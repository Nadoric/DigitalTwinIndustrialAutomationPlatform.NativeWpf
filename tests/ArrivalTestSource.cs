using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

/// <summary>每次读取跨过采样周期，先提供空场，再提供持续停留的目标。</summary>
internal sealed class ArrivalTestSource(NativeImage image, int emptyFrames) : IProductFrameSource
{
    private int _frames;
    public bool Disposed { get; private set; }

    public NativeImage Capture(CancellationToken token)
    {
        token.WaitHandle.WaitOne(110);
        token.ThrowIfCancellationRequested();
        if (++_frames <= emptyFrames)
        {
            return NativeImage.FromPixels(
                Enumerable.Repeat((byte)255, image.Width * image.Height * 3).ToArray(),
                image.Width, image.Height, 3);
        }

        return image.Clone();
    }

    public void Dispose()
    {
        Disposed = true;
    }
}
