using System.Diagnostics;
using System.IO;
using System.Text.Json;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

internal static class TwinLinkChecks
{
    private sealed class LimitedSimulationSource(ISimulationFrameSource source, int frameCount)
        : ISimulationFrameSource
    {
        private int _remaining = frameCount;
        public bool IsOccupied => source.IsOccupied;

        public NativeImage Capture(CancellationToken token)
        {
            if (_remaining-- == 0)
            {
                throw new FrameSequenceEndedException();
            }

            return source.Capture(token);
        }

        public void Dispose()
        {
            source.Dispose();
        }
    }

    private static NativeImage Scene(bool occupied)
    {
        var pixels = Enumerable.Repeat((byte)255, 320 * 240 * 3).ToArray();
        if (occupied)
        {
            for (int y = 80; y < 160; y++)
            {
                for (int x = 100; x < 220; x++)
                {
                    for (int channel = 0; channel < 3; channel++)
                    {
                        pixels[(y * 320 + x) * 3 + channel] = 0;
                    }
                }
            }
        }

        return NativeImage.FromPixels(pixels, 320, 240, 3);
    }

    private static ProductProfile WriteDemo(string directory)
    {
        Directory.CreateDirectory(directory);
        string frames = Path.Combine(directory, "frames");
        string productDirectory = Path.Combine(directory, "product");
        Directory.CreateDirectory(frames);
        Directory.CreateDirectory(productDirectory);
        using var empty = Scene(false);
        using var occupied = Scene(true);
        var recipe = new ProcessingSettings { Filter = FilterKind.None, MinArea = 80 };
        using var measurement = ProductPipeline.Measure(occupied, recipe);
        var profile = new ProductProfile
        {
            Id = Guid.Parse("7bb37482-83ad-44e2-b2dc-63b0397d9617"),
            Name = "沙盘联动样例方块",
            ImageWidth = 320,
            ImageHeight = 240,
            Recipe = recipe,
            Area = measurement.Area,
            Perimeter = measurement.Perimeter
        };
        File.WriteAllText(Path.Combine(productDirectory, "product.json"),
            JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }));
        File.WriteAllBytes(Path.Combine(productDirectory, "original.png"), occupied.Encode(".png"));
        File.WriteAllBytes(Path.Combine(productDirectory, "processed.png"), measurement.Processed.Encode(".png"));
        File.WriteAllBytes(Path.Combine(productDirectory, "binary.png"), measurement.Binary.Encode(".png"));
        for (int index = 0; index < 21; index++)
        {
            bool hasProduct = index is >= 3 and < 9 or >= 12 and < 18;
            File.WriteAllBytes(Path.Combine(frames, $"frame_{index:D4}.png"),
                hasProduct ? occupied.Encode(".png") : empty.Encode(".png"));
        }

        return profile;
    }

    public static void CreateDemo()
    {
        string directory = Path.GetFullPath("samples/twin-link-demo");
        WriteDemo(directory);
        Console.WriteLine("Demo product: " + Path.Combine(directory, "product"));
        Console.WriteLine("Demo frames: " + Path.Combine(directory, "frames"));
    }

    public static async Task<int> RunAsync(string twinTestExecutable, bool useProductSamples = false)
    {
        int checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition)
            {
                throw new Exception("双向跨进程检查失败：" + name);
            }

            checks++;
        }

        string pipeName = "RobotVisionTwin.Test." + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(Path.GetFullPath(twinTestExecutable))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("--execution-host");
        start.ArgumentList.Add(pipeName);
        using var process = Process.Start(start) ?? throw new IOException("无法启动沙盘验证宿主。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        string directory = Path.Combine(Path.GetTempPath(), "dt-twin-link-" + Guid.NewGuid().ToString("N"));
        try
        {
            var profile = WriteDemo(directory);
            var settings = new AutomationSettings
            {
                UseTwinSimulation = true,
                UseImageSequence = true,
                ImageSequenceDirectory = Path.Combine(directory, "frames"),
                Host = "",
                Port = 0,
                SamplingHz = 20,
                StableFrames = 3,
                RequireRobotFeedback = false,
                ConnectTimeoutSeconds = 5
            };
            using var robot = new TwinRobotClient(pipeName);
            await robot.ConnectAsync(settings, default);
            await robot.PrepareAsync([profile], settings, default);
            Check(robot.IsConnected && robot.ExecutionDomain == "TwinSimulation", "无需 TCP 主机与实体设备");
            if (useProductSamples)
            {
                settings.UseImageSequence = false;
                settings.ImageSequenceDirectory = "";
                Check(!AutomationInput.RequiresCamera(settings), "默认沙盘输入不需要相机或回放目录");
            }

            IProductFrameSource SourceFactory()
            {
                if (useProductSamples)
                {
                    var source = (ISimulationFrameSource)AutomationInput.Create(settings,
                        [new ProductEntry(profile, Path.Combine(directory, "product"))],
                        () => throw new Exception("错误打开相机"));
                    return new LimitedSimulationSource(source, 21);
                }

                return new ImageSequenceSource(settings.ImageSequenceDirectory);
            }
            var samples = new List<AutomaticSample>();
            var progress = new List<string>();
            string log = Path.Combine(directory, "run.jsonl");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await AutomaticRecognition.RunAsync(SourceFactory,
                [profile], settings, robot, log, (sample, _, _) =>
                {
                    samples.Add(sample);
                    return Task.CompletedTask;
                }, timeout.Token, progress: progress.Add);
            Check(samples.Count == 21, "图片序列不丢帧且正常结束");
            var sent = samples.Where(sample => sample.Sent).ToArray();
            Check(sent.Length == 2 && sent[0].ItemId != sent[1].ItemId, "两件驻留工件各发送一次");
            Check(sent.All(sample => sample.WorkflowState == "沙盘仿真已完成"
                && sample.ExecutionDomain == "TwinSimulation"), "强制等待仿真完成，不能被旧反馈设置关闭");
            Check(progress.Contains("沙盘仿真已接收") && progress.Contains("沙盘仿真执行中")
                && progress.Contains("沙盘仿真已完成"), "完整接收执行完成链");
            var history = RunHistory.Query(directory, new HistoryQuery(null, null), default);
            Check(history.Summary.Items == 2 && history.Summary.Completed == 2
                && history.Summary.SimulationCompleted == 2, "统计明确区分沙盘仿真完成");
            Check(history.Items.All(item => item.OutcomeText == "沙盘仿真完成"), "详情不冒充实体执行");
            Check(File.ReadAllLines(log).Any(line => line.Contains("run_finished")), "序列结束有正常终止事件");
            var first = sent[0];
            await robot.SendAsync(first.RunId, first.Sequence, first.Decision, settings,
                default, first.ItemId);
            await robot.WaitForCompletionAsync(first.RunId, first.Sequence, first.ItemId!.Value,
                settings, _ => Task.CompletedTask, default);
            await Task.Delay(1200);
            Check(robot.RemoteState?.Sorted == 2 && robot.RemoteState.InFlight == 0,
                "重复执行命令不重复创建仿真工件");
            Check(robot.RemoteState?.Paused == true && robot.RemoteState.PreviewAvailable,
                "序列结束暂停沙盘，识别预览随执行命令到达");
            await Task.Delay(4200);
            Check(robot.IsConnected && robot.HasFreshState, "空闲期间双向心跳不堵塞反馈队列");
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await AutomaticRecognition.RunAsync(SourceFactory,
                    [profile], settings, robot, Path.Combine(directory, "cancelled.jsonl"),
                    (_, _, _) => Task.CompletedTask, cancel.Token, progress: state =>
                    {
                        if (state == "沙盘仿真执行中")
                        {
                            cancel.Cancel();
                        }
                    });
                Check(false, "执行中取消应中断等待");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                Check(!robot.IsConnected, "执行中取消断开并保留未知结果");
            }

            var afterCancel = RunHistory.Query(directory, new HistoryQuery(null, null), default);
            Check(afterCancel.Summary.Unknown == 1 && afterCancel.Summary.SimulationCompleted == 2,
                "取消件不伪造仿真完成");
            robot.Disconnect();
            Check(!robot.IsConnected, "主动断开清理本机执行连接");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(true);
            }

            await process.WaitForExitAsync();
            string diagnostics = await error;
            await output;
            if (!string.IsNullOrWhiteSpace(diagnostics))
            {
                Console.WriteLine(diagnostics);
            }

            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }

        return checks;
    }
}
