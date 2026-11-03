using System.Runtime.InteropServices;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

// 这些声明保留原始指针参数，专门测试正常安全句柄封装无法表达的空指针及无效输出地址。
internal static class NativeBoundaryChecks
{
    private const string Dll = "DigitalTwin.Vision.Native.dll";
    private const CallingConvention Convention = CallingConvention.Cdecl;

    /// <summary>
    /// 直接调用原生接口，验证无效指针和输出地址重叠会被拒绝。
    /// </summary>
    /// <remarks>
    /// 测试使用临时非托管内存模拟调用方缓冲区，所有内存均在清理阶段释放，不打开实体相机。
    /// </remarks>
    /// <param name="image">待读取、显示或处理的原生图像。</param>
    /// <param name="recipe">与本次图像和参考特征对应的处理配方。</param>
    /// <returns>本次通过的边界检查数量。</returns>
    internal static int Run(NativeImage image, ProcessingSettings recipe)
    {
        var first = Marshal.AllocHGlobal(128);
        var second = Marshal.AllocHGlobal(128);
        var stats = Marshal.AllocHGlobal(128);
        var settings = Marshal.AllocHGlobal(128);
        var extension = Marshal.StringToHGlobalAnsi(".png");
        var checks = 0;
        // 用途：检查原生调用是否返回无效参数状态码。
        // 处理说明：将每个边界条件单独计数；返回其他状态时抛出包含测试名称的异常，便于定位失败入口。
        // 参数 status：需要检查的原生返回状态码。
        // 参数 name：用于定位失败条件的检查名称。
        void Invalid(int status, string name)
        {
            if (status != 1)
            {
                throw new Exception($"FAIL: native null argument {name}: status {status}");
            }

            checks++;
        }

        try
        {
            Marshal.StructureToPtr(NativeSettings.From(recipe), settings, false);
            Invalid(dt_image_create(IntPtr.Zero, 1, 1, 1, 1, 1, first), "create pixels");
            Invalid(dt_image_create(first, 1, 1, 1, 1, 1, IntPtr.Zero), "create output");
            Invalid(dt_image_decode(IntPtr.Zero, 1, first), "decode bytes");
            Invalid(dt_image_decode(first, 1, IntPtr.Zero), "decode output");
            Invalid(dt_image_clone(image, IntPtr.Zero), "clone output");
            Invalid(dt_image_info(image, IntPtr.Zero, first, second), "info width");
            Invalid(dt_image_info(image, first, IntPtr.Zero, second), "info height");
            Invalid(dt_image_info(image, first, second, IntPtr.Zero), "info channels");
            Invalid(dt_image_copy(image, IntPtr.Zero, image.Stride * image.Height), "copy pixels");
            Invalid(dt_image_encode(image, IntPtr.Zero, first, second), "encode extension");
            Invalid(dt_image_encode(image, extension, IntPtr.Zero, second), "encode bytes");
            Invalid(dt_image_encode(image, extension, first, IntPtr.Zero), "encode length");
            Invalid(
                dt_process(image, 1, IntPtr.Zero, IntPtr.Zero, first, stats), "process settings"
            );
            Invalid(
                dt_process(image, 1, settings, IntPtr.Zero, IntPtr.Zero, stats), "process output"
            );
            Invalid(
                dt_process(image, 1, settings, IntPtr.Zero, first, IntPtr.Zero), "process stats"
            );
            Invalid(dt_measure(image, IntPtr.Zero, first, second, stats), "measure settings");
            Invalid(dt_measure(image, settings, IntPtr.Zero, second, stats), "measure annotated");
            Invalid(dt_measure(image, settings, first, IntPtr.Zero, stats), "measure binary");
            Invalid(dt_measure(image, settings, first, second, IntPtr.Zero), "measure stats");
            Invalid(dt_measure(image, settings, first, first, stats), "measure aliased outputs");
            Invalid(dt_relative_error(100, 100, IntPtr.Zero), "relative error output");
            Invalid(
                dt_match_features(100, 100, 100, 100, 5, 5, IntPtr.Zero, first, second),
                "area error"
            );
            Invalid(
                dt_match_features(100, 100, 100, 100, 5, 5, first, IntPtr.Zero, second),
                "perimeter error"
            );
            Invalid(
                dt_match_features(100, 100, 100, 100, 5, 5, first, second, IntPtr.Zero),
                "match output"
            );
            Invalid(dt_decide(0, 1, 1, IntPtr.Zero), "decision output");
            Invalid(dt_camera_open(0, 0, 0, IntPtr.Zero), "camera open output");
            Invalid(dt_camera_read(IntPtr.Zero, first), "camera read handle");
            Invalid(dt_camera_read(IntPtr.Zero, IntPtr.Zero), "camera read output");
            return checks;
        }
        finally
        {
            Marshal.FreeHGlobal(extension);
            Marshal.FreeHGlobal(settings);
            Marshal.FreeHGlobal(stats);
            Marshal.FreeHGlobal(second);
            Marshal.FreeHGlobal(first);
        }
    }

