using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DigitalTwinIndustrialAutomationPlatform.Interop;

namespace DigitalTwinIndustrialAutomationPlatform.Recognition
{
    /// <summary>只控制追溯图片的保留，业务记录与参数快照长期保留。</summary>
    public sealed class HistorySettings
    {
        public bool SaveImages { get; set; } = true;
        public int RetentionDays { get; set; } = 30;
        public int ImageLimitMb { get; set; } = 512;

        public void Validate()
        {
            if (RetentionDays is < 1 or > 3650 || ImageLimitMb is < 1 or > 102400)
            {
                throw new ArgumentException("图片保留天数须为 1～3650，容量须为 1～102400 MB。");
            }
        }

        public static HistorySettings Load()
        {
            try
            {
                var path = Path.Combine(RunHistory.DefaultDirectory, "history-settings.json");
                var settings = File.Exists(path)
                    ? JsonSerializer.Deserialize<HistorySettings>(File.ReadAllText(path)) ?? new()
                    : new HistorySettings();
                settings.Validate();
                return settings;
            }
            catch (Exception ex) when (ex is IOException or JsonException
                or UnauthorizedAccessException or ArgumentException)
            {
                return new();
            }
        }

        public void Save()
        {
            Validate();
            RunHistory.WriteJson(Path.Combine(RunHistory.DefaultDirectory, "history-settings.json"), this);
        }
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ItemOutcome
    {
        Observing,
        Sent,
        Completed,
        Failed,
        Unknown
    }

    /// <summary>每件产品一条可原子替换的追溯快照；日志另行保留完整状态事件。</summary>
    public sealed record HistoryItem
    {
        public int SchemaVersion { get; init; } = 1;
        public Guid RunId { get; init; }
        public Guid? ItemId { get; init; }
        public long Sequence { get; init; }
        public DateTimeOffset Time { get; init; }
        public DateTimeOffset UpdatedAt { get; init; }
        public string Product { get; init; } = "未确定";
        public Guid? ProductId { get; init; }
        public bool Recognized { get; init; }
        public bool Sent { get; init; }
        public ItemOutcome Outcome { get; init; }
        public string State { get; init; } = "到料，等待稳定识别";
        public double? Area { get; init; }
        public double? Perimeter { get; init; }
        public string Method { get; init; } = "Contour";
        public YoloEvidence? Yolo { get; init; }
        public double ElapsedMs { get; init; }
        public string Endpoint { get; init; } = "旧日志未记录";
        public string ContextHash { get; init; } = "旧日志未记录";
        public string? OriginalImage { get; init; }
        public string? AnnotatedImage { get; init; }
        public string ImageNote { get; init; } = "旧日志无图片";
        public bool LegacySample { get; init; }
        public string ExecutionDomain { get; init; } = "RobotTcp";
        [JsonIgnore]
        public string DirectoryPath { get; init; } = "";
        [JsonIgnore]
        public string OutcomeText => Outcome switch
        {
            ItemOutcome.Sent => "已发送，未确认完成",
            ItemOutcome.Completed => ExecutionDomain == "TwinSimulation" ? "沙盘仿真完成" : "机器人确认完成",
            ItemOutcome.Failed => "异常待处理",
            ItemOutcome.Unknown => "结果未知",
            _ => "待识别/待确认"
        };
        [JsonIgnore]
        public string TimeText => Time.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
        [JsonIgnore]
        public string Identity => ItemId?.ToString("N") ?? "旧版采样（非件数）";
    }

    public sealed record HistoryQuery(DateTimeOffset? From, DateTimeOffset? Until,
        string Product = "", string Endpoint = "", ItemOutcome? Outcome = null);

    public sealed record HistorySummary(int Items, int Recognized, int Sent, int Completed, int SimulationCompleted,
        int Failed, int TimedOut, int Unknown, int LegacySamples, double AverageElapsedMs)
    {
        public double RecognitionPercent => Items == 0 ? 0 : Recognized * 100.0 / Items;
    }

    public sealed record HistoryResult(HistoryItem[] Items, HistorySummary Summary, string[] Warnings);

    /// <summary>文件式追溯存储；查询在后台执行，损坏记录报告警告而不伪造统计。</summary>
    public static class RunHistory
    {
        public static string DefaultDirectory => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DigitalTwinIndustrialAutomationPlatform.NativeWpf", "run-logs");
        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

