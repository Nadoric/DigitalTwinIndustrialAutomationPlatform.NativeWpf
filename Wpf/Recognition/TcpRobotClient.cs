using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public class TcpRobotClient : IRobotClient
    {
        /// <summary>
        /// 为一次网络连接建立独立的生命周期状态。
        /// </summary>
        /// <remarks>
        /// 连接对象同时持有客户端和取消控制器，后台观察结束时统一释放资源。
        /// </remarks>
        /// <param name="client">已创建并由本连接对象管理的网络客户端。</param>
        private sealed class Connection(Stream stream, IDisposable owner)
        {
            public Stream Stream { get; } = stream;
            public IDisposable Owner { get; } = owner;
            public CancellationTokenSource Lifetime { get; } = new();

            public volatile bool Alive = true;
            public Channel<string> Feedback { get; } = Channel.CreateBounded<string>(64);
        }

        private Connection? _connection;
        private int _disposed;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        public bool IsConnected => Volatile.Read(ref _connection)?.Alive == true;
        public virtual string ExecutionDomain => "RobotTcp";
        protected virtual string FeedbackSubject => "机器人";
        protected virtual string? PreviewJpeg => null;
        public string CompletionText => FeedbackSubject + "已完成";

        public virtual Task PrepareAsync(IReadOnlyList<ProductProfile> products,
            AutomationSettings settings, CancellationToken token)
        {
            return Task.CompletedTask;
        }

        /// <summary>
        /// 使用当前主机、端口和超时建立新的机器人连接。
        /// </summary>
        /// <remarks>
        /// 先断开旧连接，成功后原子替换连接状态并启动断线观察；关闭期间完成的连接会立即释放。
        /// </remarks>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        public virtual async Task ConnectAsync(AutomationSettings settings, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            settings.Validate();
            if (settings.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(settings.Host)
                || Uri.CheckHostName(settings.Host.Trim()) == UriHostNameType.Unknown)
            {
                throw new ArgumentException("TCP 执行端需要有效主机和端口。");
            }
            Disconnect();
            var client = new TcpClient { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.ConnectTimeoutSeconds));
            try
            {
                await client.ConnectAsync(settings.Host.Trim(), settings.Port, timeout.Token)
                    .ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                AttachConnection(client.GetStream(), client);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public virtual Task EndRunAsync(AutomationSettings settings, CancellationToken token)
        {
            return Task.CompletedTask;
        }

        protected void AttachConnection(Stream stream, IDisposable owner)
        {
            var connection = new Connection(stream, owner);
            Interlocked.Exchange(ref _connection, connection);
            if (Volatile.Read(ref _disposed) != 0)
            {
                Disconnect();
                connection.Lifetime.Dispose();
                throw new ObjectDisposedException(nameof(TcpRobotClient));
            }

            _ = MonitorConnectionAsync(connection);
        }

        protected virtual bool HandleSideMessage(string text)
        {
            return false;
        }

        /// <summary>
        /// 持续消费对端数据并观察连接关闭。
        /// </summary>
        /// <remarks>
        /// 按有界 NDJSON 行缓存回复，v2 发送流程按产品身份消费；读取失败会释放连接。
        /// </remarks>
        /// <param name="connection">需要观察和释放的单次网络连接会话。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task MonitorConnectionAsync(Connection connection)
        {
            try
            {
                var buffer = new byte[1024];
                var line = new List<byte>();
                var stream = connection.Stream;
                int count;
                while ((count = await stream.ReadAsync(buffer, connection.Lifetime.Token)
                    .ConfigureAwait(false)) != 0)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (buffer[i] == 10)
                        {
                            string text = Encoding.UTF8.GetString(line.ToArray());
                            line.Clear();
                            if (HandleSideMessage(text))
                            {
                                continue;
                            }

                            if (!connection.Feedback.Writer.TryWrite(text))
                            {
                                throw new IOException("机器人回复队列溢出。");
                            }
                        }
                        else
                        {
                            line.Add(buffer[i]);
                            if (line.Count > 16384)
                            {
                                throw new IOException("机器人回复超过长度限制。");
                            }
                        }
                    }
                }
            }
            catch (Exception)
            { /* 读取错误与关闭均标记断线，由运行循环报告。 */
            }
            finally
            {
                connection.Alive = false;
                connection.Feedback.Writer.TryComplete();
                connection.Owner.Dispose();
                connection.Lifetime.Dispose();
            }
        }

        /// <summary>
        /// 将唯一识别成功的产品结果编码为一行消息并发送。
        /// </summary>
        /// <remarks>
        /// 串行化并发写入，为每次发送设置取消和超时；写入失败会断开连接，不自动重发。
        /// </remarks>
        /// <param name="runId">本次自动识别运行的唯一标识。</param>
        /// <param name="sequence">本次运行内单调递增的采样序号。</param>
        /// <param name="decision">唯一识别成功后准备发送的产品判定结果。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <returns>完成后提供已写入网络流的完整消息文本的任务。</returns>
        public async Task<string> SendAsync(
            Guid runId,
            long sequence,
            RecognitionDecision decision,
            AutomationSettings settings,
            CancellationToken token,
            Guid? itemId = null
        )
        {
            if (decision.Status != RecognitionStatus.Recognized || decision.Product is null)
            {
                throw new ArgumentException("只能发送唯一识别成功的产品类型。");
            }

            var message = JsonSerializer.Serialize(new {
                type = "product_recognized",
                version = itemId.HasValue ? 2 : 1,
                itemId,
                runId,
                sequence,
                timestamp = DateTimeOffset.UtcNow,
                productId = decision.Product.Id,
                productType = decision.Product.Name,
                areaPx2 = decision.Area,
                perimeterPx = decision.Perimeter,
                areaErrorPercent = decision.AreaErrorPercent,
                perimeterErrorPercent = decision.PerimeterErrorPercent,
                recognitionMethod = decision.Method,
                yolo = decision.Yolo,
                executionDomain = ExecutionDomain,
                imageJpeg = PreviewJpeg
            });
            return await WriteMessageAsync(message, settings, token).ConfigureAwait(false);
        }

        protected async Task<string> WriteMessageAsync(string message,
            AutomationSettings settings, CancellationToken token)
        {
            await _writeGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var connection = Volatile.Read(ref _connection);
                if (connection?.Alive != true)
                {
                    throw new IOException("机器人 TCP 连接已断开。");
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(settings.SendTimeoutSeconds));
                await connection.Stream
                    .WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), timeout.Token)
                    .ConfigureAwait(false);
                return message;
            }
            catch
            {
                Disconnect();
                throw;
            }
            finally
            {
                _writeGate.Release();
            }
        }

        /// <summary>
        /// 等待当前物件的 v2 接收和执行反馈；超时不重发，调用方负责异常落盘与断开。
        /// </summary>
        /// <remarks>
        /// 首次接收确认后使用独立完成超时，重复确认不会延长等待时间。
        /// </remarks>
        public async Task<string> WaitForCompletionAsync(
            Guid runId,
            long sequence,
            Guid itemId,
            AutomationSettings settings,
            Func<string, Task> progress,
            CancellationToken token)
        {
            var connection = Volatile.Read(ref _connection)
                ?? throw new IOException("机器人连接已断开。");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.FeedbackTimeoutSeconds));
            await progress("已发送，等待接收确认");
            bool accepted = false;
            try
            {
                while (await connection.Feedback.Reader.WaitToReadAsync(timeout.Token))
                {
                    while (connection.Feedback.Reader.TryRead(out var line))
                    {
                        token.ThrowIfCancellationRequested();
                        using var json = JsonDocument.Parse(line);
                        var value = json.RootElement;
                        if (value.GetProperty("type").GetString() != "robot_feedback"
                            || value.GetProperty("version").GetInt32() != 2
                            || value.GetProperty("runId").GetGuid() != runId
                            || value.GetProperty("sequence").GetInt64() != sequence
                            || value.GetProperty("itemId").GetGuid() != itemId)
                        {
                            continue;
                        }

                        string? status = value.GetProperty("status").GetString();
                        if (status is "busy" or "failed")
                        {
                            string reason = value.TryGetProperty("message", out var detail)
                                ? detail.GetString() ?? "" : "";
                            throw new IOException(FeedbackSubject + "反馈：" + status + " · " + reason);
                        }

                        if (status == "accepted" && !accepted)
                        {
                            accepted = true;
                            timeout.CancelAfter(TimeSpan.FromSeconds(settings.CompletionTimeoutSeconds));
                            await progress(FeedbackSubject + "已接收");
                        }
                        else if (status == "executing" && accepted)
                        {
                            await progress(FeedbackSubject + "执行中");
                        }
                        else if (status == "completed" && accepted)
                        {
                            await progress(CompletionText);
                            return CompletionText;
                        }
                        else if (status != "accepted")
                        {
                            throw new IOException("机器人反馈状态或顺序无效。");
                        }
                    }
                }

                throw new IOException("等待反馈时机器人连接已断开。");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException(accepted ? "机器人执行完成超时。" : "机器人接收确认超时。");
            }
        }

        public virtual void Disconnect()
        {
            var connection = Interlocked.Exchange(ref _connection, null);
            if (connection is null)
            {
                return;
            }

            connection.Alive = false;
            try
            {
                connection.Lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            connection.Owner.Dispose();
        }

        /// <summary>
        /// 标记客户端已释放并关闭现有连接。
        /// </summary>
        /// <remarks>
        /// 标志用于阻止后续重新连接，资源清理由统一断开入口执行。
        /// </remarks>
        public void Dispose()
        {
            Interlocked.Exchange(ref _disposed, 1);
            Disconnect();
        }
    }
}
