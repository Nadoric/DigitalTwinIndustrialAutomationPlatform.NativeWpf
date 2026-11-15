using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DigitalTwinIndustrialAutomationPlatform;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Recognition;
using DigitalTwinIndustrialAutomationPlatform.Views;

internal static class HistoryChecks
{
    public static void Render()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                string directory = Path.GetFullPath(Path.Combine(
                    "artifacts/verification/history-demo", Guid.NewGuid().ToString("N")));
                Directory.CreateDirectory(directory);
                string log = Path.Combine(directory, "demo.jsonl");
                File.WriteAllText(log, "");
                var pixels = Enumerable.Repeat((byte)245, 320 * 240 * 3).ToArray();
                for (int y = 70; y < 170; y++)
                {
                    for (int x = 100; x < 220; x++)
                    {
                        int index = (y * 320 + x) * 3;
                        pixels[index] = 40;
                        pixels[index + 1] = 75;
                        pixels[index + 2] = 150;
                    }
                }

                using var image = NativeImage.FromPixels(pixels, 320, 240, 3);
                var product = new ProductProfile { Name = "螺栓 A", Area = 12000, Perimeter = 440 };
                using var frame = new RecognitionFrame(image.Clone(), new RecognitionDecision(
                    RecognitionStatus.Recognized, product, 12000, 440, 0, 0, "识别成功"));
                var trace = new RunTrace(log, Guid.NewGuid(), [product],
                    new AutomationSettings { Host = "127.0.0.1", Port = 5000 });
                trace.Observe(Guid.NewGuid(), 1, DateTimeOffset.Now.AddMinutes(-3), image, frame, true);
                trace.State("机器人已完成", ItemOutcome.Completed, true, 232);
                trace.Observe(Guid.NewGuid(), 2, DateTimeOffset.Now.AddMinutes(-2), image, frame, true);
                trace.State("机器人接收确认超时", ItemOutcome.Failed, true, 5000);
                trace.Observe(Guid.NewGuid(), 3, DateTimeOffset.Now.AddMinutes(-1), image, frame, true);
                trace.State("机器人已完成", ItemOutcome.Completed, true, 240);
                var window = new RunHistoryWindow();
                window.DisplayResult(RunHistory.Query(directory, new HistoryQuery(null, null), default));
                ((DataGrid)window.FindName("HistoryGrid")).SelectedIndex = 0;
                var content = (FrameworkElement)window.Content;
                content.Measure(new Size(1280, 820));
                content.Arrange(new Rect(0, 0, 1280, 820));
                content.UpdateLayout();
                var bitmap = new RenderTargetBitmap(1280, 820, 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(content);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var stream = File.Create("artifacts/verification/wpf-history.png"))
                {
                    encoder.Save(stream);
                }

