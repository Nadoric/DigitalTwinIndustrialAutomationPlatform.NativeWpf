using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Services;
using DigitalTwinIndustrialAutomationPlatform.Views;
using Microsoft.Win32;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        private YoloSettings _yoloSettings = YoloSettings.Load();
        private YoloReport? _lastYoloReport;
        private YoloSettings? _lastYoloSettings;

        /// <summary>编辑模型与阈值；取消操作不替换当前配置。</summary>
        private void YoloSettings_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new YoloSettingsWindow(_yoloSettings) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                _yoloSettings = dialog.ResultSettings!;
                StatusText.Text = "YOLO 模型参数已保存。";
            }
        }

        /// <summary>在后台对静止原图执行 YOLO 推理，成功后替换预览并保存结构化结果。</summary>
        /// <remarks>快照与推理会话在任务完成后释放；退出时由已有忙碌任务机制等待完成。</remarks>
        private async void YoloDetect_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready())
            {
                return;
            }

            await BusyAsync("正在运行 YOLO 识别……", async () =>
            {
                using var source = _source!.Clone();
                var watch = Stopwatch.StartNew();
                using var result = await Task.Run(() => NativeYolo.Predict(source, _yoloSettings));
                if (_closed || _closing)
                {
                    return;
                }

                var bitmap = result.Image.ToBitmapSource();
                var description = $"YOLO · {result.Report.Task} · {result.Report.Detections.Count} 项结果";
                var processed = new ProcessingResult(result.Image.Clone(), description);
                InvalidateTrainingSample();
                _processed?.Dispose();
                _processed = processed;
                _lastYoloReport = result.Report;
                _lastYoloSettings = _yoloSettings;
                _operation = ImageOperation.Original;
                PreviewImage.Source = bitmap;
                StatusText.Text = $"{description} · {watch.Elapsed.TotalMilliseconds:F0} ms · 可查看或导出 YOLO 结果";
            });
        }

        /// <summary>展示类别、置信度及边界框；语义分割的像素结果直接显示在标注图中。</summary>
        private void YoloResults_Click(object sender, RoutedEventArgs e)
        {
            if (_lastYoloReport is null)
            {
                return;
            }

            var grid = new DataGrid
            {
                IsReadOnly = true,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                ItemsSource = _lastYoloReport.Detections,
                Margin = new Thickness(16)
            };
            foreach (var column in new[]
            {
                ("类别编号", "ClassId"), ("类别", "Name"), ("置信度", "Confidence"),
                ("X", "X"), ("Y", "Y"), ("宽", "Width"), ("高", "Height"), ("角度(rad)", "Angle")
            })
            {
                grid.Columns.Add(new DataGridTextColumn
                {
                    Header = column.Item1,
                    Binding = new Binding(column.Item2)
                    {
                        StringFormat = column.Item2 == "Confidence" ? "P1" : null
                    },
                    Width = new DataGridLength(1, DataGridLengthUnitType.Star)
                });
            }

            var window = new Window
            {
                Owner = this,
                Title = $"YOLO 结果 · {_lastYoloReport.Task} · {_lastYoloReport.Detections.Count} 项",
                Width = 880,
                Height = 460,
                MinWidth = 620,
                MinHeight = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = grid
            };
            window.ShowDialog();
        }

        /// <summary>导出当前 YOLO 结果，记录来源、模型、参数和图像坐标，避免混入轮廓统计。</summary>
        private async void ExportYolo_Click(object sender, RoutedEventArgs e)
        {
            if (_lastYoloReport is null)
            {
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = "导出 YOLO 结果",
                Filter = "JSON 结果|*.json",
                FileName = "yolo-results.json"
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            var json = JsonSerializer.Serialize(new
            {
                Source = _sourceName,
                Model = _lastYoloSettings!.ModelPath,
                _lastYoloSettings.InputSize,
                _lastYoloSettings.Confidence,
                _lastYoloSettings.Iou,
                Result = _lastYoloReport
            }, new JsonSerializerOptions { WriteIndented = true });
            await BusyAsync("正在导出 YOLO 结果……", async () =>
            {
                await File.WriteAllTextAsync(dialog.FileName, json);
                StatusText.Text = $"YOLO 结果已导出：{dialog.FileName}";
            }, finishBeforeExit: true);
        }
    }
}
