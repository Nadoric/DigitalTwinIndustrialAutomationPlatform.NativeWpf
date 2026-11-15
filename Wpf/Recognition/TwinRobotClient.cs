using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public sealed record TwinRemoteState
    {
        public string Type { get; init; } = "twin_state";
        public string Protocol { get; init; } = "";
        public bool SimulationOnly { get; init; }
        public bool LiveMode { get; init; }
        public bool Paused { get; init; }
        public bool EmergencyStopped { get; init; }
        public string Alarm { get; init; } = "";
        public int InFlight { get; init; }
        public int Sorted { get; init; }
        public int[] Bins { get; init; } = [];
        public double RobotProgress { get; init; }
        public DateTimeOffset Time { get; init; }
        public bool PreviewAvailable { get; init; }
    }

    /// <summary>只连接当前用户的本机沙盘管道；不打开网络端口或实体机器人。</summary>
    public sealed class TwinRobotClient : TcpRobotClient, IRobotPreviewSink
    {
        public const string PipeName = "RobotVisionSortingTwin.Execution.v1";
        public const string Protocol = "robot-vision-twin/execute-v1";
        private CancellationTokenSource? _heartbeatStop;
        private TwinRemoteState? _state;
        private long _lastStateTicks;
        private readonly string _pipeName;
        private string? _preview;
        public override string ExecutionDomain => "TwinSimulation";
        protected override string FeedbackSubject => "沙盘仿真";
        protected override string? PreviewJpeg => _preview;
        public TwinRemoteState? RemoteState => Volatile.Read(ref _state);
        public bool HasFreshState => DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastStateTicks)
            < TimeSpan.FromSeconds(4).Ticks;

        public TwinRobotClient(string pipeName = PipeName)
        {
            _pipeName = pipeName;
        }

        public void SetPreview(string? jpegBase64)
        {
            _preview = jpegBase64?.Length <= 48000 ? jpegBase64 : null;
        }

        public override async Task ConnectAsync(AutomationSettings settings, CancellationToken token)
        {
            settings.Validate();
            Disconnect();
            var pipe = new NamedPipeClientStream(".", _pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(settings.ConnectTimeoutSeconds * 1000, token).ConfigureAwait(false);
                AttachConnection(pipe, pipe);
                Interlocked.Exchange(ref _lastStateTicks, DateTime.UtcNow.Ticks);
                var stop = new CancellationTokenSource();
                _heartbeatStop = stop;
                _ = HeartbeatAsync(settings, stop);
                await ExchangeAsync("twin_hello", [], settings, token).ConfigureAwait(false);
            }
            catch
            {
                Disconnect();
                pipe.Dispose();
                throw;
            }
        }

        public override Task PrepareAsync(IReadOnlyList<ProductProfile> products,
            AutomationSettings settings, CancellationToken token)
        {
            if (products.Count > 128)
            {
                throw new ArgumentException("沙盘联动产品目录最多 128 类。");
            }

            return ExchangeAsync("twin_session", products, settings, token);
        }

        public override async Task EndRunAsync(AutomationSettings settings, CancellationToken token)
        {
            if (!IsConnected || token.IsCancellationRequested)
            {
                Disconnect();
                return;
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await ExchangeAsync("twin_stop", [], settings, timeout.Token).ConfigureAwait(false);
            }
            catch
            {
                Disconnect();
                throw;
            }
        }

        private async Task ExchangeAsync(string type, IReadOnlyList<ProductProfile> products,
            AutomationSettings settings, CancellationToken token)
        {
            Guid identity = Guid.NewGuid();
            string message = JsonSerializer.Serialize(new
            {
                type,
                protocol = Protocol,
                version = 1,
                runId = identity,
                sequence = 0,
                itemId = identity,
                products = products.Select(product => new { product.Id, product.Name }).ToArray()
            });
            await WriteMessageAsync(message, settings, token).ConfigureAwait(false);
            await WaitForCompletionAsync(identity, 0, identity, settings,
                _ => Task.CompletedTask, token).ConfigureAwait(false);
        }

        protected override bool HandleSideMessage(string text)
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.GetProperty("type").GetString() != "twin_state")
            {
                return false;
            }

            var state = JsonSerializer.Deserialize<TwinRemoteState>(text,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("沙盘状态为空。");
            if (state.Protocol != Protocol || !state.SimulationOnly || state.Bins is null
                || state.Bins.Length != 3 || state.Bins.Any(value => value is < 0 or > 30)
                || state.InFlight is < 0 or > 64 || state.Sorted < 0 || state.Alarm is null
                || state.Alarm.Length > 512 || !double.IsFinite(state.RobotProgress)
                || state.RobotProgress is < 0 or > 1)
            {
                throw new InvalidDataException("当前连接不是受支持的仿真执行端。");
            }

            Volatile.Write(ref _state, state);
            Interlocked.Exchange(ref _lastStateTicks, DateTime.UtcNow.Ticks);
            return true;
        }

        private async Task HeartbeatAsync(AutomationSettings settings, CancellationTokenSource stop)
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (await timer.WaitForNextTickAsync(stop.Token).ConfigureAwait(false))
                {
                    await WriteMessageAsync("{\"type\":\"twin_heartbeat\",\"version\":1}",
                        settings, stop.Token).ConfigureAwait(false);
                    if (Interlocked.Read(ref _lastStateTicks) != 0 && !HasFreshState)
                    {
                        throw new IOException("沙盘状态心跳超时。");
                    }
                }
            }
            catch (Exception)
            {
                if (ReferenceEquals(_heartbeatStop, stop))
                {
                    Disconnect();
                }
            }
            finally
            {
                stop.Dispose();
            }
        }

        public override void Disconnect()
        {
            var stop = Interlocked.Exchange(ref _heartbeatStop, null);
            if (stop is not null)
            {
                try
                {
                    stop.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            Volatile.Write(ref _state, null);
            _preview = null;
            Interlocked.Exchange(ref _lastStateTicks, 0);
            base.Disconnect();
        }
    }
}
