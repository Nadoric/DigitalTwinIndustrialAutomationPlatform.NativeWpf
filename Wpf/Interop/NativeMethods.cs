using System.Runtime.InteropServices;
using DigitalTwinIndustrialAutomationPlatform.Models;
using Microsoft.Win32.SafeHandles;

namespace DigitalTwinIndustrialAutomationPlatform.Interop
{
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NativeSettings
    {
        public int StructSize;
        public int Filter;
        public int KernelSize;
        public int Edge;
        public int DerivativeKernelSize;
        public int EdgeThreshold;
        public int CannyLow;
        public int CannyHigh;
        public int CloseEdgeGaps;
        public int EdgeClosingSize;
        public int Segmentation;
        public int Threshold;
        public int ThresholdUpper;
        public int Invert;
        public int Morphology;
        public int Reserved;
        public double GaussianSigma;
        public double BilateralSigmaColor;
        public double BilateralSigmaSpace;
        public double MinArea;
        public double MatchScore;

        /// <summary>
        /// 验证并转换托管处理参数，生成与原生接口布局一致的结构。
        /// </summary>
        /// <remarks>
        /// 显式转换枚举和布尔字段，并填写结构大小；字段顺序及大小必须与原生设置结构同步维护。
        /// </remarks>
        /// <param name="s">当前图像处理配方。</param>
        /// <returns>字段顺序及大小与原生设置结构一致的参数值。</returns>
        public static NativeSettings From(ProcessingSettings s)
        {
            s.Validate();
            return new() {
                StructSize = Marshal.SizeOf<NativeSettings>(),
                Filter = (int)s.Filter,
                KernelSize = s.KernelSize,
                Edge = (int)s.Edge,
                DerivativeKernelSize = s.DerivativeKernelSize,
                EdgeThreshold = s.EdgeThreshold,
                CannyLow = s.CannyLow,
                CannyHigh = s.CannyHigh,
                CloseEdgeGaps = s.CloseEdgeGaps ? 1 : 0,
                EdgeClosingSize = s.EdgeClosingSize,
                Segmentation = (int)s.Segmentation,
                Threshold = s.Threshold,
                ThresholdUpper = s.ThresholdUpper,
                Invert = s.Invert ? 1 : 0,
                Morphology = (int)s.Morphology,
                GaussianSigma = s.GaussianSigma,
                BilateralSigmaColor = s.BilateralSigmaColor,
                BilateralSigmaSpace = s.BilateralSigmaSpace,
                MinArea = s.MinArea,
                MatchScore = s.MatchScore
            };
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    internal struct NativeStats
    {
        public double TotalArea;
        public double Area;
        public double Perimeter;
        public double Score;
        public double Mean;
        public double Deviation;
        public long PixelCount;
        public int Count;
        public int MatchX;
        public int MatchY;
        public int Reserved;
    }

    internal static class NativeMethods
    {
        private const string Dll = "DigitalTwin.Vision.Native.dll";
        private const CallingConvention Cdecl = CallingConvention.Cdecl;

        /// <summary>
        /// 在首次调用原生库前检查接口版本与结构布局。
        /// </summary>
        /// <remarks>
        /// 结构大小或接口版本不一致时停止调用，防止因字段错位而向原生算法传递错误数据。
        /// </remarks>
        static NativeMethods()
        {
            if (dt_abi_version() != 1 || Marshal.SizeOf<NativeSettings>() != 104
                || Marshal.SizeOf<NativeStats>() != 72)
            {
                throw new InvalidOperationException(
                    "C++ DLL 与 WPF 接口版本不兼容，请重新生成整个解决方案。"
                );
            }
        }

        /// <summary>
        /// 将原生状态码转换为对应的托管异常。
        /// </summary>
        /// <remarks>
        /// 成功状态直接返回；失败时立即复制当前线程的错误说明，区分无效参数与算法或设备运行错误。
        /// </remarks>
        /// <param name="status">需要检查的原生返回状态码。</param>
        internal static void Check(int status)
        {
            if (status == 0)
            {
                return;
            }

            var message = Marshal.PtrToStringUTF8(dt_last_error()) ?? "C++ 图像处理失败。";
            if (status == 1)
            {
                throw new ArgumentException(message);
            }

            throw new InvalidOperationException(message);
        }

        /// <summary>
        /// 读取原生接口的版本号。
        /// </summary>
        /// <remarks>
        /// 用于调用前兼容性检查，接口布局发生不兼容变更时必须同步调整版本。
        /// </remarks>
        /// <returns>原生接口版本号，当前为一。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_abi_version();
        /// <summary>
        /// 读取原生视觉库使用的图像库版本字符串。
        /// </summary>
        /// <remarks>
        /// 返回由原生库持有的静态字符串指针，调用方只读取，不得释放。
        /// </remarks>
        /// <returns>由原生库持有的只读字符串地址，调用方不得释放。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern IntPtr dt_opencv_version();
        /// <summary>
        /// 取得最近一次原生调用的错误说明。
        /// </summary>
        /// <remarks>
        /// 字符串采用 UTF-8 编码保存且属于当前线程，需在下一次原生调用前复制内容，不得由调用方释放。
        /// </remarks>
        /// <returns>由原生库持有的只读字符串地址，调用方不得释放。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        private static extern IntPtr dt_last_error();
        /// <summary>
        /// 从给定像素缓冲区复制创建原生图像。
        /// </summary>
        /// <remarks>
        /// 检查尺寸、通道、行跨度和缓冲区长度；成功输出的图像句柄须由配对释放函数销毁。
        /// </remarks>
        /// <param name="pixels">调用期间有效的像素缓冲区。</param>
        /// <param name="length">输入字节长度或输出编码长度，单位为字节。</param>
        /// <param name="width">请求或返回的图像宽度，单位为像素。</param>
        /// <param name="height">请求或返回的图像高度，单位为像素。</param>
        /// <param name="channels">图像通道数，支持一、三或四通道。</param>
        /// <param name="stride">每行像素占用的字节数；托管创建入口中零表示紧密排列。</param>
        /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_image_create(
            [In] byte[] pixels,
            int length,
            int width,
            int height,
            int channels,
            int stride,
            out IntPtr output
        );
        /// <summary>
        /// 将编码字节解码为原生彩色图像。
        /// </summary>
        /// <remarks>
        /// 字节缓冲区在调用期间保持有效即可；成功图像由调用方接管，失败输出保持为空。
        /// </remarks>
        /// <param name="bytes">编码图像字节或原生返回的编码缓冲区。</param>
        /// <param name="length">输入字节长度或输出编码长度，单位为字节。</param>
        /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_image_decode(
            [In] byte[] bytes, int length, out IntPtr output
        );
        /// <summary>
        /// 创建输入原生图像的独立副本。
        /// </summary>
        /// <remarks>
        /// 输入和输出互不共享可写像素，返回句柄需要独立释放。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_image_clone(NativeImage source, out IntPtr output);
        /// <summary>
        /// 释放由原生图像入口分配的图像句柄。
        /// </summary>
        /// <remarks>
        /// 只允许释放仍有效且由该库创建的句柄，空句柄可安全传入；不得重复释放。
        /// </remarks>
        /// <param name="image">调用期间有效的原生图像安全句柄。</param>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern void dt_image_release(IntPtr image);
        /// <summary>
        /// 读取原生图像的宽度、高度和通道数。
        /// </summary>
        /// <remarks>
        /// 所有输出地址均须有效，函数只读取图像属性，不复制像素。
        /// </remarks>
        /// <param name="image">调用期间有效的原生图像安全句柄。</param>
        /// <param name="width">请求或返回的图像宽度，单位为像素。</param>
        /// <param name="height">请求或返回的图像高度，单位为像素。</param>
        /// <param name="channels">图像通道数，支持一、三或四通道。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_image_info(
            NativeImage image, out int width, out int height, out int channels
        );
        /// <summary>
        /// 将原生图像逐行复制到调用方缓冲区。
        /// </summary>
        /// <remarks>
        /// 目标容量必须覆盖紧密排列的全部像素，行尾填充不会复制到目标。
        /// </remarks>
        /// <param name="image">调用期间有效的原生图像安全句柄。</param>
        /// <param name="pixels">调用期间有效的像素缓冲区。</param>
        /// <param name="capacity">目标缓冲区可写容量，单位为字节。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_image_copy(
            NativeImage image, [Out] byte[] pixels, int capacity
        );
        /// <summary>
        /// 按扩展名编码图像并分配输出字节缓冲区。
        /// </summary>
        /// <remarks>
        /// 成功后的字节缓冲区归调用方暂时持有，复制完毕必须使用配对缓冲区释放入口销毁。
        /// </remarks>
        /// <param name="image">调用期间有效的原生图像安全句柄。</param>
        /// <param name="extension">目标图像格式扩展名，例如无损图片格式扩展名。</param>
        /// <param name="bytes">编码图像字节或原生返回的编码缓冲区。</param>
        /// <param name="length">输入字节长度或输出编码长度，单位为字节。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true, CharSet = CharSet.Ansi)]
        internal static extern int dt_image_encode(
            NativeImage image, string extension, out IntPtr bytes, out int length
        );
        /// <summary>
        /// 释放原生图像编码分配的字节缓冲区。
        /// </summary>
        /// <remarks>
        /// 与图像编码入口配对，不能用于释放托管数组、图像句柄或其他来源的地址。
        /// </remarks>
        /// <param name="bytes">编码图像字节或原生返回的编码缓冲区。</param>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern void dt_buffer_release(IntPtr bytes);
        /// <summary>
        /// 执行指定的原生图像处理操作并返回统计值。
        /// </summary>
        /// <remarks>
        /// 操作编号与托管枚举及扩展操作保持一致；模板仅在匹配操作中需要，返回图像单独拥有释放责任。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="operation">要执行的图像处理操作编号或枚举值。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="template">模板匹配使用的图像；其他操作允许为空。</param>
        /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
        /// <param name="stats">返回目标数量、几何特征或直方图统计的结构。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_process(
            NativeImage source,
            int operation,
            in NativeSettings settings,
            NativeImage template,
            out IntPtr output,
            out NativeStats stats
        );
        /// <summary>
        /// 执行统一的滤波、掩膜、轮廓测量和标注流程。
        /// </summary>
        /// <remarks>
        /// 输出标注图和二值图的地址必须互不相同；只有恰好一个有效轮廓时提供可用于建档的面积和周长。
        /// </remarks>
        /// <param name="source">输入原生图像；调用期间必须保持有效，函数不会修改其原始像素。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="annotated">接收带轮廓标注图像句柄的输出地址。</param>
        /// <param name="binary">接收单通道二值图像句柄的输出地址。</param>
        /// <param name="stats">返回目标数量、几何特征或直方图统计的结构。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_measure(
            NativeImage source,
            in NativeSettings settings,
            out IntPtr annotated,
            out IntPtr binary,
            out NativeStats stats
        );
        /// <summary>
        /// 计算特征值相对于参考值的百分比误差。
        /// </summary>
        /// <remarks>
        /// 当前值须为有限非负数，参考值须为有限正数，非法数值与无效输出地址都返回参数错误。
        /// </remarks>
        /// <param name="current">当前测量的有限非负特征值。</param>
        /// <param name="reference">用于比较的有限正参考值。</param>
        /// <param name="error">输出当前特征相对于参考值的百分比误差。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_relative_error(
            double current, double reference, out double error
        );
        /// <summary>
        /// 比较面积和周长是否同时落在独立容差范围内。
        /// </summary>
        /// <remarks>
        /// 返回两项百分比误差和匹配标志，使用包含边界的容差比较，失败不会被当作有效识别。
        /// </remarks>
        /// <param name="area">当前目标面积，单位为平方像素。</param>
        /// <param name="perimeter">当前目标闭合周长，单位为像素。</param>
        /// <param name="referenceArea">产品档案中的参考面积，单位为平方像素。</param>
        /// <param name="referencePerimeter">产品档案中的参考周长，单位为像素。</param>
        /// <param name="areaTolerance">面积允许误差百分比，范围为零至一百。</param>
        /// <param name="perimeterTolerance">周长允许误差百分比，范围为零至一百。</param>
        /// <param name="areaError">输出测量面积相对于参考面积的百分比误差。</param>
        /// <param name="perimeterError">输出测量周长相对于参考周长的百分比误差。</param>
        /// <param name="matched">输出匹配标志，非零表示两项特征均满足容差。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_match_features(
            double area,
            double perimeter,
            double referenceArea,
            double referencePerimeter,
            double areaTolerance,
            double perimeterTolerance,
            out double areaError,
            out double perimeterError,
            out int matched
        );
        /// <summary>
        /// 将候选数量和场景有效性转换为识别状态编号。
        /// </summary>
        /// <remarks>
        /// 状态依次区分唯一匹配、无匹配、多个匹配、目标无效和分辨率不符，与托管识别枚举同步。
        /// </remarks>
        /// <param name="matches">候选匹配数量或候选匹配集合。</param>
        /// <param name="sameResolution">是否存在与输入图像分辨率一致的参考产品。</param>
        /// <param name="validTarget">是否测得面积和周长均有效的单目标。</param>
        /// <param name="status">接收识别状态编号的输出地址。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_decide(
            int matches, int sameResolution, int validTarget, out int status
        );
        /// <summary>
        /// 使用视频采集接口打开指定编号的相机。
        /// </summary>
        /// <remarks>
        /// 可请求图像分辨率；输出地址和编号先校验，失败时不向调用方转移相机资源。
        /// </remarks>
        /// <param name="index">设备枚举清单中的采集编号。</param>
        /// <param name="width">希望设置的图像宽度，单位为像素；零表示保留相机默认设置。</param>
        /// <param name="height">希望设置的图像高度，单位为像素；零表示保留相机默认设置。</param>
        /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_camera_open(
            int index, int width, int height, out IntPtr output
        );
        /// <summary>
        /// 从原生相机读取一幅独立图像。
        /// </summary>
        /// <remarks>
        /// 同一相机应在单一工作线程顺序使用；设备读取失败时返回错误且输出图像保持为空。
        /// </remarks>
        /// <param name="camera">已打开的原生相机句柄。</param>
        /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
        /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern int dt_camera_read(CameraHandle camera, out IntPtr output);
        /// <summary>
        /// 释放原生相机对象和底层采集资源。
        /// </summary>
        /// <remarks>
        /// 应在取帧工作结束后调用，只释放该库创建的句柄，空句柄可安全传入。
        /// </remarks>
        /// <param name="camera">已打开的原生相机句柄。</param>
        [DllImport(Dll, CallingConvention = Cdecl, ExactSpelling = true)]
        internal static extern void dt_camera_release(IntPtr camera);
    }

    internal sealed class CameraHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        /// <summary>
        /// 接管原生相机句柄并交由安全句柄管理。
        /// </summary>
        /// <remarks>
        /// 构造过程不重新打开设备，释放责任从成功创建相机的接口转移到当前对象。
        /// </remarks>
        /// <param name="pointer">待接管的原生资源地址。</param>
        internal CameraHandle(IntPtr pointer) : base(true)
        {
            SetHandle(pointer);
        }

        /// <summary>
        /// 调用原生入口释放相机及其采集资源。
        /// </summary>
        /// <remarks>
        /// 与相机创建入口配对，安全句柄可延迟释放到正在执行的互操作调用结束之后。
        /// </remarks>
        /// <returns>资源释放入口执行结束时返回真。</returns>
        protected override bool ReleaseHandle()
        {
            NativeMethods.dt_camera_release(handle);
            return true;
        }
    }
}
