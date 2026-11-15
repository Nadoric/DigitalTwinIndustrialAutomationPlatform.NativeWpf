using System.Text.Json.Serialization;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum RecognitionEngine
    {
        Contour,
        Yolo,
        YoloWithContour
    }

    public sealed record YoloProductMapping(int ClassId, Guid ProductId);
    public sealed record TrackedDetection(long TrackId, YoloDetection Detection);
    public sealed record YoloEvidence(string Task, long? SelectedTrackId,
        IReadOnlyList<TrackedDetection> Targets);

    /// <summary>自动推理参数独立于手动 YOLO 设置；区域为原图归一化坐标。</summary>
    public sealed class YoloAutomationSettings
    {
        public YoloSettings Model { get; set; } = new();
        public List<YoloProductMapping> Mappings { get; set; } = [];
        public double InferenceHz { get; set; } = 5;
        public double RoiX { get; set; }
        public double RoiY { get; set; }
        public double RoiWidth { get; set; } = 1;
        public double RoiHeight { get; set; } = 1;
        public double TrackIou { get; set; } = 0.3;
        public int MissingFrames { get; set; } = 2;
        public string ExpectedModelSha256 { get; set; } = "";
        public string ExpectedLabelsSha256 { get; set; } = "";

        public void Validate(bool requireFiles = false)
        {
            if (Model is null || Mappings is null || !double.IsFinite(InferenceHz)
                || InferenceHz is < 0.1 or > 20 || !double.IsFinite(TrackIou)
                || TrackIou is <= 0 or > 1 || MissingFrames is < 0 or > 20
                || !double.IsFinite(RoiX) || !double.IsFinite(RoiY)
                || !double.IsFinite(RoiWidth) || !double.IsFinite(RoiHeight)
                || RoiX < 0 || RoiY < 0 || RoiWidth <= 0 || RoiHeight <= 0
                || RoiX + RoiWidth > 1 || RoiY + RoiHeight > 1
                || Mappings.Any(item => item is null || item.ClassId is < 0 or > 65535
                    || item.ProductId == Guid.Empty)
                || Mappings.Select(item => item.ClassId).Distinct().Count() != Mappings.Count)
            {
                throw new ArgumentException("YOLO 自动参数无效：频率 0.1～20 Hz，ROI 在 0～1 内，类别不能重复映射。");
            }

            Model.Validate(requireFiles);
            if (Model.Task is YoloTask.Classify or YoloTask.Semantic)
            {
                throw new ArgumentException("自动分拣要求带目标框的模型，不能使用分类或语义分割模型。");
            }
        }
    }

    /// <summary>按框重叠进行一对一关联；短暂漏检保留轨迹，不把旧框当作当前识别结果。</summary>
    internal sealed class DetectionTracker(double minimumIou, int missingFrames)
    {
        private sealed class Track(long id, YoloDetection detection)
        {
            public long Id { get; } = id;
            public YoloDetection Detection { get; set; } = detection;
            public int Missed { get; set; }
        }

        private readonly List<Track> _tracks = [];
        private long _nextId;
        public int ActiveCount => _tracks.Count;

        public TrackedDetection[] Update(IReadOnlyList<YoloDetection> detections)
        {
            if (detections.Count > 128)
            {
                throw new InvalidOperationException("分拣区域目标超过 128 个，自动识别停止。");
            }

            var matches = (from track in _tracks
                           from index in Enumerable.Range(0, detections.Count)
                           let score = Iou(track.Detection, detections[index])
                           where score >= minimumIou
                           orderby score descending
                           select (track, index)).ToArray();
            var used = new HashSet<long>();
            var assigned = new Dictionary<int, Track>();
            foreach (var match in matches)
            {
                if (!used.Contains(match.track.Id) && !assigned.ContainsKey(match.index))
                {
                    used.Add(match.track.Id);
                    assigned.Add(match.index, match.track);
                    match.track.Detection = detections[match.index];
                    match.track.Missed = 0;
                }
            }

            foreach (var track in _tracks.Where(track => !used.Contains(track.Id)))
            {
                track.Missed++;
            }

            _tracks.RemoveAll(track => track.Missed > missingFrames);
            var result = new List<TrackedDetection>();
            for (int index = 0; index < detections.Count; index++)
            {
                if (!assigned.TryGetValue(index, out var track))
                {
                    track = new Track(++_nextId, detections[index]);
                    _tracks.Add(track);
                }

                result.Add(new TrackedDetection(track.Id, detections[index]));
            }

            if (_tracks.Count > 128)
            {
                throw new InvalidOperationException("保留轨迹超过 128 条，请降低漏检保留帧数或缩小区域。");
            }

            return result.ToArray();
        }

        private static double Iou(YoloDetection a, YoloDetection b)
        {
            double width = Math.Max(0, Math.Min((double)a.X + a.Width, (double)b.X + b.Width)
                - Math.Max(a.X, b.X));
            double height = Math.Max(0, Math.Min((double)a.Y + a.Height, (double)b.Y + b.Height)
                - Math.Max(a.Y, b.Y));
            double intersection = width * height;
            double union = (double)a.Width * a.Height + (double)b.Width * b.Height - intersection;
            return union > 0 ? intersection / union : 0;
        }
    }

    /// <summary>每次运行加载一次模型；多目标可观察，单工位只允许唯一、已映射且稳定的目标发送。</summary>
    internal sealed class YoloProductPipeline : IDisposable
    {
        private readonly AutomationSettings _settings;
        private readonly IReadOnlyList<ProductProfile> _products;
        private readonly YoloSession _session;
        private readonly DetectionTracker _tracker;
        public object Metadata { get; }

        public YoloProductPipeline(AutomationSettings settings, IReadOnlyList<ProductProfile> products)
        {
            ValidateProducts(settings, products);
            _settings = settings;
            _products = products;
            _session = new YoloSession(settings.Yolo.Model);
            if ((!string.IsNullOrEmpty(settings.Yolo.ExpectedModelSha256)
                    && settings.Yolo.ExpectedModelSha256 != _session.ModelSha256)
                || (!string.IsNullOrEmpty(settings.Yolo.ExpectedLabelsSha256)
                    && settings.Yolo.ExpectedLabelsSha256 != _session.LabelsSha256))
            {
                _session.Dispose();
                throw new InvalidOperationException("模型或类别表内容已变更，请重新核对自动识别映射并应用配置。");
            }
            _tracker = new DetectionTracker(settings.Yolo.TrackIou, settings.Yolo.MissingFrames);
            Metadata = new
            {
                settings.Yolo.Model.ModelPath,
                _session.ModelSha256,
                _session.LabelsSha256,
                Settings = settings.Yolo
            };
        }

        public static void ValidateProducts(AutomationSettings settings, IReadOnlyList<ProductProfile> products)
        {
            settings.Yolo.Validate(true);
            if (settings.Yolo.Mappings.Count == 0
                || settings.Yolo.Mappings.Any(map => products.All(product => product.Id != map.ProductId)))
            {
                throw new ArgumentException("请至少映射一个 YOLO 类别，且所有映射产品必须在当前产品库中。");
            }
        }

        public RecognitionFrame Recognize(NativeImage source, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var inference = _session.Predict(source);
            token.ThrowIfCancellationRequested();
            return Evaluate(source, inference.Report, inference.Image, token);
        }

        internal RecognitionFrame Evaluate(NativeImage source, YoloReport report,
            NativeImage annotated, CancellationToken token)
        {
            if (report.Task is not ("detect" or "segment" or "pose" or "obb"))
            {
                throw new InvalidOperationException("当前模型没有输出可用于自动分拣的目标框。");
            }

            if (report.Detections.Any(item => !double.IsFinite(item.Confidence)
                || item.Confidence is < 0 or > 1 || item.Width <= 0 || item.Height <= 0))
            {
                throw new InvalidOperationException("模型返回无效目标框，自动识别停止。");
            }

            var options = _settings.Yolo;
            double left = options.RoiX * source.Width;
            double top = options.RoiY * source.Height;
            double right = left + options.RoiWidth * source.Width;
            double bottom = top + options.RoiHeight * source.Height;
            var candidates = report.Detections.Where(item => item.Confidence >= options.Model.Confidence
                && item.Width > 0 && item.Height > 0
                && item.X < right && item.Y < bottom
                && (double)item.X + item.Width > left && (double)item.Y + item.Height > top).ToArray();
            var targets = _tracker.Update(candidates);
            var evidence = new YoloEvidence(report.Task,
                targets.Length == 1 ? targets[0].TrackId : null, targets);
            var decision = new RecognitionDecision(RecognitionStatus.InvalidTarget,
                null, null, null, null, null, "区域内无唯一目标或仍有未离场轨迹");
            bool empty = _tracker.ActiveCount == 0;
            if (targets.Length == 1 && _tracker.ActiveCount == 1)
            {
                var detection = targets[0].Detection;
                var mapping = options.Mappings.SingleOrDefault(map => map.ClassId == detection.ClassId);
                var product = mapping is null ? null : _products.Single(item => item.Id == mapping.ProductId);
                if (detection.X < left || detection.Y < top
                    || (double)detection.X + detection.Width > right
                    || (double)detection.Y + detection.Height > bottom)
                {
                    decision = decision with { Description = "目标跨越分拣区域边界，请完整进入区域" };
                }
                else if (product is null)
                {
                    decision = decision with
                    {
                        Status = RecognitionStatus.NoMatch,
                        Description = $"YOLO 类别 {detection.ClassId}（{detection.Name}）尚未映射产品"
                    };
                }
                else
                {
                    decision = new RecognitionDecision(RecognitionStatus.Recognized,
                        product, null, null, null, null,
                        $"YOLO：{product.Name} · {detection.Confidence:P1} · 轨迹 {targets[0].TrackId}");
                    if (_settings.Engine == RecognitionEngine.YoloWithContour)
                    {
                        using var geometric = ProductPipeline.Recognize(source, [product], _settings, token);
                        decision = geometric.Decision with
                        {
                            Description = "YOLO＋轮廓复核：" + geometric.Decision.Description
                        };
                        empty = false;
                    }
                }
            }

            decision = decision with { Method = _settings.Engine.ToString(), Yolo = evidence };
            return new RecognitionFrame(annotated.Clone(), decision) { IsEmpty = empty };
        }

        public void Dispose()
        {
            _session.Dispose();
        }
    }
}
