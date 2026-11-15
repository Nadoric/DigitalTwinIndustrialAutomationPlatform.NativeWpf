using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DigitalTwinIndustrialAutomationPlatform;
using DigitalTwinIndustrialAutomationPlatform.Cameras;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;
using DigitalTwinIndustrialAutomationPlatform.Services;

internal static class Program
{
    private static int _checks;

    /// <summary>
    /// 验证条件并累计成功检查数量。
    /// </summary>
    /// <remarks>
    /// 条件不成立时立即抛出异常，终止验证并保留失败检查的名称；并发检查使用原子计数。
    /// </remarks>
    /// <param name="condition">期望成立的验证条件。</param>
    /// <param name="name">用于定位失败条件的检查名称。</param>
    private static void Check(bool condition, string name)
    {
        if (!condition)
        {
            throw new Exception("FAIL: " + name);
        }

        Interlocked.Increment(ref _checks);
    }

    /// <summary>
    /// 确认指定操作会拒绝无效输入。
    /// </summary>
    /// <remarks>
    /// 仅将预期的参数、状态和已释放对象异常视为验证成功，防止其他异常掩盖真实缺陷。
    /// </remarks>
    /// <param name="action">需要执行或验证的操作回调。</param>
    /// <param name="name">用于定位失败条件的检查名称。</param>
    private static void Reject(Action action, string name)
    {
        try
        {
            action();
        }
        catch (Exception ex)
            when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
        {
            Check(true, name);
            return;
        }

        throw new Exception("FAIL: expected rejection: " + name);
    }

    /// <summary>
    /// 创建带指定黑色矩形的白色合成测试图。
    /// </summary>
    /// <remarks>
    /// 在托管内存中构造三通道像素，再复制到原生图像，测试过程不依赖相机或外部图片。
    /// </remarks>
    /// <param name="width">请求或返回的图像宽度，单位为像素。</param>
    /// <param name="height">请求或返回的图像高度，单位为像素。</param>
    /// <param name="rectangles">黑色矩形的位置及尺寸集合，用于构造合成目标。</param>
    /// <returns>由调用方负责释放的新原生图像对象。</returns>
    private static NativeImage Scene(
        int width = 240, int height = 180, params(int X, int Y, int W, int H)[] rectangles
    )
    {
        var pixels = Enumerable.Repeat((byte)255, width * height * 3).ToArray();
        foreach (var r in rectangles)
        {
            for (int y = r.Y; y < r.Y + r.H; ++y)
            {
                for (int x = r.X; x < r.X + r.W; ++x)
                {
                    for (int c = 0; c < 3; ++c)
                    {
                        pixels[(y * width + x) * 3 + c] = 0;
                    }
                }
            }
        }

        return NativeImage.FromPixels(pixels, width, height, 3);
    }

    /// <summary>
    /// 通过序列化生成独立的产品档案副本。
    /// </summary>
    /// <remarks>
    /// 修改副本可构造重复产品和不匹配产品，不影响后续测试使用的原始参考档案。
    /// </remarks>
    /// <param name="p">用于深复制的产品参考档案。</param>
    /// <returns>与输入档案内容一致且可以独立修改的产品副本。</returns>
    private static ProductProfile CopyProfile(ProductProfile p)
    {
        return JsonSerializer.Deserialize<ProductProfile>(JsonSerializer.Serialize(p))!;
    }

    /// <summary>
    /// 执行一次产品识别并提取结果状态。
    /// </summary>
    /// <remarks>
    /// 读取状态后立即释放识别帧持有的原生图像，适用于只关心判定结果的测试。
    /// </remarks>
    /// <param name="image">待读取、显示或处理的原生图像。</param>
    /// <param name="profiles">本次识别使用的产品档案快照集合。</param>
    /// <param name="settings">本次操作使用的处理或运行参数。</param>
    /// <returns>供界面与自动发送流程使用的识别状态。</returns>
    private static RecognitionStatus Status(
        NativeImage image, IReadOnlyList<ProductProfile> profiles, AutomationSettings settings
    )
    {
        using var frame = ProductPipeline.Recognize(image, profiles, settings, default);
        return frame.Decision.Status;
    }