                window.Close();
                app.Shutdown();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw failure;
        }
    }

    /// <summary>用真实原生图像验证逐件存储、版本快照、查询口径、证据导出和保留策略。</summary>
    public static int Run()
    {
        int checks = 0;
        void Check(bool value, string name)
        {
            if (!value)
            {
                throw new Exception("追溯检查失败：" + name);
            }

            checks++;
        }

        string directory = Path.Combine(Path.GetTempPath(), "dt-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var profile = new ProductProfile { Name = "螺栓,\"A\"" };
            var settings = new AutomationSettings { Host = "127.0.0.1", Port = 5000, UseTwinSimulation = false };
            var options = new HistorySettings { ImageLimitMb = 1, RetentionDays = 1 };
            using var image = NativeImage.FromPixels(new byte[100 * 100 * 3], 100, 100, 3);
            var decision = new RecognitionDecision(RecognitionStatus.Recognized, profile, 100, 40, 0, 0, "识别成功");
            using var frame = new RecognitionFrame(image.Clone(), decision);
            string log = Path.Combine(directory, "run.jsonl");
            File.WriteAllText(log, "");
            var run = Guid.NewGuid();
            var item = Guid.NewGuid();
            var now = DateTimeOffset.Now;
            var trace = new RunTrace(log, run, [profile], settings, options);
            trace.Observe(item, 1, now, image, frame, false);
            var query = new HistoryQuery(null, null);
            HistoryResult Read() => RunHistory.Query(directory, query, default);
            Check(Read().Summary.Items == 1 && Read().Summary.Recognized == 0, "到料与识别分别计数");
            trace.Observe(item, 3, now.AddSeconds(1), image, frame, true);
            trace.State("已发送", ItemOutcome.Observing, true);
            trace.State("机器人已完成", ItemOutcome.Completed, true, 123);
            var result = Read();
            var row = result.Items.Single();
            Check(result.Summary.Completed == 1 && result.Summary.Sent == 1
                && result.Summary.Recognized == 1, "逐件完成统计");
            Check(row.Time == now && row.Sequence == 3, "稳定识别保留首次到料时间");
            Check(RunHistory.ImagePath(row, row.OriginalImage) is not null
                && RunHistory.ImagePath(row, row.AnnotatedImage) is not null, "双图留存");
            Check(RunHistory.ImagePath(row, "../../outside.png") is null, "图片路径边界");
            string context = RunHistory.ReadContext(row);
            profile.Name = "已变更配方";
            Check(RunHistory.ReadContext(row) == context && context.Contains("ContourAreaPerimeter"), "参数快照不可变");
            Check(RunHistory.Query(directory, query with { Product = "螺栓", Endpoint = "5000",
                Outcome = ItemOutcome.Completed }, default).Items.Length == 1, "组合筛选");
            Check(RunHistory.Query(directory, query with { Until = now }, default).Items.Length == 0, "结束时间排他");
            Check(RunHistory.Query(directory, query with { From = now.AddSeconds(1) }, default).Items.Length == 0, "开始时间筛选");

            string csv = Path.Combine(directory, "export.csv");
            RunHistory.ExportCsv(csv, [row, row with { Product = "=SUM(1,2)" }]);
            string exported = File.ReadAllText(csv);
            Check(exported.Contains("\"\"A\"\"") && exported.Contains("'=SUM"), "CSV 转义与公式保护");
            string zip = Path.Combine(directory, "evidence.zip");
            RunHistoryWindow.ExportEvidence(zip, row);
            using (var archive = ZipFile.OpenRead(zip))
            {
                Check(archive.GetEntry("original.png") is not null
                    && archive.GetEntry("annotated.png") is not null
                    && archive.GetEntry("context.json") is not null, "证据包完整");
            }

            trace.Observe(Guid.NewGuid(), 5, now.AddSeconds(2), image, frame, false);
            trace.Stop("连接中断");
            Check(Read().Summary.Unknown == 1 && Read().Summary.Items == 2, "未决件停止后标记未知");
            trace.Observe(Guid.NewGuid(), 6, now.AddSeconds(3), image, frame, true);
            trace.State("机器人忙碌", ItemOutcome.Failed, false, 10);
            Check(Read().Summary.Failed == 1, "异常统计");
            trace.State("机器人执行完成超时", ItemOutcome.Failed, true, 1000);
            Check(Read().Summary.TimedOut == 1, "超时独立计数");

            foreach (string file in Directory.GetFiles(log + ".trace/images", "*.png"))
            {
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-2));
            }

            string log2 = Path.Combine(directory, "next.jsonl");
            File.WriteAllText(log2, "");
            var trace2 = new RunTrace(log2, Guid.NewGuid(), [profile], settings, options);
            Check(RunHistory.ImagePath(row, row.OriginalImage) is null && Read().Summary.Items == 3,
                "清理过期图片保留元数据");
            RunHistoryWindow.ExportEvidence(zip, row);
            using (var archive = ZipFile.OpenRead(zip))
            {
                Check(archive.GetEntry("original.png") is null
                    && archive.GetEntry("说明.txt") is not null, "过期证据包说明");
            }

            var noise = new byte[1024 * 1024 * 3];
            new Random(123).NextBytes(noise);
            using var large = NativeImage.FromPixels(noise, 1024, 1024, 3);
            using var largeFrame = new RecognitionFrame(large.Clone(), decision);
            trace2.Observe(Guid.NewGuid(), 1, now, large, largeFrame, true);
            var capacityRow = Read().Items.Single(value => value.RunId != run);
            Check(capacityRow.ImageNote.Contains("容量不足") && capacityRow.OriginalImage is null,
                "超配额保留业务记录");

            string oldLog = Path.Combine(directory, "old.jsonl");
            var oldRun = Guid.NewGuid();
            var oldId = Guid.NewGuid();
            var oldSample = new AutomaticSample(oldRun, 1, now, decision, true, "{}", 50)
            {
                ItemId = oldId, WorkflowState = "机器人已完成"
            };
            File.WriteAllLines(oldLog,
            [
                JsonSerializer.Serialize(oldSample),
                JsonSerializer.Serialize(oldSample with { Sequence = 2, Sent = false,
                    WorkflowState = "等待离场（去重）" }),
                JsonSerializer.Serialize(oldSample with { ItemId = null }),
                "{\"Type\":\"run_stopped\"}", "{partial"
            ]);
            result = Read();
            Check(result.Summary.Items == 5 && result.Summary.LegacySamples == 1,
                "旧版重复采样按件汇总，缺少编号不计产量");
            Check(result.Summary.Completed == 2 && result.Summary.Sent == 3, "驻留采样不覆盖完成结果");
            Check(result.Warnings.Length == 1, "损坏尾行可见提示");
            File.WriteAllText(Path.Combine(log + ".trace", "broken.item.json"), "broken");
            Check(Read().Warnings.Length == 2, "损坏逐件快照可见提示");
            File.WriteAllText(Path.Combine(directory, "interrupted.jsonl"), JsonSerializer.Serialize(new
            {
                Type = "send_intent", RunId = Guid.NewGuid(), ItemId = Guid.NewGuid(), Time = now
            }));
            Check(Read().Summary.Items == 6 && Read().Summary.Unknown == 3,
                "旧运行只有发送意图时仍保留未知件");
            string disabledLog = Path.Combine(directory, "disabled.jsonl");
            File.WriteAllText(disabledLog, "");
            var disabled = new RunTrace(disabledLog, Guid.NewGuid(), [profile], settings,
                new HistorySettings { SaveImages = false });
            disabled.Observe(Guid.NewGuid(), 1, now, image, frame, false);
            Check(Read().Items.Any(value => value.ImageNote == "已关闭图片留存"
                && value.OriginalImage is null), "关闭图片留存保留元数据");
            try
            {
                RunHistory.Query(directory, query with { From = now, Until = now }, default);
                Check(false, "应拒绝倒置日期");
            }
            catch (ArgumentException)
            {
                Check(true, "拒绝倒置日期");
            }
            File.AppendAllText(Path.Combine(log + ".trace", "context.json"), " ");
            try
            {
                RunHistory.ReadContext(row);
                Check(false, "应拒绝变更的参数快照");
            }
            catch (InvalidDataException)
            {
                Check(true, "指纹校验");
            }

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                RunHistory.Query(directory, query, canceled.Token);
                Check(false, "应响应取消");
            }
            catch (OperationCanceledException)
            {
                Check(true, "查询取消");
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        return checks;
    }
}
