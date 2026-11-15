using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DigitalTwinIndustrialAutomationPlatform;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;
using DigitalTwinIndustrialAutomationPlatform.Views;

internal static class YoloChecks
{
    /// <summary>在 STA 中执行真实界面命令并离屏绘制主界面、模型配置窗口。</summary>
    internal static void RenderUi()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher)
                );
                var application = new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown
                };
                var window = new MainWindow();
                const System.Reflection.BindingFlags flags =
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var pageType = typeof(MainWindow).GetNestedType(
                    "AppPage", System.Reflection.BindingFlags.NonPublic
                )!;
                typeof(MainWindow).GetMethod("ShowPage", flags)!.Invoke(
                    window, [Enum.Parse(pageType, "Module"), "recognition-sorting"]
                );
                using var image = NativeImage.Decode(File.ReadAllBytes(
                    Path.Combine(AppContext.BaseDirectory, "YoloFixtures", "bus.jpg")
                ));
                typeof(MainWindow).GetMethod("SetSource", flags)!.Invoke(window, [image, "bus.jpg"]);
                if (!UiCommands.YoloDetect.CanExecute(null, window))
                {
                    throw new Exception("YOLO command should be enabled for a still image.");
                }

                UiCommands.YoloDetect.Execute(null, window);
                var frame = new DispatcherFrame();
                var started = DateTime.UtcNow;
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
                timer.Tick += (_, _) =>
                {
                    if (!(bool)typeof(MainWindow).GetField("_busy", flags)!.GetValue(window)!
                        || DateTime.UtcNow - started > TimeSpan.FromSeconds(15))
                    {
                        frame.Continue = false;
                    }
                };
                timer.Start();
                Dispatcher.PushFrame(frame);
                timer.Stop();
                if (typeof(MainWindow).GetField("_lastYoloReport", flags)!.GetValue(window)
                    is not YoloReport { Detections.Count: > 0 }
                    || !UiCommands.ExportYolo.CanExecute(null, window))
                {
                    throw new Exception("YOLO UI command did not publish a result.");
                }

                void Capture(FrameworkElement content, int width, int height, string name)
                {
                    content.Measure(new Size(width, height));
                    content.Arrange(new Rect(0, 0, width, height));
                    content.UpdateLayout();
                    var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
                    var background = new DrawingVisual();
                    using (var context = background.RenderOpen())
                    {
                        context.DrawRectangle(
                            new SolidColorBrush(Color.FromRgb(243, 245, 249)),
                            null, new Rect(0, 0, width, height)
                        );
                    }
                    target.Render(background);
                    target.Render(content);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    var directory = Path.GetFullPath(Path.Combine("artifacts", "verification"));
                    Directory.CreateDirectory(directory);
                    using var stream = File.Create(Path.Combine(directory, name));
                    encoder.Save(stream);
                }

                Capture((FrameworkElement)window.Content, 1500, 940, "wpf-yolo.png");
                var settings = new YoloSettingsWindow(new YoloSettings());
                Capture((FrameworkElement)settings.Content, 680, 570, "wpf-yolo-settings.png");
                var product = new ProductProfile { Name = "示例产品 A" };
                var automation = new AutomationSettings
                {
                    Engine = RecognitionEngine.YoloWithContour,
                    Yolo = new YoloAutomationSettings
                    {
                        Mappings = [new YoloProductMapping(0, product.Id)]
                    }
                };
                var automatic = new YoloAutomationWindow(automation, [product], new YoloSettings());
                Capture((FrameworkElement)automatic.Content, 880, 740, "wpf-yolo-automation.png");
                UiCommands.Reset.Execute(null, window);
                if (UiCommands.ExportYolo.CanExecute(null, window))
                {
                    throw new Exception("Replacing the displayed result must invalidate YOLO export.");
                }

                application.Shutdown();
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            throw failure;
        }

        Console.WriteLine("SUCCESS: YOLO WPF command, result lifetime and settings render checks.");
    }

    /// <summary>使用实际 C++ DLL、小型 ONNX 网络与官方模型验证推理和错误边界。</summary>
    internal static int Run()
    {
        var checks = 0;
        var fixtures = Path.Combine(AppContext.BaseDirectory, "YoloFixtures");
        var output = Path.GetFullPath(Path.Combine("artifacts", "verification"));
        Directory.CreateDirectory(output);

        void Check(bool condition, string name)
        {
            if (!condition)
            {
                throw new InvalidOperationException("FAIL YOLO: " + name);
            }

            checks++;
        }

        void Reject(Action action, string name)
        {
            try
            {
                action();
            }
            catch (Exception error) when (
                error is ArgumentException or InvalidOperationException or IOException
            )
            {
                checks++;
                return;
            }

            throw new Exception("FAIL YOLO: expected rejection: " + name);
        }

        YoloSettings Settings(string name, YoloTask task = YoloTask.Auto)
        {
            return new YoloSettings
            {
                ModelPath = Path.Combine(fixtures, name + ".onnx"),
                LabelsPath = Path.Combine(fixtures, "labels.txt"),
                InputSize = 32,
                Task = task
            };
        }

        using var source = NativeImage.FromPixels(new byte[64 * 32 * 3], 64, 32, 3);
        var before = source.CopyPixels();
        var gridSettings = Settings("grid");
        using (var result = NativeYolo.Predict(source, gridSettings))
        {
            Check(result.Report.Task == "detect", "infer grid detection task");
            Check(result.Report.Detections.Count == 2, "class-aware NMS removes same-class overlap");
            var detection = result.Report.Detections.Single(item => item.ClassId == 0);
            Check(detection.X == 16 && detection.Y == 16
                && detection.Width == 32 && detection.Height == 16,
                "scale boxes to non-square source and clip padding");
            Check(detection.Name == "产品\"A\\B", "UTF-8 labels and JSON escaping");
            Check(result.Image.Width == 64 && result.Image.Height == 32,
                "annotation keeps original dimensions");
        }

        Check(source.CopyPixels().SequenceEqual(before), "inference does not change source pixels");
        gridSettings.Confidence = 0.95;
        using (var result = NativeYolo.Predict(source, gridSettings))
        {
            Check(result.Report.Detections.Count == 0, "confidence filtering allows empty detections");
        }

        foreach (var channels in new[] { 1, 4 })
        {
            using var image = NativeImage.FromPixels(new byte[32 * 32 * channels], 32, 32, channels);
            using var result = NativeYolo.Predict(image, Settings("end2end"));
            Check(result.Report.Detections.Count == 2 && result.Image.ChannelCount == 3,
                "end-to-end output skips NMS and accepts source channels " + channels);
        }

        foreach (var task in new[]
        {
            ("pose", YoloTask.Pose), ("obb", YoloTask.Obb),
            ("segment", YoloTask.Segment), ("classify", YoloTask.Classify)
        })
        {
            using var result = NativeYolo.Predict(source, Settings(task.Item1, task.Item2));
            Check(result.Report.Task == task.Item1 && result.Report.Detections.Count == 1,
                "postprocessing and annotation: " + task.Item1);
            if (task.Item2 == YoloTask.Pose)
            {
                Check(result.Report.Detections[0].Keypoints is [{ X: 32, Y: 32 }],
                    "pose keypoints exported in source coordinates");
            }
        }

        using (var result = NativeYolo.Predict(source, Settings("semantic")))
        {
            var pixels = result.Image.CopyPixels();
            Check(result.Report.Task == "semantic", "infer semantic segmentation task");
            Check(pixels.AsSpan(0, 3).SequenceEqual(pixels.AsSpan((31 * 64) * 3, 3)),
                "semantic map crops right-bottom padding after upsampling");
        }

        Reject(() => NativeYolo.Predict(source, Settings("invalid", YoloTask.Detect)).Dispose(),
            "invalid output rank/attributes");
        Reject(() => NativeYolo.Predict(source, Settings("invalid-segment", YoloTask.Segment)).Dispose(),
            "mask coefficient/prototype mismatch");
        var missing = Settings("missing");
        Reject(() => NativeYolo.Predict(source, missing).Dispose(), "missing model");
        var invalid = Settings("grid");
        invalid.InputSize = 33;
        Reject(() => NativeYolo.Predict(source, invalid).Dispose(), "invalid input size");
        invalid.InputSize = 32;
        invalid.Confidence = double.NaN;
        Reject(() => NativeYolo.Predict(source, invalid).Dispose(), "non-finite threshold");

        var status = YoloMethods.dt_yolo_create(
            [1, 2, 3], 3, 32, 1, 0.25, 0.5, "", out var failedHandle
        );
        Check(status != 0 && failedHandle == IntPtr.Zero, "corrupt model cannot escape C++ boundary");
        status = YoloMethods.dt_yolo_create([], 0, 32, 1, 0.25, 0.5, "", out failedHandle);
        Check(status == 1 && failedHandle == IntPtr.Zero, "empty native model rejected");

        // 真实权重验证避免仅通过固定输出网络而遗漏实际 ONNX 算子兼容性。
        using var bus = NativeImage.Decode(File.ReadAllBytes(Path.Combine(fixtures, "bus.jpg")));
        using var real = NativeYolo.Predict(bus, new YoloSettings());
        Check(real.Report.Task == "detect" && real.Report.Detections.Any(item => item.Name == "bus"),
            "official YOLO26n finds bus in upstream sample");
        Check(real.Report.Detections.Count(item => item.Name == "person") >= 2,
            "official YOLO26n finds people");
        Check(real.Report.Detections.All(item => item.Confidence is >= 0.25 and <= 1
            && item.Width > 0 && item.Height > 0 && item.X >= 0 && item.Y >= 0
            && item.X + item.Width <= bus.Width && item.Y + item.Height <= bus.Height),
            "real detection scores and coordinates are valid");
        File.WriteAllBytes(Path.Combine(output, "yolo26n-bus.png"), real.Image.Encode(".png"));
        File.WriteAllText(Path.Combine(output, "yolo26n-bus.json"), JsonSerializer.Serialize(
            real.Report, new JsonSerializerOptions { WriteIndented = true }
        ));

        var unicodeDirectory = Path.Combine(output, "中文模型路径");
        Directory.CreateDirectory(unicodeDirectory);
        File.Copy(Settings("grid").ModelPath, Path.Combine(unicodeDirectory, "检测.onnx"), true);
        var unicode = Settings("grid");
        unicode.ModelPath = Path.Combine(unicodeDirectory, "检测.onnx");
        using var unicodeResult = NativeYolo.Predict(source, unicode);
        Check(unicodeResult.Report.Detections.Count == 2, "model loading supports Chinese paths");
        return checks;
    }
}
