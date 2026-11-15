using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

internal static class YoloAutomationChecks
{
    private sealed class ArrivalSignal(int emptySamples) : IArrivalSignal
    {
        private int _samples;

        public bool IsOccupied(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ++_samples > emptySamples;
        }
    }

    /// <summary>真实模型会话与 TCP 回环，加合成检测验证区域、跟踪、映射和几何复核。</summary>
    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool value, string name)
        {
            if (!value)
            {
                throw new Exception("连续 YOLO 检查失败：" + name);
            }

            checks++;
        }

        void Reject(Action action, string name)
        {
            try
            {
                action();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                checks++;
                return;
            }

            throw new Exception("连续 YOLO 未拒绝：" + name);
        }

        var pixels = Enumerable.Repeat((byte)255, 64 * 32 * 3).ToArray();
        for (int y = 8; y < 24; y++)
        {
            for (int x = 20; x < 44; x++)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    pixels[(y * 64 + x) * 3 + channel] = 0;
                }
            }
        }

        using var image = NativeImage.FromPixels(pixels, 64, 32, 3);
        var recipe = new ProcessingSettings { Filter = FilterKind.None, MinArea = 10 };
        using var measurement = ProductPipeline.Measure(image, recipe);
        var product = new ProductProfile
        {
            Name = "自动 YOLO 测试件",
            ImageWidth = 64,
            ImageHeight = 32,
            Area = measurement.Area,
            Perimeter = measurement.Perimeter,
            Recipe = recipe
        };
        AutomationSettings Settings()
        {
            return new AutomationSettings
            {
                Host = "127.0.0.1",
                UseTwinSimulation = false,
                Port = 5000,
                StableFrames = 2,
                Engine = RecognitionEngine.Yolo,
                Yolo = new YoloAutomationSettings
                {
                    InferenceHz = 20,
                    Model = new YoloSettings
                    {
                        ModelPath = Path.Combine(AppContext.BaseDirectory, "YoloFixtures", "pose.onnx"),
                        LabelsPath = Path.Combine(AppContext.BaseDirectory, "YoloFixtures", "labels.txt"),
                        InputSize = 32,
                        Task = YoloTask.Pose
                    },
                    Mappings = [new YoloProductMapping(0, product.Id)]
                }
            };
        }

        YoloDetection Detection(int classId = 0, int x = 18, int width = 28, double confidence = 0.9)
        {
            return new YoloDetection(classId, "产品", confidence, x, 6, width, 20, 0, []);
        }

        var settings = Settings();
        using (var session = new YoloSession(settings.Yolo.Model))
        {
            using var first = session.Predict(image);
            using var second = session.Predict(image);
            Check(first.Report.Detections.Count == 1 && second.Report.Detections.Count == 1,
                "复用真实原生会话");
            Check(session.ModelSha256 == Convert.ToHexString(SHA256.HashData(
                File.ReadAllBytes(settings.Yolo.Model.ModelPath))), "记录实际加载模型的指纹");
            session.Dispose();
            Reject(() => session.Predict(image), "已释放会话");
        }

        using (var pipeline = new YoloProductPipeline(settings, [product]))
        {
            RecognitionFrame Evaluate(params YoloDetection[] values)
            {
                return pipeline.Evaluate(image, new YoloReport("detect", values), image, default);
            }

            using var empty = Evaluate();
            Check(empty.IsEmpty, "启动空场");
            using var first = Evaluate(Detection());
            long id = first.Decision.Yolo!.SelectedTrackId!.Value;
            Check(first.Decision.Status == RecognitionStatus.Recognized
                && first.Decision.Product?.Id == product.Id, "类别映射为稳定产品 GUID");
            Check(first.Decision.Area is null && first.Decision.Perimeter is null, "检测框不冒充轮廓测量");
            using var moved = Evaluate(Detection(x: 19));
            Check(moved.Decision.Yolo!.SelectedTrackId == id, "跨帧移动保留轨迹");
            using var flicker = Evaluate(Detection(classId: 1, x: 19));
            Check(flicker.Decision.Status == RecognitionStatus.NoMatch
                && flicker.Decision.Yolo!.SelectedTrackId == id && !flicker.IsEmpty,
                "未映射类不视为空场，类别波动保留物理轨迹");
            using var missing1 = Evaluate();
            using var missing2 = Evaluate();
            using var missing3 = Evaluate();
            Check(!missing1.IsEmpty && !missing2.IsEmpty && missing3.IsEmpty,
                "短暂漏检不解锁去重，过期后才确认离场");
            using var returned = Evaluate(Detection());
            Check(returned.Decision.Yolo!.SelectedTrackId != id, "离场后重新编号轨迹");
            using var multiple = Evaluate(Detection(), Detection(x: 1, width: 10));
            Check(multiple.Decision.Status == RecognitionStatus.InvalidTarget
                && multiple.Decision.Yolo!.Targets.Count == 2, "多目标可观察但禁止单工位发送");
            Reject(() => pipeline.Evaluate(image, new YoloReport("classify", []), image, default),
                "Auto 模式推断出分类任务");
        }

        var gate = new ArrivalGate(2);
        gate.Observe(true, null);
        gate.Observe(true, null);
        gate.Observe(false, product.Id, 1);
        Check(!gate.Observe(false, product.Id, 2), "同类不同轨迹不累积稳定帧");
        Check(gate.Observe(false, product.Id, 2), "同轨迹稳定后触发");
        Check(!gate.Observe(false, product.Id, 3), "未离场不能因轨迹变化重复发送");

        settings = Settings();
        settings.Yolo.RoiWidth = 0.5;
        using (var pipeline = new YoloProductPipeline(settings, [product]))
        {
            using var outside = pipeline.Evaluate(image,
                new YoloReport("detect", [Detection(x: 40, width: 10)]), image, default);
            Check(outside.IsEmpty, "区域外不参与分拣");
            using var border = pipeline.Evaluate(image,
                new YoloReport("detect", [Detection(x: 25, width: 20)]), image, default);
            Check(!border.IsEmpty && border.Decision.Status == RecognitionStatus.InvalidTarget,
                "跨边界目标占位但不发送");
        }

        settings = Settings();
        settings.Engine = RecognitionEngine.YoloWithContour;
        using (var pipeline = new YoloProductPipeline(settings, [product]))
        {
            using var valid = pipeline.Evaluate(image,
                new YoloReport("detect", [Detection()]), image, default);
            Check(valid.Decision.Status == RecognitionStatus.Recognized
                && valid.Decision.Area == product.Area, "YOLO 后使用真实轮廓复核");
            product.Area *= 2;
            using var invalid = pipeline.Evaluate(image,
                new YoloReport("detect", [Detection()]), image, default);
            Check(invalid.Decision.Status == RecognitionStatus.NoMatch, "类别正确但轮廓不符拒绝发送");
            product.Area /= 2;
        }

        settings = Settings();
        settings.Port = 0;
        Reject(() => settings.Validate(), "连接仍拒绝未设置端口");
        settings.Validate(false);
        Check(true, "允许在连接之前编辑引擎选项");
        var tracker = new DetectionTracker(0.3, 2);
        var pair = tracker.Update([Detection(x: 0, width: 10), Detection(x: 40, width: 10)]);
        var reordered = tracker.Update([Detection(x: 41, width: 10), Detection(x: 1, width: 10)]);
        Check(pair[0].TrackId != pair[1].TrackId && reordered[0].TrackId == pair[1].TrackId
            && reordered[1].TrackId == pair[0].TrackId, "同类多目标一对一关联，结果顺序变化不交换身份");

        settings = Settings();
        settings.Yolo.ExpectedModelSha256 = new string('0', 64);
        Reject(() => new YoloProductPipeline(settings, [product]), "已变更的模型绑定");
        settings = Settings();
        using (var pipeline = new YoloProductPipeline(settings, [product]))
        {
            using var low = pipeline.Evaluate(image,
                new YoloReport("detect", [Detection(confidence: 0.1)]), image, default);
            Check(low.IsEmpty, "低置信度目标过滤");
            Reject(() => pipeline.Evaluate(image,
                new YoloReport("detect", [Detection(confidence: double.NaN)]), image, default),
                "非法置信度不能伪装空场");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                pipeline.Recognize(image, canceled.Token);
                Check(false, "应响应取消");
            }
            catch (OperationCanceledException)
            {
                Check(true, "推理前响应取消");
            }
        }

        settings = Settings();
        settings.Yolo.Mappings.Add(new YoloProductMapping(0, product.Id));
        Reject(() => settings.Validate(), "重复类别映射");
        settings = Settings();
        settings.Yolo.RoiX = double.NaN;
        Reject(() => settings.Validate(), "非有限区域");
        settings = Settings();
        settings.Yolo.Model.Task = YoloTask.Classify;
        Reject(() => settings.Validate(), "无定位框的任务");
        settings = Settings();
        settings.Yolo.Mappings[0] = new YoloProductMapping(0, Guid.NewGuid());
        Reject(() => YoloProductPipeline.ValidateProducts(settings, [product]), "失效产品映射");

        var listener = new TcpListener(IPAddress.Loopback, 0);
        string directory = Path.Combine(Path.GetTempPath(), "dt-yolo-auto-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        listener.Start();
        try
        {
            settings = Settings();
            settings.Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var robot = new TcpRobotClient();
            var accept = listener.AcceptTcpClientAsync();
            await robot.ConnectAsync(settings, default);
            using var peer = await accept;
            using var reader = new StreamReader(peer.GetStream());
            var samples = new List<AutomaticSample>();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string log = Path.Combine(directory, "auto.jsonl");
            try
            {
                await AutomaticRecognition.RunAsync(() => new FakeSource(image), [product],
                    settings, robot, log, (sample, _, _) =>
                    {
                        samples.Add(sample);
                        if (samples.Count == 7)
                        {
                            stop.Cancel();
                        }

                        return Task.CompletedTask;
                    }, stop.Token, arrivalSignal: new ArrivalSignal(settings.StableFrames));
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }

            Check(samples.Count == 7 && samples.Count(sample => sample.Sent) == 1,
                "连续真实 YOLO 推理驻留只发送一次");
            string? line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(2));
            using var payload = JsonDocument.Parse(line!);
            Check(payload.RootElement.GetProperty("areaPx2").ValueKind == JsonValueKind.Null
                && payload.RootElement.GetProperty("recognitionMethod").GetString() == "Yolo"
                && payload.RootElement.GetProperty("yolo").GetProperty("Targets").GetArrayLength() == 1,
                "TCP 包含检测证据且没有伪造几何值");
            var row = RunHistory.Query(directory, new HistoryQuery(null, null), default).Items.Single();
            Check(row.Method == "Yolo" && row.Yolo?.Targets.Count == 1, "逐件追溯保存检测证据");
            string context = RunHistory.ReadContext(row);
            Check(context.Contains("ModelSha256") && context.Contains("Mappings"), "追溯保留实际模型和类别映射");
        }
        finally
        {
            listener.Stop();
            Directory.Delete(directory, true);
        }

        return checks;
    }
}
