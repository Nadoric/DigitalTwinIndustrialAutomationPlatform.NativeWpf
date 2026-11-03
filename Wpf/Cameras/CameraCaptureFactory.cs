using System.IO;
using System.Runtime.Versioning;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Cameras
{
    [SupportedOSPlatform("windows")]
    public static class CameraCaptureFactory
    {
        /// <summary>
        /// 按稳定设备标识打开原生相机并验证设备列表。
        /// </summary>
        /// <remarks>
        /// 打开前重新解析采集编号，打开后复查同一编号的设备标识，防止插拔造成相机误选；失败时释放相机。
        /// </remarks>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="width">希望设置的图像宽度，单位为像素；零表示保留相机默认设置。</param>
        /// <param name="height">希望设置的图像高度，单位为像素；零表示保留相机默认设置。</param>
        /// <returns>已经打开且由调用方负责释放的相机对象。</returns>
        public static NativeCamera Open(ProcessingSettings settings, int width = 0, int height = 0)
        {
            var device = CameraIdentity.Resolve(
                settings.CameraDeviceId, DirectShowCameraEnumerator.Enumerate()
            );
            var camera = new NativeCamera(device.CaptureIndex!.Value, width, height);
            try
            {
                var current = DirectShowCameraEnumerator.Enumerate().FirstOrDefault(
                    d => d.CaptureIndex == device.CaptureIndex
                );
                if (current is null
                    || !current.Id.Equals(device.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("连接过程中设备列表发生变化，请重新刷新并选择相机。");
                }

                return camera;
            }
            catch
            {
                camera.Dispose();
                throw;
            }
        }
    }
}
