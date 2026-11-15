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
    /// <summary>由设备适配器提供已消抖的到料电平；读取失败应抛出异常并停止运行。</summary>
    public interface IArrivalSignal
    {
        bool IsOccupied(CancellationToken token);
    }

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
    )
    {
        public Guid? ItemId { get; init; }
        public string WorkflowState { get; init; } = "等待到料";
        public string ExecutionDomain { get; init; } = "RobotTcp";
    }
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
    )
    {
        public string ItemId { get; init; } = "—";
    }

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
            IRobotClient robot,
            string logPath,
            Func<AutomaticSample, NativeImage, RecognitionFrame, Task> report,
            CancellationToken token,
            ShutdownCoordinator? writes = null,
            Action<string>? progress = null,
            IArrivalSignal? arrivalSignal = null
        )
        {
            settings = JsonSerializer.Deserialize<AutomationSettings>(JsonSerializer.Serialize(settings))!;
            profiles = JsonSerializer.Deserialize<ProductProfile[]>(JsonSerializer.Serialize(profiles))!;
            return Task.Run(async () =>
            {
                settings.Validate();
                settings.UseTwinSimulation = robot.ExecutionDomain == "TwinSimulation";
                if (robot.ExecutionDomain == "TwinSimulation")
                {
                    settings.RequireRobotFeedback = true;
                }
                if (profiles.Count == 0)
                {
                    throw new ArgumentException("请先建立或加载产品类。");
                }

                ProductPipeline.ValidateRecognitionProfiles(profiles);
                using var yolo = settings.Engine == RecognitionEngine.Contour
                    ? null : new YoloProductPipeline(settings, profiles);
                using var source = sourceFactory();
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(logPath))!);
                using var log = new StreamWriter(logPath, false, new UTF8Encoding(false))
                {
                    AutoFlush = true
                };
                var runId = Guid.NewGuid();
                var trace = new RunTrace(logPath, runId, profiles, settings, modelMetadata: yolo?.Metadata);
                long sequence = 0;
                var arrival = new ArrivalGate(settings.StableFrames);
                double? arrivalSince = null;
                var clock = Stopwatch.StartNew();
                double nextDue = 0;
                var intervalMs = 1000.0 / (yolo is null ? settings.SamplingHz : settings.Yolo.InferenceHz);
                var stableTimeoutSeconds = Math.Max(10,
                    (settings.StableFrames + (yolo is null ? 0 : settings.Yolo.MissingFrames) + 1)
                    * intervalMs / 1000 * 2);
                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (!robot.IsConnected)
                        {
                            throw new IOException("机器人连接已断开，自动识别停止。请重新连接后再开始。");
                        }

                        // 持续读帧以丢弃旧帧；只有达到采样时刻才测量和发送，不积压分析任务。
                        if (source is ISequentialFrameSource)
                        {
                            double remaining = nextDue - clock.Elapsed.TotalMilliseconds;
                            if (remaining > 0)
                            {
                                await Task.Delay(TimeSpan.FromMilliseconds(remaining), token).ConfigureAwait(false);
                            }
                        }

                        using var frame = source.Capture(token);
                        if (source is ISequentialFrameSource && (frame.Width != profiles[0].ImageWidth
                            || frame.Height != profiles[0].ImageHeight))
                        {
                            throw new InvalidDataException("回放帧分辨率与产品档案不一致，请使用相同尺寸的样例序列。");
                        }
                        if (source is not ISequentialFrameSource && clock.Elapsed.TotalMilliseconds < nextDue)
                        {
                            await Task.Delay(1, token).ConfigureAwait(false);
                            continue;
                        }

                        var capturedAt = DateTimeOffset.Now;
                        var watch = Stopwatch.StartNew();
                        using var result = source is ISimulationFrameSource { IsOccupied: false }
                            ? new RecognitionFrame(frame.Clone(), new RecognitionDecision(
                                RecognitionStatus.InvalidTarget, null, null, null, null, null,
                                "沙盘仿真空场，等待下一件产品") { Method = settings.Engine.ToString() }) { IsEmpty = true }
                            : yolo is null
                            ? ProductPipeline.Recognize(frame, profiles, settings, token)
                            : yolo.Recognize(frame, token);
                        token.ThrowIfCancellationRequested();
                        string? message = null;
                        string state = arrival.ItemId is null ? "等待清空/到料" : "等待离场（去重）";
                        Exception? fault = null;
                        bool empty = arrivalSignal is null
                            ? result.IsEmpty
                            : !arrivalSignal.IsOccupied(token);
                        bool triggered = arrival.Observe(empty, result.Decision.Product?.Id,
                            result.Decision.Yolo?.SelectedTrackId);
                        if (arrival.ItemId is Guid itemId)
                        {
                            trace.Observe(itemId, sequence + 1, capturedAt, frame, result, triggered);
                        }
                        if (arrival.ItemId is not null && arrivalSince is null)
                        {
                            arrivalSince = clock.Elapsed.TotalSeconds;
                        }
                        else if (arrival.ItemId is null)
                        {
                            arrivalSince = null;
                        }

                        bool unstable = !triggered && arrival.IsArmed && arrivalSince.HasValue
                            && clock.Elapsed.TotalSeconds - arrivalSince.Value > stableTimeoutSeconds;
                        if (unstable)
                        {
                            fault = new InvalidOperationException(
                                $"到料 {stableTimeoutSeconds:F0} 秒后仍无法得到稳定识别，请处理产品。");
                            state = "异常待处理：" + fault.Message;
                        }
                        if (triggered)
                        {
                            try
                            {
                                if (result.Decision.Status != RecognitionStatus.Recognized)
                                {
                                    throw new InvalidOperationException("到料后识别失败：" + result.Decision.Description);
                                }

                                // 先记录发送意图，断电或半包失败时也能追溯可能已执行的产品。
                                if (robot is IRobotPreviewSink preview)
                                {
                                    preview.SetPreview(SortingTelemetryPublisher.EncodePreview(result.Image.ToBitmapSource()));
                                }

                                await log.WriteLineAsync(JsonSerializer.Serialize(new
                                {
                                    Type = "send_intent", RunId = runId, Sequence = sequence + 1,
                                    arrival.ItemId, Time = DateTimeOffset.UtcNow
                                })).ConfigureAwait(false);
                                message = await robot.SendAsync(runId, sequence + 1,
                                    result.Decision, settings, token,
                                    settings.RequireRobotFeedback ? arrival.ItemId : null).ConfigureAwait(false);
                                state = robot.ExecutionDomain == "TwinSimulation"
                                    ? "已提交沙盘，等待仿真完成" : "已写入 TCP（未确认执行）";
                                trace.State(state, settings.RequireRobotFeedback
                                    ? ItemOutcome.Observing : ItemOutcome.Sent, true);
                                if (settings.RequireRobotFeedback)
                                {
                                    state = await robot.WaitForCompletionAsync(runId, sequence + 1,
                                        arrival.ItemId!.Value, settings, async status =>
                                        {
                                            trace.State(status, status == robot.CompletionText
                                                ? ItemOutcome.Completed : ItemOutcome.Observing, true);
                                            await log.WriteLineAsync(JsonSerializer.Serialize(new
                                            {
                                                Type = "robot_state", RunId = runId,
                                                Sequence = sequence + 1, arrival.ItemId,
                                                Time = DateTimeOffset.UtcNow, State = status
                                            })).ConfigureAwait(false);
                                            progress?.Invoke(status);
                                        }, token).ConfigureAwait(false);
                                }
                            }
                            catch (Exception ex)
                            {
                                fault = ex;
                                state = "异常待处理（发送或执行结果可能未知）：" + ex.Message;
                            }
                        }

                        var sample = new AutomaticSample(runId, ++sequence, capturedAt, result.Decision,
                            message is not null, message, watch.Elapsed.TotalMilliseconds)
                        {
                            ItemId = arrival.ItemId,
                            WorkflowState = state,
                            ExecutionDomain = robot.ExecutionDomain
                        };
                        if (triggered || fault is not null)
                        {
                            trace.State(state, fault is not null
                                ? token.IsCancellationRequested ? ItemOutcome.Unknown : ItemOutcome.Failed
                                : settings.RequireRobotFeedback ? ItemOutcome.Completed : ItemOutcome.Sent,
                                message is not null, watch.Elapsed.TotalMilliseconds);
                        }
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
                        if (fault is not null)
                        {
                            robot.Disconnect();
                            if (token.IsCancellationRequested)
                            {
                                throw new OperationCanceledException(token);
                            }

                            throw new InvalidOperationException(state, fault);
                        }
                        nextDue += intervalMs;
                        if (nextDue <= clock.Elapsed.TotalMilliseconds)
                        {
                            nextDue = (Math.Floor(clock.Elapsed.TotalMilliseconds / intervalMs) + 1) * intervalMs;
                        }
                    }
                }
                catch (FrameSequenceEndedException)
                {
                    trace.Stop("图片序列已结束，未完成识别的件待核对。");
                    await log.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        Type = "run_finished", RunId = runId, Sequence = sequence,
                        Time = DateTimeOffset.UtcNow, State = "图片序列回放结束"
                    })).ConfigureAwait(false);
                    progress?.Invoke("图片序列回放结束");
                }
                catch (Exception ex)
                {
                    trace.Stop("运行终止，结果待核对：" + ex.Message);
                    // 设备读取、取消或业务失败均保留终止事件；不自动恢复未知执行结果。
                    await log.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        Type = "run_stopped", RunId = runId, Sequence = sequence,
                        arrival.ItemId, Time = DateTimeOffset.UtcNow,
                        State = token.IsCancellationRequested ? "已取消，请现场确认" : "异常待处理",
                        Error = ex.Message
                    })).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    await robot.EndRunAsync(settings, token).ConfigureAwait(false);
                }
            }, token);
        }
    }
}
