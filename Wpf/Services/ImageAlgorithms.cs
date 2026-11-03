using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Services
{
    /// <summary>提供图像工具的中文名称和原生调用适配；算法实现在原生视觉源文件中统一维护。</summary>
    public static class ImageAlgorithms
    {
        public static readonly string[] FilterNames = [
            "高斯平滑",
            "中值滤波",
            "双边滤波",
            "均值滤波",
            "不滤波",
            "Sobel（一阶）",
            "Scharr（一阶）",
            "Prewitt（一阶）",
            "Roberts（一阶）",
            "Laplacian（二阶）",
            "LoG（二阶）"
        ];
        public static readonly string[] EdgeNames =
            ["灰度阈值轮廓", "Canny", "Sobel", "Scharr", "Prewitt", "Roberts", "Laplacian", "LoG"];

        /// <summary>
        /// 生成当前滤波与轮廓来源的中文流程说明。
        /// </summary>
        /// <remarks>
        /// 只用于产品列表和处理提示，不参与图像运算或配方键计算。
        /// </remarks>
        /// <param name="s">当前图像处理配方。</param>
        /// <returns>用于当前界面或流程的文本说明。</returns>
        public static string Summary(ProcessingSettings s)
        {
            return $"灰度 → {FilterNames[(int)s.Filter]} → {EdgeNames[(int)s.Edge]}";
        }

        /// <summary>
        /// 按当前配方调用原生灰度优先滤波。
        /// </summary>
        /// <remarks>
        /// 返回新的原生图像，输入图像保持不变，调用方负责释放结果。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="s">当前图像处理配方。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage Filter(NativeImage source, ProcessingSettings s)
        {
            return NativeVision.Process(source, 1, s).Image;
        }

        /// <summary>
        /// 从已经滤波的图像生成二值掩膜。
        /// </summary>
        /// <remarks>
        /// 此入口不重复滤波，供测量和需要控制处理阶段的工具使用。
        /// </remarks>
        /// <param name="filtered">已经完成灰度与滤波的原生图像。</param>
        /// <param name="s">当前图像处理配方。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage Mask(NativeImage filtered, ProcessingSettings s)
        {
            return NativeVision.Process(filtered, 10, s).Image;
        }

        /// <summary>
        /// 从原始图像按完整配方生成二值掩膜。
        /// </summary>
        /// <remarks>
        /// 原生库统一执行灰度、滤波和边缘或分割，避免建档与预览使用不同顺序。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="s">当前图像处理配方。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage CreateMask(NativeImage source, ProcessingSettings s)
        {
            return NativeVision.Process(source, 2, s).Image;
        }
    }
}
