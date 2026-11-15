using System.IO;
using DigitalTwinIndustrialAutomationPlatform.Interop;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    /// <summary>仿真输入显式区分空场与到料，空场不调用视觉模型生成虚假检测。</summary>
    public interface ISimulationFrameSource : ISequentialFrameSource
    {
        bool IsOccupied { get; }
    }

    /// <summary>循环读取当前产品库原图；每件前后保留足够空场，不占用相机设备。</summary>
    public sealed class ProductSampleFrameSource : ISimulationFrameSource
    {
        private readonly string[] _paths;
        private readonly int _emptyFrames;
        private readonly int _cycleFrames;
        private readonly NativeImage _empty;
        private NativeImage? _sample;
        private int _loadedIndex = -1;
        private long _position;
        private bool _disposed;
        public bool IsOccupied { get; private set; }

        public ProductSampleFrameSource(IReadOnlyList<ProductEntry> products, int stableFrames)
        {
            if (products.Count == 0 || stableFrames is < 1 or > 20)
            {
                throw new ArgumentException("沙盘仿真需要至少一个已加载产品及有效稳定帧数。");
            }

            _paths = products.Select(product => Path.Combine(
                product.DirectoryPath, product.Profile.OriginalImage)).ToArray();
            foreach (string path in _paths)
            {
                if (!File.Exists(path))
                {
                    throw new FileNotFoundException("沙盘仿真找不到产品原图，请重新加载产品档案。", path);
                }
            }

            int width = products[0].Profile.ImageWidth;
            int height = products[0].Profile.ImageHeight;
            _empty = NativeImage.FromPixels(
                Enumerable.Repeat((byte)255, checked(width * height * 3)).ToArray(), width, height, 3);
            _emptyFrames = stableFrames + 1;
            _cycleFrames = _emptyFrames + stableFrames + 2;
        }

        public NativeImage Capture(CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            int productIndex = (int)((_position / _cycleFrames) % _paths.Length);
            IsOccupied = _position % _cycleFrames >= _emptyFrames;
            _position++;
            if (!IsOccupied)
            {
                return _empty.Clone();
            }

            if (_loadedIndex != productIndex)
            {
                _sample?.Dispose();
                _sample = null;
                _loadedIndex = -1;
                _sample = NativeImage.Decode(File.ReadAllBytes(_paths[productIndex]));
                _loadedIndex = productIndex;
            }

            token.ThrowIfCancellationRequested();
            return _sample!.Clone();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _sample?.Dispose();
            _empty.Dispose();
        }
    }

    /// <summary>启动校验与实际采样共用输入选择规则，沙盘默认直接使用产品库仿真。</summary>
    public static class AutomationInput
    {
        public static bool RequiresCamera(AutomationSettings settings)
        {
            return !settings.UseTwinSimulation && !settings.UseImageSequence;
        }

        public static IProductFrameSource Create(AutomationSettings settings,
            IReadOnlyList<ProductEntry> products, Func<IProductFrameSource> cameraFactory)
        {
            if (settings.UseImageSequence)
            {
                return new ImageSequenceSource(settings.ImageSequenceDirectory);
            }

            if (settings.UseTwinSimulation)
            {
                return new ProductSampleFrameSource(products, settings.StableFrames);
            }

            return cameraFactory();
        }
    }
}