    /// <summary>
    /// 从给定像素缓冲区复制创建原生图像。
    /// </summary>
    /// <remarks>
    /// 检查尺寸、通道、行跨度和缓冲区长度；成功输出的图像句柄须由配对释放函数销毁。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="pixels">调用期间有效的像素缓冲区。</param>
    /// <param name="length">输入字节长度或输出编码长度，单位为字节。</param>
    /// <param name="width">请求或返回的图像宽度，单位为像素。</param>
    /// <param name="height">请求或返回的图像高度，单位为像素。</param>
    /// <param name="channels">图像通道数，支持一、三或四通道。</param>
    /// <param name="stride">每行像素占用的字节数；托管创建入口中零表示紧密排列。</param>
    /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_image_create(
        IntPtr pixels, int length, int width, int height, int channels, int stride, IntPtr output
    );
    /// <summary>
    /// 将编码字节解码为原生彩色图像。
    /// </summary>
    /// <remarks>
    /// 字节缓冲区在调用期间保持有效即可；成功图像由调用方接管，失败输出保持为空。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="bytes">编码图像字节或原生返回的编码缓冲区。</param>
    /// <param name="length">输入字节长度或输出编码长度，单位为字节。</param>
    /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_image_decode(IntPtr bytes, int length, IntPtr output);
    /// <summary>
    /// 创建输入原生图像的独立副本。
    /// </summary>
    /// <remarks>
    /// 输入和输出互不共享可写像素，返回句柄需要独立释放。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="image">调用期间有效的原生图像安全句柄。</param>
    /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_image_clone(NativeImage image, IntPtr output);
    /// <summary>
    /// 读取原生图像的宽度、高度和通道数。
    /// </summary>
    /// <remarks>
    /// 所有输出地址均须有效，函数只读取图像属性，不复制像素。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="image">调用期间有效的原生图像安全句柄。</param>
    /// <param name="width">请求或返回的图像宽度，单位为像素。</param>
    /// <param name="height">请求或返回的图像高度，单位为像素。</param>
    /// <param name="channels">图像通道数，支持一、三或四通道。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_image_info(
        NativeImage image, IntPtr width, IntPtr height, IntPtr channels
    );
    /// <summary>
    /// 将原生图像逐行复制到调用方缓冲区。
    /// </summary>
    /// <remarks>
    /// 目标容量必须覆盖紧密排列的全部像素，行尾填充不会复制到目标。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="image">调用期间有效的原生图像安全句柄。</param>
    /// <param name="pixels">调用期间有效的像素缓冲区。</param>
    /// <param name="capacity">目标缓冲区可写容量，单位为字节。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_image_copy(NativeImage image, IntPtr pixels, int capacity);
    /// <summary>
    /// 按扩展名编码图像并分配输出字节缓冲区。
    /// </summary>
    /// <remarks>
    /// 成功后的字节缓冲区归调用方暂时持有，复制完毕必须使用配对缓冲区释放入口销毁。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="image">调用期间有效的原生图像安全句柄。</param>
    /// <param name="extension">目标图像格式扩展名，例如无损图片格式扩展名。</param>
    /// <param name="bytes">编码图像字节或原生返回的编码缓冲区。</param>
    /// <param name="length">输入字节长度或输出编码长度，单位为字节。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_image_encode(
        NativeImage image, IntPtr extension, IntPtr bytes, IntPtr length
    );
    /// <summary>
    /// 执行指定的原生图像处理操作并返回统计值。
    /// </summary>
    /// <remarks>
    /// 操作编号与托管枚举及扩展操作保持一致；模板仅在匹配操作中需要，返回图像单独拥有释放责任。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="image">调用期间有效的原生图像安全句柄。</param>
    /// <param name="operation">要执行的图像处理操作编号或枚举值。</param>
    /// <param name="settings">原生处理设置结构的地址，测试可主动传入空地址。</param>
    /// <param name="template">模板匹配使用的图像；其他操作允许为空。</param>
    /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
    /// <param name="stats">返回目标数量、几何特征或直方图统计的结构。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_process(
        NativeImage image,
        int operation,
        IntPtr settings,
        IntPtr template,
        IntPtr output,
        IntPtr stats
    );
    /// <summary>
    /// 执行统一的滤波、掩膜、轮廓测量和标注流程。
    /// </summary>
    /// <remarks>
    /// 输出标注图和二值图的地址必须互不相同；只有恰好一个有效轮廓时提供可用于建档的面积和周长。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="image">调用期间有效的原生图像安全句柄。</param>
    /// <param name="settings">原生处理设置结构的地址，测试可主动传入空地址。</param>
    /// <param name="annotated">接收带轮廓标注图像句柄的输出地址。</param>
    /// <param name="binary">接收单通道二值图像句柄的输出地址。</param>
    /// <param name="stats">返回目标数量、几何特征或直方图统计的结构。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_measure(
        NativeImage image, IntPtr settings, IntPtr annotated, IntPtr binary, IntPtr stats
    );
    /// <summary>
    /// 计算特征值相对于参考值的百分比误差。
    /// </summary>
    /// <remarks>
    /// 当前值须为有限非负数，参考值须为有限正数，非法数值与无效输出地址都返回参数错误。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="current">当前测量的有限非负特征值。</param>
    /// <param name="reference">用于比较的有限正参考值。</param>
    /// <param name="error">输出当前特征相对于参考值的百分比误差。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_relative_error(double current, double reference, IntPtr error);
    /// <summary>
    /// 比较面积和周长是否同时落在独立容差范围内。
    /// </summary>
    /// <remarks>
    /// 返回两项百分比误差和匹配标志，使用包含边界的容差比较，失败不会被当作有效识别。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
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
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_match_features(
        double area,
        double perimeter,
        double referenceArea,
        double referencePerimeter,
        double areaTolerance,
        double perimeterTolerance,
        IntPtr areaError,
        IntPtr perimeterError,
        IntPtr matched
    );
    /// <summary>
    /// 将候选数量和场景有效性转换为识别状态编号。
    /// </summary>
    /// <remarks>
    /// 状态依次区分唯一匹配、无匹配、多个匹配、目标无效和分辨率不符，与托管识别枚举同步。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="matches">候选匹配数量或候选匹配集合。</param>
    /// <param name="sameResolution">是否存在与输入图像分辨率一致的参考产品。</param>
    /// <param name="validTarget">是否测得面积和周长均有效的单目标。</param>
    /// <param name="status">接收识别状态编号的输出地址。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_decide(
        int matches, int sameResolution, int validTarget, IntPtr status
    );
    /// <summary>
    /// 使用视频采集接口打开指定编号的相机。
    /// </summary>
    /// <remarks>
    /// 可请求图像分辨率；输出地址和编号先校验，失败时不向调用方转移相机资源。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="index">设备枚举清单中的采集编号。</param>
    /// <param name="width">希望设置的图像宽度，单位为像素；零表示保留相机默认设置。</param>
    /// <param name="height">希望设置的图像高度，单位为像素；零表示保留相机默认设置。</param>
    /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_camera_open(int index, int width, int height, IntPtr output);
    /// <summary>
    /// 从原生相机读取一幅独立图像。
    /// </summary>
    /// <remarks>
    /// 同一相机应在单一工作线程顺序使用；设备读取失败时返回错误且输出图像保持为空。 此测试声明保留原始指针参数，用于主动传入空地址验证错误路径。
    /// </remarks>
    /// <param name="camera">已打开的原生相机句柄。</param>
    /// <param name="output">接收新建原生资源句柄的输出参数；成功后由调用方负责释放。</param>
    /// <returns>零表示成功，一表示无效参数，二表示算法或设备运行错误。</returns>
    [DllImport(Dll, CallingConvention = Convention, ExactSpelling = true)]
    private static extern int dt_camera_read(IntPtr camera, IntPtr output);
}
