using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Services
{
    /// <summary>
    /// 接管图像工具输出，并保存中文说明和检测统计。
    /// </summary>
    /// <remarks>
    /// 调用方使用结束后应释放结果；纯显示操作的计数和面积可以保持默认零值。
    /// </remarks>
    /// <param name="image">由该结果对象负责释放的原生输出图像。</param>
    /// <param name="description">用于状态栏或统计窗口的中文结果说明。</param>
    /// <param name="count">本次操作检测到的有效目标数量。</param>
    /// <param name="totalArea">有效目标面积总和，单位为平方像素。</param>
    public sealed class ProcessingResult(
        NativeImage image, string description, int count = 0, double totalArea = 0
    )
        : IDisposable
    {
        public NativeImage Image { get; } = image;
        public string Description { get; } = description;
        public int Count { get; } = count;
        public double TotalArea { get; } = totalArea;

        /// <summary>
        /// 释放图像工具结果持有的原生图像。
        /// </summary>
        /// <remarks>
        /// 描述、计数与面积是托管值，图像只在结果对象未释放时可用于显示或保存。
        /// </remarks>
        public void Dispose()
        {
            Image.Dispose();
        }
    }

    /// <summary>图像处理结果的界面适配层；图像运算和统计计算由原生动态库执行。</summary>
    public static class ImageProcessor
    {
        /// <summary>
        /// 通过原生接口把输入图像转换为灰度图。
        /// </summary>
        /// <remarks>
        /// 输入须为有效八位灰度或彩色图像，返回的新图像由调用方负责释放。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage ToGray(NativeImage source)
        {
            return NativeVision.Process(source, 7, new()).Image;
        }

        /// <summary>
        /// 按阈值分割配方生成二值图像。
        /// </summary>
        /// <remarks>
        /// 支持固定阈值、灰度范围和自动阈值，前景反选由同一原生流程处理。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage Segment(NativeImage source, ProcessingSettings settings)
        {
            return NativeVision.Process(source, 9, settings).Image;
        }

        /// <summary>
        /// 执行指定图像工具并构造适合界面显示的结果说明。
        /// </summary>
        /// <remarks>
        /// 只在托管层解释统计值和生成提示，实际像素计算和模板匹配均由原生库完成。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="operation">要执行的图像处理操作编号或枚举值。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="template">模板匹配使用的图像；其他操作允许为空。</param>
        /// <returns>包含原生图像、中文说明和统计值的处理结果，使用后必须释放。</returns>
        public static ProcessingResult Apply(
            NativeImage source,
            ImageOperation operation,
            ProcessingSettings settings,
            NativeImage? template
        )
        {
            var (output, stats) = NativeVision.Process(source, (int)operation, settings, template);
            var description = operation switch {
                ImageOperation.Original => "原始图像",
                ImageOperation.Grayscale => "灰度图像 · 后续滤波与边缘处理统一使用灰度图",
                ImageOperation.Filter =>
                    $"灰度滤波完成 · {ImageAlgorithms.FilterNames[(int)settings.Filter]}",
                ImageOperation.Edges => $"边缘/分割完成 · {ImageAlgorithms.Summary(settings)}",
                ImageOperation.Morphology =>
                    $"形态学 {settings.Morphology} · 阈值 {settings.Threshold}",
                ImageOperation.Contours or ImageOperation.Detect =>
                    $"{(operation == ImageOperation.Detect ? "检测" : "轮廓提取")}完成 · {stats.Count} 个目标 · 总面积 {stats.TotalArea:F0} px²",
                ImageOperation.Match =>
                    $"模板匹配 · 最佳分数 {stats.Score:F3} · 合格线 {settings.MatchScore:F2} · {(stats.Count == 1 ? "匹配通过" : "未通过")}",
                _ => "图像处理完成"
            };
            return new(output, description, stats.Count, stats.TotalArea);
        }

        /// <summary>
        /// 取得原生生成的灰度直方图和统计说明。
        /// </summary>
        /// <remarks>
        /// 结果包含直方图图像、均值、标准差与像素数，调用方显示完成后应释放结果对象。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <returns>包含原生图像、中文说明和统计值的处理结果，使用后必须释放。</returns>
        public static ProcessingResult Histogram(NativeImage source)
        {
            var (plot, stats) = NativeVision.Process(source, 8, new());
            return new(
                plot,
                $"灰度直方图 · 均值 {stats.Mean:F2} · 标准差 {stats.Deviation:F2} · 像素数 {stats.PixelCount:N0}"
            );
        }
    }
}