    /// <summary>
    /// 运行算法、产品存储、通信和资源释放的完整集成验证。
    /// </summary>
    /// <remarks>
    /// 普通模式使用合成图像和本机回环通信；指定界面参数时，只在独立线程中生成页面预览。
    /// </remarks>
    /// <param name="args">启动验证程序时传入的命令行参数。</param>
    /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
    public static async Task Main(string[] args)
    {
        if (args is ["--update-test-products", var productsToUpdate])
        {
            TestProductSamples.Create(productsToUpdate, true);
            return;
        }
        if (args is ["--verify-twin-sample-input", var sampleTwinExecutable])
        {
            Console.WriteLine($"SUCCESS: {await TwinLinkChecks.RunAsync(sampleTwinExecutable, true)} product-sample twin execution checks.");
            return;
        }
        if (args is ["--create-test-products", var outputDirectory])
        {
            TestProductSamples.Create(outputDirectory);
            return;
        }
        if (args is ["--create-twin-demo"])
        {
            TwinLinkChecks.CreateDemo();
            return;
        }

        if (args is ["--verify-twin-execution", var twinExecutable])
        {
            Console.WriteLine($"SUCCESS: {await TwinLinkChecks.RunAsync(twinExecutable)} cross-process twin execution checks.");
            return;
        }
        if (args is ["--render-history-ui"])
        {
            HistoryChecks.Render();
            return;
        }
        if (args is ["--render-yolo-ui"])
        {
            YoloChecks.RenderUi();
            return;
        }

        if (args is ["--verify-yolo"])
        {
            Console.WriteLine($"SUCCESS: {YoloChecks.Run()} YOLO integration checks.");
            return;
        }

        if (args is ["--publish-twin"])
        {
            await SortingTelemetryChecks.PublishDemoAsync();
            return;
        }

        if (args is ["--verify-telemetry"])
        {
            var telemetryChecks = await SortingTelemetryChecks.RunAsync();
            Console.WriteLine($"SUCCESS: {telemetryChecks} independent twin publisher checks.");
            return;
        }

        if (args.Length == 2 && args[0] == "--render-ui")
        {
            RenderUi(args[1]);
            return;
        }

        Check(NativeVision.OpenCvVersion == "5.0.0", "actual native DLL reports OpenCV 5.0.0");
        Check(
            Marshal.SizeOf<NativeSettings>() == 104 && Marshal.SizeOf<NativeStats>() == 72,
            "C ABI packing"
        );
        Reject(
            () => NativeImage.Decode([1, 2, 3, 4]).Dispose(),
            "invalid encoded bytes do not escape as C++ exceptions"
        );
        Reject(
            () => NativeImage.FromPixels([0], 10, 10, 3).Dispose(), "short pixel buffer rejected"
        );
        Reject(
            () => NativeImage.FromPixels([0, 0], 1, 1, 2).Dispose(), "unsupported channels rejected"
        );
        using (var padded = NativeImage.FromPixels([10, 20, 30, 99, 40, 50, 60, 99], 3, 2, 1, 4))
        {
            Check(
                padded.CopyPixels().SequenceEqual(new byte[] { 10, 20, 30, 40, 50, 60 }),
                "row padding excluded when exporting pixels"
            );
        }

        using var image = Scene(240, 180, (60, 45, 80, 90), (5, 5, 3, 3));
        var before = image.CopyPixels();
        var recipe =
            new ProcessingSettings { Filter = FilterKind.Median, KernelSize = 3, MinArea = 80 };
        _checks += NativeBoundaryChecks.Run(image, recipe);
        _checks += YoloChecks.Run();
        using var measured = ProductPipeline.Measure(image, recipe);
        Check(
            measured.IsSingleTarget && measured.Area > 6000 && measured.Area < 7200,
            "measurement excludes small noise"
        );
        Check(measured.Perimeter > 300 && measured.Perimeter < 350, "closed contour perimeter");
        var abiSettings = NativeSettings.From(recipe);
        abiSettings.StructSize = 0;
        Check(
            NativeMethods.dt_process(
                image, 1, in abiSettings, NativeImage.NullTemplate, out var failedOutput, out _
            ) == 1
                && failedOutput == IntPtr.Zero,
            "incompatible native settings reject atomically"
        );
        abiSettings = NativeSettings.From(recipe);
        abiSettings.CannyHigh = abiSettings.CannyLow;
        Check(
            NativeMethods.dt_measure(
                image, in abiSettings, out var failedDisplay, out var failedBinary, out _
            ) == 1
                && failedDisplay == IntPtr.Zero && failedBinary == IntPtr.Zero,
            "native validation protects all measurement outputs"
        );
        Check(
            NativeMethods.dt_image_copy(image, new byte[1], 1) == 1,
            "native copy rejects undersized output"
        );
        var directory =
            Path.Combine(Path.GetTempPath(), "C++视觉验证_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var entry = ProductStore.Save(directory, "螺栓A", image, measured, recipe);
            var loaded = ProductStore.Load(entry.DirectoryPath);
            var profile = loaded.Profile;
            Check(
                profile.Name == "螺栓A" && profile.Area == measured.Area
                    && profile.Perimeter == measured.Perimeter,
                "product archive features round-trip"
            );
            Check(
                ProductPipeline.RecipeKey(profile.Recipe) == ProductPipeline.RecipeKey(recipe),
                "recipe and enums round-trip"
            );
            using (
                var decoded =
                    OpenCvImageService.LoadColor(Path.Combine(entry.DirectoryPath, "original.png"))
            )
            {
                Check(
                    decoded.CopyPixels().SequenceEqual(before),
                    "PNG with Unicode filename preserves original pixels"
                );
            }

            Check(ProductStore.Discover(directory).Count() == 1, "product archive discoverable");
            foreach (var extension in new[]
            {
                ".png",
                ".bmp",
                ".tif",
                ".jpg"
            }

            )
            {
                using var decoded = NativeImage.Decode(image.Encode(extension));
                Check(
                    decoded.Width == image.Width && decoded.Height == image.Height,
                    "codec " + extension
                );
            }

            var config = new AutomationSettings {
                Host = "127.0.0.1",
                Port = 12345,
                SamplingHz = 10,
                AreaTolerancePercent = 0,
                PerimeterTolerancePercent = 0
            };
            using (var recognized = ProductPipeline.Recognize(image, [profile], config, default))
            {
                Check(
                    recognized.Decision.Status == RecognitionStatus.Recognized
                        && recognized.Decision.AreaErrorPercent == 0
                        && recognized.Decision.PerimeterErrorPercent == 0,
                    "native training and recognition have identical features"
                );
            }

            using (var shifted = Scene(240, 180, (90, 60, 80, 90)))
            {
                Check(
                    Status(shifted, [profile], config) == RecognitionStatus.Recognized,
                    "translation does not change classification"
                );
            }

            using (var blank = Scene())
            {
                Check(
                    Status(blank, [profile], config) == RecognitionStatus.InvalidTarget,
                    "empty scene rejected"
                );
            }

            using (var two = Scene(240, 180, (20, 40, 60, 90), (150, 40, 60, 90)))
            {
                using var m = ProductPipeline.Measure(two, recipe);
                Check(m.Count == 2 && !m.IsSingleTarget, "multiple targets rejected");
                Reject(
                    () => ProductStore.Save(directory, "multiple", two, m, recipe),
                    "multiple-target enrollment rejected"
                );
                Check(
                    Status(two, [profile], config) == RecognitionStatus.InvalidTarget,
                    "multiple-target recognition rejected"
                );
            }

            using (var wrong = Scene(120, 90))
            {
                Check(
                    Status(wrong, [profile], config) == RecognitionStatus.ResolutionMismatch,
                    "resolution mismatch rejected"
                );
            }

            var duplicate = CopyProfile(profile);
            duplicate.Id = Guid.NewGuid();
            duplicate.Name = "螺栓B";
            Check(
                Status(image, [profile, duplicate], config) == RecognitionStatus.Ambiguous,
                "ambiguous product classes rejected"
            );
            var different = CopyProfile(profile);
            different.Area *= 2;
            Check(
                Status(image, [different], config) == RecognitionStatus.NoMatch,
                "out-of-tolerance product rejected"
            );
            var legacy = CopyProfile(profile);
            legacy.SchemaVersion = 1;
            Reject(
                () => Status(image, [legacy], config),
                "legacy color-first reference requires reenrollment"
            );
            var cancelled = new CancellationToken(true);
            try
            {
                ProductPipeline.Recognize(image, [profile], config, cancelled).Dispose();
                throw new Exception("cancellation ignored");
            }
            catch (OperationCanceledException)
            {
                Check(true, "recognition respects cancellation");
            }

            Check(
                ProductPipeline.RelativeError(105, 100) == 5
                    && ProductPipeline.RelativeError(95, 100) == 5,
                "native relative feature errors"
            );
            Reject(() => ProductPipeline.RelativeError(100, 0), "zero feature reference rejected");
            Reject(() => ProductPipeline.RelativeError(double.NaN, 100), "NaN feature rejected");
            var tolerance =
                new AutomationSettings { AreaTolerancePercent = 5, PerimeterTolerancePercent = 5 };
            Check(
                NativeVision.MatchFeatures(
                    profile.Area * 1.05, profile.Perimeter * .95, profile, tolerance, out _, out _
                ),
                "inclusive tolerance boundary"
            );
            Check(
                !NativeVision.MatchFeatures(
                    profile.Area * 1.051, profile.Perimeter, profile, tolerance, out _, out _
                ),
                "outside tolerance boundary"
            );
            using var clean = Scene(240, 180, (60, 45, 80, 90));
            foreach (var edge in Enum.GetValues<EdgeKind>())
            {
                var r = new ProcessingSettings {
                    Filter = FilterKind.Gaussian,
                    KernelSize = 3,
                    MinArea = 80,
                    Edge = edge,
                    EdgeThreshold = 30,
                    CannyLow = 25,
                    CannyHigh = 90,
                    CloseEdgeGaps = true
                };
                using var m = ProductPipeline.Measure(clean, r);
                Check(m.IsSingleTarget && m.Area > 5000, edge + " produces one measurable target");
                var saved = ProductStore.Save(directory, "算法_" + edge, clean, m, r);
                var p = ProductStore.Load(saved.DirectoryPath).Profile;
                Check(
                    Status(clean, [p], config) == RecognitionStatus.Recognized,
                    edge + " archive recipe recognized"
                );
            }

            using (var pixels = NativeImage.FromPixels([0, 49, 50, 100, 150, 255], 6, 1, 1))
            {
                var r = new ProcessingSettings {
                    Segmentation = SegmentationKind.Range,
                    Threshold = 50,
                    ThresholdUpper = 150,
                    Invert = false
                };
                using var band = ImageProcessor.Segment(pixels, r);
                Check(
                    band.CopyPixels().SequenceEqual(new byte[] { 0, 0, 255, 255, 255, 0 }),
                    "inclusive range threshold"
                );
                r.Invert = true;
                using var inverse = ImageProcessor.Segment(pixels, r);
                Check(
                    inverse.CopyPixels().SequenceEqual(new byte[] { 255, 255, 0, 0, 0, 255 }),
                    "inverse range threshold"
                );
                r.Segmentation = SegmentationKind.Fixed;
                r.Threshold = 49;
                r.Invert = false;
                using var fixedMask = ImageProcessor.Segment(pixels, r);
                Check(
                    fixedMask.CopyPixels().SequenceEqual(new byte[] { 0, 0, 255, 255, 255, 255 }),
                    "fixed threshold boundary"
                );
                r.Segmentation = SegmentationKind.Otsu;
                using var otsu = ImageProcessor.Segment(pixels, r);
                Check(otsu.CopyPixels().All(v => v is 0 or 255), "Otsu returns binary mask");
            }

            var random = new Random(731);
            var colorful = new byte[80 * 60 * 3];
            random.NextBytes(colorful);
            using (var color = NativeImage.FromPixels(colorful, 80, 60, 3))
            using (var gray = ImageProcessor.ToGray(color))
            using (var bgra = NativeImage.FromPixels(Enumerable.Range(0, 80 * 60).SelectMany(i => new byte[] { colorful[i * 3], colorful[i * 3 + 1], colorful[i * 3 + 2], 255 }).ToArray(), 80, 60, 4))
            {
                foreach (var kind in Enum.GetValues<FilterKind>())
                {
                    var r = new ProcessingSettings { Filter = kind, KernelSize = 3 };
                    using var c = ImageAlgorithms.Filter(color, r);
                    using var g = ImageAlgorithms.Filter(gray, r);
                    using var a = ImageAlgorithms.Filter(bgra, r);
                    Check(
                        c.Channels() == 1 && c.CopyPixels().SequenceEqual(g.CopyPixels()),
                        kind + " grayscale BEFORE filtering"
                    );
                    Check(a.CopyPixels().SequenceEqual(g.CopyPixels()), kind + " BGRA conversion");
                    if (kind >= FilterKind.Sobel)
                    {
                        using var flat = NativeImage.FromPixels(
                            Enumerable.Repeat((byte)120, 80 * 60).ToArray(), 80, 60, 1
                        );
                        using var zero = ImageAlgorithms.Filter(flat, r);
                        Check(
                            zero.CopyPixels().All(v => v == 0),
                            kind + " constant image derivative is zero"
                        );
                    }
                }

                foreach (var edge in Enum.GetValues<EdgeKind>())
                {
                    var r = new ProcessingSettings {
                        Filter = FilterKind.Bilateral, KernelSize = 3, Edge = edge
                    };
                    using var c = ImageAlgorithms.CreateMask(color, r);
                    using var g = ImageAlgorithms.CreateMask(gray, r);
                    Check(
                        c.CopyPixels().SequenceEqual(g.CopyPixels()),
                        edge + " nonlinear grayscale-first mask"
                    );
                }

                Check(
                    color.CopyPixels().SequenceEqual(colorful),
                    "native operations preserve immutable source"
                );
                // 在托管内存中独立裁剪一块纹理作为模板，验证原生匹配返回的坐标和分数。
                var crop = new byte[20 * 15 * 3];
                for (int y = 0; y < 15; y++)
                {
                    Array.Copy(colorful, ((y + 18) * 80 + 25) * 3, crop, y * 20 * 3, 20 * 3);
                }

                using var template = NativeImage.FromPixels(crop, 20, 15, 3);
                var (matchImage, match) = NativeVision.Process(
                    color, 6, new ProcessingSettings { MatchScore = .99 }, template
                );
                using (matchImage)
                {
                    Check(
                        match.Count == 1 && match.Score > .999 && match.MatchX == 25
                            && match.MatchY == 18,
                        "template score and location returned through ABI"
                    );
                }

                using var flatTemplate = Scene(20, 15);
                Reject(
                    () => ImageProcessor.Apply(color, ImageOperation.Match, new(), flatTemplate)
                              .Dispose(),
                    "constant template rejected"
                );
                Reject(
                    () => ImageProcessor.Apply(color, ImageOperation.Match, new(), null).Dispose(),
                    "missing template rejected"
                );
            }

            foreach (var op in Enum.GetValues<ImageOperation>().Where(
                         o => o != ImageOperation.Match
                     ))
            {
                using var output = ImageProcessor.Apply(clean, op, recipe, null);
                Check(
                    output.Image.Width == clean.Width && output.Image.Height == clean.Height,
                    "preview operation " + op
                );
            }

            foreach (var morphology in Enum.GetValues<MorphKind>())
            {
                var r = recipe.Copy();
                r.Morphology = morphology;
                using var output = ImageProcessor.Apply(clean, ImageOperation.Morphology, r, null);
                Check(output.Image.Channels() == 1, "morphology " + morphology);
            }

            using (var hist = ImageProcessor.Histogram(clean))
            {
                Check(
                    hist.Image.Width == 820 && hist.Image.Height == 420,
                    "histogram image generated natively"
                );
            }

            using (var known = NativeImage.FromPixels([10, 20, 30, 40], 2, 2, 1))
            {
                var (histogram, stats) = NativeVision.Process(known, 8, new());
                using (histogram)
                {
                    Check(
                        stats.Mean == 25 && Math.Abs(stats.Deviation - Math.Sqrt(125)) < 1e-9
                            && stats.PixelCount == 4,
                        "histogram numeric statistics"
                    );
                }
            }

            Check(
                image.CopyPixels().SequenceEqual(before), "all algorithms preserve original scene"
            );
            await VerifyRobotAsync(image, profile, duplicate, different, config, directory);
            await VerifyShutdownAsync();
            await Task.Run(() => Parallel.For(0, 80, i =>
            {
                using var clone = image.Clone();
                using var m = ProductPipeline.Measure(clone, recipe);
                Check(m.Area == measured.Area && m.Perimeter == measured.Perimeter, "concurrent independent native handles");
            }));
            using (var disposable = image.Clone())
            {
                disposable.Dispose();
                Reject(
                    () => disposable.Clone().Dispose(), "disposed SafeHandle rejects native use"
                );
            }

            Check(
                ProductStore.IndexPath.Contains(
                    "DigitalTwinIndustrialAutomationPlatform.NativeWpf"
                ),
                "product index isolated from original app"
            );
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        _checks += await SortingTelemetryChecks.RunAsync();
        _checks += HistoryChecks.Run();
        _checks += await YoloAutomationChecks.RunAsync();
        _checks += await SimulationInputChecks.RunAsync();
        Console.WriteLine(
            $"SUCCESS: {_checks} checks; OpenCV {NativeVision.OpenCvVersion}; {RuntimeInformation.ProcessArchitecture}"
        );
    }

    /// <summary>
    /// 验证机器人报文和自动采样循环的端到端行为。
    /// </summary>
    /// <remarks>
    /// 启动本机服务端检查报文内容、顺序、采样频率和拒绝发送条件，并在结束时关闭测试连接。
    /// </remarks>
    /// <param name="image">待读取、显示或处理的原生图像。</param>
    /// <param name="profile">与当前目标进行比较的参考产品档案。</param>
    /// <param name="duplicate">特征重复的参考档案，用于验证多重匹配拒绝。</param>
    /// <param name="different">特征超出容差的参考档案，用于验证无匹配。</param>
    /// <param name="config">当前自动识别与连接参数的快照。</param>
    /// <param name="directory">要访问的产品、测试或输出目录。</param>
    /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
    private static async Task VerifyRobotAsync(
        NativeImage image,
        ProductProfile profile,
        ProductProfile duplicate,
        ProductProfile different,
        AutomationSettings config,
        string directory
    )
    {
        _checks += await WorkflowChecks.RunAsync();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            config.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var robot = new TcpRobotClient();
            var accepted = listener.AcceptTcpClientAsync();
            await robot.ConnectAsync(config, default);
            using var peer = await accepted;
            using var reader =
                new StreamReader(peer.GetStream(), new UTF8Encoding(false), false, 1024, true);
            using var success = ProductPipeline.Recognize(image, [profile], config, default);
            var runId = Guid.NewGuid();
            await robot.SendAsync(runId, 42, success.Decision, config, default);
            var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
            using (var payload = JsonDocument.Parse(line!))
            {
                Check(
                    payload.RootElement.GetProperty("productType").GetString() == "螺栓A",
                    "robot receives UTF-8 product type"
                );
                Check(
                    payload.RootElement.GetProperty("sequence").GetInt64() == 42
                        && payload.RootElement.GetProperty("runId").GetGuid() == runId,
                    "robot message identity"
                );
                Check(
                    payload.RootElement.GetProperty("areaPx2").GetDouble() == profile.Area,
                    "robot receives native measurement"
                );
            }

            Reject(
                () => robot
                          .SendAsync(
                              runId,
                              43,
                              new(RecognitionStatus.NoMatch, null, null, null, null, null, "no"),
                              config,
                              default
                          )
                          .GetAwaiter()
                          .GetResult(),
                "unmatched decision cannot be sent"
            );
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var source = new ArrivalTestSource(image, config.StableFrames);
            var samples = new List<AutomaticSample>();
            var writes = new ShutdownCoordinator();
            var log = Path.Combine(directory, "run.jsonl");
            try
            {
                await AutomaticRecognition.RunAsync(() => source, [profile], config, robot, log, (sample, _, _) =>
                {
                    samples.Add(sample);
                    if (samples.Count == config.StableFrames * 2 + 3)
                    {
                        stop.Cancel();
                    }

                    return Task.CompletedTask;
                }, stop.Token, writes);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }

            Check(
                samples.Count == config.StableFrames * 2 + 3 && samples.Count(s => s.Sent) == 1,
                "automatic loop sends a stationary item once"
            );
            for (int i = 0; i < 1; i++)
            {
                line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(3));
                using var payload = JsonDocument.Parse(line!);
                Check(
                    payload.RootElement.GetProperty("sequence").GetInt64() == config.StableFrames * 2,
                    "automatic NDJSON ordered sequence"
                );
            }

            Check(
                (samples[2].Time - samples[0].Time).TotalMilliseconds >= 170,
                "sampling scheduler respects frequency"
            );
            Check(
                File.ReadAllLines(log).Length == samples.Count + 2 && source.Disposed,
                "automatic loop persists samples and releases source"
            );
            var recordedItems = RunHistory.Query(directory, new HistoryQuery(null, null), default)
                .Items.Where(item => item.RunId == samples[0].RunId).ToArray();
            Check(recordedItems.Length == 1 && recordedItems[0].Sent && recordedItems[0].Recognized
                && recordedItems[0].Outcome == ItemOutcome.Sent,
                "automatic loop creates one trace item and does not infer completion from v1 send");
            Check(
                await writes.FinishAsync([], TimeSpan.FromSeconds(1)),
                "automatic logs drain on shutdown"
            );
            foreach (var profiles in new[]
            {
                new[]
                {
                    different
                },
                new[]
                {
                    profile,
                    duplicate
                }
            }

            )
            {
                using var noSendStop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await AutomaticRecognition.RunAsync(() => new FakeSource(image), profiles, config, robot, Path.Combine(directory, Guid.NewGuid() + ".jsonl"), (sample, _, _) =>
                    {
                        Check(!sample.Sent, "unmatched/ambiguous automatic sample not sent");
                        noSendStop.Cancel();
                        return Task.CompletedTask;
                    }, noSendStop.Token);
                }
                catch (OperationCanceledException) when (noSendStop.IsCancellationRequested)
                {
                }

                Check(peer.Available == 0, "no robot payload for rejected sample");
            }

