using System.Windows;
using DigitalTwinIndustrialAutomationPlatform.Cameras;
using DigitalTwinIndustrialAutomationPlatform.Views;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        private bool HasSelectedCamera => !string.IsNullOrWhiteSpace(_settings.CameraDeviceId);

        /// <summary>
        /// 打开相机选择窗口，并保存用户确认的设备身份。
        /// </summary>
        /// <remarks>
        /// 选择结果同时记录稳定标识、名称和当前编号，后续真正连接时仍会重新解析设备编号。
        /// </remarks>
        /// <returns>完成后指示用户确认或当前准备条件是否满足的任务。</returns>
        private async Task<bool> ChooseCameraAsync()
        {
            if (_closed || _closing || _busy || _navigating || _automaticTask is not null
                || !IsRecognitionModule)
            {
                return false;
            }

            var dialog = new CameraConnectionWindow(_settings.CameraDeviceId) { Owner = this };
            if (dialog.ShowDialog() != true
                || dialog.SelectedDevice is not { CanCapture : true } device || _closing)
            {
                return false;
            }

            bool selected = false;
            await BusyAsync("正在切换所选相机……", async () =>
            {
                await StopCameraAsync();
                var candidate = _settings.Copy();
                candidate.CameraDeviceId = device.Id;
                candidate.CameraName = device.Name;
                candidate.CameraIndex = device.CaptureIndex!.Value;
                candidate.Save();
                _settings = candidate;
                selected = true;
                StatusText.Text = "已选择相机 · " + device.Name;
            });
            return selected;
        }

        /// <summary>
        /// 确保后续采集已有明确的相机选择。
        /// </summary>
        /// <remarks>
        /// 已有选择时继续执行；没有选择时提示用户从清单选择，取消则终止当前采集操作。
        /// </remarks>
        /// <returns>完成后指示用户确认或当前准备条件是否满足的任务。</returns>
        private Task<bool> EnsureCameraSelectedAsync()
        {
            return HasSelectedCamera ? Task.FromResult(true) : ChooseCameraAsync();
        }

        /// <summary>
        /// 处理连接相机操作，启动当前设备的预览流程。
        /// </summary>
        /// <remarks>
        /// 先通过统一入口检查忙碌与模块状态，避免与自动识别或其他采集任务同时占用设备。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ConnectCamera_Click(object sender, RoutedEventArgs e)
        {
            if (await ChooseCameraAsync())
            {
                Start_Click(sender, e);
            }
        }

        /// <summary>
        /// 处理断开相机操作，停止相关采样与预览任务。
        /// </summary>
        /// <remarks>
        /// 通过已有的取消和等待流程结束设备使用，不在界面线程直接并发销毁正在读取的相机。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void DisconnectCamera_Click(object sender, RoutedEventArgs e)
        {
            if (_closed || _closing || _busy || _navigating || !IsRecognitionModule)
            {
                return;
            }

            await BusyAsync("正在停止采集并断开相机……", async () =>
            {
                await StopAutomaticAsync();
                await StopCameraAsync();
                StatusText.Text = "相机采集已断开，保留最后一帧和所选设备。";
            });
        }

        /// <summary>
        /// 根据选择与采集状态更新相机提示。
        /// </summary>
        /// <remarks>
        /// 提示区分尚未选择、已选择和正在使用，使用户知道下一步是否需要扫描或连接设备。
        /// </remarks>
        private void UpdateCameraStatus()
        {
            CameraStateText.Text =
                !HasSelectedCamera ? "相机未选择 · 请使用“采集 → 连接相机”搜索设备"
                : _automaticTask is not null
                    ? $"采样任务 · {_settings.CameraName}（采集状态见运行记录）"
                : _cameraTask is not null
                    ? (_cameraHasFrame ? $"相机已连接 · {_settings.CameraName} · 预览中"
                                       : $"正在连接 · {_settings.CameraName}")
                    : $"已选择 · {_settings.CameraName} · 当前未占用设备";
        }
    }
}
