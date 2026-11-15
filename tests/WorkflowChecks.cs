using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using DigitalTwinIndustrialAutomationPlatform.Recognition;

internal static class WorkflowChecks
{
    /// <summary>验证驻留去重、启动清空、类别抖动和真实 TCP 分帧/状态关联。</summary>
    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool value)
        {
            if (!value)
            {
                throw new Exception("分拣闭环专项检查失败：" + checks);
            }

            checks++;
        }

        var gate = new ArrivalGate(2);
        var product = Guid.NewGuid();
        Check(!gate.Observe(false, product));
        Check(!gate.Observe(false, product));
        Check(!gate.Observe(true, null));
        Check(!gate.Observe(true, null));
        Check(!gate.Observe(false, product));
        var first = gate.ItemId;
        Check(gate.Observe(false, product));
        Check(!gate.Observe(false, product));
        Check(!gate.Observe(false, null));
        Check(gate.ItemId == first);
        gate.Observe(true, null);
        gate.Observe(true, null);
        gate.Observe(false, product);
        Check(gate.ItemId != first);
        Check(gate.Observe(false, product));

        foreach (string scenario in new[]
        {
            "completed", "busy", "failed", "timeout", "completion_timeout", "order", "disconnect",
            "malformed", "cancel"
        })
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var settings = new AutomationSettings
                {
                    Host = "127.0.0.1",
                    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                    FeedbackTimeoutSeconds = 1,
                    CompletionTimeoutSeconds = 1
                };
                using var robot = new TcpRobotClient();
                var accept = listener.AcceptTcpClientAsync();
                await robot.ConnectAsync(settings, default);
                using var peer = await accept;
                var run = Guid.NewGuid();
                var item = Guid.NewGuid();
                settings.RequireRobotFeedback = true;
                var decision = new RecognitionDecision(RecognitionStatus.Recognized,
                    new ProductProfile { Name = "测试产品" }, 10, 20, 0, 0, "测试");
                await robot.SendAsync(run, 7, decision, settings, default, item);
                using var reader = new StreamReader(peer.GetStream(), Encoding.UTF8, false, 1024, true);
                using var request = JsonDocument.Parse((await reader.ReadLineAsync())!);
                Check(request.RootElement.GetProperty("version").GetInt32() == 2
                    && request.RootElement.GetProperty("itemId").GetGuid() == item);
                var states = new List<string>();
                using var cancellation = new CancellationTokenSource();
                var waiting = robot.WaitForCompletionAsync(run, 7, item, settings, state =>
                {
                    states.Add(state);
                    return Task.CompletedTask;
                }, cancellation.Token);
                string Feedback(string status, Guid identity)
                {
                    return JsonSerializer.Serialize(new
                    {
                        type = "robot_feedback", version = 2, runId = run,
                        sequence = 7, itemId = identity, status
                    }) + "\n";
                }

                if (scenario == "cancel")
                {
                    cancellation.Cancel();
                }
                else if (scenario == "malformed")
                {
                    await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes("invalid\n"));
                }
                else if (scenario == "completion_timeout")
                {
                    await peer.GetStream().WriteAsync(Encoding.UTF8.GetBytes(Feedback("accepted", item)));
                }
                else if (scenario == "disconnect")
                {
                    peer.Close();
                }
                else if (scenario != "timeout")
                {
                    string payload = Feedback("completed", Guid.NewGuid());
                    if (scenario == "completed")
                    {
                        payload += Feedback("accepted", item) + Feedback("executing", item);
                    }

                    payload += Feedback(scenario == "order" ? "completed" : scenario, item);
                    var bytes = Encoding.UTF8.GetBytes(payload);
                    await peer.GetStream().WriteAsync(bytes.AsMemory(0, 11));
                    await peer.GetStream().WriteAsync(bytes.AsMemory(11));
                }

                try
                {
                    string outcome = await waiting.WaitAsync(TimeSpan.FromSeconds(3));
                    Check(scenario == "completed" && outcome == "机器人已完成"
                        && states.Count == 4);
                }
                catch (Exception ex) when (ex is IOException or TimeoutException
                    or JsonException or OperationCanceledException)
                {
                    Check(scenario != "completed");
                }
            }
            finally
            {
                listener.Stop();
            }
        }

        return checks;
    }
}
