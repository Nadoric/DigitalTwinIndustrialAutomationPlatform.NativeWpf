using System.Collections.ObjectModel;
using System.Text.Json;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using DigitalTwinIndustrialAutomationPlatform.Models;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

namespace DigitalTwinIndustrialAutomationPlatform.Views
{
    public partial class YoloAutomationWindow : Window
    {
        internal sealed record MappingRow(int ClassId, Guid ProductId, string ProductName);
        private readonly ObservableCollection<MappingRow> _mappings = [];
        private readonly ProductProfile[] _products;
        private readonly YoloSettings _manual;
        private YoloSettings _model;
        public YoloAutomationSettings? ResultSettings { get; private set; }
        public RecognitionEngine ResultEngine { get; private set; }

        public YoloAutomationWindow(AutomationSettings automation,
            ProductProfile[] products, YoloSettings manual)
        {
            InitializeComponent();
            _products = products;
            _manual = manual;
            var settings = automation.Yolo;
            _model = JsonSerializer.Deserialize<YoloSettings>(JsonSerializer.Serialize(settings.Model))!;
            EngineBox.SelectedIndex = (int)automation.Engine;
            HzBox.Text = settings.InferenceHz.ToString();
            TrackIouBox.Text = settings.TrackIou.ToString();
            MissingBox.Text = settings.MissingFrames.ToString();
            XBox.Text = settings.RoiX.ToString();
            YBox.Text = settings.RoiY.ToString();
            WidthBox.Text = settings.RoiWidth.ToString();
            HeightBox.Text = settings.RoiHeight.ToString();
            ClassBox.Text = "0";
            ProductBox.ItemsSource = products;
            ProductBox.SelectedIndex = products.Length > 0 ? 0 : -1;
            foreach (var map in settings.Mappings)
            {
                _mappings.Add(new MappingRow(map.ClassId, map.ProductId,
                    products.FirstOrDefault(product => product.Id == map.ProductId)?.Name ?? "产品已移出库"));
            }

            MappingGrid.ItemsSource = _mappings;
            UpdateModelText();
        }

        private void UpdateModelText()
        {
            ModelText.Text = $"{_model.ModelPath}\n输入 {_model.InputSize} · {_model.Task}"
                + $" · 置信度 {_model.Confidence:P1} · NMS IoU {_model.Iou:F2}";
        }

        private void EditModel_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new YoloSettingsWindow(_model, false) { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                ReplaceModel(dialog.ResultSettings!);
            }
        }

        private void CopyModel_Click(object sender, RoutedEventArgs e)
        {
            ReplaceModel(JsonSerializer.Deserialize<YoloSettings>(JsonSerializer.Serialize(_manual))!);
        }

        private void ReplaceModel(YoloSettings model)
        {
            if (_model.ModelPath != model.ModelPath || _model.LabelsPath != model.LabelsPath
                || _model.Task != model.Task)
            {
                _mappings.Clear();
                ErrorText.Text = "模型或类别表已更换，请重新添加并核对类别映射。";
            }

            _model = model;
            UpdateModelText();
        }

        private void AddMapping_Click(object sender, RoutedEventArgs e)
        {
            if (!int.TryParse(ClassBox.Text, out int classId) || classId < 0
                || ProductBox.SelectedItem is not ProductProfile product)
            {
                ErrorText.Text = "请填写非负类别编号并选择产品。";
                return;
            }

            var previous = _mappings.FirstOrDefault(map => map.ClassId == classId);
            if (previous is not null)
            {
                _mappings.Remove(previous);
            }

            _mappings.Add(new MappingRow(classId, product.Id, product.Name));
            ErrorText.Text = "";
        }

        private void RemoveMapping_Click(object sender, RoutedEventArgs e)
        {
            if (MappingGrid.SelectedItem is MappingRow row)
            {
                _mappings.Remove(row);
            }
        }

        private void Apply_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var settings = new YoloAutomationSettings
                {
                    Model = _model,
                    InferenceHz = double.Parse(HzBox.Text),
                    TrackIou = double.Parse(TrackIouBox.Text),
                    MissingFrames = int.Parse(MissingBox.Text),
                    RoiX = double.Parse(XBox.Text),
                    RoiY = double.Parse(YBox.Text),
                    RoiWidth = double.Parse(WidthBox.Text),
                    RoiHeight = double.Parse(HeightBox.Text),
                    Mappings = _mappings.Select(map => new YoloProductMapping(map.ClassId, map.ProductId)).ToList()
                };
                var engine = (RecognitionEngine)EngineBox.SelectedIndex;
                settings.Validate(false);
                if (engine != RecognitionEngine.Contour)
                {
                    YoloProductPipeline.ValidateProducts(new AutomationSettings { Yolo = settings }, _products);
                    settings.ExpectedModelSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_model.ModelPath)));
                    string labels = string.IsNullOrWhiteSpace(_model.LabelsPath)
                        ? "" : File.ReadAllText(_model.LabelsPath).TrimStart('\uFEFF');
                    settings.ExpectedLabelsSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(labels)));
                }

                ResultSettings = settings;
                ResultEngine = engine;
                DialogResult = true;
            }
            catch (Exception ex)
            {
                ErrorText.Text = ex.Message;
            }
        }
    }
}
