namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    public interface IRobotPreviewSink
    {
        void SetPreview(string? jpegBase64);
    }

    /// <summary>产品执行适配器；本机沙盘与既有 TCP 通知共享逐件状态机。</summary>
    public interface IRobotClient : IDisposable
    {
        bool IsConnected { get; }
        string ExecutionDomain { get; }
        string CompletionText { get; }
        Task ConnectAsync(AutomationSettings settings, CancellationToken token);
        Task PrepareAsync(IReadOnlyList<ProductProfile> products, AutomationSettings settings,
            CancellationToken token);
        Task EndRunAsync(AutomationSettings settings, CancellationToken token);
        Task<string> SendAsync(Guid runId, long sequence, RecognitionDecision decision,
            AutomationSettings settings, CancellationToken token, Guid? itemId = null);
        Task<string> WaitForCompletionAsync(Guid runId, long sequence, Guid itemId,
            AutomationSettings settings, Func<string, Task> progress, CancellationToken token);
        void Disconnect();
    }
}
