using System.Windows;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Views;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        /// <summary>
        /// 打开滤波参数编辑窗口。
        /// </summary>
        /// <remarks>
        /// 指定滤波类别并复用统一参数编辑流程，取消时不修改当前处理配方。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void FilterSettings_Click(object sender, RoutedEventArgs e)
        {
            await ShowProcessingSettingsAsync(ProcessingSettingsSection.Filter);
        }

        /// <summary>
        /// 打开边缘算子参数编辑窗口。
        /// </summary>
        /// <remarks>
        /// 仅向编辑器开放边缘类别所需参数，修改成功后由统一流程决定是否刷新预览。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void EdgeSettings_Click(object sender, RoutedEventArgs e)
        {
            await ShowProcessingSettingsAsync(ProcessingSettingsSection.Edges);
        }

        /// <summary>
        /// 打开轮廓与灰度分割参数编辑窗口。
        /// </summary>
        /// <remarks>
        /// 使用当前配方副本编辑轮廓来源、分割阈值与面积条件，保存成功后再应用。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ContourSettings_Click(object sender, RoutedEventArgs e)
        {
            await ShowProcessingSettingsAsync(ProcessingSettingsSection.Contours);
        }

        /// <summary>
        /// 打开形态学参数编辑窗口。
        /// </summary>
        /// <remarks>
        /// 编辑分割方式、结构元素和形态学类型，避免把未确认的输入直接写入运行设置。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void MorphologySettings_Click(object sender, RoutedEventArgs e)
        {
            await ShowProcessingSettingsAsync(ProcessingSettingsSection.Morphology);
        }

        /// <summary>
        /// 打开模板匹配参数编辑窗口。
        /// </summary>
        /// <remarks>
        /// 将匹配分数等参数交由对应类别编辑器校验，确认后才替换当前配置。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void MatchSettings_Click(object sender, RoutedEventArgs e)
        {
            await ShowProcessingSettingsAsync(ProcessingSettingsSection.Match);
        }

        /// <summary>
        /// 显示指定参数类别并应用用户确认的有效配置。
        /// </summary>
        /// <remarks>
        /// 停止阈值预览计时器后更新表单，清除过期建档数据，并在条件允许时重新处理当前图像。
        /// </remarks>
        /// <param name="section">当前需要编辑的参数类别。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task ShowProcessingSettingsAsync(ProcessingSettingsSection section)
        {
            if (_closed || _closing || _busy || _navigating || _automaticTask is not null
                || _stoppingAutomatic)
            {
                return;
            }

            try
            {
                if (IsRecognitionModule)
                {
                    CommitThreshold();
                }

                _thresholdTimer.Stop();
                var dialog =
                    new ProcessingSettingsWindow(_settings, section) { Owner = this, Icon = Icon };
                if (dialog.ShowDialog() != true || dialog.ResultSettings is not {} candidate
                    || _closed || _closing)
                {
                    return;
                }

                InvalidateTrainingSample();
                _settings = candidate;
                ThresholdSlider.Value = candidate.Threshold;
                ThresholdBox.Text = candidate.Threshold.ToString();
                InvertCheck.IsChecked = candidate.Invert;
                _thresholdTimer.Stop(); // 更新表单值不触发重复预览。
                var message =
                    ProcessingSettingsWindow.SectionTitle(section) + "已保存，请重新测量后建档。";
                SettingsSaveStatus.Text = message;
                StatusText.Text = message;
                _refreshRecognitionResult = _source is not null && !IsRecognitionModule;
                UpdateControls();
                if (IsRecognitionModule && _source is not null && _cameraTask is null
                    && _operation != ImageOperation.Original)
                {
                    await ProcessAsync(_operation, false);
                }
            }
            catch (Exception ex)
            {
                if (!_closed && !_closing)
                {
                    ShowError(ex);
                }
            }
        }
    }
}
