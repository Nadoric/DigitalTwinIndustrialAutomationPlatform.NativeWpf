using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DigitalTwinIndustrialAutomationPlatform.Models
{
    /// <summary>
    /// 根据文件元数据构造图像列表项。
    /// </summary>
    /// <remarks>
    /// 保存原始字节大小和创建时间，显示格式由只读属性生成，不在界面筛选时重复读取磁盘。
    /// </remarks>
    /// <param name="FullPath">图像文件的完整路径。</param>
    /// <param name="Name">文件列表中显示的文件名。</param>
    /// <param name="Size">文件实际大小，单位为字节。</param>
    /// <param name="Created">文件系统记录的创建时间。</param>
    public sealed record ImageFileItem(string FullPath, string Name, long Size, DateTime Created)
    {
        public string SizeText => Size < 1024      ? $"{Size} B"
                                  : Size < 1048576 ? $"{Size / 1024.0:F1} KB"
                                                   : $"{Size / 1048576.0:F1} MB";
        public string CreatedText => Created.ToString("yyyy-MM-dd HH:mm:ss");

        /// <summary>
        /// 读取指定文件的名称、大小和创建时间。
        /// </summary>
        /// <remarks>
        /// 使用完整文件路径创建只读列表项，文件不存在或无法访问时由调用方统一报告错误。
        /// </remarks>
        /// <param name="path">要访问的完整文件路径。</param>
        /// <returns>包含完整路径、名称、大小和创建时间的图像文件列表项。</returns>
        public static ImageFileItem FromPath(string path)
        {
            var info = new FileInfo(path);
            return new(info.FullName, info.Name, info.Length, info.CreationTime);
        }
    }

    public enum ImageOperation
    {
        Original,
        Filter,
        Edges,
        Contours,
        Detect,
        Morphology,
        Match,
        Grayscale
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum FilterKind
    {
        Gaussian = 0,
        Median = 1,
        Bilateral = 2,
        Mean,
        None,
        Sobel,
        Scharr,
        Prewitt,
        Roberts,
        Laplacian,
        LoG
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum EdgeKind
    {
        ThresholdContour = 0,
        Canny,
        Sobel,
        Scharr,
        Prewitt,
        Roberts,
        Laplacian,
        LoG
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum SegmentationKind
    {
        Fixed = 0,
        Range,
        Otsu
    }

    public enum MorphKind
    {
        Open,
        Close,
        Erode,
        Dilate
    }

    public sealed class ProcessingSettings
    {
        public int CameraIndex { get; set; }
        public string CameraDeviceId { get; set; } = string.Empty;
        public string CameraName { get; set; } = string.Empty;
        public int Threshold { get; set; } = 160;
        public int ThresholdUpper { get; set; } = 255;
        public SegmentationKind Segmentation { get; set; } = SegmentationKind.Fixed;
        public EdgeKind Edge { get; set; } = EdgeKind.ThresholdContour;
        public int EdgeThreshold { get; set; } = 50;
        public int DerivativeKernelSize { get; set; } = 3;
        public double GaussianSigma { get; set; }
        public double BilateralSigmaColor { get; set; } = 75;
        public double BilateralSigmaSpace { get; set; } = 75;
        public bool CloseEdgeGaps { get; set; }
        public int EdgeClosingSize { get; set; } = 3;
        public bool Invert { get; set; } = true;
        public int KernelSize { get; set; } = 5;
        public int CannyLow { get; set; } = 50;
        public int CannyHigh { get; set; } = 150;
        public double MinArea { get; set; } = 300;
        public double MatchScore { get; set; } = 0.8;
        public FilterKind Filter { get; set; } = FilterKind.Gaussian;
        public MorphKind Morphology { get; set; } = MorphKind.Open;

        /// <summary>
        /// 创建处理参数的独立快照。
        /// </summary>
        /// <remarks>
        /// 当前字段均为值或不可变字符串，浅复制足以让编辑窗口和后台任务避免直接修改正在使用的设置。
        /// </remarks>
        /// <returns>独立的图像处理设置对象。</returns>
        public ProcessingSettings Copy()
        {
            return (ProcessingSettings)MemberwiseClone();
        }

        private static string SettingsPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DigitalTwinIndustrialAutomationPlatform.NativeWpf",
            "settings.json"
        );

        /// <summary>
        /// 验证图像处理参数的范围和组合关系。
        /// </summary>
        /// <remarks>
        /// 检查阈值顺序、奇数核大小、枚举值及有限数条件，无效配方会在进入原生库前被拒绝。
        /// </remarks>
        public void Validate()
        {
            if (CameraIndex < 0 || Threshold is < 0 or > 255 || KernelSize is < 3 or > 31
                || KernelSize % 2 == 0 || ThresholdUpper is < 0 or > 255
                || (Segmentation == SegmentationKind.Range && Threshold > ThresholdUpper)
                || EdgeThreshold is < 0 or > 255 || DerivativeKernelSize is not(3 or 5 or 7)
                || EdgeClosingSize is < 3 or > 15 || EdgeClosingSize % 2 == 0
                || !double.IsFinite(GaussianSigma) || GaussianSigma is < 0 or > 100
                || !double.IsFinite(BilateralSigmaColor) || BilateralSigmaColor is <= 0 or > 1000
                || !double.IsFinite(BilateralSigmaSpace) || BilateralSigmaSpace is <= 0 or > 1000
                || !Enum.IsDefined(Edge) || !Enum.IsDefined(Segmentation) || CannyLow < 0
                || CannyHigh > 255 || CannyLow >= CannyHigh || MinArea < 0
                || !double.IsFinite(MinArea) || MatchScore is < 0 or > 1
                || !double.IsFinite(MatchScore) || !Enum.IsDefined(Filter)
                || !Enum.IsDefined(Morphology))
            {
                throw new ArgumentException(
                    "参数无效：阈值为 0～255（区间下限≤上限，Canny 低<高），平滑核为 3～31 "
                    + "奇数，微分核为 3/5/7，闭运算核为 3～15 奇数；请检查 "
                    + "Sigma、最小面积和匹配分数。"
                );
            }
        }

        /// <summary>
        /// 从新应用的独立配置目录读取处理参数。
        /// </summary>
        /// <remarks>
        /// 文件缺失、内容损坏或参数无效时回退为默认设置，不修改旧项目的配置文件。
        /// </remarks>
        /// <returns>独立的图像处理设置对象。</returns>
        public static ProcessingSettings Load()
        {
            try
            {
                if (!File.Exists(SettingsPath))
                {
                    return new();
                }

                var settings =
                    JsonSerializer.Deserialize<ProcessingSettings>(File.ReadAllText(SettingsPath))
                    ?? new();
                settings.Validate();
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
        /// 验证并保存当前处理参数。
        /// </summary>
        /// <remarks>
        /// 创建独立配置目录后序列化全部设置；调用方决定如何提示磁盘错误及是否需要等待写入结束。
        /// </remarks>
        public void Save()
        {
            Validate();
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(
                SettingsPath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })
            );
        }
    }

    /// <summary>
    /// 保存一次人工检测的输入条件和结果统计。
    /// </summary>
    /// <remarks>
    /// 记录用于本次会话汇总和表格导出，不代表自动识别运行日志。
    /// </remarks>
    /// <param name="Time">检测结果登记时的本地时间。</param>
    /// <param name="Source">图像来源路径或相机说明。</param>
    /// <param name="Threshold">检测使用的阈值。</param>
    /// <param name="Invert">是否将暗色区域作为前景。</param>
    /// <param name="Count">满足检测条件的目标数量。</param>
    /// <param name="TotalArea">所有有效目标的面积总和，单位为平方像素。</param>
    /// <param name="ElapsedMilliseconds">本次检测耗时，单位为毫秒。</param>
    public sealed record DetectionRecord(
        DateTime Time,
        string Source,
        int Threshold,
        bool Invert,
        int Count,
        double TotalArea,
        double ElapsedMilliseconds
    );
}
