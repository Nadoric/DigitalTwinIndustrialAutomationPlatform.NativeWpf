using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;
using DigitalTwinIndustrialAutomationPlatform.Services;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        private readonly ObservableCollection<ProductEntry> _products = new();
        private readonly ObservableCollection<RunRow> _runRows = new();
        private IRobotClient _robot = new TwinRobotClient();
        private readonly CancellationTokenSource _shutdown = new();
        private readonly DispatcherTimer _robotStatusTimer =
            new() { Interval = TimeSpan.FromSeconds(1) };
        private AutomationSettings _automation = AutomationSettings.Load();
        private ProductMeasurement? _trainingMeasurement;
        private NativeImage? _trainingOriginal;
        private ProcessingSettings? _trainingRecipe;
        private CancellationTokenSource? _automaticCts;
        private Task? _automaticTask;
        private bool _stoppingAutomatic;
        private bool _closing;
        private bool _allowClose;
        private bool _lastRobotConnected;
        private string? _runLogPath;
        private long _sampleCount;
        private long _matchCount;
        private long _sentCount;
        private Views.RunHistoryWindow? _historyWindow;
        private bool _workflowFault;

        private void ExecutionTarget_Click(object sender, RoutedEventArgs e)
        {
            UpdateControls();
        }

        private void ChooseSequence_Click(object sender, RoutedEventArgs e)
        {
            if (_automaticTask is not null || _busy || _closing)
            {
                return;
            }

            var dialog = new OpenFolderDialog { Title = "选择按文件名排序的图片序列目录" };
            if (dialog.ShowDialog(this) == true)
            {
                SequenceDirectoryBox.Text = dialog.FolderName;
                UseImagesCheck.IsChecked = true;
            }
        }

        private void UpdateTwinExecutionState()
        {
            if (_robot is not TwinRobotClient twin || !_robot.IsConnected)
            {
                TwinExecutionStateText.Text = "沙盘完成反馈仅代表仿真执行，不涉及实体设备。";
                return;
            }

            var state = twin.RemoteState;
            TwinExecutionStateText.Text = state is null ? "沙盘已连接，等待状态心跳…"
                : $"沙盘：{(state.LiveMode ? "跟随平台" : "独立演示")} · {(state.Paused ? "暂停" : "运行")}"
                    + $" · 在途 {state.InFlight} · 仿真完成 {state.Sorted} · 机械臂 {state.RobotProgress:P0}"
                    + $" · 料仓 {string.Join(" / ", state.Bins)} · {state.Alarm}";
        }

        /// <summary>编辑运行引擎与映射，先保存独立副本，成功后才替换主窗口设置。</summary>
        private void AutomaticEngine_Click(object sender, RoutedEventArgs e)
        {
            if (_automaticTask is not null || _busy || _closing || _navigating)
            {
                return;
            }

            var dialog = new Views.YoloAutomationWindow(_automation,
                _products.Select(product => product.Profile).ToArray(), _yoloSettings) { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                var candidate = JsonSerializer.Deserialize<AutomationSettings>(JsonSerializer.Serialize(_automation))!;
                candidate.Engine = dialog.ResultEngine;
                candidate.Yolo = dialog.ResultSettings!;
                candidate.Save(false);
                _automation = candidate;
                UpdateControls();
                StatusText.Text = "自动识别引擎与产品映射已保存。";
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        /// <summary>打开独立追溯窗口；查询使用磁盘快照，不占用相机或机器人。</summary>
        private void OpenHistory_Click(object sender, RoutedEventArgs e)
        {
            if (_closing || _closed)
            {
                return;
            }

            if (_historyWindow is not null)
            {
                _historyWindow.Activate();
                return;
            }

            _historyWindow = new Views.RunHistoryWindow(_exitCoordinator) { Owner = this };
            _historyWindow.Closed += (_, _) => _historyWindow = null;
            _historyWindow.Show();
        }

        /// <summary>
        /// 绑定产品库、运行记录与机器人连接状态控件。
        /// </summary>
        /// <remarks>
        /// 从独立配置恢复连接及采样参数，注册产品索引加载，并启动只观察连接状态的界面计时器。
        /// </remarks>
        private void InitializeRecognition()
        {
            ProductsGrid.ItemsSource = _products;
            RunRecordsGrid.ItemsSource = _runRows;
            RobotHostBox.Text = _automation.Host;
            RobotPortBox.Text = _automation.Port.ToString();
            AreaToleranceBox.Text =
                _automation.AreaTolerancePercent.ToString(CultureInfo.CurrentCulture);
            PerimeterToleranceBox.Text =
                _automation.PerimeterTolerancePercent.ToString(CultureInfo.CurrentCulture);
            SamplingHzBox.Text = _automation.SamplingHz.ToString(CultureInfo.CurrentCulture);
            ProductDirectoryBox.Text = _automation.ProductSaveDirectory;
            RequireFeedbackCheck.IsChecked = _automation.RequireRobotFeedback;
            StableFramesBox.Text = _automation.StableFrames.ToString();
            FeedbackTimeoutBox.Text = _automation.FeedbackTimeoutSeconds.ToString();
            CompletionTimeoutBox.Text = _automation.CompletionTimeoutSeconds.ToString();
            UseTwinCheck.IsChecked = _automation.UseTwinSimulation;
            UseImagesCheck.IsChecked = _automation.UseImageSequence;
            SequenceDirectoryBox.Text = _automation.ImageSequenceDirectory;
            _robotStatusTimer.Tick += (_, _) =>
            {
                if (_closed || _closing)
                {
                    return;
                }

                var connected = _robot.IsConnected;
                if (connected != _lastRobotConnected)
                {
                    UpdateControls();
                }

                UpdateTwinTelemetrySession();
                UpdateTwinExecutionState();
            };
            _robotStatusTimer.Start();
            Loaded += LoadProductIndex;
        }

        /// <summary>
        /// 在窗口加载后异步恢复已登记的产品库。
        /// </summary>
        /// <remarks>
        /// 去除重复产品名称并显示失效目录的数量；读取工作放在后台，界面集合更新在界面线程执行。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void LoadProductIndex(object sender, RoutedEventArgs e)
        {
            Loaded -= LoadProductIndex;
            await BusyAsync("正在恢复产品库……", async () =>
            {
                var result = await Task.Run(ProductStore.LoadIndex);
                if (_closed || _closing)
                {
                    return;
                }

                foreach (var item in result.Entries)
                {
                    if (_products.Any(p => p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    _products.Add(item);
                }

                StatusText.Text = result.Errors.Count == 0 ? $"产品库已就绪 · {_products.Count} 个产品类" : $"已加载 {_products.Count} 个产品类，{result.Errors.Count} 个失效记录未加载，可重新导入目录。";
            });
        }

        /// <summary>
        /// 根据识别任务和机器人连接刷新相关操作区。
        /// </summary>
        /// <remarks>
        /// 自动识别期间限制产品和连接参数编辑，同时更新连接说明与产品数量。
        /// </remarks>
        private void UpdateRecognitionControls()
        {
            var running = _automaticTask is not null;
            var idle = !_busy && !_navigating && !_closing && !running && !_stoppingAutomatic;
            ProductEditorPanel.IsEnabled = idle;
            ProductsGrid.IsEnabled = idle && _cameraTask is null;
            RobotEndpointPanel.IsEnabled = idle && !_robot.IsConnected && UseTwinCheck.IsChecked != true;
            ExecutionSourcePanel.IsEnabled = idle;
            UseImagesCheck.Content = UseTwinCheck.IsChecked == true
                ? "自定义图片回放（可选）" : "使用图片序列（无需相机）";
            SequenceDirectoryBox.Visibility = UseImagesCheck.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            ChooseSequenceButton.Visibility = SequenceDirectoryBox.Visibility;
            UseTwinCheck.IsEnabled = idle && !_robot.IsConnected;
            RequireFeedbackCheck.IsEnabled = idle && UseTwinCheck.IsChecked != true;
            if (UseTwinCheck.IsChecked == true)
            {
                RequireFeedbackCheck.IsChecked = true;
            }

            RequireFeedbackCheck.Content = UseTwinCheck.IsChecked == true
                ? "沙盘执行反馈（强制）" : "机器人 v2 执行反馈";
            RobotEndpointPanel.Visibility = UseTwinCheck.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
            RunParameterPanel.IsEnabled = idle;
            WorkflowParameterPanel.IsEnabled = idle;
            AutomaticEngineButton.Content = $"自动引擎：{_automation.Engine} / 配置";
            ResetWorkflowButton.IsEnabled = idle && _workflowFault;
            _lastRobotConnected = _robot.IsConnected;
            RobotStateText.Text = UseTwinCheck.IsChecked == true
                ? _lastRobotConnected ? "独立三维沙盘已连接 · 本机双向执行管道（仅仿真）" : "沙盘未连接，请先启动独立沙盘程序"
                :
                _lastRobotConnected
                    ? $"机器人已连接 · {_automation.Host}:{_automation.Port} · TCP / JSON 行报文"
                    : "机器人未连接 · TCP / UTF-8 JSON 行报文";
            ProductLibraryStatus.Text = $"{_products.Count} 个产品类 · 面积 px² / 周长 px";
        }

        /// <summary>
        /// 使当前产品建档测量结果失效并释放旧样本。
        /// </summary>
        /// <remarks>
        /// 图像或处理参数变化后必须重新测量，防止将旧特征误保存为新图片的参考档案。
        /// </remarks>
        private void InvalidateTrainingSample()
        {
            _lastYoloReport = null;
            _trainingMeasurement?.Dispose();
            _trainingMeasurement = null;
            _trainingOriginal?.Dispose();
            _trainingOriginal = null;
            _trainingRecipe = null;
            if (MeasurementText is not null)
            {
                MeasurementText.Text = "拍照或导入单个产品，再点击“滤波 + 轮廓测量”";
            }
        }

        /// <summary>
        /// 选择本地图片作为产品建档样本。
        /// </summary>
        /// <remarks>
        /// 复用图像加载和来源替换流程，保留磁盘原文件，并清除与旧图像相关的测量结果。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ImportProductImage_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            var dialog = new OpenFileDialog {
                Title = "选择用于产品建档的本地图像",
                Filter = ImageFilter,
                Multiselect = false,
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            // 复用图像解码和来源切换流程，保留电脑上的原文件，并使旧测量结果失效。
            var previousSource = _source;
            await ImportFilesAsync([dialog.FileName]);
            if (!_closed && !_closing && !ReferenceEquals(previousSource, _source)
                && _sourceName.Equals(
                    Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase
                ))
            {
                StatusText.Text =
                    "本地图像已载入 · 调整处理参数后点击“滤波 + 轮廓测量”，即可保存为产品类。";
            }
        }

        /// <summary>
        /// 从已选相机获取一幅用于产品建档的静止图像。
        /// </summary>
        /// <remarks>
        /// 停止冲突的采集任务并丢弃启动阶段帧，使曝光趋稳后再把有效图像交给界面。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void CaptureProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false, true))
            {
                return;
            }

            if (!await EnsureCameraSelectedAsync())
            {
                return;
            }

            await BusyAsync("正在拍照……", async () =>
            {
                await StopCameraAsync();
                var token = _shutdown.Token;
                var cameraSelection = _settings.Copy();
                using var photo = await Task.Run(() =>
                {
                    using var source = new ProductCameraSource(cameraSelection, 0, 0);
                    // 丢弃启动阶段帧，让相机曝光趋于稳定。
                    for (var i = 0; i < 5; i++)
                    {
                        using var warmup = source.Capture(token);
                    }

                    return source.Capture(token);
                }, token);
                if (_closed || _closing)
                {
                    return;
                }

                SetSource(photo, "产品拍照 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                StatusText.Text = $"拍照完成 · {photo.Width} × {photo.Height} · 下一步：滤波 + 轮廓测量";
            });
        }

        /// <summary>
        /// 使用当前配方测量建档样本的轮廓面积与周长。
        /// </summary>
        /// <remarks>
        /// 后台调用原生测量入口，并保存对应原图和配方副本，确保后续归档与显示使用同一批数据。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void MeasureProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready())
            {
                return;
            }

            CommitThreshold();
            await BusyAsync("正在滤波、提取轮廓并测量……", async () =>
            {
                using var snapshot = _source!.Clone();
                var recipe = _settings.Copy();
                ProductMeasurement? measurement = await Task.Run(() => ProductPipeline.Measure(snapshot, recipe));
                try
                {
                    if (_closed || _closing)
                    {
                        return;
                    }

                    var bitmap = measurement.Processed.ToBitmapSource();
                    bitmap.Freeze();
                    InvalidateTrainingSample();
                    _processed?.Dispose();
                    _processed = new ProcessingResult(measurement.Processed.Clone(), "产品轮廓测量");
                    PreviewImage.Source = bitmap;
                    _operation = ImageOperation.Original;
                    if (!measurement.IsSingleTarget)
                    {
                        MeasurementText.Text = $"有效轮廓 {measurement.Count} 个，建档要求恰好 1 个；请调整阈值和最小面积。";
                        StatusText.Text = MeasurementText.Text;
                        return;
                    }

                    _trainingOriginal = snapshot.Clone();
                    _trainingRecipe = recipe;
                    _trainingMeasurement = measurement;
                    measurement = null;
                    MeasurementText.Text = $"面积 {_trainingMeasurement.Area:F2} px² · 周长 {_trainingMeasurement.Perimeter:F2} px · {ImageAlgorithms.Summary(recipe)}";
                    StatusText.Text = "测量完成 · 填写产品名称、选择目录并保存产品类";
                }
                finally
                {
                    measurement?.Dispose();
                }
            });
        }

        /// <summary>
        /// 选择产品档案保存目录并更新目录输入框。
        /// </summary>
        /// <remarks>
        /// 只修改应用的保存位置设置，不移动或删除已有产品档案。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private void ChooseProductDirectory_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            var dialog = new OpenFolderDialog { Title = "选择产品类保存根目录" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            ProductDirectoryBox.Text = dialog.FolderName;
            _automation.ProductSaveDirectory = dialog.FolderName;
            try
            {
                _automation.Save();
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        /// <summary>
        /// 将有效单目标测量、原图及配方保存为产品档案。
        /// </summary>
        /// <remarks>
        /// 持久化操作由退出协调器跟踪，保存成功后才更新界面产品库和目录索引。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void SaveProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready() || _trainingMeasurement is null || _trainingOriginal is null
                || _trainingRecipe is null)
            {
                return;
            }

            var name = ProductNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                ShowError(new ArgumentException("请在右侧“产品类”页填写产品名称。"));
                return;
            }

            if (_products.Any(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                ShowError(new ArgumentException("当前产品库已有同名产品类，请使用不同名称。"));
                return;
            }

            if (ProductPipeline.RecipeKey(_trainingRecipe) != ProductPipeline.RecipeKey(_settings))
            {
                InvalidateTrainingSample();
                ShowError(new ArgumentException("处理参数已变化，请重新测量后保存。"));
                return;
            }

            if (string.IsNullOrWhiteSpace(ProductDirectoryBox.Text))
            {
                ChooseProductDirectory_Click(sender, e);
            }

            if (string.IsNullOrWhiteSpace(ProductDirectoryBox.Text))
            {
                return;
            }

            var root = ProductDirectoryBox.Text;
            await BusyAsync("正在保存产品类……", async () =>
            {
                using var original = _trainingOriginal.Clone();
                using var measurement = new ProductMeasurement(_trainingMeasurement.Processed.Clone(), _trainingMeasurement.Binary.Clone(), _trainingMeasurement.Count, _trainingMeasurement.Area, _trainingMeasurement.Perimeter);
                var recipe = _trainingRecipe.Copy();
                var saved = await Task.Run(() => ProductStore.Save(root, name, original, measurement, recipe));
                if (_closed)
                {
                    return;
                }

                _products.Add(saved);
                ProductsGrid.SelectedItem = saved;
                var entries = _products.ToArray();
                await Task.Run(() => ProductStore.SaveIndex(entries));
                StatusText.Text = "产品类已保存（参数、原图、处理图和二值图）· " + saved.DirectoryPath;
            }, finishBeforeExit: true);
        }

        /// <summary>
        /// 从用户选择的目录发现并载入产品档案。
        /// </summary>
        /// <remarks>
        /// 逐项校验档案与图像文件，过滤重复项，保留可用产品并向用户说明无法载入的项目。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void LoadProducts_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            var dialog =
                new OpenFolderDialog { Title = "选择单个产品类目录或包含多个产品类的根目录" };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            await BusyAsync("正在加载产品库……", async () =>
            {
                var loaded = await Task.Run(() =>
                {
                    var valid = new List<ProductEntry>();
                    var errors = new List<string>();
                    foreach (var path in ProductStore.Discover(dialog.FolderName))
                    {
                        try
                        {
                            valid.Add(ProductStore.Load(path));
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"{Path.GetFileName(path)}: {ex.Message}");
                        }
                    }

                    return (valid, errors);
                });
                if (_closed || _closing)
                {
                    return;
                }

                foreach (var item in loaded.valid)
                {
                    if (_products.Any(p => p.Profile.Id != item.Profile.Id
                        && p.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        loaded.errors.Add($"跳过重名产品：{item.Name}");
                        continue;
                    }

                    var previous = _products.FirstOrDefault(p => p.Profile.Id == item.Profile.Id);
                    if (previous is null)
                    {
                        _products.Add(item);
                    }
                    else
                    {
                        bool wasSelected = ReferenceEquals(ProductsGrid.SelectedItem, previous);
                        _products[_products.IndexOf(previous)] = item;
                        if (wasSelected)
                        {
                            ProductsGrid.SelectedItem = item;
                        }
                    }
                }

                var entries = _products.ToArray();
                await _exitCoordinator.RunWriteAsync(() => Task.Run(() => ProductStore.SaveIndex(entries)));
                if (_closed || _closing)
                {
                    return;
                }

                StatusText.Text = $"产品库：{_products.Count} 类 · {loaded.errors.Count} 项未导入";
                if (loaded.errors.Count > 0)
                {
                    MessageBox.Show(this, string.Join("\n", loaded.errors.Take(12)), "部分产品类未加载");
                }
            });
        }

        /// <summary>
        /// 把选中产品的原始样本与处理配方载入工作区。
        /// </summary>
        /// <remarks>
        /// 停止冲突操作后重新解码样本，切换配方和图像，使用户可以复核或重新建档。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void UseProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false) || ProductsGrid.SelectedItem is not ProductEntry entry)
            {
                return;
            }

            await BusyAsync("正在载入产品样本……", async () =>
            {
                using var image = await Task.Run(() => OpenCvImageService.LoadColor(Path.Combine(entry.DirectoryPath, entry.Profile.OriginalImage)));
                if (_closed || _closing)
                {
                    return;
                }

                var selectedCamera = _settings;
                _settings = entry.Profile.Recipe.Copy();
                _settings.CameraIndex = selectedCamera.CameraIndex;
                _settings.CameraDeviceId = selectedCamera.CameraDeviceId;
                _settings.CameraName = selectedCamera.CameraName;
                ThresholdSlider.Value = _settings.Threshold;
                ThresholdBox.Text = _settings.Threshold.ToString();
                InvertCheck.IsChecked = _settings.Invert;
                SetSource(image, Path.Combine(entry.DirectoryPath, entry.Profile.OriginalImage));
                ProductNameBox.Text = entry.Name;
                StatusText.Text = entry.Profile.RequiresReenrollment ? "旧产品原图与参数已载入；请按灰度流程重新测量，以新名称建档并移出旧产品类，或先移出旧类再用原名称保存。" : "产品原图与灰度配方已载入，可重新测量；同名产品不会覆盖。";
            });
        }

        /// <summary>
        /// 将选中产品从当前应用库索引中移出。
        /// </summary>
        /// <remarks>
        /// 仅改变库的登记关系并保存索引，不删除用户选择的产品档案目录。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void RemoveProduct_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false) || ProductsGrid.SelectedItem is not ProductEntry entry)
            {
                return;
            }

            await BusyAsync("正在更新产品库……", async () =>
            {
                var remaining = _products.Where(p => p != entry).ToArray();
                await Task.Run(() => ProductStore.SaveIndex(remaining));
                if (_closed || _closing)
                {
                    return;
                }

                _products.Remove(entry);
                StatusText.Text = "产品已移出当前库，磁盘上的产品类目录保留。";
            }, finishBeforeExit: true);
        }

        /// <summary>
        /// 在产品选择变化后刷新可执行操作。
        /// </summary>
        /// <remarks>
        /// 按钮状态由当前选择和任务状态共同决定，不在选择事件中直接执行测量或设备操作。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">列表选择变更事件参数。</param>
        private void ProductsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>
        /// 从界面读取并验证机器人连接和自动采样参数。
        /// </summary>
        /// <remarks>
        /// 生成新的设置对象后统一校验端口、容差和频率，避免在任务启动后才发现输入无效。
        /// </remarks>
        /// <returns>自动识别与机器人连接设置对象。</returns>
        private AutomationSettings ReadAutomationSettings()
        {
            var candidate = new AutomationSettings {
                UseTwinSimulation = UseTwinCheck.IsChecked == true,
                UseImageSequence = UseImagesCheck.IsChecked == true,
                ImageSequenceDirectory = SequenceDirectoryBox.Text,
                Engine = _automation.Engine,
                Yolo = _automation.Yolo,
                Host = RobotHostBox.Text.Trim(),
                Port = UseTwinCheck.IsChecked == true ? 0 : int.Parse(RobotPortBox.Text),
                AreaTolerancePercent = double.Parse(AreaToleranceBox.Text),
                PerimeterTolerancePercent = double.Parse(PerimeterToleranceBox.Text),
                SamplingHz = double.Parse(SamplingHzBox.Text),
                ProductSaveDirectory = ProductDirectoryBox.Text,
                ConnectTimeoutSeconds = _automation.ConnectTimeoutSeconds,
                SendTimeoutSeconds = _automation.SendTimeoutSeconds,
                RequireRobotFeedback = UseTwinCheck.IsChecked == true || RequireFeedbackCheck.IsChecked == true,
                StableFrames = int.Parse(StableFramesBox.Text),
                FeedbackTimeoutSeconds = int.Parse(FeedbackTimeoutBox.Text),
                CompletionTimeoutSeconds = int.Parse(CompletionTimeoutBox.Text)
            };
            candidate.Validate();
            return candidate;
        }

        /// <summary>
        /// 根据当前界面参数建立机器人连接。
        /// </summary>
        /// <remarks>
        /// 使用统一忙碌流程等待连接，并在成功后保存已验证的设置及刷新连接状态。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ConnectRobot_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false))
            {
                return;
            }

            await BusyAsync("正在连接机器人……", async () =>
            {
                var candidate = ReadAutomationSettings();
                candidate.Save();
                _robot.Dispose();
                _robot = candidate.UseTwinSimulation ? new TwinRobotClient() : new TcpRobotClient();
                await _robot.ConnectAsync(candidate, _shutdown.Token);
                try
                {
                    await _robot.PrepareAsync(_products.Select(product => product.Profile).ToArray(),
                        candidate, _shutdown.Token);
                }
                catch
                {
                    _robot.Disconnect();
                    throw;
                }
                if (_closed || _closing)
                {
                    _robot.Disconnect();
                    return;
                }

                _automation = candidate;
                StatusText.Text = candidate.UseTwinSimulation
                    ? "沙盘已连接，请在沙盘勾选跟随平台并配置产品到 A/B/C 料仓。"
                    : $"机器人已连接 · {candidate.Host}:{candidate.Port}";
            });
        }

        /// <summary>
        /// 停止自动识别并断开机器人连接。
        /// </summary>
        /// <remarks>
        /// 先取消发送循环再关闭连接，防止仍在运行的采样继续向已断开的设备发送结果。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void DisconnectRobot_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _navigating || _closing || !IsRecognitionModule)
            {
                return;
            }

            await BusyAsync("正在停止识别并断开机器人……", async () =>
            {
                await StopAutomaticAsync();
                _robot.Disconnect();
                StatusText.Text = "机器人已断开";
            });
        }

        /// <summary>
        /// 验证产品库、连接和参数后启动自动识别。
        /// </summary>
        /// <remarks>
        /// 停止手动预览，冻结本次使用的产品和设置副本，并创建独立日志与取消会话。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void AutoStart_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _navigating || _closing || _automaticTask is not null
                || !IsRecognitionModule)
            {
                return;
            }

            try
            {
                if (_workflowFault)
                {
                    throw new InvalidOperationException("请先现场处理异常产品，再点击复位异常。");
                }

                if (!_robot.IsConnected)
                {
                    throw new InvalidOperationException("请先连接机器人。");
                }

                if (_products.Count == 0)
                {
                    throw new InvalidOperationException("请先保存或加载产品类。");
                }

                var config = ReadAutomationSettings();
                var profiles = _products.Select(p => p.Profile).ToArray();
                ProductPipeline.ValidateRecognitionProfiles(profiles);
                if (config.Engine != RecognitionEngine.Contour)
                {
                    YoloProductPipeline.ValidateProducts(config, profiles);
                }
                if (profiles.Select(p => (p.ImageWidth, p.ImageHeight)).Distinct().Count() != 1)
                {
                    throw new ArgumentException(
                        "当前库中产品类的图像分辨率不一致，请使用同一相机及相同采集尺寸建档，或移出"
                        + "不同分辨率的产品类。"
                    );
                }

                if ((AutomationInput.RequiresCamera(config) && !await EnsureCameraSelectedAsync())
                    || _closed || _closing)
                {
                    return;
                }

                if (config.UseImageSequence)
                {
                    using var validation = new ImageSequenceSource(config.ImageSequenceDirectory);
                }

                config.Save();
                _automation = config;
                // 先停止手动预览，两个流程不会同时占用摄像头。
                await BusyAsync("正在切换到自动识别……", async () =>
                {
                    await StopCameraAsync();
                    await _robot.PrepareAsync(profiles, config, _shutdown.Token);
                });
                if (_closed || _closing || !_robot.IsConnected)
                {
                    return;
                }

                _thresholdTimer.Stop();
                InvalidateTrainingSample();
                _sampleCount = _matchCount = _sentCount = 0;
                _runRows.Clear();
                ContinuousYoloGrid.ItemsSource = null;
                LastRobotMessage.Text = string.Empty;
                _runLogPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "DigitalTwinIndustrialAutomationPlatform.NativeWpf",
                    "run-logs",
                    $"run_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.jsonl"
                );
                _automaticCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                if (_sortingTelemetryEnabled)
                {
                    _sortingTelemetry ??= new SortingTelemetryPublisher();
                    _sortingTelemetry.SetSession(true, profiles);
                }

                _automaticTask = AutomaticLoopAsync(config, profiles, _automaticCts);
                AutoStateText.Text =
                    config.UseTwinSimulation && !config.UseImageSequence
                        ? $"正在运行 · {config.Engine} · 产品库样本循环仿真（无需相机）"
                        : $"正在运行 · {config.Engine} · 请先清空工位 {config.StableFrames} 次采样";
                UpdateControls();
            }
            catch (Exception ex)
            {
                if (!_closed && !_closing)
                {
                    ShowError(ex);
                }
            }
        }

        /// <summary>
        /// 协调后台自动识别任务与界面结果展示。
        /// </summary>
        /// <remarks>
        /// 通过回调更新图像和最近运行记录，统一处理取消与设备错误，并在任务结束后恢复界面状态。
        /// </remarks>
        /// <param name="config">当前自动识别与连接参数的快照。</param>
        /// <param name="profiles">本次识别使用的产品档案快照集合。</param>
        /// <param name="session">当前采集或自动识别会话使用的取消控制对象。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task AutomaticLoopAsync(
            AutomationSettings config, ProductProfile[] profiles, CancellationTokenSource session
        )
        {
            try
            {
                var cameraSelection = _settings.Copy();
                var products = _products.ToArray();
                await AutomaticRecognition.RunAsync(() => AutomationInput.Create(config, products,
                    () => new ProductCameraSource(cameraSelection, profiles[0].ImageWidth, profiles[0].ImageHeight)), profiles, config, _robot, _runLogPath!, async (sample, original, result) =>
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        if (_closed || _closing || _navigating)
                        {
                            return;
                        }

                        SetSource(original, $"自动采样 #{sample.Sequence} · {sample.Time:HH:mm:ss.fff}");
                        var bitmap = result.Image.ToBitmapSource();
                        bitmap.Freeze();
                        if (_sortingTelemetryEnabled)
                        {
                            _sortingTelemetry?.TryPublish(sample, bitmap);
                        }

                        _processed = new ProcessingResult(result.Image.Clone(), result.Decision.Description);
                        PreviewImage.Source = bitmap;
                        _sampleCount++;
                        if (sample.Decision.Status == RecognitionStatus.Recognized)
                        {
                            _matchCount++;
                        }

                        if (sample.Sent)
                        {
                            _sentCount++;
                            LastRobotMessage.Text = sample.Message;
                        }

                        var decision = sample.Decision;
                        if (decision.Yolo is not null)
                        {
                            ContinuousYoloGrid.ItemsSource = decision.Yolo.Targets;
                            ContinuousYoloText.Text = $"{decision.Method} · {decision.Yolo.Task}"
                                + $" · 区域内本帧 {decision.Yolo.Targets.Count} 个目标"
                                + $" · 耗时 {sample.ElapsedMs:F0} ms（含保存与反馈等待）";
                        }
                        else if (config.Engine != RecognitionEngine.Contour)
                        {
                            ContinuousYoloGrid.ItemsSource = null;
                            ContinuousYoloText.Text = decision.Description;
                        }
                        _runRows.Add(new RunRow(sample.Sequence, sample.Time.ToString("HH:mm:ss.fff"), decision.Product?.Name ?? "—", decision.Area?.ToString("F2") ?? "—", decision.Perimeter?.ToString("F2") ?? "—", decision.Description, sample.WorkflowState) { ItemId = sample.ItemId?.ToString("N") ?? "—" });
                        while (_runRows.Count > 300)
                        {
                            _runRows.RemoveAt(0);
                        }

                        MeasurementText.Text = $"面积 {decision.Area?.ToString("F2") ?? "—"} px² · 周长 {decision.Perimeter?.ToString("F2") ?? "—"} px";
                        AutoStateText.Text = $"采样 {_sampleCount} 帧 · 匹配 {_matchCount} 帧 · 已提交 {_sentCount} 件 · 本次耗时 {sample.ElapsedMs:F0} ms";
                        StatusText.Text = decision.Description + " · " + sample.WorkflowState;
                    });
                }, session.Token, _exitCoordinator, state =>
                {
                    _ = Dispatcher.InvokeAsync(() => AutoStateText.Text = state);
                });
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                // 停止期间执行结果可能未知，要求现场处理并重新连接。
                _workflowFault = true;
                _robot.Disconnect();
            }
            catch (Exception ex)
            {
                if (!_closed && !_closing)
                {
                    _workflowFault = true;
                    AutoStateText.Text = "自动识别已停止 · " + ex.GetBaseException().Message;
                    ShowError(ex);
                }
            }
            finally
            {
                if (ReferenceEquals(_automaticCts, session))
                {
                    _automaticCts = null;
                    _automaticTask = null;
                    _sortingTelemetry?.SetSession(false, _products.Select(product => product.Profile));
                }

                session.Dispose();
                if (!_closed && !_closing)
                {
                    AutoStateText.Text += " · 已停止";
                    UpdateControls();
                }
            }
        }

        /// <summary>
        /// 请求取消自动识别并等待当前任务结束。
        /// </summary>
        /// <remarks>
        /// 停止操作可被多个入口复用；等待任务完成后再清理会话状态，避免并发释放资源。
        /// </remarks>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private void ResetWorkflow_Click(object sender, RoutedEventArgs e)
        {
            if (_automaticTask is not null || _busy || _closing)
            {
                return;
            }

            _workflowFault = false;
            AutoStateText.Text = "异常已复位；请重新连接，清空工位后启动。";
            UpdateControls();
        }

        private async Task StopAutomaticAsync()
        {
            var task = _automaticTask;
            if (task is null)
            {
                return;
            }

            _stoppingAutomatic = true;
            _automaticCts?.Cancel();
            UpdateControls();
            try
            {
                await task;
            }
            finally
            {
                _stoppingAutomatic = false;
                if (!_closed)
                {
                    UpdateControls();
                }
            }
        }

        /// <summary>
        /// 响应停止识别按钮并执行统一停止流程。
        /// </summary>
        /// <remarks>
        /// 任务是否存在由停止入口自行判断，界面无需直接操作原生相机或网络发送线程。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void AutoStop_Click(object sender, RoutedEventArgs e)
        {
            await StopAutomaticAsync();
        }

        /// <summary>
        /// 把本次完整运行日志复制到用户指定的位置。
        /// </summary>
        /// <remarks>
        /// 使用持久化任务跟踪导出过程，防止窗口退出时截断已经开始的日志复制。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ExportRunLog_Click(object sender, RoutedEventArgs e)
        {
            if (!Ready(false) || _runLogPath is null || !File.Exists(_runLogPath))
            {
                return;
            }

            var source = _runLogPath;
            var dialog = new SaveFileDialog {
                Title = "导出完整运行日志",
                Filter = "JSON Lines 日志|*.jsonl",
                FileName = Path.GetFileName(source)
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            await BusyAsync("正在导出运行日志……", async () =>
            {
                if (!Path.GetFullPath(source).Equals(Path.GetFullPath(dialog.FileName), StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Run(() => File.Copy(source, dialog.FileName, true));
                }

                StatusText.Text = "完整运行日志已导出 · " + dialog.FileName;
            }, finishBeforeExit: true);
        }
    }
}
