using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    /// <summary>
    /// 向独立沙盘发布只读遥测；无项目引用，管道不可用时不阻塞相机和机器人通信。
    /// </summary>
    internal sealed class SortingTelemetryPublisher : IDisposable
    {
        private sealed record ProductIdentity(Guid Id, string Name);
        private sealed record Session(bool Running, ProductIdentity[] Products);
        private sealed record PendingSample(AutomaticSample Sample, BitmapSource Image);

        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<PendingSample> _queue = Channel.CreateBounded<PendingSample>(
            new BoundedChannelOptions(16)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            });
        private Session _session = new(false, []);
        private readonly Task _worker;

        internal Task Completion => _worker;

        /// <summary>后台连接同一 Windows 用户的沙盘，程序启动顺序不受限制。</summary>
        public SortingTelemetryPublisher()
        {
            _worker = Task.Run(PublishLoopAsync);
        }

        /// <summary>替换只读会话快照；产品列表只包含身份与名称，不包含文件路径。</summary>
        public void SetSession(bool running, IEnumerable<ProductProfile> products)
        {
            var identities = products.Take(128)
                .Select(product => new ProductIdentity(product.Id, product.Name)).ToArray();
            Volatile.Write(ref _session, new Session(running, identities));
        }

        /// <summary>只将冻结位图放入有界队列，编码和网络等待都由后台任务负责。</summary>
        public void TryPublish(AutomaticSample sample, BitmapSource image)
        {
            if (!_stop.IsCancellationRequested && image.IsFrozen)
            {
                _queue.Writer.TryWrite(new PendingSample(sample, image));
            }
        }

        private async Task PublishLoopAsync()
        {
            var token = _stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await using var pipe = new NamedPipeClientStream(".",
                            "RobotVisionSortingTwin.v1", PipeDirection.Out, PipeOptions.Asynchronous);
                        await pipe.ConnectAsync(300, token);
                        var writer = new StreamWriter(pipe, new UTF8Encoding(false),
                            4096, true) { AutoFlush = true, NewLine = "\n" };
                        // 重新连接只跟随新采样，避免把断线期间的积压误当作实时产线。
                        while (_queue.Reader.TryRead(out _))
                        {
                        }

                        await WriteSessionAsync(writer, token);
                        using var heartbeat = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
                        var ticks = 0;
                        while (await heartbeat.WaitForNextTickAsync(token))
                        {
                            while (_queue.Reader.TryRead(out var pending))
                            {
                                await WriteSampleAsync(writer, pending, token);
                            }

                            if (++ticks % 4 == 0)
                            {
                                await WriteSessionAsync(writer, token);
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or TimeoutException
                        or UnauthorizedAccessException)
                    {
                        // 沙盘为可选观察端；失败不改变产品识别和机器人发送的业务结果。
                        await Task.Delay(700, token);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }

        private async Task WriteSessionAsync(StreamWriter writer, CancellationToken token)
        {
            var session = Volatile.Read(ref _session);
            var message = new
            {
                Schema = "robot-vision-twin/v1",
                Type = "session",
                session.Running,
                Time = DateTimeOffset.UtcNow,
                session.Products
            };
            await WriteLineAsync(writer, JsonSerializer.Serialize(message), token);
        }

        private async Task WriteSampleAsync(
            StreamWriter writer, PendingSample pending, CancellationToken token)
        {
            var session = Volatile.Read(ref _session);
            var sample = pending.Sample;
            var decision = sample.Decision;
            var message = new
            {
                Schema = "robot-vision-twin/v1",
                Type = "sample",
                session.Running,
                sample.RunId,
                sample.Sequence,
                sample.ItemId,
                sample.WorkflowState,
                sample.ExecutionDomain,
                SupportsItemIdentity = true,
                sample.Time,
                Status = decision.Status.ToString(),
                ProductId = decision.Product?.Id,
                ProductName = decision.Product?.Name,
                decision.Area,
                decision.Perimeter,
                decision.Method,
                decision.Yolo,
                sample.Sent,
                sample.ElapsedMs,
                ImageJpeg = EncodePreview(pending.Image)
            };
            await WriteLineAsync(writer, JsonSerializer.Serialize(message), token);
        }

        /// <summary>单条写入最多等待一秒；沙盘繁忙不会无限积压后台任务。</summary>
        private static async Task WriteLineAsync(
            StreamWriter writer, string line, CancellationToken token)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await writer.WriteLineAsync(line.AsMemory(), timeout.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new IOException("沙盘遥测写入超时。");
            }
        }

        /// <summary>将冻结显示图缩至最长边 320 像素；编码失败时仍发布识别数值。</summary>
        internal static string? EncodePreview(BitmapSource source)
        {
            try
            {
                var scale = Math.Min(1, 320.0 / Math.Max(source.PixelWidth, source.PixelHeight));
                var image = new TransformedBitmap(source, new ScaleTransform(scale, scale));
                image.Freeze();
                var encoder = new JpegBitmapEncoder { QualityLevel = 72 };
                encoder.Frames.Add(BitmapFrame.Create(image));
                using var stream = new MemoryStream();
                encoder.Save(stream);
                return stream.Length <= 100000 ? Convert.ToBase64String(stream.ToArray()) : null;
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException
                or InvalidOperationException or IOException)
            {
                return null;
            }
        }

        /// <summary>立即取消后台等待；由后台任务退出后释放取消资源。</summary>
        public void Dispose()
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }

            _queue.Writer.TryComplete();
            _stop.Cancel();
            _ = _worker.ContinueWith(_ => _stop.Dispose(), TaskScheduler.Default);
        }
    }
}
