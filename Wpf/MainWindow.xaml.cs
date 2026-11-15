using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Cameras;
using DigitalTwinIndustrialAutomationPlatform.Recognition;
using DigitalTwinIndustrialAutomationPlatform.Services;
using DigitalTwinIndustrialAutomationPlatform.Views;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow : System.Windows.Window
    {
        private const string ImageFilter =
            "图像文件|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|所有文件|*.*";
        private static readonly HashSet<string> ImageExtensions = new(
            StringComparer.OrdinalIgnoreCase
        ) { ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff" };
        private readonly ObservableCollection<ImageFileItem> _files = new();
        private readonly List<DetectionRecord> _records = new();
        private readonly ICollectionView _fileView;
        private readonly DispatcherTimer _thresholdTimer =
            new() { Interval = TimeSpan.FromMilliseconds(280) };
        private ProcessingSettings _settings = ProcessingSettings.Load();
        private NativeImage? _source;
        private NativeImage? _template;
        private ProcessingResult? _processed;
        private string _sourceName = string.Empty;
        private string _templatePath = string.Empty;
        private string _search = string.Empty;
        private ImageOperation _operation = ImageOperation.Original;
        private CancellationTokenSource? _cameraCts;
        private Task? _cameraTask;
        private bool _cameraHasFrame;
        private bool _busy;
        private Task? _busyAction;
        private readonly ShutdownCoordinator _exitCoordinator = new();
        private bool _workersStopped = true;
        private bool _initialized;
        private volatile bool _closed;

        /// <summary>
        /// 初始化主窗口、命令、页面导航与识别模块。
        /// </summary>
        /// <remarks>
        /// 加载独立应用设置，绑定文件视图和阈值预览计时器，再根据当前状态刷新控件可用性。
        /// </remarks>
        public MainWindow()
        {
            InitializeComponent();
            _fileView = CollectionViewSource.GetDefaultView(_files);
            _fileView.Filter = item =>
                item is ImageFileItem file
                && (string.IsNullOrEmpty(_search)
                    || file.FullPath.Contains(_search, StringComparison.OrdinalIgnoreCase));
            FilesGrid.ItemsSource = _fileView;
            ThresholdSlider.Value = _settings.Threshold;
            ThresholdBox.Text = _settings.Threshold.ToString();
            InvertCheck.IsChecked = _settings.Invert;
            _thresholdTimer.Tick += ThresholdTimer_Tick;
            _initialized = true;
            InitializeCommands();
            InitializeNavigation();
            InitializeRecognition();
            UpdateControls();
        }

        /// <summary>
        /// 检查当前操作所需的模块、任务和图像条件。
        /// </summary>
        /// <remarks>
        /// 根据操作需要决定是否要求已有图像或允许预览继续，拒绝时更新状态提示而不启动新工作。
        /// </remarks>
        /// <param name="needsImage">当前操作是否要求已有输入图像。</param>
        /// <param name="allowCamera">是否允许在实时相机预览尚未结束时继续操作。</param>
        /// <returns>满足当前函数描述的状态或条件时返回真，否则返回假。</returns>
        private bool Ready(bool needsImage = true, bool allowCamera = false)
        {
            if (_closed || _closing || _busy || _navigating || _automaticTask is not null
                || !IsRecognitionModule)
            {
                return false;
            }

            if (!allowCamera && _cameraTask is not null)
            {
                StatusText.Text = "请先点击“采样”或“停止”，再处理当前帧。";
                return false;
            }

            if (needsImage && _source is null)
            {
                StatusText.Text = "请先打开图片，或开始摄像头采集。";
                return false;
            }

            return true;
        }

        /// <summary>
        /// 以统一忙碌状态执行异步界面操作。
        /// </summary>
        /// <remarks>
        /// 负责暂停预览计时、禁用冲突入口、显示错误和恢复状态；重要写入还会登记到退出协调器。
        /// </remarks>
        /// <param name="status">操作执行期间在状态栏显示的中文提示。</param>
        /// <param name="action">需要执行或验证的操作回调。</param>
        /// <param name="finishBeforeExit">是否将操作登记为退出前必须完成的持久化工作。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task
        BusyAsync(string status, Func<Task> action, bool finishBeforeExit = false)
        {
            if (_busy || _closed || _closing)
            {
                return;
            }

            _busy = true;
            _thresholdTimer.Stop();
            UpdateControls();
            StatusText.Text = status;
            try
            {
                _busyAction = finishBeforeExit ? _exitCoordinator.RunWriteAsync(action) : action();
                await _busyAction;
            }
            catch (Exception ex)
            {
                if (!_closed && !_closing)
                {
                    ShowError(ex);
                }
            }
            finally
            {
                _busyAction = null;
                _busy = false;
                if (!_closed)
                {
                    UpdateControls();
                }
            }
        }

        /// <summary>
        /// 根据窗口与任务状态统一刷新控件和活动提示。
        /// </summary>
        /// <remarks>
        /// 同时更新文件摘要、识别与相机区域，并通知命令系统重新计算启用条件。
        /// </remarks>
        private void UpdateControls()
        {
            ActionToolbar.IsEnabled = !_busy && !_navigating && !_closing;
            NavigationPanel.IsEnabled = HomePage.IsEnabled = SettingsPage.IsEnabled =
                !_busy && !_navigating && !_closing;
            FilesGrid.IsEnabled =
                !_busy && !_closing && _cameraTask is null && _automaticTask is null;
            ThresholdSlider.IsEnabled = ThresholdBox.IsEnabled = InvertCheck.IsEnabled =
                !_busy && !_closing && _automaticTask is null;
            StartButton.IsEnabled =
                !_busy && !_closing && _cameraTask is null && _automaticTask is null;
            StopButton.IsEnabled =
                !_busy && !_closing && _cameraTask is not null && _automaticTask is null;
            BusyIndicator.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
            ActivityText.Text = _automaticTask is not null ? "自动识别中"
                                : _navigating              ? "正在切换"
                                : _busy                    ? "处理中"
                                : _cameraTask is not null  ? "摄像头预览"
                                : IsRecognitionModule      ? (_source is null ? "待命" : "图像就绪")
                                : _page == AppPage.Home    ? "平台首页"
                                : _page == AppPage.Settings ? "平台设置"
                                : _page == AppPage.About    ? "关于平台"
                                                            : "模块就绪";
            FilesSummary.Text = string.IsNullOrEmpty(_search)
                                    ? $"{_files.Count} 个文件"
                                    : $"{_fileView.Cast<object>().Count()} / {_files.Count} 个文件";
            UpdateRecognitionControls();
            UpdateCameraStatus();
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>
        /// 把异常转换为用户可读的操作提示。
        /// </summary>
        /// <remarks>
        /// 读取最内层原因，对动态库或位数问题补充检查建议，再同步状态栏和提示窗口。
        /// </remarks>
        /// <param name="error">本次操作捕获到的异常对象。</param>
        private void ShowError(Exception error)
        {
            var cause = error.GetBaseException();
            var text = cause.Message;
            if (cause is DllNotFoundException or BadImageFormatException)
            {
                text = "视觉算法库加载失败。请以 Windows x64 运行，并重新生成项目以复制 C++ 算法 "
                       + "DLL 和 OpenCV 5.0.0 运行库。\n" + text;
            }

            StatusText.Text = "操作失败 · " + text;
            MessageBox.Show(this, text, "操作提示", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        /// <summary>
        /// 选择一张或多张本地图像并导入文件列表。
        /// </summary>
        /// <remarks>
        /// 在状态允许时显示文件选择窗口，确认后统一异步读取与加载第一张图片。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Open_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            var dialog = new OpenFileDialog {
                Title = "打开产品图片（可多选）", Filter = ImageFilter, Multiselect = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                await ImportFilesAsync(dialog.FileNames);
            }
        }

        /// <summary>
        /// 导入所选文件夹当前层的受支持图像。
        /// </summary>
        /// <remarks>
        /// 后台枚举并排序图像路径，不递归访问子目录，再交由公共导入逻辑去重与加载。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Folder_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            var dialog = new OpenFolderDialog { Title = "选择图片文件夹（导入本层图片）" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            await BusyAsync("正在读取文件夹……", async () =>
            {
                var paths = await Task.Run(() => Directory.EnumerateFiles(dialog.FolderName).Where(path => ImageExtensions.Contains(Path.GetExtension(path))).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray());
                await ImportCoreAsync(paths);
            });
        }

        /// <summary>
        /// 为一组图像路径启动统一的异步导入操作。
        /// </summary>
        /// <remarks>
        /// 通过忙碌封装避免导入期间并发修改文件选择或启动图像处理。
        /// </remarks>
        /// <param name="paths">本次导入的图像文件路径集合。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private Task ImportFilesAsync(string[] paths)
        {
            return BusyAsync("正在读取文件……", () => ImportCoreAsync(paths));
        }

        /// <summary>
        /// 读取图像文件元数据并合并到界面列表。
        /// </summary>
        /// <remarks>
        /// 按完整路径去重，清除搜索条件后选中并加载本次导入的第一幅图像。
        /// </remarks>
        /// <param name="paths">本次导入的图像文件路径集合。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task ImportCoreAsync(string[] paths)
        {
            var items = await Task.Run(() => paths.Select(ImageFileItem.FromPath).ToArray());
            if (_closed || _closing)
            {
                return;
            }

            if (items.Length == 0)
            {
                StatusText.Text = "未找到受支持的图片。";
                return;
            }

            var existing = new HashSet<string>(
                _files.Select(file => file.FullPath), StringComparer.OrdinalIgnoreCase
            );
            foreach (var item in items)
            {
                if (existing.Add(item.FullPath))
                {
                    _files.Add(item);
                }
            }

            SearchBox.Text = string.Empty;
            _search = string.Empty;
            _fileView.Refresh();
            FilesGrid.SelectedItem = _files.First(
                file => string.Equals(
                    file.FullPath, items[0].FullPath, StringComparison.OrdinalIgnoreCase
                )
            );
            await LoadCoreAsync(items[0].FullPath);
        }

        /// <summary>
        /// 异步解码指定文件并将其设置为当前原始图像。
        /// </summary>
        /// <remarks>
        /// 解码发生在后台；窗口开始关闭后不再替换界面图像，临时原生图像始终及时释放。
        /// </remarks>
        /// <param name="path">要访问的完整文件路径。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task LoadCoreAsync(string path)
        {
            using var loaded = await Task.Run(() => OpenCvImageService.LoadColor(path));
            if (_closed || _closing)
            {
                return;
            }

            SetSource(loaded, path);
            StatusText.Text =
                $"已加载 · {Path.GetFileName(path)} · {loaded.Width} × {loaded.Height} · 共 {_files.Count} 个文件";
        }

        /// <summary>
        /// 替换当前原图、预览和来源名称。
        /// </summary>
        /// <remarks>
        /// 先生成可显示位图并克隆输入，再释放旧图及旧处理结果，同时使建档测量失效。
        /// </remarks>
        /// <param name="image">待读取、显示或处理的原生图像。</param>
        /// <param name="name">显示在工作区中的来源路径或采集说明。</param>
        private void SetSource(NativeImage image, string name)
        {
            var bitmap = image.ToBitmapSource();
            bitmap.Freeze();
            var next = image.Clone();
            InvalidateTrainingSample();
            _source?.Dispose();
            _source = next;
            _processed?.Dispose();
            _processed = null;
            _operation = ImageOperation.Original;
            _sourceName = name;
            PreviewImage.Source = bitmap;
            EmptyHint.Visibility = Visibility.Collapsed;
            PathText.Text = name;
            UpdateControls();
        }

        /// <summary>
        /// 在文件列表选择变化后加载对应图像。
        /// </summary>
        /// <remarks>
        /// 初始化、忙碌和采集期间不触发加载，避免选择事件与现有任务交叉执行。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">列表选择变更事件参数。</param>
        private async void FilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized || !Ready(false) || FilesGrid.SelectedItem is not ImageFileItem item)
            {
                return;
            }

            await BusyAsync("正在打开图片……", () => LoadCoreAsync(item.FullPath));
        }

        /// <summary>
        /// 为文件列表行显示从一开始的序号。
        /// </summary>
        /// <remarks>
        /// 序号依据当前行位置生成，用于展示而不作为图像或产品的稳定标识。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">当前正在创建或显示的数据表格行。</param>
        private void FilesGrid_LoadingRow(object sender, DataGridRowEventArgs e)
        {
            e.Row.Header = (e.Row.GetIndex() + 1).ToString();
        }

        /// <summary>
        /// 按用户输入刷新文件视图过滤条件。
        /// </summary>
        /// <remarks>
        /// 使用完整路径进行不区分大小写匹配，并更新搜索结果数量和控件状态。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Search_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || !_initialized)
            {
                return;
            }

            _search = SearchBox.Text.Trim();
            _fileView.Refresh();
            StatusText.Text =
                $"搜索结果：{_fileView.Cast<object>().Count()} / {_files.Count} 个文件";
            UpdateControls();
        }

        /// <summary>
        /// 在搜索框按回车时触发文件搜索。
        /// </summary>
        /// <remarks>
        /// 标记键盘事件已处理，避免同一次回车继续触发其他默认命令。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">键盘事件参数，可读取按键并设置已处理标志。</param>
        private void SearchBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                Search_Click(sender, e);
            }
        }

        /// <summary>
        /// 异步处理当前静止图像并更新结果与检测记录。
        /// </summary>
        /// <remarks>
        /// 克隆原图和模板、冻结配方副本后调用原生算法；只有指定操作才将结果计入会话统计。
        /// </remarks>
        /// <param name="operation">要执行的图像处理操作编号或枚举值。</param>
        /// <param name="recordDetection">是否将本次检测结果计入会话统计。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task ProcessAsync(ImageOperation operation, bool recordDetection = true)
        {
            if (!Ready())
            {
                return;
            }

            CommitThreshold();
            await BusyAsync("正在处理图像……", async () =>
            {
                using var snapshot = _source!.Clone();
                using var template = _template?.Clone();
                var settings = _settings.Copy();
                var sourceName = _sourceName;
                var watch = Stopwatch.StartNew();
                ProcessingResult? result = await Task.Run(() => ImageProcessor.Apply(snapshot, operation, settings, template));
                try
                {
                    if (_closed || _closing)
                    {
                        return;
                    }

                    var bitmap = result.Image.ToBitmapSource();
                    bitmap.Freeze();
                    InvalidateTrainingSample();
                    _processed?.Dispose();
                    _processed = result;
                    result = null;
                    _operation = operation;
                    PreviewImage.Source = bitmap;
                    watch.Stop();
                    StatusText.Text = $"{_processed.Description} · {watch.Elapsed.TotalMilliseconds:F0} ms";
                    if (recordDetection && operation == ImageOperation.Detect)
                    {
                        _records.Add(new(DateTime.Now, sourceName, settings.Threshold, settings.Invert, _processed.Count, _processed.TotalArea, watch.Elapsed.TotalMilliseconds));
                    }
                }
                finally
                {
                    result?.Dispose();
                }
            });
        }

        /// <summary>
        /// 请求显示当前图像的灰度结果。
        /// </summary>
        /// <remarks>
        /// 复用统一处理入口，使灰度显示采用与测量流程一致的原生转换算法。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Grayscale_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Grayscale);
        }

        /// <summary>
        /// 请求按当前配方执行图像滤波。
        /// </summary>
        /// <remarks>
        /// 通过统一处理入口完成忙碌管理、原图快照和结果替换。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Filter_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Filter);
        }

        /// <summary>
        /// 请求按当前配方生成边缘或分割结果。
        /// </summary>
        /// <remarks>
        /// 滤波和掩膜生成由原生库完成，界面层只负责提交操作类型与展示结果。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Edges_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Edges);
        }

        /// <summary>
        /// 请求提取并标注符合面积条件的外轮廓。
        /// </summary>
        /// <remarks>
        /// 复用当前处理参数和统一异步入口，不在界面线程执行像素计算。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Contours_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Contours);
        }

        /// <summary>
        /// 请求执行目标检测并登记检测结果。
        /// </summary>
        /// <remarks>
        /// 检测完成后更新目标数量、面积和耗时记录，可用于后续会话统计与导出。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Detect_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Detect);
        }

        /// <summary>
        /// 请求执行当前选定的形态学处理。
        /// </summary>
        /// <remarks>
        /// 原生库依据分割参数和结构元素生成结果，界面统一管理输出图像生命周期。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Morphology_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Morphology);
        }

        /// <summary>
        /// 恢复当前原始图像的显示。
        /// </summary>
        /// <remarks>
        /// 通过统一处理入口生成原图副本，不复用已经被替换或释放的处理结果。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Reset_Click(object sender, RoutedEventArgs e)
        {
            await ProcessAsync(ImageOperation.Original);
        }

        /// <summary>
        /// 在阈值滑块变化时同步输入框并安排延迟预览。
        /// </summary>
        /// <remarks>
        /// 忽略初始化或不允许更新的状态，连续拖动只在计时到期后执行一次处理。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">数值变化事件参数，包含变化前后的值。</param>
        private void ThresholdSlider_ValueChanged(
            object sender, RoutedPropertyChangedEventArgs<double> e
        )
        {
            if (!_initialized)
            {
                return;
            }

            if (_settings.Segmentation == SegmentationKind.Range
                && ThresholdSlider.Value > _settings.ThresholdUpper)
            {
                ThresholdSlider.Value = _settings.ThresholdUpper;
                return;
            }

            _settings.Threshold = (int)Math.Round(ThresholdSlider.Value);
            if (_trainingRecipe is not null
                && Recognition.ProductPipeline.RecipeKey(_trainingRecipe)
                       != Recognition.ProductPipeline.RecipeKey(_settings))
            {
                InvalidateTrainingSample();
            }

            ThresholdBox.Text = _settings.Threshold.ToString();
            ScheduleThresholdRefresh();
        }

        /// <summary>
        /// 将阈值滑块向上调整一个单位。
        /// </summary>
        /// <remarks>
        /// 滑块自身的范围限制有效阈值，后续同步与预览由值变化事件统一处理。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void ThresholdUp_Click(object sender, RoutedEventArgs e)
        {
            ThresholdSlider.Value = Math.Min(255, Math.Round(ThresholdSlider.Value) + 1);
        }

        /// <summary>
        /// 将阈值滑块向下调整一个单位。
        /// </summary>
        /// <remarks>
        /// 通过滑块修改触发一致的输入框同步和延迟预览流程。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void ThresholdDown_Click(object sender, RoutedEventArgs e)
        {
            ThresholdSlider.Value = Math.Max(0, Math.Round(ThresholdSlider.Value) - 1);
        }

        /// <summary>
        /// 在阈值输入框失去焦点时提交数值。
        /// </summary>
        /// <remarks>
        /// 把文本转换和范围修正交由统一提交入口，避免文本与滑块值长期不一致。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void ThresholdBox_LostFocus(object sender, RoutedEventArgs e)
        {
            CommitThreshold();
        }

        /// <summary>
        /// 在阈值输入框按回车时提交数值。
        /// </summary>
        /// <remarks>
        /// 只处理确认键并阻止事件继续传播，其他输入仍按普通文本编辑处理。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">键盘事件参数，可读取按键并设置已处理标志。</param>
        private void ThresholdBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                CommitThreshold();
            }
        }

        /// <summary>
        /// 将阈值文本规范化并同步到滑块和配方。
        /// </summary>
        /// <remarks>
        /// 对解析结果进行合法范围处理，使后续预览和检测读取同一个阈值。
        /// </remarks>
        private void CommitThreshold()
        {
            if (int.TryParse(ThresholdBox.Text, out var value))
            {
                ThresholdSlider.Value = Math.Clamp(value, 0, 255);
            }

            ThresholdBox.Text = ((int)Math.Round(ThresholdSlider.Value)).ToString();
        }

        /// <summary>
        /// 在前景反选变化时更新配方并安排预览。
        /// </summary>
        /// <remarks>
        /// 状态变化只修改布尔参数，真正处理由延迟预览入口统一调度。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void InvertChanged(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
            {
                return;
            }

            _settings.Invert = InvertCheck.IsChecked == true;
            if (_trainingRecipe is not null
                && Recognition.ProductPipeline.RecipeKey(_trainingRecipe)
                       != Recognition.ProductPipeline.RecipeKey(_settings))
            {
                InvalidateTrainingSample();
            }

            ScheduleThresholdRefresh();
        }

        /// <summary>
        /// 为当前图像处理安排一次防抖预览。
        /// </summary>
        /// <remarks>
        /// 先停止旧计时再按条件重新启动，避免快速调整参数产生多次并发算法调用。
        /// </remarks>
        private void ScheduleThresholdRefresh()
        {
            _thresholdTimer.Stop();
            if (IsRecognitionModule && !_navigating && !_closing && !_busy && _automaticTask is null
                && _source is not null && _cameraTask is null
                && _operation is ImageOperation.Detect or ImageOperation.Contours or
                       ImageOperation.Morphology)
            {
                _thresholdTimer.Start();
            }
        }

        /// <summary>
        /// 在防抖计时到期后刷新当前操作预览。
        /// </summary>
        /// <remarks>
        /// 先停止计时器，再调用处理入口且不重复记录检测次数。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ThresholdTimer_Tick(object? sender, EventArgs e)
        {
            _thresholdTimer.Stop();
            await ProcessAsync(_operation, false); // 阈值预览不重复计入检测记录。
        }

        /// <summary>
        /// 检查模板条件并启动模板匹配。
        /// </summary>
        /// <remarks>
        /// 没有模板时先引导选择，后续匹配沿用统一的图像快照和异步处理流程。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Match_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready())
            {
                return;
            }

            if (_template is null)
            {
                await SelectTemplateAsync();
            }

            if (_template is not null)
            {
                await ProcessAsync(ImageOperation.Match);
            }
        }

        /// <summary>
        /// 响应选择模板操作并异步加载模板图像。
        /// </summary>
        /// <remarks>
        /// 模板解码成功后才替换旧模板，取消选择时保留当前模板状态。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void TemplateFile_Click(object sender, RoutedEventArgs e)
        {
            if (Ready(false))
            {
                await SelectTemplateAsync();
            }
        }

        /// <summary>
        /// 从本地文件选择并加载模板图像。
        /// </summary>
        /// <remarks>
        /// 后台解码后接管独立图像副本，释放旧模板并更新模板路径提示。
        /// </remarks>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task SelectTemplateAsync()
        {
            var dialog = new OpenFileDialog {
                Title = "选择特征模板（尺寸不能大于检测图像）", Filter = ImageFilter
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            await BusyAsync("正在加载模板……", async () =>
            {
                using var loaded = await Task.Run(() => OpenCvImageService.LoadColor(dialog.FileName));
                if (_closed || _closing)
                {
                    return;
                }

                var next = loaded.Clone();
                _template?.Dispose();
                _template = next;
                _templatePath = dialog.FileName;
                StatusText.Text = $"已设置模板 · {Path.GetFileName(dialog.FileName)} · {loaded.Width} × {loaded.Height}";
            });
        }

        /// <summary>
        /// 生成当前显示图像的直方图并显示统计窗口。
        /// </summary>
        /// <remarks>
        /// 对当前结果或原图建立快照，在后台计算直方图，窗口使用冻结位图显示结果。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Histogram_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready())
            {
                return;
            }

            await BusyAsync("正在计算直方图……", async () =>
            {
                using var snapshot = (_processed?.Image ?? _source!).Clone();
                using var histogram = await Task.Run(() => ImageProcessor.Histogram(snapshot));
                if (_closed || _closing)
                {
                    return;
                }

                var bitmap = histogram.Image.ToBitmapSource();
                bitmap.Freeze();
                var content = new DockPanel
                {
                    Margin = new Thickness(15)
                };
                var label = new TextBlock
                {
                    Text = histogram.Description,
                    Margin = new Thickness(0, 10, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                };
                DockPanel.SetDock(label, Dock.Bottom);
                content.Children.Add(label);
                content.Children.Add(new Image { Source = bitmap, Stretch = Stretch.Uniform });
                new System.Windows.Window
                {
                    Owner = this,
                    Title = "灰度直方图 · 当前显示图像",
                    Width = 860,
                    Height = 520,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Content = content
                }.ShowDialog();
                StatusText.Text = histogram.Description;
            });
        }

        /// <summary>
        /// 把当前显示图像编码并保存到用户选择的路径。
        /// </summary>
        /// <remarks>
        /// 检查扩展名后调用原生编码，文件写入纳入退出协调，防止保存尚未完成时直接退出。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready())
            {
                return;
            }

            var dialog = new SaveFileDialog {
                Title = "保存当前显示图像",
                Filter = "PNG 图像|*.png|JPEG 图像|*.jpg|BMP 图像|*.bmp|TIFF 图像|*.tif",
                FileName = "result_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"),
                DefaultExt = ".png",
                AddExtension = true
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            await BusyAsync("正在保存……", async () =>
            {
                using var snapshot = (_processed?.Image ?? _source!).Clone();
                await Task.Run(() =>
                {
                    var extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
                    if (!ImageExtensions.Contains(extension))
                    {
                        throw new ArgumentException("不支持该图像扩展名，请选择 PNG、JPG、BMP 或 TIFF。");
                    }

                    File.WriteAllBytes(dialog.FileName, snapshot.Encode(extension));
                });
                if (!_closed)
                {
                    StatusText.Text = "保存成功 · " + dialog.FileName;
                }
            }, finishBeforeExit: true);
        }

        /// <summary>
        /// 导航到平台设置页面。
        /// </summary>
        /// <remarks>
        /// 复用异步页面切换入口，确保离开识别页面前完成相关任务停止。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Settings_Click(object sender, RoutedEventArgs e)
        {
            await NavigateAsync(AppPage.Settings);
        }

        /// <summary>
        /// 显示当前图像和来源的属性说明。
        /// </summary>
        /// <remarks>
        /// 读取宽高、通道、像素类型以及当前阈值和模板信息，不启动新的算法任务。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Properties_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(true, true))
            {
                return;
            }

            var image = _processed?.Image ?? _source!;
            MessageBox.Show(
                this,
                $"来源：{_sourceName}\n原图：{_source!.Width} × {_source.Height}\n"
                    + $"当前图：{image.Width} × {image.Height}\n通道：{image.Channels()}\n像素类型：{image.Type()}\n"
                    + $"阈值：{_settings.Threshold} / {(_settings.Invert ? "暗色前景" : "亮色前景")}\n"
                    + $"模板：{(string.IsNullOrEmpty(_templatePath) ? "未设置" : _templatePath)}",
                "图像属性",
                MessageBoxButton.OK,
                MessageBoxImage.Information
            );
        }

        /// <summary>
        /// 显示本次会话的检测数量与耗时统计。
        /// </summary>
        /// <remarks>
        /// 统计来自已登记的检测记录，并说明重复检测、阈值预览和导出的计数规则。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Statistics_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }

            var total = _records.Sum(record => record.Count);
            var empty = _records.Count(record => record.Count == 0);
            var average =
                _records.Count == 0 ? 0 : _records.Average(record => record.ElapsedMilliseconds);
            var last = _records.LastOrDefault();
            MessageBox.Show(
                this,
                $"导入文件：{_files.Count}\n本次会话检测次数：{_records.Count}\n累计目标数：{total}\n"
                    + $"无目标次数：{empty}\n平均耗时：{average:F1} ms\n"
                    + $"最近一次：{(last is null ? "暂无检测记录" : $"{last.Time:HH:mm:ss}，{last.Count} 个目标，面积 {last.TotalArea:F0} px²")}\n\n"
                    + "每次点击“运行检测”会新增一条记录；重复检测同一张图也会累加。阈值自动预览不计"
                    + "数。可从“文件”导出 CSV。",
                "信息统计",
                MessageBoxButton.OK,
                MessageBoxImage.Information
            );
        }

        /// <summary>
        /// 将当前会话检测记录导出为表格可读文件。
        /// </summary>
        /// <remarks>
        /// 输出固定列并采用统一数值格式，对来源文字执行公式前缀和引号处理，避免被表格应用误解释。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Export_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false, true))
            {
                return;
            }

            if (_records.Count == 0)
            {
                StatusText.Text = "暂无检测记录，请先点击“运行检测”。";
                return;
            }

            var dialog = new SaveFileDialog {
                Title = "导出检测记录",
                Filter = "CSV 文件|*.csv",
                FileName = "检测记录_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv"
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            var records = _records.ToArray();
            await BusyAsync("正在导出记录……", async () =>
            {
                await Task.Run(() =>
                {
                    using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(true));
                    writer.WriteLine("时间,来源,阈值,暗色前景,目标数量,总面积_px2,耗时_ms");
                    foreach (var row in records)
                    {
                        // 防止文件名被表格应用解释为公式。
                        var source = row.Source;
                        if (source.Length > 0 && "=+-@\t\r\n".Contains(source[0]))
                        {
                            source = "'" + source;
                        }

                        source = "\"" + source.Replace("\"", "\"\"") + "\"";
                        writer.WriteLine($"{row.Time:yyyy-MM-dd HH:mm:ss},{source},{row.Threshold},{row.Invert},{row.Count}," + row.TotalArea.ToString("F2", CultureInfo.InvariantCulture) + "," + row.ElapsedMilliseconds.ToString("F2", CultureInfo.InvariantCulture));
                    }
                });
                if (!_closed)
                {
                    StatusText.Text = $"已导出 {records.Length} 条记录 · {dialog.FileName}";
                }
            }, finishBeforeExit: true);
        }

        /// <summary>
        /// 根据已选设备启动实时相机预览。
        /// </summary>
        /// <remarks>
        /// 创建独立取消会话并更新连接提示，已有预览或自动识别任务时不重复启动。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Start_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false) || _cameraTask is not null)
            {
                return;
            }

            if (!await EnsureCameraSelectedAsync() || _closed || _closing)
            {
                return;
            }

            _cameraHasFrame = false;
            _cameraCts = new CancellationTokenSource();
            _cameraTask = CameraLoopAsync(_cameraCts, _settings.Copy());
            StatusText.Text = $"正在连接相机 {_settings.CameraName}……";
            UpdateControls();
        }

        /// <summary>
        /// 在后台顺序取帧并将预览结果交给界面线程。
        /// </summary>
        /// <remarks>
        /// 相机仅由该工作流程持有和释放；每幅图像生成冻结位图和独立副本，关闭或取消后停止更新。
        /// </remarks>
        /// <param name="session">当前采集或自动识别会话使用的取消控制对象。</param>
        /// <param name="selection">本次取帧使用的设备选择与处理参数快照。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task
        CameraLoopAsync(CancellationTokenSource session, Models.ProcessingSettings selection)
        {
            var token = session.Token;
            try
            {
                await Task.Run(async () =>
                {
                    // 摄像头对象仅由此工作线程使用和释放，停止操作不会并发 Dispose。
                    using var source = new ProductCameraSource(selection, 0, 0);
                    while (!token.IsCancellationRequested)
                    {
                        using var frame = source.Capture(token);
                        if (_closed || token.IsCancellationRequested)
                        {
                            break;
                        }

                        var bitmap = frame.ToBitmapSource();
                        bitmap.Freeze();
                        NativeImage? next = frame.Clone();
                        try
                        {
                            await Dispatcher.InvokeAsync(() =>
                            {
                                if (_closed || _closing || token.IsCancellationRequested || _busy)
                                {
                                    return;
                                }

                                var firstFrame = !_cameraHasFrame;
                                _cameraHasFrame = true;
                                InvalidateTrainingSample();
                                _source?.Dispose();
                                _source = next;
                                next = null;
                                _processed?.Dispose();
                                _processed = null;
                                _operation = ImageOperation.Original;
                                _sourceName = $"相机 {selection.CameraName}";
                                PathText.Text = _sourceName;
                                PreviewImage.Source = bitmap;
                                EmptyHint.Visibility = Visibility.Collapsed;
                                StatusText.Text = $"实时预览 · {selection.CameraName} · {_source!.Width} × {_source.Height} · 点击“采样”冻结图像";
                                if (firstFrame)
                                {
                                    UpdateControls();
                                }
                            });
                        }
                        finally
                        {
                            next?.Dispose();
                        }

                        await Task.Delay(80, token);
                    }
                }, token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!_closed && !_closing)
                {
                    ShowError(ex);
                }
            }
            finally
            {
                if (ReferenceEquals(_cameraCts, session))
                {
                    _cameraCts = null;
                    _cameraTask = null;
                    _cameraHasFrame = false;
                }

                session.Dispose();
                if (!_closed)
                {
                    UpdateControls();
                }
            }
        }

        /// <summary>
        /// 取消实时预览并等待相机工作任务退出。
        /// </summary>
        /// <remarks>
        /// 不直接从界面线程释放正在读取的原生设备，以避免驱动与句柄释放发生竞争。
        /// </remarks>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task StopCameraAsync()
        {
            var task = _cameraTask;
            _cameraCts?.Cancel();
            if (task is not null)
            {
                await task;
            }
        }

        /// <summary>
        /// 响应停止预览按钮并冻结当前显示状态。
        /// </summary>
        /// <remarks>
        /// 通过公共停止入口等待取帧结束，再由界面继续对静止图像执行操作。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Stop_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }

            await StopCameraAsync();
            if (!_closed)
            {
                StatusText.Text = "采集已停止，保留最后一帧。";
            }
        }

        /// <summary>
        /// 停止实时预览并保留最近采集的图像作为样本。
        /// </summary>
        /// <remarks>
        /// 只有有效预览帧到达后才允许采样，避免把尚未连接成功的状态当作有效图像。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Sample_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }

            var wasCamera = _cameraTask is not null;
            await StopCameraAsync();
            if (_closed || _closing)
            {
                return;
            }

            if (_source is null)
            {
                StatusText.Text = "尚无图像，请先开始摄像头或打开图片。";
                return;
            }

            if (wasCamera)
            {
                _sourceName += " / 采样 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            }

            PathText.Text = _sourceName;
            StatusText.Text = "采样已就绪，可检测、处理或保存当前图像。";
        }

        /// <summary>
        /// 关闭当前图像并释放相关结果和建档数据。
        /// </summary>
        /// <remarks>
        /// 必要时先停止预览，再清理图像状态与提示，避免旧样本继续参与后续处理。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void CloseImage_Click(object sender, RoutedEventArgs e)
        {
            if (_busy)
            {
                return;
            }

            await StopCameraAsync();
            if (_closed || _closing)
            {
                return;
            }

            _thresholdTimer.Stop();
            InvalidateTrainingSample();
            _source?.Dispose();
            _source = null;
            _processed?.Dispose();
            _processed = null;
            _operation = ImageOperation.Original;
            _sourceName = string.Empty;
            FilesGrid.SelectedItem = null;
            PreviewImage.Source = null;
            EmptyHint.Visibility = Visibility.Visible;
            PathText.Text = string.Empty;
            StatusText.Text = "当前图像已关闭";
            UpdateControls();
        }

        /// <summary>
        /// 清空导入文件列表和当前工作图像。
        /// </summary>
        /// <remarks>
        /// 在允许操作时复用图像关闭流程，并重置搜索与文件摘要。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void ClearFiles_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            _files.Clear();
            SearchBox.Text = string.Empty;
            _search = string.Empty;
            StatusText.Text = "文件列表已清空，当前图像保留。";
            UpdateControls();
        }

        /// <summary>
        /// 将预览图像恢复为适应窗口的显示方式。
        /// </summary>
        /// <remarks>
        /// 只修改显示缩放，不改变原始像素、处理参数或测量结果。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Fit_Click(object sender, RoutedEventArgs e)
        {
            ImageScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ImageScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            PreviewImage.Stretch = Stretch.Uniform;
        }

        /// <summary>
        /// 按图像真实像素尺寸显示当前预览。
        /// </summary>
        /// <remarks>
        /// 调整显示方式以便检查细节，不对原生图像执行重新采样。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void ActualSize_Click(object sender, RoutedEventArgs e)
        {
            ImageScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            ImageScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            PreviewImage.Stretch = Stretch.None;
        }

        /// <summary>
        /// 显示识别与分拣模块的操作和通信说明。
        /// </summary>
        /// <remarks>
        /// 说明产品建档、唯一匹配条件、报文限制及重复采样行为，避免把发送成功误认为设备执行完成。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Help_Click(object sender, RoutedEventArgs e)
        {
            MessageBox.Show(
                this,
                "建档：拍照（或打开图片） → 设置滤波/阈值/最小面积 → 滤波+轮廓测量 → "
                    + "填产品名称和保存目录 → 保存产品类。\n\n" + "每个产品类保存 "
                    + "product.json、original.png、processed.png、binary.png。面积单位 "
                    + "px²，周长单位 px，要求恰好一个有效外轮廓。\n\n"
                    + "运行：加载所有产品类 → 填域名/IP、端口、面积/周长误差及采样频率 → "
                    + "连接机器人 → 开始自动识别。\n\n"
                    + "仅在面积和周长均满足允许误差、且唯一匹配一个产品类时发送 UTF-8 JSON "
                    + "行报文。多个候选、不匹配或无单目标时不发送。\n\n"
                    + "机器人需实现本项目协议：TCP 服务端按换行分包，读取 "
                    + "productType/productId。TCP 写入成功不代表机器人已执行，当前无 ACK "
                    + "和自动重发。\n\n" + "自动识别期间可停止或断开；离开模块/"
                    + "退出会先停止采样。运行记录自动写入本机日志，可在停止后导出。\n\n"
                    + "所有产品类须使用一致的采集分辨率、视距和照明；同一物体停留在画面中会按每个采"
                    + "样周期重复发送。",
                "识别与分拣模块 · 使用说明",
                MessageBoxButton.OK,
                MessageBoxImage.Information
            );
        }

        /// <summary>
        /// 请求关闭主窗口。
        /// </summary>
        /// <remarks>
        /// 统一进入窗口关闭事件，让后台任务取消和重要数据写入按既定顺序完成。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Exit_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        /// <summary>
        /// 将主窗口切换为最小化状态。
        /// </summary>
        /// <remarks>
        /// 该操作只改变窗口显示，不停止正在运行的预览或自动识别任务。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Minimize_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        /// <summary>
        /// 在普通窗口与最大化状态之间切换。
        /// </summary>
        /// <remarks>
        /// 保留窗口原有布局约束，不改变模块状态或后台任务。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void Maximize_Click(object sender, RoutedEventArgs e)
        {
            WindowState =
                WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        /// <summary>
        /// 协调主窗口关闭、任务取消和数据持久化。
        /// </summary>
        /// <remarks>
        /// 首次关闭先取消采样并保存设置，普通工作共享等待期限，重要写入完成后再释放图像并允许真正关闭。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">关闭事件参数，首次关闭会暂时取消以等待任务和重要写入。</param>
        private async void Window_Closing(object? sender, CancelEventArgs e)
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                if (_closing)
                {
                    return;
                }

                _closing = true;
                _thresholdTimer.Stop();
                _robotStatusTimer.Stop();
                _sortingTelemetry?.Dispose();
                _sortingTelemetry = null;
                StatusText.Text = "正在退出 · 停止采样并保存数据……";
                _shutdown.Cancel();
                _automaticCts?.Cancel();
                _cameraCts?.Cancel();
                _robot.Dispose(); // 先关闭 Socket，唤醒正在等待的连接/发送，不再发送新报文。
                UpdateControls();
                var settings = _settings.Copy();
                var saveSettings = _exitCoordinator.RunWriteAsync(() => Task.Run(() =>
                {
                    try
                    {
                        settings.Save();
                    }
                    catch (Exception ex)when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                    }
                }));
                try
                {
                    // 各任务同时收到取消，共用一次 1.5 秒宽限期。落盘操作不受该期限截断。
                    _workersStopped = await _exitCoordinator.FinishAsync(
                        new[] { _automaticTask, _cameraTask, _busyAction, saveSettings },
                        TimeSpan.FromMilliseconds(1500)
                    );
                }
                finally
                {
                    _allowClose = true;
                    Close();
                }

                return;
            }

            _closed = true;
            InvalidateTrainingSample();
            _source?.Dispose();
            _source = null;
            _processed?.Dispose();
            _processed = null;
            _template?.Dispose();
            _template = null;
            // 超时的工作线程仍持有自己的快照与取消令牌，不与其并发释放相机或 CTS。
            if (_workersStopped)
            {
                _shutdown.Dispose();
            }
        }
    }
}
