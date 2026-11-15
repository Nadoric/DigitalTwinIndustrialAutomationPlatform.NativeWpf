using System.IO;
using System.Text.Json;

namespace DigitalTwinIndustrialAutomationPlatform.Models
{
    public enum YoloTask
    {
        Auto,
        Detect,
        Segment,
        Pose,
        Obb,
        Classify,
        Semantic
    }

    /// <summary>独立保存 YOLO 模型参数，不与几何测量配方混用。</summary>
    public sealed class YoloSettings
    {
        public string ModelPath { get; set; } = Path.Combine(
            AppContext.BaseDirectory, "models", "yolo26n.onnx"
        );
        public string LabelsPath { get; set; } = Path.Combine(
            AppContext.BaseDirectory, "models", "yolo26n.names.txt"
        );
        public int InputSize { get; set; } = 640;
        public YoloTask Task { get; set; } = YoloTask.Auto;
        public double Confidence { get; set; } = 0.25;
        public double Iou { get; set; } = 0.5;

        private static string ConfigPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DigitalTwinIndustrialAutomationPlatform.NativeWpf",
            "yolo.json"
        );

        /// <summary>检查参数范围；运行或保存时同时确认模型和可选类别表存在。</summary>
        public void Validate(bool requireFiles = true)
        {
            if (string.IsNullOrWhiteSpace(ModelPath)
                || !ModelPath.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
                || InputSize is < 32 or > 2048 || InputSize % 32 != 0
                || !Enum.IsDefined(Task)
                || !double.IsFinite(Confidence) || Confidence is <= 0 or > 1
                || !double.IsFinite(Iou) || Iou is <= 0 or > 1)
            {
                throw new ArgumentException(
                    "请选择 ONNX 模型；输入边长为 32～2048 的 32 倍数；置信度和 IoU 为 (0, 1]。"
                );
            }

            if (requireFiles && !File.Exists(ModelPath))
            {
                throw new FileNotFoundException("找不到 YOLO 模型，请在“YOLO 参数”中选择模型。", ModelPath);
            }

            if (requireFiles && !string.IsNullOrWhiteSpace(LabelsPath) && !File.Exists(LabelsPath))
            {
                throw new FileNotFoundException("找不到类别表，请选择有效文件，或清空以使用 COCO 类别。", LabelsPath);
            }
        }

        /// <summary>读取独立配置；格式错误时恢复默认模型参数，缺失文件交由运行入口提示。</summary>
        public static YoloSettings Load()
        {
            try
            {
                var settings = File.Exists(ConfigPath)
                    ? JsonSerializer.Deserialize<YoloSettings>(File.ReadAllText(ConfigPath)) ?? new()
                    : new();
                settings.Validate(false);
                return settings;
            }
            catch (Exception error) when (
                error is IOException or UnauthorizedAccessException or JsonException or ArgumentException
            )
            {
                return new();
            }
        }

        /// <summary>校验后通过临时文件替换保存配置，写入失败时保留原配置。</summary>
        public void Save()
        {
            Validate();
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            var temporary = ConfigPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, ConfigPath, true);
        }
    }
}
