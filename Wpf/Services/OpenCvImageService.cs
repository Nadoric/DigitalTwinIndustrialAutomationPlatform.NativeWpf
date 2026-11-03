using System.IO;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Services
{
    /// <summary>文件访问保留在托管层以支持中文路径，解码和图像运算交由原生视觉动态库完成。</summary>
    public static class OpenCvImageService
    {
        /// <summary>
        /// 读取本地文件字节并解码为原生彩色图像。
        /// </summary>
        /// <remarks>
        /// 文件访问留在托管层以支持中文路径，格式合法性和图像解码交由原生库检查。
        /// </remarks>
        /// <param name="path">要访问的完整文件路径。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage LoadColor(string path)
        {
            return NativeImage.Decode(File.ReadAllBytes(path));
        }

        /// <summary>
        /// 提供图像服务层的统一灰度转换入口。
        /// </summary>
        /// <remarks>
        /// 直接复用图像处理适配器，确保所有调用使用相同的原生转换行为。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage Grayscale(NativeImage source)
        {
            return ImageProcessor.ToGray(source);
        }

        /// <summary>
        /// 使用默认高斯平滑和边缘阈值生成边缘图。
        /// </summary>
        /// <remarks>
        /// 这是固定默认参数的便捷入口，需要自定义配方时应使用图像算法适配器。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage DetectEdges(NativeImage source)
        {
            return ImageAlgorithms.CreateMask(
                source,
                new ProcessingSettings {
                    Filter = FilterKind.Gaussian, KernelSize = 5, Edge = EdgeKind.Canny
                }
            );
        }
    }
}
