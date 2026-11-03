using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace DigitalTwinIndustrialAutomationPlatform.Platform
{
    /// <summary>
    /// 构造一个平台模块的入口定义。
    /// </summary>
    /// <remarks>
    /// 稳定标识用于导航，名称和简介用于界面展示，图标内容由模块入口控件解释。
    /// </remarks>
    /// <param name="Id">用于注册和导航的稳定模块标识。</param>
    /// <param name="Name">模块的中文显示名称。</param>
    /// <param name="Description">首页展示的模块功能简介。</param>
    /// <param name="Icon">入口图标使用的字符内容。</param>
    public sealed record ModuleDefinition(string Id, string Name, string Description, string Icon);

    /// <summary>
    /// 根据模块定义构造支持绑定通知的入口状态。
    /// </summary>
    /// <remarks>
    /// 入口定义保持不变，选中状态通过属性变更通知同步到首页和侧边栏。
    /// </remarks>
    /// <param name="definition">要显示并维护选中状态的模块定义。</param>
    public sealed class ModuleEntry(ModuleDefinition definition) : INotifyPropertyChanged
    {
        public ModuleDefinition Definition { get; } = definition;
        public string Id => Definition.Id;
        public string Name => Definition.Name;
        public string Description => Definition.Description;
        public string Icon => Definition.Icon;
        public bool CanOpenProductImages => Id == PlatformInfo.RecognitionSortingId;

        private bool _isSelected;
        public bool IsSelected
        {
            get => _isSelected;
            set {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>
        /// 通知界面模块入口的绑定属性已经变化。
        /// </summary>
        /// <remarks>
        /// 使用调用成员名称作为默认属性名，使导航选中状态等变化能够及时刷新。
        /// </remarks>
        /// <param name="name">发生变化的绑定属性名，默认由调用成员名称提供。</param>
        private void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new(name));
        }
    }
}