            robot.Disconnect();
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>
    /// 验证退出协调器的等待期限和持久化保证。
    /// </summary>
    /// <remarks>
    /// 分别模拟空闲、取帧阻塞和写入未完成，确认普通工作可超时退出而已开始的数据写入会被等待。
    /// </remarks>
    /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
    private static async Task VerifyShutdownAsync()
    {
        var coordinator = new ShutdownCoordinator();
        Check(
            await coordinator.FinishAsync([], TimeSpan.FromSeconds(1)), "idle shutdown immediate"
        );
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator = new();
        var watch = Stopwatch.StartNew();
        Check(
            !await coordinator.FinishAsync([blocked.Task], TimeSpan.FromMilliseconds(50))
                && watch.ElapsedMilliseconds < 1000,
            "unresponsive frame reader has bounded shutdown"
        );
        blocked.SetResult();
        var durable = new ShutdownCoordinator();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool completed = false;
        var write = durable.RunWriteAsync(async () =>
        {
            await release.Task;
            completed = true;
        });
        var finish = durable.FinishAsync([], TimeSpan.FromMilliseconds(50));
        await Task.Delay(70);
        Check(!finish.IsCompleted, "pending product write survives shutdown");
        release.SetResult();
        await write;
        Check(await finish && completed, "essential persistence finishes before exit");
    }

