using System.IO;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

internal static class SimulationInputChecks
{
    private sealed class Executor : IRobotClient
    {
        public bool IsConnected { get; private set; } = true;
        public string ExecutionDomain => "TwinSimulation";
        public string CompletionText => "沙盘仿真已完成";
        public List<Guid> Products { get; } = [];
        public int Finished { get; private set; }

        public Task ConnectAsync(AutomationSettings settings, CancellationToken token)
        {
            return Task.CompletedTask;
        }

        public Task PrepareAsync(IReadOnlyList<ProductProfile> products,
            AutomationSettings settings, CancellationToken token)
        {
            return Task.CompletedTask;
        }

        public Task EndRunAsync(AutomationSettings settings, CancellationToken token)
        {
            Finished++;
            return Task.CompletedTask;
        }

        public Task<string> SendAsync(Guid runId, long sequence, RecognitionDecision decision,
            AutomationSettings settings, CancellationToken token, Guid? itemId = null)
        {
            Products.Add(decision.Product!.Id);
            return Task.FromResult("simulated submission");
        }

        public async Task<string> WaitForCompletionAsync(Guid runId, long sequence, Guid itemId,
            AutomationSettings settings, Func<string, Task> progress, CancellationToken token)
        {
            await progress("沙盘仿真已接收");
            await progress("沙盘仿真执行中");
            await progress(CompletionText);
            return CompletionText;
        }

        public void Disconnect()
        {
            IsConnected = false;
        }

        public void Dispose()
        {
            Disconnect();
        }
    }

    /// <summary>以真实产品档案及原生算法验证默认沙盘输入，不创建或枚举任何相机。</summary>
    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool condition, string name)
        {
            if (!condition)
            {
                throw new Exception("沙盘输入检查失败：" + name);
            }

            checks++;
        }

        string directory = Path.Combine(Path.GetTempPath(), "dt-library-sim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var entries = new List<ProductEntry>();
            for (int index = 0; index < 2; index++)
            {
                var pixels = Enumerable.Repeat((byte)255, 96 * 80 * 3).ToArray();
                for (int y = 16; y < 48; y++)
                {
                    for (int x = 16; x < (index == 0 ? 40 : 68); x++)
                    {
                        for (int channel = 0; channel < 3; channel++)
                        {
                            pixels[(y * 96 + x) * 3 + channel] = 0;
                        }
                    }
                }

                using var image = NativeImage.FromPixels(pixels, 96, 80, 3);
                var recipe = new ProcessingSettings { Filter = FilterKind.None, MinArea = 80 };
                using var measured = ProductPipeline.Measure(image, recipe);
                entries.Add(ProductStore.Save(directory, "仿真产品" + index, image, measured, recipe));
            }

            var settings = new AutomationSettings
            {
                UseTwinSimulation = true,
                UseImageSequence = false,
                ImageSequenceDirectory = "",
                SamplingHz = 20,
                StableFrames = 2
            };
            Check(!AutomationInput.RequiresCamera(settings), "沙盘默认不需要相机");
            Check(AutomationInput.RequiresCamera(new AutomationSettings { UseTwinSimulation = false }),
                "非沙盘相机输入仍保留");
            Check(!AutomationInput.RequiresCamera(new AutomationSettings
            {
                UseTwinSimulation = false, UseImageSequence = true
            }), "显式图片回放不需要相机");
            IProductFrameSource CameraMustNotOpen()
            {
                throw new Exception("沙盘路径错误调用了相机工厂");
            }

            using (var source = AutomationInput.Create(settings, entries, CameraMustNotOpen))
            {
                Check(source is ProductSampleFrameSource, "无需目录即选择产品库仿真");
                var occupied = new List<bool>();
                for (int frame = 0; frame < 18; frame++)
                {
                    using var image = source.Capture(default);
                    occupied.Add(((ISimulationFrameSource)source).IsOccupied);
                    Check(image.Width == 96 && image.Height == 80, "仿真图像保持产品分辨率");
                }

                Check(occupied.Take(3).All(value => !value) && occupied.Skip(3).Take(4).All(value => value)
                    && occupied.Skip(7).Take(3).All(value => !value), "自动生成稳定空场和驻留帧");
                Check(occupied[17], "所有产品结束后自动循环");
            }

            using var executor = new Executor();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var samples = new List<AutomaticSample>();
            string log = Path.Combine(directory, "run.jsonl");
            try
            {
                await AutomaticRecognition.RunAsync(
                    () => AutomationInput.Create(settings, entries, CameraMustNotOpen),
                    entries.Select(entry => entry.Profile).ToArray(), settings, executor, log,
                    (sample, _, _) =>
                    {
                        samples.Add(sample);
                        if (samples.Count == 15)
                        {
                            stop.Cancel();
                        }

                        return Task.CompletedTask;
                    }, stop.Token);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }

            Check(samples.Count == 15 && samples.Count(sample => sample.Sent) == 2,
                "两个产品分别唯一提交，驻留不重复");
            Check(executor.Products.SequenceEqual(entries.Select(entry => entry.Profile.Id)), "按库中产品顺序仿真识别");
            Check(samples.Take(3).All(sample => sample.Decision.Status == RecognitionStatus.InvalidTarget),
                "显式仿真空场不产生虚假模型检测");
            var history = RunHistory.Query(directory, new HistoryQuery(null, null), default);
            Check(history.Summary.SimulationCompleted == 2 && history.Summary.Items == 2,
                "仿真识别保留逐件完成记录");
            Check(RunHistory.ReadContext(history.Items[0]).Contains("ProductSamples"), "运行快照标明产品库仿真输入");
            Check(executor.Finished == 1, "退出时结束仿真执行会话");
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        return checks;
    }
}
