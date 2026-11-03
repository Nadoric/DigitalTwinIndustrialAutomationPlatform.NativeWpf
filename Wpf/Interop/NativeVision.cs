using System.Runtime.InteropServices;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

namespace DigitalTwinIndustrialAutomationPlatform.Interop
{
    /// <summary>负责托管与原生参数转换；图像处理、几何测量和特征比较全部在原生动态库中完成。</summary>
    public static class NativeVision
    {
        public static string OpenCvVersion =>
            Marshal.PtrToStringUTF8(NativeMethods.dt_opencv_version())!;

        /// <summary>
        /// 调用原生图像工具并接管返回的图像和统计结果。
        /// </summary>
        /// <remarks>
        /// 将托管配方转换为固定布局参数；没有模板时传入专用空句柄，所有像素运算均在原生库完成。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="operation">要执行的图像处理操作编号或枚举值。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="template">模板匹配使用的图像；其他操作允许为空。</param>
        /// <returns>新的原生图像及与该操作对应的统计结构。</returns>
        internal static (NativeImage Image, NativeStats Stats) Process(
            NativeImage source,
            int operation,
            ProcessingSettings settings,
            NativeImage? template = null
        )
        {
            var recipe = NativeSettings.From(settings);
            NativeMethods.Check(NativeMethods.dt_process(
                source,
                operation,
                in recipe,
                template ?? NativeImage.NullTemplate,
                out var pointer,
                out var stats
            ));
            return (NativeImage.Adopt(pointer), stats);
        }

        /// <summary>
        /// 调用统一原生测量流程，返回标注图、二值图和轮廓特征。
        /// </summary>
        /// <remarks>
        /// 成功后分别接管两个图像指针；包装过程中若出现异常，会清理已接管对象和尚未接管的指针。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <returns>同时持有标注图、二值图及轮廓特征的测量结果，使用后必须释放。</returns>
        public static ProductMeasurement Measure(NativeImage source, ProcessingSettings settings)
        {
            var recipe = NativeSettings.From(settings);
            NativeMethods.Check(NativeMethods.dt_measure(
                source, in recipe, out var annotated, out var binary, out var stats
            ));
            NativeImage? display = null;
            NativeImage? mask = null;
            try
            {
                // 转移给安全句柄前先清空临时指针；接管失败时包装器也会释放资源，避免重复释放。
                var displayPointer = annotated;
                annotated = IntPtr.Zero;
                display = NativeImage.Adopt(displayPointer);
                var maskPointer = binary;
                binary = IntPtr.Zero;
                mask = NativeImage.Adopt(maskPointer);
                return new(display, mask, stats.Count, stats.Area, stats.Perimeter);
            }
            catch
            {
                display?.Dispose();
                mask?.Dispose();
                if (annotated != IntPtr.Zero)
                {
                    NativeMethods.dt_image_release(annotated);
                }

                if (binary != IntPtr.Zero)
                {
                    NativeMethods.dt_image_release(binary);
                }

                throw;
            }
        }

        /// <summary>
        /// 计算当前特征相对于参考特征的百分比误差。
        /// </summary>
        /// <remarks>
        /// 实际计算由原生库完成；参考值必须大于零，当前值和参考值都必须是有限数。
        /// </remarks>
        /// <param name="current">当前测量的有限非负特征值。</param>
        /// <param name="reference">用于比较的有限正参考值。</param>
        /// <returns>当前特征相对于参考值的百分比误差。</returns>
        public static double RelativeError(double current, double reference)
        {
            NativeMethods.Check(NativeMethods.dt_relative_error(current, reference, out var error));
            return error;
        }

        /// <summary>
        /// 调用原生容差比较，判断面积和周长是否同时符合参考档案。
        /// </summary>
        /// <remarks>
        /// 比较使用两个独立的百分比容差，并回传两项误差，供识别说明和机器人报文使用。
        /// </remarks>
        /// <param name="area">当前目标面积，单位为平方像素。</param>
        /// <param name="perimeter">当前目标闭合周长，单位为像素。</param>
        /// <param name="profile">与当前目标进行比较的参考产品档案。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="areaError">输出测量面积相对于参考面积的百分比误差。</param>
        /// <param name="perimeterError">输出测量周长相对于参考周长的百分比误差。</param>
        /// <returns>面积和周长都满足各自容差时返回真，否则返回假。</returns>
        public static bool MatchFeatures(
            double area,
            double perimeter,
            ProductProfile profile,
            AutomationSettings settings,
            out double areaError,
            out double perimeterError
        )
        {
            NativeMethods.Check(NativeMethods.dt_match_features(
                area,
                perimeter,
                profile.Area,
                profile.Perimeter,
                settings.AreaTolerancePercent,
                settings.PerimeterTolerancePercent,
                out areaError,
                out perimeterError,
                out var matched
            ));
            return matched != 0;
        }

        /// <summary>
        /// 根据匹配数量、分辨率和目标有效性生成识别状态。
        /// </summary>
        /// <remarks>
        /// 原生状态编号与托管枚举保持一致，唯一匹配成功后才允许业务流程发送产品类型。
        /// </remarks>
        /// <param name="matches">候选匹配数量或候选匹配集合。</param>
        /// <param name="sameResolution">是否存在与输入图像分辨率一致的参考产品。</param>
        /// <param name="validTarget">是否测得面积和周长均有效的单目标。</param>
        /// <returns>供界面与自动发送流程使用的识别状态。</returns>
        public static RecognitionStatus Decide(int matches, bool sameResolution, bool validTarget)
        {
            NativeMethods.Check(NativeMethods.dt_decide(
                matches, sameResolution ? 1 : 0, validTarget ? 1 : 0, out var status
            ));
            return (RecognitionStatus)status;
        }
    }

    public sealed class NativeCamera : IDisposable
    {
        private readonly CameraHandle _handle;

        /// <summary>
        /// 按采集编号打开原生相机，并请求指定分辨率。
        /// </summary>
        /// <remarks>
        /// 宽或高为零时保持设备默认配置；创建失败时由原生入口返回错误，不构造无效相机对象。
        /// </remarks>
        /// <param name="index">设备枚举清单中的采集编号。</param>
        /// <param name="width">希望设置的图像宽度，单位为像素；零表示保留相机默认设置。</param>
        /// <param name="height">希望设置的图像高度，单位为像素；零表示保留相机默认设置。</param>
        public NativeCamera(int index, int width = 0, int height = 0)
        {
            NativeMethods.Check(
                NativeMethods.dt_camera_open(index, width, height, out var pointer)
            );
            _handle = new(pointer);
        }

        /// <summary>
        /// 从已打开的相机读取一幅独立图像。
        /// </summary>
        /// <remarks>
        /// 读取可能受设备驱动影响而阻塞，因此应由专用工作线程顺序调用；返回图像由调用方释放。
        /// </remarks>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public NativeImage Capture()
        {
            NativeMethods.Check(NativeMethods.dt_camera_read(_handle, out var pointer));
            return NativeImage.Adopt(pointer);
        }

        /// <summary>
        /// 释放当前对象持有的相机安全句柄。
        /// </summary>
        /// <remarks>
        /// 应在采集循环结束后调用，避免界面线程与取帧线程并发操作同一设备。
        /// </remarks>
        public void Dispose()
        {
            _handle.Dispose();
        }
    }
}