    /// <summary>
    /// 在单线程单元线程上初始化并绘制真实的界面视图。
    /// </summary>
    /// <remarks>
    /// 分别生成首页和识别页面图片，同时用原生测量结果检查像素到界面的显示通路。
    /// </remarks>
    /// <param name="output">首页预览图片的完整保存路径，同目录还会生成识别页面预览。</param>
    private static void RenderUi(string output)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var window = new MainWindow();
                var content = (FrameworkElement)window.Content;
                // 用途：将当前界面内容绘制为指定路径的图片。
                // 处理说明：先执行布局计算，再用离屏位图保存预览；此局部函数与窗口共享同一界面线程。
                // 参数 path：要访问的完整文件路径。
                void Capture(string path)
                {
                    content.Measure(new Size(1500, 940));
                    content.Arrange(new Rect(0, 0, 1500, 940));
                    content.UpdateLayout();
                    var target = new RenderTargetBitmap(1500, 940, 96, 96, PixelFormats.Pbgra32);
                    target.Render(content);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(target));
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                    using (var stream = File.Create(path))
                    {
                        encoder.Save(stream);
                    }
                }

                Capture(output);
                const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                var pageType = typeof(MainWindow).GetNestedType("AppPage", System.Reflection.BindingFlags.NonPublic)!;
                typeof(MainWindow).GetMethod("ShowPage", flags)!.Invoke(window, [Enum.Parse(pageType, "Module"), "recognition-sorting"]);
                using var image = Scene(640, 480, (170, 100, 250, 260));
                using var measured = ProductPipeline.Measure(image, new ProcessingSettings { MinArea = 80 });
                typeof(MainWindow).GetMethod("SetSource", flags)!.Invoke(window, [measured.Processed, "C++ DLL / OpenCV 5.0.0 验证图"]);
                Capture(Path.Combine(Path.GetDirectoryName(output)!, "wpf-recognition.png"));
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

        Console.WriteLine("WPF render verified: " + output);
    }
}

/// <summary>
/// 使用外部样本构造用于集成验证的模拟帧源。
/// </summary>
/// <remarks>
/// 保存样本引用而不转移所有权，每次采样都返回独立的原生图像副本。
/// </remarks>
/// <param name="image">由测试流程持有并在全部采样结束后释放的样本图像。</param>
internal sealed class FakeSource(NativeImage image) : IProductFrameSource
{
    public bool Disposed { get; private set; }

    /// <summary>
    /// 返回合成图像的独立副本，模拟一次相机采样。
    /// </summary>
    /// <remarks>
    /// 先检查取消请求，再克隆原生图像；调用者负责释放返回的帧。
    /// </remarks>
    /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
    /// <returns>由调用方负责释放的新原生图像对象。</returns>
    public NativeImage Capture(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return image.Clone();
    }

    /// <summary>
    /// 记录测试帧源已被释放。
    /// </summary>
    /// <remarks>
    /// 该帧源不拥有作为样本传入的原始图像，因此不会释放外部持有的样本句柄。
    /// </remarks>
    public void Dispose()
    {
        Disposed = true;
    }
}
