using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace DigitalTwinIndustrialAutomationPlatform.Interop
{
    /// <summary>管理原生图像句柄及释放责任；像素和图像对象保留在动态库内，只有显示或导出时才复制。</summary>
    public sealed class NativeImage : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal static NativeImage NullTemplate { get; } = new(IntPtr.Zero, false);
        public int Width { get; }
        public int Height { get; }
        public int ChannelCount { get; }
        public int Stride => checked(Width * ChannelCount);

        /// <summary>
        /// 接管图像句柄并缓存宽度、高度和通道数。
        /// </summary>
        /// <remarks>
        /// 是否拥有释放责任由参数决定；读取图像信息失败时立即释放已接管的句柄，避免构造失败造成泄漏。
        /// </remarks>
        /// <param name="pointer">待接管的原生资源地址。</param>
        /// <param name="ownsHandle">是否由当前安全句柄负责最终释放该原生资源。</param>
        private NativeImage(IntPtr pointer, bool ownsHandle) : base(ownsHandle)
        {
            SetHandle(pointer);
            if (pointer == IntPtr.Zero)
            {
                return;
            }

            try
            {
                NativeMethods.Check(NativeMethods.dt_image_info(
                    this, out var width, out var height, out var channels
                ));
                Width = width;
                Height = height;
                ChannelCount = channels;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// 将原生接口返回的有效图像句柄包装为安全句柄。
        /// </summary>
        /// <remarks>
        /// 空指针被视为接口异常；包装后由此对象负责调用原生释放函数，不应再手动释放同一指针。
        /// </remarks>
        /// <param name="pointer">待接管的原生资源地址。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        internal static NativeImage Adopt(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
            {
                throw new InvalidOperationException("C++ DLL 返回了空图像。");
            }

            return new(pointer, true);
        }

        /// <summary>
        /// 把托管像素缓冲区复制为原生图像。
        /// </summary>
        /// <remarks>
        /// 支持八位灰度、三通道和四通道图像；未指定行跨度时按紧密排列计算，缓冲区大小由原生入口复查。
        /// </remarks>
        /// <param name="pixels">调用期间有效的像素缓冲区。</param>
        /// <param name="width">请求或返回的图像宽度，单位为像素。</param>
        /// <param name="height">请求或返回的图像高度，单位为像素。</param>
        /// <param name="channels">图像通道数，支持一、三或四通道。</param>
        /// <param name="stride">每行像素占用的字节数；托管创建入口中零表示紧密排列。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage FromPixels(
            byte[] pixels, int width, int height, int channels, int stride = 0
        )
        {
            ArgumentNullException.ThrowIfNull(pixels);
            if (stride == 0)
            {
                stride = checked(width * channels);
            }

            NativeMethods.Check(NativeMethods.dt_image_create(
                pixels, pixels.Length, width, height, channels, stride, out var output
            ));
            return Adopt(output);
        }

        /// <summary>
        /// 将内存中的编码图像解码为彩色原生图像。
        /// </summary>
        /// <remarks>
        /// 调用方只传递文件字节，文件路径不进入原生接口，因此能够支持中文文件名与中文目录。
        /// </remarks>
        /// <param name="bytes">编码图像字节或原生返回的编码缓冲区。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public static NativeImage Decode(byte[] bytes)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            NativeMethods.Check(NativeMethods.dt_image_decode(bytes, bytes.Length, out var output));
            return Adopt(output);
        }

        /// <summary>
        /// 创建像素内容独立的原生图像副本。
        /// </summary>
        /// <remarks>
        /// 副本拥有单独的释放责任，可供后台处理使用而不修改界面当前持有的图像。
        /// </remarks>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public NativeImage Clone()
        {
            NativeMethods.Check(NativeMethods.dt_image_clone(this, out var output));
            return Adopt(output);
        }

        /// <summary>
        /// 判断图像句柄是否为空或已经关闭。
        /// </summary>
        /// <remarks>
        /// 该检查只读取安全句柄状态，不访问已经释放的原生图像内存。
        /// </remarks>
        /// <returns>句柄为空或已关闭时返回真，否则返回假。</returns>
        public bool Empty()
        {
            return IsInvalid || IsClosed;
        }

        /// <summary>
        /// 返回构造时缓存的图像通道数。
        /// </summary>
        /// <remarks>
        /// 常见返回值为一、三或四；读取属性本身不触发像素复制或新的原生调用。
        /// </remarks>
        /// <returns>图像的缓存通道数。</returns>
        public int Channels()
        {
            return ChannelCount;
        }

        /// <summary>
        /// 生成用于图像属性窗口的像素类型说明。
        /// </summary>
        /// <remarks>
        /// 当前包装器只接收八位无符号图像，类型说明由通道数构成。
        /// </remarks>
        /// <returns>用于当前界面或流程的文本说明。</returns>
        public string Type()
        {
            return $"CV_8UC{ChannelCount}";
        }

        /// <summary>
        /// 将原生图像复制为紧密排列的托管字节数组。
        /// </summary>
        /// <remarks>
        /// 使用受检查的长度运算避免溢出，逐行复制会去掉原始图像可能存在的行尾填充。
        /// </remarks>
        /// <returns>包含紧密排列像素或完整编码图像内容的托管字节数组。</returns>
        public byte[] CopyPixels()
        {
            var bytes = new byte[checked(Stride * Height)];
            NativeMethods.Check(NativeMethods.dt_image_copy(this, bytes, bytes.Length));
            return bytes;
        }

        /// <summary>
        /// 将原生图像编码为指定格式的托管字节数组。
        /// </summary>
        /// <remarks>
        /// 原生编码缓冲区在复制完成或发生异常后都会释放；保存文件的位置由上层托管代码决定。
        /// </remarks>
        /// <param name="extension">目标图像格式扩展名，例如无损图片格式扩展名。</param>
        /// <returns>包含紧密排列像素或完整编码图像内容的托管字节数组。</returns>
        public byte[] Encode(string extension)
        {
            NativeMethods.Check(
                NativeMethods.dt_image_encode(this, extension, out var pointer, out var length)
            );
            try
            {
                var bytes = new byte[length];
                Marshal.Copy(pointer, bytes, 0, length);
                return bytes;
            }
            finally
            {
                NativeMethods.dt_buffer_release(pointer);
            }
        }

        /// <summary>
        /// 把原生图像转换为可在界面中显示的冻结位图。
        /// </summary>
        /// <remarks>
        /// 依据通道数选择灰度或彩色像素格式，复制像素后冻结结果，使后台生成的位图可安全传给界面线程。
        /// </remarks>
        /// <returns>已冻结且可交给界面线程显示的位图。</returns>
        public BitmapSource ToBitmapSource()
        {
            var format = ChannelCount switch {
                1 => PixelFormats.Gray8,
                3 => PixelFormats.Bgr24,
                4 => PixelFormats.Bgra32,
                _ => throw new InvalidOperationException("不支持的图像通道数。")
            };
            var bitmap =
                BitmapSource.Create(Width, Height, 96, 96, format, null, CopyPixels(), Stride);
            bitmap.Freeze();
            return bitmap;
        }

        /// <summary>
        /// 释放安全句柄持有的原生图像。
        /// </summary>
        /// <remarks>
        /// 由安全句柄生命周期调用，与原生图像创建入口配对；界面层不直接销毁图像内部对象。
        /// </remarks>
        /// <returns>资源释放入口执行结束时返回真。</returns>
        protected override bool ReleaseHandle()
        {
            NativeMethods.dt_image_release(handle);
            return true;
        }
    }
}
