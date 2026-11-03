using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Runtime.Versioning;
using DigitalTwinIndustrialAutomationPlatform.Interop;
using DigitalTwinIndustrialAutomationPlatform.Services;
using DigitalTwinIndustrialAutomationPlatform.Cameras;
using DigitalTwinIndustrialAutomationPlatform.Models;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public interface IProductFrameSource : IDisposable
    {
        /// <summary>
        /// 获取一幅供产品测量使用的独立图像。
        /// </summary>
        /// <remarks>
        /// 实现应响应取消请求；返回图像的释放责任属于调用方，帧源本身由采样流程统一释放。
        /// </remarks>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        NativeImage Capture(CancellationToken token);
    }

    [SupportedOSPlatform("windows")]
    public sealed class ProductCameraSource : IProductFrameSource
    {
        private readonly NativeCamera _camera;

        /// <summary>
        /// 使用当前设备选择创建产品采样帧源。
        /// </summary>
        /// <remarks>
        /// 通过相机工厂重新核验稳定标识，并请求本次产品识别所需的图像分辨率。
        /// </remarks>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="width">希望设置的图像宽度，单位为像素；零表示保留相机默认设置。</param>
        /// <param name="height">希望设置的图像高度，单位为像素；零表示保留相机默认设置。</param>
        public ProductCameraSource(ProcessingSettings settings, int width, int height)
        {
            _camera = CameraCaptureFactory.Open(settings, width, height);
        }

        /// <summary>
        /// 读取相机图像并在前后检查取消请求。
        /// </summary>
        /// <remarks>
        /// 若取帧后已经收到取消，立即释放新图像；避免退出过程中向上层交付不再需要的帧。
        /// </remarks>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <returns>由调用方负责释放的新原生图像对象。</returns>
        public NativeImage Capture(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var frame = _camera.Capture();
            try
            {
                token.ThrowIfCancellationRequested();
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 关闭产品采样帧源持有的原生相机。
        /// </summary>
        /// <remarks>
        /// 由采样流程退出时调用，与创建相机的工作线程使用同一资源生命周期。
        /// </remarks>
        public void Dispose()
        {
            _camera.Dispose();
        }
    }

    /// <summary>
    /// 记录一次已经完成的自动采样结果。
    /// </summary>
    /// <remarks>
    /// 同一次采样的发送情况、测量结论和耗时一起落盘，便于与机器人接收的序号关联。
    /// </remarks>
    /// <param name="RunId">本次运行的唯一标识。</param>
    /// <param name="Sequence">运行内递增的采样序号。</param>
    /// <param name="Time">本次有效取样发生的时间。</param>
    /// <param name="Decision">产品识别结论与对应几何特征。</param>
    /// <param name="Sent">是否已成功写入机器人网络流。</param>
    /// <param name="Message">实际发送的完整消息；未发送时为空。</param>
    /// <param name="ElapsedMs">从采样分析到结果记录的处理耗时，单位为毫秒。</param>
    public sealed record AutomaticSample(
        Guid RunId,
        long Sequence,
        DateTimeOffset Time,
        RecognitionDecision Decision,
        bool Sent,
        string? Message,
        double ElapsedMs
    );
    /// <summary>
    /// 构造用于界面表格展示的一条运行记录。
    /// </summary>
    /// <remarks>
    /// 字段已经转换为展示文本，完整原始记录仍以逐条日志形式保存在磁盘。
    /// </remarks>
    /// <param name="Sequence">本次采样序号。</param>
    /// <param name="Time">格式化后的采样时间。</param>
    /// <param name="Product">识别到的产品名称或无匹配提示。</param>
    /// <param name="Area">格式化后的目标面积。</param>
    /// <param name="Perimeter">格式化后的目标周长。</param>
    /// <param name="Result">本次识别状态说明。</param>
    /// <param name="SendState">是否发送及发送结果的显示文字。</param>
    public sealed record RunRow(
        long Sequence,
        string Time,
        string Product,
        string Area,
        string Perimeter,
        string Result,
        string SendState
    );

    public static class AutomaticRecognition
    {
        /// <summary>
        /// 运行定频采样、产品识别、条件发送和逐条日志记录。
        /// </summary>
        /// <remarks>
        /// 持续读取设备帧以丢弃过期图像，只在到达采样时刻测量；唯一识别后发送报文，完成的采样均先落盘再回调界面。
        /// </remarks>
        /// <param name="sourceFactory">创建本次采样帧源的工厂回调。</param>
        /// <param name="profiles">本次识别使用的产品档案快照集合。</param>
        /// <param name="settings">本次操作使用的处理或运行参数。</param>
        /// <param name="robot">已经建立连接的机器人通信客户端。</param>
        /// <param name="logPath">本次运行日志的完整文件路径。</param>
        /// <param name="report">每次完整采样落盘后通知上层的异步回调。</param>
        /// <param name="token">用于中止等待或后台工作的取消令牌。</param>
        /// <param name="writes">可选的退出写入协调器，用于等待日志持久化完成。</param>
        /// <returns>表示该异步流程完成、取消或失败的任务。</returns>
        public static Task RunAsync(
            Func<IProductFrameSource> sourceFactory,
            IReadOnlyList<ProductProfile> profiles,
            AutomationSettings settings,
            TcpRobotClient robot,
            string logPath,
            Func<AutomaticSample, NativeImage, RecognitionFrame, Task> report,
            CancellationToken token,
            ShutdownCoordinator? writes = null
        )
        {
            return Task.Run(async () =>
            {
                settings.Validate();
                if (profiles.Count == 0)
                {
                    throw new ArgumentException("请先建立或加载产品类。");
                }

                ProductPipeline.ValidateRecognitionProfiles(profiles);
                using var source = sourceFactory();
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
                using var log = new StreamWriter(logPath, false, new UTF8Encoding(false))
                {
                    AutoFlush = true
                };
                var runId = Guid.NewGuid();
                long sequence = 0;
                var clock = Stopwatch.StartNew();
                double nextDue = 0;
                var intervalMs = 1000.0 / settings.SamplingHz;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (!robot.IsConnected)
                    {
                        throw new IOException("机器人连接已断开，自动识别停止。请重新连接后再开始。");
                    }

                    // 持续读帧以丢弃旧帧；只有达到采样时刻才测量和发送，不积压分析任务。
                    using var frame = source.Capture(token);
                    if (clock.Elapsed.TotalMilliseconds < nextDue)
                    {
                        await Task.Delay(1, token).ConfigureAwait(false);
                        continue;
                    }

                    var capturedAt = DateTimeOffset.Now;
                    var watch = Stopwatch.StartNew();
                    using var result = ProductPipeline.Recognize(frame, profiles, settings, token);
                    token.ThrowIfCancellationRequested();
                    string? message = null;
                    if (result.Decision.Status == RecognitionStatus.Recognized)
                    {
                        message = await robot.SendAsync(runId, sequence + 1, result.Decision, settings, token).ConfigureAwait(false);
                    }

                    var sample = new AutomaticSample(runId, ++sequence, capturedAt, result.Decision, message is not null, message, watch.Elapsed.TotalMilliseconds);
                    // 每次完成的采样均落盘；UI 仅保留最近记录。
                    var line = JsonSerializer.Serialize(sample);
                    if (writes is null)
                    {
                        await log.WriteLineAsync(line).ConfigureAwait(false);
                    }
                    else
                    {
                        await writes.RunWriteAsync(() => log.WriteLineAsync(line)).ConfigureAwait(false);
                    }

                    await report(sample, frame, result).ConfigureAwait(false);
                    nextDue += intervalMs;
                    if (nextDue <= clock.Elapsed.TotalMilliseconds)
                    {
                        nextDue = (Math.Floor(clock.Elapsed.TotalMilliseconds / intervalMs) + 1) * intervalMs;
                    }
                }
            }, token);
        }
    }
}
