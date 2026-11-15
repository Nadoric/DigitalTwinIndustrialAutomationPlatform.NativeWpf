using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using DigitalTwinIndustrialAutomationPlatform.Recognition;
using DigitalTwinIndustrialAutomationPlatform.Services;
using Microsoft.Win32;

namespace DigitalTwinIndustrialAutomationPlatform.Views
{
    public partial class RunHistoryWindow : Window
    {
        private CancellationTokenSource? _query;
        private HistoryResult? _result;
        private int _page;
        private const int PageSize = 200;
        private readonly ShutdownCoordinator? _writes;

        public RunHistoryWindow(ShutdownCoordinator? writes = null)
        {
            _writes = writes;
            InitializeComponent();
            var settings = HistorySettings.Load();
            SaveImagesCheck.IsChecked = settings.SaveImages;
            RetentionBox.Text = settings.RetentionDays.ToString();
            LimitBox.Text = settings.ImageLimitMb.ToString();
            FromDate.SelectedDate = DateTime.Today.AddDays(-7);
            UntilDate.SelectedDate = DateTime.Today;
            Loaded += async (_, _) => await QueryAsync();
            Closed += (_, _) => _query?.Cancel();
        }

        /// <summary>后台读取一致的查询快照，新查询或关闭窗口会取消旧任务。</summary>
        private async Task QueryAsync()
        {
            _query?.Cancel();
            using var session = new CancellationTokenSource();
            _query = session;
            try
            {
                var query = new HistoryQuery(
                    FromDate.SelectedDate is DateTime from ? new DateTimeOffset(from) : null,
                    UntilDate.SelectedDate is DateTime until ? new DateTimeOffset(until.AddDays(1)) : null,
                    ProductFilter.Text.Trim(), EndpointFilter.Text.Trim(),
                    OutcomeFilter.SelectedIndex == 0 ? null : (ItemOutcome)(OutcomeFilter.SelectedIndex - 1));
                NoticeText.Text = "正在查询…";
                var result = await Task.Run(() => RunHistory.Query(RunHistory.DefaultDirectory, query, session.Token));
                session.Token.ThrowIfCancellationRequested();
                DisplayResult(result);
                NoticeText.Text = result.Warnings.Length == 0
                    ? $"查询完成，共 {result.Items.Length} 条。耗时包含机器人反馈等待；旧记录未保存的字段显示为未知。"
                    : $"查询完成，发现 {result.Warnings.Length} 项读取警告："
                        + string.Join("；", result.Warnings.Take(3));
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                NoticeText.Text = "查询失败：" + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_query, session))
                {
                    _query = null;
                }
            }
        }

        internal void DisplayResult(HistoryResult result)
        {
            _result = result;
            _page = 0;
            ShowPage();
            var summary = result.Summary;
            SummaryText.Text = $"到料 {summary.Items} 件 · 稳定识别 {summary.Recognized} 件"
                + $"（{summary.RecognitionPercent:F1}%） · 发送 {summary.Sent} 件 · 确认完成 {summary.Completed} 件"
                + $"（沙盘 {summary.SimulationCompleted} / TCP {summary.Completed - summary.SimulationCompleted}）"
                + $" · 异常 {summary.Failed} 件（超时 {summary.TimedOut}） · 待确认/未知 {summary.Unknown} 件"
                + $" · 平均处理 {summary.AverageElapsedMs:F1} ms · 旧版采样 {summary.LegacySamples} 次";
        }

        private void ShowPage()
        {
            if (_result is null)
            {
                return;
            }

            int pages = Math.Max(1, (_result.Items.Length + PageSize - 1) / PageSize);
            _page = Math.Clamp(_page, 0, pages - 1);
            HistoryGrid.ItemsSource = _result.Items.Skip(_page * PageSize).Take(PageSize).ToArray();
            PageText.Text = $"第 {_page + 1} / {pages} 页（每页 {PageSize} 条）";
        }

        private async void Query_Click(object sender, RoutedEventArgs e)
        {
            await QueryAsync();
        }

        private void Previous_Click(object sender, RoutedEventArgs e)
        {
            _page--;
            ShowPage();
        }

        private void Next_Click(object sender, RoutedEventArgs e)
        {
            _page++;
            ShowPage();
        }

        /// <summary>按需解码缩略预览并释放文件句柄，允许后台清理过期证据。</summary>
        private static BitmapImage? LoadPreview(string? path)
        {
            if (path is null)
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 1000;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }

        private void Selection_Changed(object sender, SelectionChangedEventArgs e)
        {
            OriginalPreview.Source = null;
            AnnotatedPreview.Source = null;
            DetailsText.Text = "";
            ImageNoteText.Text = "选择一条记录查看原图和标注图。";
            if (HistoryGrid.SelectedItem is not HistoryItem item)
            {
                return;
            }

            try
            {
                string? original = RunHistory.ImagePath(item, item.OriginalImage);
                string? annotated = RunHistory.ImagePath(item, item.AnnotatedImage);
                OriginalPreview.Source = LoadPreview(original);
                AnnotatedPreview.Source = LoadPreview(annotated);
                ImageNoteText.Text = item.ImageNote
                    + (original is null || annotated is null ? " · 图片未保存、已过期或不可用" : "");
                DetailsText.Text = JsonSerializer.Serialize(item, new JsonSerializerOptions { WriteIndented = true })
                    + "\n\n参数快照：\n" + RunHistory.ReadContext(item);
            }
            catch (Exception ex)
            {
                ImageNoteText.Text = "证据读取失败：" + ex.Message;
            }
        }

        private async void ExportCsv_Click(object sender, RoutedEventArgs e)
        {
            var snapshot = _result;
            if (snapshot is null)
            {
                return;
            }

            var dialog = new SaveFileDialog { Filter = "CSV 文件|*.csv", FileName = "运行追溯.csv" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                await PersistAsync(() => RunHistory.ExportCsv(dialog.FileName, snapshot.Items));
                NoticeText.Text = $"已导出全部查询结果 {snapshot.Items.Length} 条。";
            }
            catch (Exception ex)
            {
                NoticeText.Text = "导出失败：" + ex.Message;
            }
        }

        private async void ExportEvidence_Click(object sender, RoutedEventArgs e)
        {
            if (HistoryGrid.SelectedItem is not HistoryItem item)
            {
                return;
            }

            var dialog = new SaveFileDialog { Filter = "证据压缩包|*.zip", FileName = "产品证据.zip" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                await PersistAsync(() => ExportEvidence(dialog.FileName, item));
                NoticeText.Text = "证据已导出，缺失或过期图片会在包内说明。";
            }
            catch (Exception ex)
            {
                NoticeText.Text = "导出失败：" + ex.Message;
            }
        }

        internal static void ExportEvidence(string path, HistoryItem item)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
                {
                    void WriteText(string name, string text)
                    {
                        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                        writer.Write(text);
                    }

                    WriteText("item.json", JsonSerializer.Serialize(item, new JsonSerializerOptions { WriteIndented = true }));
                    WriteText("context.json", RunHistory.ReadContext(item));
                    var missing = new List<string>();
                    foreach (var image in new[] { (item.OriginalImage, "original.png"), (item.AnnotatedImage, "annotated.png") })
                    {
                        string? source = RunHistory.ImagePath(item, image.Item1);
                        if (source is null)
                        {
                            missing.Add(image.Item2);
                        }
                        else
                        {
                            zip.CreateEntryFromFile(source, image.Item2);
                        }
                    }

                    WriteText("说明.txt", item.ImageNote + "\n缺失图片：" + string.Join("、", missing));
                }

                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }

        private Task PersistAsync(Action action)
        {
            return _writes is null ? Task.Run(action) : _writes.RunWriteAsync(() => Task.Run(action));
        }

        private void SaveSettings_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                new HistorySettings
                {
                    SaveImages = SaveImagesCheck.IsChecked == true,
                    RetentionDays = int.Parse(RetentionBox.Text), ImageLimitMb = int.Parse(LimitBox.Text)
                }.Save();
                NoticeText.Text = "图片保留设置已保存，从下一次自动识别生效。";
            }
            catch (Exception ex)
            {
                NoticeText.Text = "设置保存失败：" + ex.Message;
            }
        }
    }
}
