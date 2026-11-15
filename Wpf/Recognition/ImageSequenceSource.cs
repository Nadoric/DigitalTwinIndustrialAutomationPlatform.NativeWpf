using System.IO;
using DigitalTwinIndustrialAutomationPlatform.Interop;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    /// <summary>有穷图片回放按采样时刻读取，保留序列内每一帧。</summary>
    public interface ISequentialFrameSource : IProductFrameSource
    {
    }

    public sealed class FrameSequenceEndedException : Exception
    {
    }

    public sealed class ImageSequenceSource : ISequentialFrameSource
    {
        private readonly string[] _files;
        private int _index;

        public ImageSequenceSource(string directory)
        {
            if (!Directory.Exists(directory))
            {
                throw new DirectoryNotFoundException("请先选择图片序列目录。");
            }

            _files = Directory.EnumerateFiles(directory)
                .Where(path => new[] { ".png", ".jpg", ".jpeg", ".bmp", ".tif", ".tiff" }
                    .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase).ToArray();
            if (_files.Length == 0)
            {
                throw new ArgumentException("目录内没有支持的图片，请按 0001、0002 等文件名排列回放顺序。");
            }
        }

        public NativeImage Capture(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (_index == _files.Length)
            {
                throw new FrameSequenceEndedException();
            }

            byte[] bytes = File.ReadAllBytes(_files[_index++]);
            token.ThrowIfCancellationRequested();
            return NativeImage.Decode(bytes);
        }

        public void Dispose()
        {
        }
    }
}
