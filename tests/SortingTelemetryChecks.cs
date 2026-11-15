using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

internal static class SortingTelemetryChecks
{
    /// <summary>跨进程集成检查专用发送端，只发送合成采样，不操作相机或实体机器人。</summary>
    public static async Task PublishDemoAsync()
    {
        var publisher = new SortingTelemetryPublisher();
        try
        {
            var profile = new ProductProfile
            {
                Id = Guid.Parse("c0d83cd0-c580-487f-9c11-fc53f88c00a1"),
                Name = "跨进程验证工件"
            };
            publisher.SetSession(true, [profile]);
            var pixels = new byte[64 * 48];
            Array.Fill(pixels, (byte)180);
            var image = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Gray8,
                null, pixels, 64);
            image.Freeze();
            var runId = Guid.NewGuid();
            var decision = new RecognitionDecision(RecognitionStatus.Recognized,
                profile, 1200, 140, 0, 0, "合成遥测采样");
            await Task.Delay(1000);
            for (var sequence = 1; sequence <= 3; sequence++)
            {
                publisher.TryPublish(new AutomaticSample(runId, sequence,
                    DateTimeOffset.UtcNow, decision, false, null, 2) { ItemId = Guid.NewGuid() }, image);
                await Task.Delay(500);
            }

            publisher.SetSession(false, [profile]);
            await Task.Delay(1400);
        }
        finally
        {
            publisher.Dispose();
            await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }

        Console.WriteLine("Published 3 synthetic telemetry samples; no physical devices used.");
    }

    /// <summary>验证真实发布器的消息、冻结图像编码、启停、断线重连与非阻塞队列。</summary>
    public static async Task<int> RunAsync()
    {
        var checks = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var publisher = new SortingTelemetryPublisher();
        try
        {
            var profile = new ProductProfile
            {
                Name = "联动验证产品",
                Area = 1200,
                Perimeter = 140,
                ImageWidth = 40,
                ImageHeight = 30
            };
            publisher.SetSession(true, [profile]);
            var pixels = new byte[40 * 30 * 3];
            Array.Fill(pixels, (byte)180);
            var image = BitmapSource.Create(40, 30, 96, 96, PixelFormats.Bgr24,
                null, pixels, 120);
            image.Freeze();
            var decision = new RecognitionDecision(RecognitionStatus.Recognized,
                profile, 1200, 140, 0, 0, "识别成功");
            var run = Guid.NewGuid();
            var sample = new AutomaticSample(run, 1, DateTimeOffset.UtcNow,
                decision, true, "test-message", 4.5);

            await using (var server = NewServer())
            {
                await server.WaitForConnectionAsync(token);
                using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                using var session = await ReadTypeAsync(reader, "session", token);
                Assert(session.RootElement.GetProperty("Schema").GetString() == "robot-vision-twin/v1",
                    "versioned independent telemetry schema");
                checks++;
                publisher.TryPublish(sample, image);
                using var actual = await ReadTypeAsync(reader, "sample", token);
                var root = actual.RootElement;
                Assert(root.GetProperty("RunId").GetGuid() == run
                    && root.GetProperty("ProductId").GetGuid() == profile.Id
                    && root.GetProperty("Sent").GetBoolean()
                    && root.GetProperty("Status").GetString() == "Recognized",
                    "publisher preserves recognition identity and TCP write state");
                checks++;
                var jpeg = Convert.FromBase64String(root.GetProperty("ImageJpeg").GetString()!);
                Assert(jpeg.Length > 100 && jpeg[0] == 0xFF && jpeg[1] == 0xD8,
                    "frozen image encoded on background worker");
                checks++;
                publisher.SetSession(false, [profile]);
                using var stopped = await ReadTypeAsync(reader, "session", token);
                Assert(!stopped.RootElement.GetProperty("Running").GetBoolean(),
                    "stop state reaches twin without extra samples");
                checks++;
            }

            await using (var server = NewServer())
            {
                await server.WaitForConnectionAsync(token);
                using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, true);
                using var session = await ReadTypeAsync(reader, "session", token);
                Assert(session.RootElement.GetProperty("Products")[0]
                    .GetProperty("Id").GetGuid() == profile.Id, "product catalog resent on reconnect");
                checks++;
                publisher.SetSession(true, [profile]);
                publisher.TryPublish(sample with { Sequence = 2 }, image);
                using var received = await ReadTypeAsync(reader, "sample", token);
                Assert(received.RootElement.GetProperty("Sequence").GetInt64() == 2,
                    "publisher reconnects and continues next sample");
                checks++;
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (var i = 0; i < 200; i++)
            {
                publisher.TryPublish(sample with { Sequence = i + 3 }, image);
            }

            Assert(watch.Elapsed < TimeSpan.FromSeconds(1),
                "offline optional twin does not block recognition callback");
            checks++;
        }
        finally
        {
            publisher.Dispose();
            await publisher.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        }

        return checks;
    }

    private static NamedPipeServerStream NewServer()
    {
        return new NamedPipeServerStream("RobotVisionSortingTwin.v1", PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    }

    private static async Task<JsonDocument> ReadTypeAsync(
        StreamReader reader, string type, CancellationToken token)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(token)
                ?? throw new InvalidOperationException("Telemetry stream closed unexpectedly.");
            var json = JsonDocument.Parse(line);
            if (json.RootElement.GetProperty("Type").GetString() == type)
            {
                return json;
            }

            json.Dispose();
        }
    }

    private static void Assert(bool condition, string name)
    {
        if (!condition)
        {
            throw new InvalidOperationException("FAIL: " + name);
        }
    }
}
