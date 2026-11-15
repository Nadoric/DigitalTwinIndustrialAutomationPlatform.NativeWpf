using System.Globalization;
using System.IO;
using System.Windows;
using DigitalTwinIndustrialAutomationPlatform.Models;
using Microsoft.Win32;

namespace DigitalTwinIndustrialAutomationPlatform.Views
{
    public partial class YoloSettingsWindow : Window
    {
        private readonly bool _persist;
        public YoloSettings? ResultSettings
        {
            get; private set;
        }

        /// <summary>载入配置副本；保存成功后才向调用方交付新参数。</summary>
        public YoloSettingsWindow(YoloSettings settings, bool persist = true)
        {
            _persist = persist;
            InitializeComponent();
            ModelBox.Text = settings.ModelPath;
            LabelsBox.Text = settings.LabelsPath;
            SizeBox.Text = settings.InputSize.ToString(CultureInfo.CurrentCulture);
            ConfidenceBox.Text = settings.Confidence.ToString(CultureInfo.CurrentCulture);
            IouBox.Text = settings.Iou.ToString(CultureInfo.CurrentCulture);
            TaskBox.ItemsSource = new[]
            {
                "自动判断", "目标检测", "实例分割", "姿态估计", "旋转框检测", "图像分类", "语义分割"
            };
            TaskBox.SelectedIndex = (int)settings.Task;
        }

        /// <summary>选择 ONNX 模型，并优先使用同名类别表，避免继承旧模型的类别名称。</summary>
        private void BrowseModel_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 YOLO ONNX 模型",
                Filter = "ONNX 模型|*.onnx",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                ModelBox.Text = dialog.FileName;
                var labels = Path.ChangeExtension(dialog.FileName, ".names.txt");
                LabelsBox.Text = File.Exists(labels) ? labels : string.Empty;
            }
        }

        /// <summary>选择与模型类别索引一致的 UTF-8 类别表。</summary>
        private void BrowseLabels_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择类别表",
                Filter = "类别表|*.txt|所有文件|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true)
            {
                LabelsBox.Text = dialog.FileName;
            }
        }

        /// <summary>校验数值和文件，保存成功后关闭；失败时保留表单供修正。</summary>
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var settings = new YoloSettings
                {
                    ModelPath = Path.GetFullPath(ModelBox.Text.Trim()),
                    LabelsPath = LabelsBox.Text.Trim(),
                    InputSize = int.Parse(SizeBox.Text, CultureInfo.CurrentCulture),
                    Confidence = double.Parse(ConfidenceBox.Text, CultureInfo.CurrentCulture),
                    Iou = double.Parse(IouBox.Text, CultureInfo.CurrentCulture),
                    Task = (YoloTask)TaskBox.SelectedIndex
                };
                settings.Validate();
                if (_persist)
                {
                    settings.Save();
                }
                ResultSettings = settings;
                DialogResult = true;
            }
            catch (Exception error) when (
                error is ArgumentException or IOException or UnauthorizedAccessException
                    or FormatException or OverflowException
            )
            {
                ErrorText.Text = error.Message;
            }
        }
    }
}