        internal static void WriteJson<T>(string path, T value)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false));
                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }

        /// <summary>流式读取旧日志；新运行优先使用逐件快照，避免采样和状态事件重复计数。</summary>
        public static HistoryResult Query(string directory, HistoryQuery query, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (query.From.HasValue && query.Until.HasValue && query.From >= query.Until)
            {
                throw new ArgumentException("结束时间必须晚于开始时间。");
            }

            var rows = new List<HistoryItem>();
            var warnings = new List<string>();
            if (Directory.Exists(directory))
            {
                foreach (string log in Directory.EnumerateFiles(directory, "*.jsonl"))
                {
                    token.ThrowIfCancellationRequested();
                    string trace = log + ".trace";
                    if (Directory.Exists(trace))
                    {
                        foreach (string path in Directory.EnumerateFiles(trace, "*.item.json"))
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                var item = JsonSerializer.Deserialize<HistoryItem>(File.ReadAllText(path))
                                    ?? throw new JsonException("记录为空");
                                if (item.SchemaVersion != 1 || item.RunId == Guid.Empty
                                    || item.ItemId is null || item.ItemId == Guid.Empty
                                    || item.Product is null || item.Endpoint is null || item.State is null
                                    || item.ContextHash is null || !double.IsFinite(item.ElapsedMs)
                                    || item.ElapsedMs < 0 || !Enum.IsDefined(item.Outcome))
                                {
                                    throw new JsonException("不支持的逐件记录");
                                }

                                rows.Add(item with { DirectoryPath = trace });
                            }
                            catch (Exception ex) when (IsReadError(ex))
                            {
                                warnings.Add(Path.GetFileName(path) + ": " + ex.Message);
                            }
                        }
                    }
                    else
                    {
                        ReadLegacy(log, rows, warnings, token);
                    }
                }
            }

            var filtered = rows.Where(item => (!query.From.HasValue || item.Time >= query.From)
                && (!query.Until.HasValue || item.Time < query.Until)
                && item.Product.Contains(query.Product, StringComparison.OrdinalIgnoreCase)
                && item.Endpoint.Contains(query.Endpoint, StringComparison.OrdinalIgnoreCase)
                && (!query.Outcome.HasValue || item.Outcome == query.Outcome))
                .OrderByDescending(item => item.Time).ToArray();
            var pieces = filtered.Where(item => !item.LegacySample).ToArray();
            var summary = new HistorySummary(pieces.Length, pieces.Count(item => item.Recognized),
                pieces.Count(item => item.Sent), pieces.Count(item => item.Outcome == ItemOutcome.Completed),
                pieces.Count(item => item.Outcome == ItemOutcome.Completed && item.ExecutionDomain == "TwinSimulation"),
                pieces.Count(item => item.Outcome == ItemOutcome.Failed),
                pieces.Count(item => item.State.Contains("超时", StringComparison.Ordinal)),
                pieces.Count(item => item.Outcome is ItemOutcome.Unknown or ItemOutcome.Observing),
                filtered.Length - pieces.Length,
                pieces.Where(item => item.ElapsedMs > 0).Select(item => item.ElapsedMs)
                    .DefaultIfEmpty(0).Average());
            return new(filtered, summary, warnings.ToArray());
        }

        private static bool IsReadError(Exception ex)
        {
            return ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException;
        }

        private static void ReadLegacy(string log, List<HistoryItem> rows,
            List<string> warnings, CancellationToken token)
        {
            var pieces = new Dictionary<(Guid, Guid), HistoryItem>();
            try
            {
                using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                string? line;
                int number = 0;
                while ((line = reader.ReadLine()) is not null)
                {
                    token.ThrowIfCancellationRequested();
                    number++;
                    try
                    {
                        using var document = JsonDocument.Parse(line);
                        if (document.RootElement.TryGetProperty("Type", out var type))
                        {
                            var value = document.RootElement;
                            if (value.TryGetProperty("RunId", out var runValue)
                                && runValue.TryGetGuid(out var eventRun)
                                && value.TryGetProperty("ItemId", out var itemValue)
                                && itemValue.ValueKind == JsonValueKind.String
                                && itemValue.TryGetGuid(out var eventItem))
                            {
                                var key = (eventRun, eventItem);
                                pieces.TryGetValue(key, out var previous);
                                DateTimeOffset eventTime = value.TryGetProperty("Time", out var timeValue)
                                    && timeValue.TryGetDateTimeOffset(out var time) ? time : default;
                                string state = value.TryGetProperty("State", out var stateValue)
                                    ? stateValue.GetString() ?? "结果未知" : "有发送意图，结果未知";
                                var updated = previous ?? new HistoryItem
                                {
                                    RunId = eventRun, ItemId = eventItem, Time = eventTime,
                                    UpdatedAt = eventTime, Outcome = ItemOutcome.Unknown
                                };
                                if (type.GetString() == "robot_state")
                                {
                                    updated = updated with
                                    {
                                        State = state, Sent = true,
                                        Outcome = state is "机器人已完成" or "沙盘仿真已完成"
                                            ? ItemOutcome.Completed : ItemOutcome.Unknown
                                    };
                                }
                                else if (previous is null || previous.Outcome is ItemOutcome.Unknown or ItemOutcome.Observing)
                                {
                                    updated = updated with { State = state, Outcome = ItemOutcome.Unknown };
                                }

                                pieces[key] = updated;
                            }

                            continue;
                        }

                        var sample = JsonSerializer.Deserialize<AutomaticSample>(line)
                            ?? throw new JsonException("采样为空");
                        if (sample.RunId == Guid.Empty || sample.Decision is null
                            || !double.IsFinite(sample.ElapsedMs) || sample.ElapsedMs < 0)
                        {
                            throw new JsonException("缺少采样身份");
                        }

                        var row = new HistoryItem
                        {
                            RunId = sample.RunId, ItemId = sample.ItemId, Sequence = sample.Sequence,
                            Time = sample.Time, UpdatedAt = sample.Time,
                            Product = sample.Decision.Product?.Name ?? "未确定",
                            ProductId = sample.Decision.Product?.Id,
                            Recognized = sample.Decision.Status == RecognitionStatus.Recognized,
                            Sent = sample.Sent, State = sample.WorkflowState,
                            Method = sample.Decision.Method, Yolo = sample.Decision.Yolo,
                            ExecutionDomain = sample.ExecutionDomain,
                            Area = sample.Decision.Area, Perimeter = sample.Decision.Perimeter,
                            ElapsedMs = sample.ElapsedMs, LegacySample = !sample.ItemId.HasValue,
                            Outcome = sample.WorkflowState.Contains("异常") ? ItemOutcome.Failed
                                : sample.WorkflowState is "机器人已完成" or "沙盘仿真已完成" ? ItemOutcome.Completed
                                : sample.Sent ? ItemOutcome.Sent : ItemOutcome.Unknown
                        };
                        if (sample.ItemId is Guid id)
                        {
                            var key = (sample.RunId, id);
                            if (!pieces.TryGetValue(key, out var previous)
                                || row.Outcome is ItemOutcome.Failed or ItemOutcome.Completed
                                || (row.Sent && !previous.Sent))
                            {
                                pieces[key] = row with
                                {
                                    Time = previous?.Time ?? row.Time,
                                    Sent = row.Sent || previous?.Sent == true,
                                    Recognized = row.Recognized || previous?.Recognized == true,
                                    Product = row.ProductId.HasValue ? row.Product : previous?.Product ?? row.Product,
                                    ProductId = row.ProductId ?? previous?.ProductId
                                };
                            }
                        }
                        else
                        {
                            rows.Add(row);
                        }
                    }
                    catch (JsonException)
                    {
                        warnings.Add($"{Path.GetFileName(log)} 第 {number} 行无效或未写完");
                    }
                }
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                warnings.Add(Path.GetFileName(log) + ": " + ex.Message);
            }

            rows.AddRange(pieces.Values);
        }

        /// <summary>只允许读取记录目录内的证据文件；已清理图片返回空路径。</summary>
        public static string? ImagePath(HistoryItem item, string? relative)
        {
            if (string.IsNullOrWhiteSpace(relative) || string.IsNullOrWhiteSpace(item.DirectoryPath)
                || Path.IsPathRooted(relative))
            {
                return null;
            }

            string root = Path.GetFullPath(item.DirectoryPath) + Path.DirectorySeparatorChar;
            string path = Path.GetFullPath(Path.Combine(root, relative));
            return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path)
                ? path : null;
        }

        public static string ReadContext(HistoryItem item)
        {
            string? path = ImagePath(item, "context.json");
            if (path is null)
            {
                return "旧记录没有独立参数快照。";
            }

            string context = File.ReadAllText(path);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)));
            if (hash != item.ContextHash)
            {
                throw new InvalidDataException("参数快照指纹不匹配，文件可能已被修改。");
            }

            return context;
        }

        /// <summary>CSV 使用 UTF-8 BOM，所有文本字段转义并防止被表格软件当作公式执行。</summary>
        public static void ExportCsv(string path, IEnumerable<HistoryItem> items)
        {
            string Cell(string value)
            {
                if (value.TrimStart().StartsWith('=') || value.TrimStart().StartsWith('+')
                    || value.TrimStart().StartsWith('-') || value.TrimStart().StartsWith('@'))
                {
                    value = "'" + value;
                }

                return "\"" + value.Replace("\"", "\"\"") + "\"";
            }

            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(true)))
                {
                    writer.WriteLine("到料时间,运行编号,件编号,产品,识别成功,已发送,结果,状态,耗时ms,执行端,参数指纹,图片说明,识别引擎,轨迹编号,模型类别,置信度,执行域");
                    foreach (var item in items)
                    {
                        var target = item.Yolo?.Targets.FirstOrDefault(
                            target => target.TrackId == item.Yolo.SelectedTrackId);
                        writer.WriteLine(string.Join(",", new[]
                        {
                            item.Time.ToString("O"), item.RunId.ToString(), item.Identity, item.Product,
                            item.Recognized.ToString(), item.Sent.ToString(), item.OutcomeText, item.State,
                            item.ElapsedMs.ToString("F2", CultureInfo.InvariantCulture), item.Endpoint,
                            item.ContextHash, item.ImageNote, item.Method,
                            target?.TrackId.ToString(CultureInfo.InvariantCulture) ?? "",
                            target?.Detection.ClassId.ToString(CultureInfo.InvariantCulture) ?? "",
                            target?.Detection.Confidence.ToString("F4", CultureInfo.InvariantCulture) ?? "",
                            item.ExecutionDomain
                        }.Select(Cell)));
                    }
                }

                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
        }
    }

    /// <summary>由自动采样线程串行调用，写入前保存参数快照，避免后续配方变更影响追溯。</summary>
    internal sealed class RunTrace
    {
        private readonly string _directory;
        private readonly string _root;
        private readonly HistorySettings _settings;
        private readonly string _hash;
        private readonly Guid _runId;
        private readonly string _endpoint;
        private readonly string _executionDomain;
        private HistoryItem? _current;

        public RunTrace(string logPath, Guid runId, IReadOnlyList<ProductProfile> products,
            AutomationSettings automation, HistorySettings? settings = null, object? modelMetadata = null)
        {
            _directory = logPath + ".trace";
            _root = Path.GetDirectoryName(Path.GetFullPath(logPath))!;
            _settings = settings ?? HistorySettings.Load();
            _settings.Validate();
            _runId = runId;
            _endpoint = automation.UseTwinSimulation ? "本机沙盘 / 命名管道" : automation.Host + ":" + automation.Port;
            _executionDomain = automation.UseTwinSimulation ? "TwinSimulation" : "RobotTcp";
            string context = JsonSerializer.Serialize(new
            {
                SchemaVersion = 1, RunId = runId, Time = DateTimeOffset.UtcNow,
                InputSource = automation.UseImageSequence ? "ImageSequence"
                    : automation.UseTwinSimulation ? "ProductSamples" : "Camera",
                Algorithm = automation.Engine == RecognitionEngine.Contour
                    ? "ContourAreaPerimeter/v3-gray-before-filter" : automation.Engine.ToString(),
                Model = modelMetadata ?? (object)"不适用：当前自动识别使用轮廓配方，未使用 YOLO",
                ApplicationVersion = Platform.PlatformInfo.Version,
                OpenCvVersion = NativeVision.OpenCvVersion, Automation = automation, Products = products
            });
            _hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(context)));
            Directory.CreateDirectory(_directory);
            File.WriteAllText(Path.Combine(_directory, "context.json"), context, new UTF8Encoding(false));
            try
            {
                PruneImages(0);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 图片维护失败不丢弃参数快照，下一次留存会记录具体图片错误。
            }
        }

        public void Observe(Guid id, long sequence, DateTimeOffset time,
            NativeImage original, RecognitionFrame result, bool decisive)
        {
            if (_current?.ItemId == id && !decisive)
            {
                return;
            }

            var decision = result.Decision;
            _current = new HistoryItem
            {
                RunId = _runId, ItemId = id, Sequence = sequence,
                Time = _current?.ItemId == id ? _current.Time : time,
                UpdatedAt = DateTimeOffset.UtcNow, Endpoint = _endpoint, ContextHash = _hash,
                ExecutionDomain = _executionDomain,
                Product = decision.Product?.Name ?? "未确定", ProductId = decision.Product?.Id,
                Area = decision.Area, Perimeter = decision.Perimeter,
                Method = decision.Method, Yolo = decision.Yolo,
                Recognized = decisive && decision.Status == RecognitionStatus.Recognized,
                ImageNote = _settings.SaveImages ? "尚未保存" : "已关闭图片留存"
            };
            Save();
            if (_settings.SaveImages)
            {
                try
                {
                    byte[] source = original.Encode(".png");
                    byte[] annotated = result.Image.Encode(".png");
                    long size = source.LongLength + annotated.LongLength;
                    if (!PruneImages(size))
                    {
                        _current = _current with { ImageNote = "图片容量不足，已保留业务记录" };
                    }
                    else
                    {
                        string stem = id.ToString("N") + "_" + sequence;
                        Directory.CreateDirectory(Path.Combine(_directory, "images"));
                        string sourceName = Path.Combine("images", stem + "_original.png");
                        string resultName = Path.Combine("images", stem + "_annotated.png");
                        File.WriteAllBytes(Path.Combine(_directory, sourceName), source);
                        File.WriteAllBytes(Path.Combine(_directory, resultName), annotated);
                        _current = _current with
                        {
                            OriginalImage = sourceName, AnnotatedImage = resultName,
                            ImageNote = "已保存；图片可能按保留策略清理"
                        };
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or InvalidOperationException or ArgumentException)
                {
                    _current = _current with { ImageNote = "图片保存失败：" + ex.Message };
                }

                Save();
            }
        }

        public void State(string state, ItemOutcome outcome, bool sent, double elapsedMs = 0)
        {
            if (_current is null)
            {
                return;
            }

            _current = _current with
            {
                UpdatedAt = DateTimeOffset.UtcNow, State = state, Outcome = outcome,
                Sent = sent || _current.Sent,
                ElapsedMs = elapsedMs > 0 ? elapsedMs : _current.ElapsedMs
            };
            Save();
        }

        public void Stop(string reason)
        {
            if (_current?.Outcome == ItemOutcome.Observing)
            {
                State(reason, ItemOutcome.Unknown, _current.Sent);
            }
        }

        private void Save()
        {
            RunHistory.WriteJson(Path.Combine(_directory, _current!.ItemId + ".item.json"), _current);
        }

        /// <summary>仅清理本应用追溯目录的 PNG 证据，保留 JSON 与当前物件图片。</summary>
        private bool PruneImages(long incoming)
        {
            var files = Directory.EnumerateDirectories(_root, "*.jsonl.trace")
                .SelectMany(path => Directory.Exists(Path.Combine(path, "images"))
                    ? Directory.EnumerateFiles(Path.Combine(path, "images"), "*.png") : [])
                .Select(path => new FileInfo(path)).OrderBy(file => file.LastWriteTimeUtc).ToArray();
            long bytes = files.Sum(file => file.Length);
            long limit = _settings.ImageLimitMb * 1024L * 1024L;
            foreach (var file in files)
            {
                bool active = _current?.ItemId is Guid id
                    && file.DirectoryName == Path.Combine(_directory, "images")
                    && file.Name.StartsWith(id.ToString("N"), StringComparison.OrdinalIgnoreCase);
                if (!active && (file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-_settings.RetentionDays)
                    || bytes + incoming > limit))
                {
                    try
                    {
                        long length = file.Length;
                        file.Delete();
                        bytes -= length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            return bytes + incoming <= limit;
        }
    }
}
