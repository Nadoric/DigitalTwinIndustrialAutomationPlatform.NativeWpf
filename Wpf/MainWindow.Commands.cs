using System.Windows;
using System.Windows.Input;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        /// <summary>
        /// 为菜单、按钮和快捷键注册统一的执行与启用规则。
        /// </summary>
        /// <remarks>
        /// 命令共享主窗口状态判断，避免不同入口对忙碌、预览或自动识别状态采用不一致的限制。
        /// </remarks>
        private void InitializeCommands()
        {
            // 用途：判断识别模块当前是否允许响应模块级命令。
            // 处理说明：同时排除窗口关闭、忙碌和页面切换状态，避免模块切换期间执行设备操作。
            // 返回值：满足当前函数描述的状态或条件时返回真，否则返回假。
            bool ModuleAvailable()
            {
                return !_closed && !_closing && !_busy && !_navigating && IsRecognitionModule;
            }

            // 用途：判断主窗口是否处于允许执行全局操作的空闲状态。
            // 处理说明：自动识别运行或正在停止时也视为非空闲，防止参数和任务生命周期交叉修改。
            // 返回值：满足当前函数描述的状态或条件时返回真，否则返回假。
            bool GlobalIdle()
            {
                return !_closed && !_closing && !_busy && !_navigating && _automaticTask is null
                       && !_stoppingAutomatic;
            }

            // 用途：判断识别模块是否处于可接受普通操作的空闲状态。
            // 处理说明：在全局空闲条件上进一步要求当前页面确实属于识别模块。
            // 返回值：满足当前函数描述的状态或条件时返回真，否则返回假。
            bool Idle()
            {
                return GlobalIdle() && IsRecognitionModule;
            }

            // 用途：判断识别模块是否空闲且没有实时相机预览。
            // 处理说明：需要稳定图像的处理、产品库管理和模板操作共用此条件。
            // 返回值：满足当前函数描述的状态或条件时返回真，否则返回假。
            bool Paused()
            {
                return Idle() && _cameraTask is null;
            }

            // 用途：判断是否可以对当前静止图像执行处理操作。
            // 处理说明：要求预览已停止且已经加载或采样图像，避免命令在没有输入时触发算法。
            // 返回值：满足当前函数描述的状态或条件时返回真，否则返回假。
            bool HasImage()
            {
                return Paused() && _source is not null;
            }

            // 用途：把一个界面命令绑定到执行回调、启用条件和快捷键。
            // 处理说明：执行和启用检查都会标记事件已处理；命令声明中的键盘手势同时注册到窗口。
            // 参数 command：需要绑定的界面命令实例。
            // 参数 handler：命令执行时调用的事件处理函数。
            // 参数 enabled：用于判断命令当前能否执行的回调。
            void Bind(RoutedUICommand command, RoutedEventHandler handler, Func<bool> enabled)
            {
                CommandBindings.Add(new CommandBinding(command, (sender, e) =>
                {
                    handler(sender, e);
                    e.Handled = true;
                }, (_, e) =>
                {
                    e.CanExecute = enabled();
                    e.Handled = true;
                }));
                foreach (InputGesture gesture in command.InputGestures)
                {
                    if (gesture is KeyGesture key)
                    {
                        InputBindings.Add(new KeyBinding(command, key));
                    }
                }
            }

            Bind(UiCommands.Open, Open_Click, Paused);
            Bind(UiCommands.Folder, Folder_Click, Paused);
            Bind(UiCommands.Save, Save_Click, HasImage);
            Bind(
                UiCommands.CloseImage,
                CloseImage_Click,
                () => Idle() && (_source is not null || _cameraTask is not null)
            );
            Bind(UiCommands.ClearFiles, ClearFiles_Click, () => Paused() && _files.Count > 0);
            Bind(UiCommands.Exit, Exit_Click, () => !_closed);
            Bind(UiCommands.Start, Start_Click, Paused);
            Bind(UiCommands.Stop, Stop_Click, () => Idle() && _cameraTask is not null);
            Bind(
                UiCommands.Sample,
                Sample_Click,
                () => Idle() && _cameraTask is not null && _cameraHasFrame
            );
            Bind(UiCommands.Detect, Detect_Click, HasImage);
            Bind(UiCommands.YoloDetect, YoloDetect_Click, HasImage);
            Bind(UiCommands.YoloSettings, YoloSettings_Click, Paused);
            Bind(UiCommands.YoloResults, YoloResults_Click, () => Paused() && _lastYoloReport is not null);
            Bind(UiCommands.ExportYolo, ExportYolo_Click, () => Paused() && _lastYoloReport is not null);
            Bind(UiCommands.Grayscale, Grayscale_Click, HasImage);
            Bind(UiCommands.Filter, Filter_Click, HasImage);
            Bind(UiCommands.Edges, Edges_Click, HasImage);
            Bind(UiCommands.Contours, Contours_Click, HasImage);
            Bind(UiCommands.Morphology, Morphology_Click, HasImage);
            Bind(UiCommands.Histogram, Histogram_Click, HasImage);
            Bind(UiCommands.Match, Match_Click, HasImage);
            Bind(UiCommands.TemplateFile, TemplateFile_Click, Paused);
            Bind(UiCommands.Reset, Reset_Click, HasImage);
            Bind(UiCommands.Fit, Fit_Click, () => Idle() && _source is not null);
            Bind(UiCommands.ActualSize, ActualSize_Click, () => Idle() && _source is not null);
            Bind(UiCommands.Properties, Properties_Click, () => Idle() && _source is not null);
            Bind(UiCommands.Settings, Settings_Click, GlobalIdle);
            Bind(UiCommands.FilterSettings, FilterSettings_Click, GlobalIdle);
            Bind(UiCommands.EdgeSettings, EdgeSettings_Click, GlobalIdle);
            Bind(UiCommands.ContourSettings, ContourSettings_Click, GlobalIdle);
            Bind(UiCommands.MorphologySettings, MorphologySettings_Click, GlobalIdle);
            Bind(UiCommands.MatchSettings, MatchSettings_Click, GlobalIdle);
            Bind(UiCommands.Statistics, Statistics_Click, Idle);
            Bind(UiCommands.Export, Export_Click, () => Idle() && _records.Count > 0);
            Bind(UiCommands.Search, Search_Click, Idle);
            Bind(UiCommands.FocusSearch, (_, _) =>
            {
                SearchBox.Focus();
                SearchBox.SelectAll();
            }, Idle);
            Bind(UiCommands.ConnectCamera, ConnectCamera_Click, Idle);
            Bind(
                UiCommands.DisconnectCamera,
                DisconnectCamera_Click,
                () => ModuleAvailable() && (_cameraTask is not null || _automaticTask is not null)
            );
            Bind(UiCommands.CaptureProduct, CaptureProduct_Click, Idle);
            Bind(UiCommands.ImportProductImage, ImportProductImage_Click, Paused);
            Bind(UiCommands.MeasureProduct, MeasureProduct_Click, HasImage);
            Bind(
                UiCommands.SaveProduct,
                SaveProduct_Click,
                () => HasImage() && _trainingMeasurement?.IsSingleTarget == true
            );
            Bind(UiCommands.LoadProducts, LoadProducts_Click, Paused);
            Bind(UiCommands.ChooseProductDirectory, ChooseProductDirectory_Click, Paused);
            Bind(
                UiCommands.UseProduct,
                UseProduct_Click,
                () => Paused() && ProductsGrid.SelectedItem is Recognition.ProductEntry
            );
            Bind(
                UiCommands.RemoveProduct,
                RemoveProduct_Click,
                () => Paused() && ProductsGrid.SelectedItem is Recognition.ProductEntry
            );
            Bind(
                UiCommands.ConnectRobot, ConnectRobot_Click, () => Paused() && !_robot.IsConnected
            );
            Bind(
                UiCommands.DisconnectRobot,
                DisconnectRobot_Click,
                () => ModuleAvailable() && (_robot.IsConnected || _automaticTask is not null)
            );
            Bind(
                UiCommands.AutoStart,
                AutoStart_Click,
                () => Idle() && _robot.IsConnected && _products.Count > 0
            );
            Bind(
                UiCommands.AutoStop,
                AutoStop_Click,
                () => ModuleAvailable() && _automaticTask is not null && !_stoppingAutomatic
            );
            Bind(
                UiCommands.ExportRunLog,
                ExportRunLog_Click,
                () => Paused() && _runLogPath is not null && System.IO.File.Exists(_runLogPath)
            );
            Bind(UiCommands.Help, Help_Click, () => !_closed);
        }
    }
}
