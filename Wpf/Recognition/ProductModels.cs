using System.IO;
using System.Text.Json;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public sealed class ProductProfile
    {
        public int SchemaVersion { get; set; } = 2;
        // v1 的参考特征可能来自“彩色滤波后转灰度”，不能与新流程混用。
        public string ProcessingPipeline =>
            SchemaVersion == 2 ? "GrayscaleBeforeFilterV1" : "LegacyColorBeforeGrayscale";
        public bool RequiresReenrollment => SchemaVersion == 1;
        public Guid Id { get; set; } = Guid.NewGuid();
        public string Name { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
        public double Area { get; set; }
        public double Perimeter { get; set; }
        public int ImageWidth { get; set; }
        public int ImageHeight { get; set; }
        public ProcessingSettings Recipe { get; set; } = new();
        public string OriginalImage { get; set; } = "original.png";
        public string ProcessedImage { get; set; } = "processed.png";
        public string BinaryImage { get; set; } = "binary.png";

        /// <summary>
        /// 检查产品档案版本、身份、尺寸和参考特征是否合法。
        /// </summary>
        /// <remarks>
        /// 要求固定的图像文件名及有效的面积、周长和配方，防止不兼容或损坏的档案进入识别流程。
        /// </remarks>
        public void Validate()
        {
            if (SchemaVersion is not(1 or 2) || Id == Guid.Empty || string.IsNullOrWhiteSpace(Name)
                || Name.Length > 80 || Name.Any(char.IsControl) || !double.IsFinite(Area)
                || Area <= 0 || !double.IsFinite(Perimeter) || Perimeter <= 0 || ImageWidth <= 0
                || ImageHeight <= 0 || Recipe is null || OriginalImage != "original.png"
                || ProcessedImage != "processed.png" || BinaryImage != "binary.png")
            {
                throw new InvalidDataException("产品类格式或测量参数无效。");
            }

            Recipe.Validate();
        }
    }

    /// <summary>
    /// 把产品档案与其磁盘位置关联为产品库条目。
    /// </summary>
    /// <remarks>
    /// 界面展示属性从档案读取，目录路径用于载入原图和保存库索引。
    /// </remarks>
    /// <param name="Profile">已经通过校验的产品参考档案。</param>
    /// <param name="DirectoryPath">存放参数和三幅样本图像的完整目录。</param>
    public sealed record ProductEntry(ProductProfile Profile, string DirectoryPath)
    {
        public string Name => Profile.Name;
        public double Area => Profile.Area;
        public double Perimeter => Profile.Perimeter;
        public string Algorithms =>
            Profile.RequiresReenrollment
                ? "旧版流程 · 请载入样本重新建档"
                : DigitalTwinIndustrialAutomationPlatform.Services.ImageAlgorithms.Summary(
                      Profile.Recipe
                  );
        public string Resolution => $"{Profile.ImageWidth} × {Profile.ImageHeight}";
    }

    public enum RecognitionStatus
    {
        Recognized,
        NoMatch,
        Ambiguous,
        InvalidTarget,
        ResolutionMismatch
    }

    /// <summary>
    /// 构造可展示、记录并用于条件发送的产品识别结论。
    /// </summary>
    /// <remarks>
    /// 只有唯一匹配时才填充对应产品；未得到有效测量或误差时，相应可空字段保持为空。
    /// </remarks>
    /// <param name="Status">识别状态，区分成功、无匹配、多重匹配、目标无效和分辨率不符。</param>
    /// <param name="Product">唯一识别成功的产品档案，失败或歧义时为空。</param>
    /// <param name="Area">目标面积，单位为平方像素；没有有效测量时为空。</param>
    /// <param name="Perimeter">闭合周长，单位为像素；没有有效测量时为空。</param>
    /// <param name="AreaErrorPercent">面积相对参考值的百分比误差，可为空。</param>
    /// <param name="PerimeterErrorPercent">周长相对参考值的百分比误差，可为空。</param>
    /// <param name="Description">供界面和日志使用的中文说明。</param>
    public sealed record RecognitionDecision(
        RecognitionStatus Status,
        ProductProfile? Product,
        double? Area,
        double? Perimeter,
        double? AreaErrorPercent,
        double? PerimeterErrorPercent,
        string Description
    )
    {
        public string Method { get; init; } = "Contour";
        public YoloEvidence? Yolo { get; init; }
    }
    /// <summary>
    /// 保存一项同时满足面积与周长容差的候选产品。
    /// </summary>
    /// <remarks>
    /// 多项候选同时成立时，业务流程会判为歧义并停止发送产品类型。
    /// </remarks>
    /// <param name="Profile">符合当前测量的参考产品档案。</param>
    /// <param name="Area">本帧测得的目标面积，单位为平方像素。</param>
    /// <param name="Perimeter">本帧测得的目标周长，单位为像素。</param>
    /// <param name="AreaError">相对于档案面积的误差百分比。</param>
    /// <param name="PerimeterError">相对于档案周长的误差百分比。</param>
    public sealed record MatchCandidate(
        ProductProfile Profile,
        double Area,
        double Perimeter,
        double AreaError,
        double PerimeterError
    );

    public sealed class AutomationSettings
    {
        public bool UseTwinSimulation { get; set; } = true;
        public bool UseImageSequence { get; set; }
        public string ImageSequenceDirectory { get; set; } = "";
        public RecognitionEngine Engine { get; set; }
        public YoloAutomationSettings Yolo { get; set; } = new();
        public string Host { get; set; } = "192.168.0.1";
        public int Port { get; set; } = 0;
        public double AreaTolerancePercent { get; set; } = 5;
        public double PerimeterTolerancePercent { get; set; } = 5;
        public double SamplingHz { get; set; } = 1;
        public string ProductSaveDirectory { get; set; } = string.Empty;
        public int ConnectTimeoutSeconds { get; set; } = 5;
        public int SendTimeoutSeconds { get; set; } = 3;
        public bool RequireRobotFeedback { get; set; }
        public int StableFrames { get; set; } = 3;
        public int FeedbackTimeoutSeconds { get; set; } = 5;
        public int CompletionTimeoutSeconds { get; set; } = 30;

        /// <summary>
        /// 检查机器人连接、容差、频率和超时设置。
        /// </summary>
        /// <remarks>
        /// 主机必须是合法域名或地址，端口及采样频率须在规定范围，数值不能包含非有限值。
        /// </remarks>
        public void Validate(bool requireEndpoint = true)
        {
            if (!Enum.IsDefined(Engine) || Yolo is null)
            {
                throw new ArgumentException("自动识别引擎无效。");
            }

            if (Engine != RecognitionEngine.Contour)
            {
                Yolo.Validate();
            }

            if ((!UseTwinSimulation && (string.IsNullOrWhiteSpace(Host)
                    || Uri.CheckHostName(Host.Trim()) == UriHostNameType.Unknown))
                || Port < (requireEndpoint && !UseTwinSimulation ? 1 : 0) || Port > 65535 || !double.IsFinite(AreaTolerancePercent)
                || AreaTolerancePercent is < 0 or > 100
                || !double.IsFinite(PerimeterTolerancePercent)
                || PerimeterTolerancePercent is < 0 or > 100 || !double.IsFinite(SamplingHz)
                || SamplingHz is < 0.1 or > 20 || ConnectTimeoutSeconds is < 1 or > 60
                || SendTimeoutSeconds is < 1 or > 60 || StableFrames is < 1 or > 20
                || FeedbackTimeoutSeconds is < 1 or > 60
                || CompletionTimeoutSeconds is < 1 or > 600)
            {
                throw new ArgumentException(
                    "请填写有效域名/IP（不含 http://）、端口 1～65535、误差 0～100% 和频率 0.1～20 "
                    + "Hz。"
                );
            }
        }

        private static string ConfigPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DigitalTwinIndustrialAutomationPlatform.NativeWpf",
            "recognition-automation.json"
        );

        /// <summary>
        /// 从独立应用目录读取自动识别配置。
        /// </summary>
        /// <remarks>
        /// 读取或校验失败时返回默认设置，由连接和启动入口再次要求用户提供有效参数。
        /// </remarks>
        /// <returns>自动识别与机器人连接设置对象。</returns>
        public static AutomationSettings Load()
        {
            try
            {
                var settings = File.Exists(ConfigPath)
                                   ? JsonSerializer.Deserialize<AutomationSettings>(
                                         File.ReadAllText(ConfigPath)
                                     ) ?? new()
                                   : new();
                settings.Validate(false);
                return settings;
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or JsonException or
                    ArgumentException
            )
            {
                return new();
            }
        }

        /// <summary>
        /// 以临时文件替换方式保存有效自动识别配置。
        /// </summary>
        /// <remarks>
        /// 先完成校验和序列化，再覆盖正式文件，减少中途写入失败留下不完整配置的风险。
        /// </remarks>
        public void Save(bool requireEndpoint = true)
        {
            Validate(requireEndpoint);
            Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
            var temporary = ConfigPath + ".tmp";
            File.WriteAllText(
                temporary,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })
            );
            File.Move(temporary, ConfigPath, true);
        }
    }
}
