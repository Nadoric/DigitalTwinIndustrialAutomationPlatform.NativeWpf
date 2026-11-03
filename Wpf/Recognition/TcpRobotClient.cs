using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public sealed class TcpRobotClient : IDisposable
    {
        /// <summary>
        /// 为一次网络连接建立独立的生命周期状态。
        /// </summary>
        /// <remarks>
        /// 连接对象同时持有客户端和取消控制器，后台观察结束时统一释放资源。
        /// </remarks>
        /// <param name="client">已创建并由本连接对象管理的网络客户端。</param>
        private sealed class Connection(TcpClient client)
        {
            public TcpClient Client { get; } = client;
            public CancellationTokenSource Lifetime { get; } = new();

            public volatile bool Alive = true;
        }

        private Connection? _connection;
        private int _disposed;
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        public bool IsConnected => Volatile.Read(ref _connection)?.Alive == true;

        /// <summary>
        /// 使用当前主机、端口和超时建立新的机器人连接。
        /// </summary>
        /// <remarks>
        /// 先断开旧连接，成功后原子替换连接状态并启动断线观察；关闭期间完成的连接会立即释放。
        /// </remarks>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        public async Task ConnectAsync(AutomationSettings settings, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            settings.Validate();
            Disconnect();
            var client = new TcpClient { NoDelay = true };
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.ConnectTimeoutSeconds));
            try
            {
                await client.ConnectAsync(settings.Host.Trim(), settings.Port, timeout.Token)
                    .ConfigureAwait(false);
                timeout.Token.ThrowIfCancellationRequested();
                var connection = new Connection(client);
                Interlocked.Exchange(ref _connection, connection);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    Disconnect();
                    connection.Lifetime.Dispose();
                    throw new ObjectDisposedException(nameof(TcpRobotClient));
                }

                _ = MonitorConnectionAsync(connection);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 持续消费对端数据并观察连接关闭。
        /// </summary>
        /// <remarks>
        /// 当前协议不解析回复作为执行确认；读取结束或失败都会标记断线并释放连接资源。
        /// </remarks>
        /// <param name="connection">需要观察和释放的单次网络连接会话。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private static async Task MonitorConnectionAsync(Connection connection)
        {
            try
            {
                // 消费对端数据并检测 EOF。当前不解释这些字节，不将其视为分拣完成 ACK。
                var buffer = new byte[1024];
                var stream = connection.Client.GetStream();
                while (
                    await stream.ReadAsync(buffer, connection.Lifetime.Token).ConfigureAwait(false)
                    != 0)
                {
                }
            }
            catch (Exception)
            { /* 读取错误与关闭均标记断线，由运行循环报告。 */
            }
            finally
            {
                connection.Alive = false;
                connection.Client.Dispose();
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
            CancellationToken token
        )
        {
            if (decision.Status != RecognitionStatus.Recognized || decision.Product is null)
            {
                throw new ArgumentException("只能发送唯一识别成功的产品类型。");
            }

            var message = JsonSerializer.Serialize(new {
                type = "product_recognized",
                version = 1,
                runId,
                sequence,
                timestamp = DateTimeOffset.UtcNow,
                productId = decision.Product.Id,
                productType = decision.Product.Name,
                areaPx2 = decision.Area,
                perimeterPx = decision.Perimeter,
                areaErrorPercent = decision.AreaErrorPercent,
                perimeterErrorPercent = decision.PerimeterErrorPercent
            });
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
                await connection.Client.GetStream()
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
        /// 移除当前连接并取消其后台观察任务。
        /// </summary>
        /// <remarks>
        /// 通过原子交换避免重复取得同一连接，随后关闭套接字以唤醒可能阻塞的读写。
        /// </remarks>
        public void Disconnect()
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

            connection.Client.Dispose();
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
