using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Security.Cryptography;
using DigitalTwinIndustrialAutomationPlatform.Models;
using Microsoft.Win32.SafeHandles;

namespace DigitalTwinIndustrialAutomationPlatform.Interop
{
    public sealed record YoloKeypoint(double X, double Y, double Confidence);

    public sealed record YoloDetection(
        int ClassId,
        string Name,
        double Confidence,
        int X,
        int Y,
        int Width,
        int Height,
        double Angle,
        IReadOnlyList<YoloKeypoint> Keypoints
    );

    public sealed record YoloReport(string Task, IReadOnlyList<YoloDetection> Detections);

    /// <summary>持有标注图和可导出的识别结果，调用方负责释放。</summary>
    public sealed class YoloResult(NativeImage image, YoloReport report) : IDisposable
    {
        public NativeImage Image { get; } = image;
        public YoloReport Report { get; } = report;

        /// <summary>释放本次推理的原生标注图。</summary>
        public void Dispose()
        {
            Image.Dispose();
        }
    }

    /// <summary>将 YOLO 模型、会话和返回缓冲区限制在一次后台调用中。</summary>
    public static class NativeYolo
    {
        /// <summary>执行 CPU 推理；源图只读，返回结果独立拥有图像，支持中文文件路径。</summary>
        /// <remarks>耗时的模型加载和推理由调用方安排在工作线程；连续推理使用独立 YoloSession。</remarks>
        public static YoloResult Predict(NativeImage source, YoloSettings settings)
        {
            using var session = new YoloSession(settings);
            return session.Predict(source);
        }
    }

    /// <summary>一次自动运行复用一个 CPU 模型；禁止并发推理，释放与运行串行进行。</summary>
    public sealed class YoloSession : IDisposable
    {
        private readonly YoloHandle _handle;
        private int _busy;
        public string ModelSha256 { get; }
        public string LabelsSha256 { get; }

        public YoloSession(YoloSettings settings)
        {
            ArgumentNullException.ThrowIfNull(settings);
            settings.Validate();
            var model = File.ReadAllBytes(settings.ModelPath);
            var labels = string.IsNullOrWhiteSpace(settings.LabelsPath)
                ? string.Empty
                : File.ReadAllText(settings.LabelsPath).TrimStart('\uFEFF');
            ModelSha256 = Convert.ToHexString(SHA256.HashData(model));
            LabelsSha256 = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(labels)));
            NativeMethods.Check(YoloMethods.dt_yolo_create(
                model, model.Length, settings.InputSize, (int)settings.Task,
                settings.Confidence, settings.Iou, labels, out var pointer
            ));
            _handle = new YoloHandle(pointer);
        }

        public YoloResult Predict(NativeImage source)
        {
            ArgumentNullException.ThrowIfNull(source);
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            if (Interlocked.Exchange(ref _busy, 1) != 0)
            {
                throw new InvalidOperationException("同一 YOLO 会话不能并发推理。");
            }

            try
            {
                return PredictCore(source);
            }
            finally
            {
                Volatile.Write(ref _busy, 0);
            }
        }

        private YoloResult PredictCore(NativeImage source)
        {
            NativeMethods.Check(YoloMethods.dt_yolo_predict(
                _handle, source, out var imagePointer, out var jsonPointer, out var length
            ));
            NativeImage? image = null;
            try
            {
                image = NativeImage.Adopt(imagePointer);
                var json = new byte[length];
                Marshal.Copy(jsonPointer, json, 0, length);
                var report = JsonSerializer.Deserialize<YoloReport>(json)
                    ?? throw new InvalidDataException("YOLO 返回了无效的识别结果。");
                var result = new YoloResult(image, report);
                image = null;
                return result;
            }
            finally
            {
                image?.Dispose();
                NativeMethods.dt_buffer_release(jsonPointer);
            }
        }

        public void Dispose()
        {
            _handle.Dispose();
        }
    }

    internal static class YoloMethods
    {
        private const string Dll = "DigitalTwin.Vision.Native.dll";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int dt_yolo_create(
            byte[] model,
            int length,
            int inputSize,
            int task,
            double confidence,
            double iou,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string labels,
            out IntPtr output
        );

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern int dt_yolo_predict(
            YoloHandle session, NativeImage source,
            out IntPtr annotated, out IntPtr json, out int length
        );

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
        internal static extern void dt_yolo_release(IntPtr session);
    }

    internal sealed class YoloHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        /// <summary>接管成功创建的 YOLO 会话句柄。</summary>
        internal YoloHandle(IntPtr pointer) : base(true)
        {
            SetHandle(pointer);
        }

        /// <summary>释放会话网络与相关原生内存。</summary>
        protected override bool ReleaseHandle()
        {
            YoloMethods.dt_yolo_release(handle);
            return true;
        }
    }
}
