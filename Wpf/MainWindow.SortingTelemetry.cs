using System.Windows;
using System.Windows.Controls;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        private SortingTelemetryPublisher? _sortingTelemetry;
        private bool _sortingTelemetryEnabled = true;

        /// <summary>独立沙盘只接收已有结果；此开关不改变相机采样和实体机器人指令。</summary>
        private void TwinTelemetry_Click(object sender, RoutedEventArgs e)
        {
            _sortingTelemetryEnabled = sender is MenuItem { IsChecked: true };
            if (!_sortingTelemetryEnabled)
            {
                _sortingTelemetry?.Dispose();
                _sortingTelemetry = null;
            }
            else
            {
                UpdateTwinTelemetrySession();
            }

            StatusText.Text = _sortingTelemetryEnabled
                ? "已启用独立三维沙盘遥测，沙盘启动后会自动连接。"
                : "已关闭独立三维沙盘遥测。";
        }

        /// <summary>复用现有状态时钟发布产品目录与会话状态，不增加业务任务等待。</summary>
        private void UpdateTwinTelemetrySession()
        {
            if (!_sortingTelemetryEnabled || _closing || _closed)
            {
                return;
            }

            _sortingTelemetry ??= new SortingTelemetryPublisher();
            _sortingTelemetry.SetSession(_automaticTask is not null,
                _products.Select(product => product.Profile));
        }
    }
}
