using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DigitalTwinIndustrialAutomationPlatform.Platform;

namespace DigitalTwinIndustrialAutomationPlatform
{
    public partial class MainWindow
    {
        private enum AppPage
        {
            Home,
            Module,
            Settings,
            About
        }

        private AppPage _page = AppPage.Home;
        private string? _activeModuleId;
        private bool _navigating;
        private bool _refreshRecognitionResult;

        /// <summary>
        /// 初始化模块清单并显示平台首页。
        /// </summary>
        /// <remarks>
        /// 设置欢迎提示和默认导航状态，使窗口打开时不会直接启动相机或识别任务。
        /// </remarks>
        private void InitializeNavigation()
        {
            InitializeModules();
            ShowPage(AppPage.Home);
            StatusText.Text = $"欢迎使用{PlatformInfo.Name} · 请从首页选择应用模块。";
        }

        /// <summary>
        /// 切换各页面的可见性并记录当前模块标识。
        /// </summary>
        /// <remarks>
        /// 只负责界面显示和导航同步；需要停止后台工作的切换应通过异步导航入口执行。
        /// </remarks>
        /// <param name="page">需要显示或导航到的平台页面。</param>
        /// <param name="moduleId">目标模块的稳定标识，平台级页面允许为空。</param>
        private void ShowPage(AppPage page, string? moduleId = null)
        {
            _page = page;
            _activeModuleId = page == AppPage.Module ? moduleId : null;
            HomePage.Visibility = page == AppPage.Home ? Visibility.Visible : Visibility.Collapsed;
            SettingsPage.Visibility =
                page == AppPage.Settings ? Visibility.Visible : Visibility.Collapsed;
            AboutPage.Visibility =
                page == AppPage.About ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (id, view) in _moduleViews)
            {
                view.Visibility = page == AppPage.Module && id == moduleId ? Visibility.Visible
                                                                           : Visibility.Collapsed;
            }

            SyncNavigation();
            CommandManager.InvalidateRequerySuggested();
        }

        /// <summary>
        /// 同步首页、设置、关于与模块入口的选中状态。
        /// </summary>
        /// <remarks>
        /// 以当前页面和模块标识为唯一依据更新导航，避免点击被拒绝后留下错误高亮。
        /// </remarks>
        private void SyncNavigation()
        {
            HomeNavigation.IsChecked = _page == AppPage.Home;
            SettingsNavigation.IsChecked = _page == AppPage.Settings;
            AboutNavigation.IsChecked = _page == AppPage.About;
            foreach (var module in _modules)
            {
                module.IsSelected = _page == AppPage.Module && module.Id == _activeModuleId;
            }
        }

        /// <summary>
        /// 在停止相关后台任务后安全切换页面。
        /// </summary>
        /// <remarks>
        /// 页面切换期间阻止重复导航，并根据目标页面更新设置或识别显示，结束后恢复控件状态。
        /// </remarks>
        /// <param name="page">需要显示或导航到的平台页面。</param>
        /// <param name="moduleId">目标模块的稳定标识，平台级页面允许为空。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        private async Task NavigateAsync(AppPage page, string? moduleId = null)
        {
            if (_closed || _closing || _busy || _navigating)
            {
                SyncNavigation();
                return;
            }

            if (page == AppPage.Module)
            {
                moduleId ??= PlatformInfo.RecognitionSortingId;
                if (!_moduleViews.ContainsKey(moduleId))
                {
                    SyncNavigation();
                    ShowError(new ArgumentException("该应用模块尚未注册。"));
                    return;
                }
            }

            if (_page == page && (page != AppPage.Module || _activeModuleId == moduleId))
            {
                SyncNavigation();
                return;
            }

            if (IsRecognitionModule)
            {
                CommitThreshold();
            }

            _thresholdTimer.Stop();
            _navigating = true;
            UpdateControls();
            try
            {
                if (IsRecognitionModule
                    && (page != AppPage.Module || moduleId != PlatformInfo.RecognitionSortingId))
                {
                    if (_cameraTask is not null)
                    {
                        StatusText.Text = "正在停止识别模块摄像头并切换页面……";
                    }

                    await StopAutomaticAsync();
                    await StopCameraAsync();
                }

                if (_closed)
                {
                    return;
                }

                if (page == AppPage.Settings)
                {
                    SettingsSaveStatus.Text = string.Empty;
                }

                ShowPage(page, moduleId);
                StatusText.Text = page switch {
                    AppPage.Home => $"平台首页 · 已接入 {_modules.Count} 个应用模块。",
                    AppPage.Module =>
                        $"{_modules.First(module => module.Id == moduleId).Name} · 已进入模块工作区。",
                    AppPage.Settings => "平台设置 · 当前配置范围为识别与分拣系统模块。",
                    _ => $"关于 · {PlatformInfo.Name}。"
                };
            }
            catch (Exception ex)
            {
                if (!_closed)
                {
                    SyncNavigation();
                    ShowError(ex);
                }
            }
            finally
            {
                _navigating = false;
                if (!_closed)
                {
                    UpdateControls();
                }
            }

            if (!_closed && IsRecognitionModule && _refreshRecognitionResult)
            {
                _refreshRecognitionResult = false;
                if (_source is not null && _operation != Models.ImageOperation.Original)
                {
                    await ProcessAsync(_operation, false);
                }
            }
        }

        /// <summary>
        /// 根据导航控件请求切换平台级页面。
        /// </summary>
        /// <remarks>
        /// 读取入口携带的页面信息，并统一交由异步导航流程处理任务停止和界面切换。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void Navigation_Click(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag : string tag }
                && Enum.TryParse<AppPage>(tag, out var page))
            {
                await NavigateAsync(page);
            }
        }

        /// <summary>
        /// 根据侧边栏模块入口请求打开对应模块。
        /// </summary>
        /// <remarks>
        /// 使用入口绑定的稳定模块标识进行导航，不通过按钮文字推断模块身份。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void ModuleNavigation_Click(object sender, RoutedEventArgs e)
        {
            var id = sender switch {
                RadioButton item => item.Tag as string,
                Button button => button.CommandParameter as string,
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(id))
            {
                await NavigateAsync(AppPage.Module, id);
            }
        }

        /// <summary>
        /// 从首页模块卡片进入对应应用页面。
        /// </summary>
        /// <remarks>
        /// 复用侧边栏使用的模块导航流程，使首页入口具有相同的状态约束。
        /// </remarks>
        /// <param name="sender">触发此事件的窗口或控件。</param>
        /// <param name="e">本次界面事件的参数。</param>
        private async void OpenFromHome_Click(object sender, RoutedEventArgs e)
        {
            await NavigateAsync(AppPage.Module, PlatformInfo.RecognitionSortingId);
            if (!_closed && !_navigating && IsRecognitionModule)
            {
                Open_Click(sender, e);
            }
        }
    }
}
