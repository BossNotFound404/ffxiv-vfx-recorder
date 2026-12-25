using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RoundTableStudio;

internal sealed record FanProbeSession(int ProcessId, DateTime StartedUtc, string Directory)
{
    internal const string Host = "ffxiv_dx11.exe";
    internal string Stem => FormattableString.Invariant($"draws-{ProcessId}-{StartedUtc.ToFileTimeUtc()}");
}

internal sealed record FanSequenceRequest(FanProbeSession Session, int Shot, string Token, string Report,
    bool Paced60 = false, bool AutoStart = false, int RequestedFrames = FanSequenceBridge.FrameCount, bool ManualStop = false)
{
    internal string ArmPath => Report + ".arm";
    // 0.8.0-dev: append ":ref" (manual takes on an extension that advertises referenceSupported).
    internal bool Reference { get; init; }
    // Diagnostic: also the experimental rule C stage window (":ref-stage").
    internal bool Stage { get; init; }
    // Diagnostic: every frame until the budget runs out (short takes), instead of sampling.
    internal bool Continuous { get; init; }
    internal string ReferenceSuffix => !Reference ? "" : (Stage ? ":ref-stage" : ":ref") + (Continuous ? "-burst" : "");
}

internal enum SequenceSignal { WaitingForEffect, Capturing }

internal sealed record FanSequenceRecording(FanSequenceRequest Request, string Status, string IndexSha256)
{
    internal int FrameCount { get; init; }
    internal string? StopReason { get; init; }
    internal bool CanExport => Status == "complete" || (!Request.Paced60 && Status == "fan_draw_budget_exhausted");
}

internal static class FanSequenceBridge
{
    internal const int FrameCount = 240;
    internal const int MaxFrames = 360;
    private const string Addon = "FFxivGreenScreenDrawProbe.addon64";
    private const string Profile = "GreenScreenDrawProbe.lab.ini";
    private const string ReadySuffix = ".json.ready.json";
    private const string NativeSchema = "fan-native-sequence-v1";
    private const string OperationSchema = "fan-native-operation-sequence-v2";
    internal const string PacedSamplingMode = "paced_qpc";
    internal static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan CaptureTimeout = TimeSpan.FromSeconds(90);
    internal const int TriggerTimeoutMs = 120_000;
    // From the first frame file on: 6 GB, the most the extension holds, took 72 seconds on a slow disk.
    internal static readonly TimeSpan WriteTimeout = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan PollDelay = TimeSpan.FromMilliseconds(120);

    internal static FanProbeSession CurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), FanProbeSession.Host, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("特效录制需要在 FFXIV 的 DX11 客户端中使用。");
        var modules = process.Modules.Cast<ProcessModule>().ToArray();
        var probe = Array.FindAll(modules, module => module.ModuleName.Equals(Addon, StringComparison.OrdinalIgnoreCase));
        if (probe.Length != 1 || !Array.Exists(modules, module => module.ModuleName.Equals("d3d11.dll", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("本次游戏没有载入可用的 ReShade 特效采集扩展。请配置扩展后重新启动游戏。");
        string profile = Path.Combine(Path.GetDirectoryName(probe[0].FileName)!, Profile);
        if (!File.Exists(profile)) throw new InvalidOperationException($"找不到采集扩展的设置文件。{profile}");
        return new(process.Id, process.StartTime.ToUniversalTime(), ReadReportDirectory(profile));
    }

    internal static string ReadReportDirectory(string profile)
    {
        string? directory = null;
        bool capture = false;
        var text = new UTF8Encoding(false, true).GetString(ReadFile(profile, 128 * 1024));
        using var reader = new StringReader(text.TrimStart('\uFEFF'));
        while (reader.ReadLine() is { } line)
        {
            line = line.Trim(' ', '\t', '\r');
            if (line.Length == 0 || line[0] is ';' or '#') continue;
            if (line[0] == '[')
            {
                if (line[^1] != ']') throw new InvalidDataException("采集扩展设置文件的分节无效。");
                capture = line[1..^1].Trim(' ', '\t').Equals("capture", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!capture) continue;
            int equals = line.IndexOf('=');
            if (equals < 0) throw new InvalidDataException("采集扩展设置文件有无效的设置项。");
            if (!line[..equals].Trim(' ', '\t').Equals("ReportDirectory", StringComparison.OrdinalIgnoreCase)) continue;
            if (directory != null) throw new InvalidDataException("采集扩展设置文件重复填写了报告目录。");
            directory = line[(equals + 1)..].Trim(' ', '\t');
        }
        if (directory == null || !Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("请在采集扩展设置中填写已存在的本机报告目录。");

        return ResolveReportDirectory(Path.GetFullPath(directory));
    }

    private static string ResolveReportDirectory(string path)
    {
        var root = Path.GetPathRoot(path)!;
        RequireFixedDrive(root);
        string resolved = root;
        foreach (string part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = new DirectoryInfo(Path.Combine(resolved, part));
            FileAttributes attributes = directory.Attributes;
            if (attributes == (FileAttributes)(-1) || (attributes & FileAttributes.Directory) == 0)
                throw new InvalidDataException($"采集扩展的报告目录不存在。{path}");
            resolved = directory.FullName;
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                var target = directory.ResolveLinkTarget(returnFinalTarget: true)
                    ?? throw new InvalidDataException("无法找到报告目录链接指向的位置。");
                resolved = Path.GetFullPath(target.FullName);
                RequireFixedDrive(Path.GetPathRoot(resolved)!);
            }
        }
        return resolved;
    }

    private static void RequireFixedDrive(string root)
    {
        if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new InvalidDataException("特效采集报告目录须位于本机固定磁盘。");
    }

    internal static async Task<FanSequenceRecording> RecordAsync(FanProbeSession session, Action requested,
        CancellationToken cancellation, bool pacedExporterAvailable = false, Action<string>? reportRequested = null,
        bool autoStart = false, Action<SequenceSignal>? progress = null, Func<bool>? cancelRequested = null,
        bool manualStop = false, Func<bool>? stopRequested = null, int count = FrameCount)
    {
        var readyWait = Stopwatch.StartNew();
        FanSequenceRequest? request;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            request = FindReady(session, pacedExporterAvailable, autoStart, manualStop, count);
            if (request != null) break;
            await Task.Delay(PollDelay, cancellation).ConfigureAwait(false);
        } while (readyWait.Elapsed < ReadyTimeout);
        if (request == null)
            throw new InvalidOperationException($"采集扩展没有发布可用的新镜头。请确认 ReShade 中已启用蓝扇采集。{session.Directory}");

        cancellation.ThrowIfCancellationRequested();
        PublishRequest(request);
        reportRequested?.Invoke(request.Report);
        requested();
        await AwaitReportFileAsync(request, ReportTimeout(autoStart), cancellation, progress, cancelRequested, stopRequested).ConfigureAwait(false);
        return ReadCompleted(request);
    }

    internal static FanSequenceRequest? FindReady(FanProbeSession session, bool pacedExporterAvailable = false, bool autoStart = false,
        bool manualStop = false, int count = FrameCount)
    {
        if (count is < 2 or > MaxFrames || (!manualStop && count != FrameCount)) throw new ArgumentOutOfRangeException(nameof(count));
        var ready = ReadReady(session);
        if (ready == null) return null;
        var (request, notice) = ready.Value;
        if (!ReadFlag(notice, "fanCastSupported") || !ReadFlag(notice, "fanSequenceSupported") ||
            ReadInt(notice, "fanSequenceMaxFrames") < count || !ReadFlag(notice, "fanSequenceRequestTokenBound"))
            throw new InvalidOperationException("当前采集扩展不支持这版蓝扇序列。请更新扩展并启用 FanCast。");
        bool paced = (manualStop || pacedExporterAvailable) && ReadFlag(notice, "fanSequencePaced60Supported");
        if (manualStop && (autoStart || !paced || !ReadFlag(notice, "fanManualStopSupported")))
            throw new InvalidOperationException("当前采集扩展不支持手动录制蓝扇。请更新配套扩展并重启游戏，或选择「立即录一段」。");
        if (autoStart && (!paced || !SupportsAutoStart(notice, "fanAutoStartSupported")))
            throw new InvalidOperationException("当前采集扩展不支持等待蓝扇出现。请更新配套扩展，或选择「立即录一段」。");
        if (!paced && notice.TryGetProperty("fanSequenceAlphaWitnessSupported", out var witness) &&
            witness.ValueKind == JsonValueKind.False)
            throw new InvalidOperationException("当前配置无法整理旧格式蓝扇。请补齐配套的全画幅整理工具，或在扩展设置中启用 DrawPacket 后重启游戏。");
        return request with { Paced60 = paced, AutoStart = autoStart, ManualStop = manualStop, RequestedFrames = count,
            Reference = WantsReference(notice, manualStop), Stage = WantsStage(notice, manualStop),
            Continuous = WantsContinuous(notice, manualStop) };
    }

    // 0.8.0-dev: set by the panel from the saved setting; read when a manual take is requested.
    internal static volatile bool ReferenceRequested;

    // S6e: the add-on runs with lab fault injection (GREEN_SCREEN_TEST_FAULTS=1 and a Test* key)
    // or a lab limit on reference files. Takes from such a session are not normal recordings; the
    // panel says so next to every record button. Set by ReadReady, which all recorders share (S6f).
    internal static volatile bool TestFaultsActive;

    internal static bool ReadTestFaults(JsonElement notice) =>
        ReadFlag(notice, "testFaultsActive") || ReadInt(notice, "labReferenceDiskReserveGiB") > 0;

    // For the panel, before anything is recorded. Reads files: call it off the drawing thread.
    internal static void RefreshTestFaults()
    {
        try { _ = ReadReady(CurrentSession()); }
        catch (Exception) { } // no usable extension or a take in progress: recording itself reports that
    }

    internal static bool WantsReference(JsonElement notice, bool manualStop) =>
        manualStop && ReferenceRequested && ReadFlag(notice, "referenceSupported");

    // Diagnostic only: the stage window is an experimental observation window, not a completeness check.
    internal static volatile bool StageRequested;
    internal const string StageMode = "stage_rule_c_experimental";

    internal static bool WantsStage(JsonElement notice, bool manualStop) =>
        WantsReference(notice, manualStop) && StageRequested &&
        notice.TryGetProperty("referenceModes", out var modes) && modes.ValueKind == JsonValueKind.Array &&
        modes.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == StageMode);

    internal static volatile bool ContinuousRequested;

    internal static bool WantsContinuous(JsonElement notice, bool manualStop) =>
        WantsReference(notice, manualStop) && ContinuousRequested &&
        notice.TryGetProperty("referenceSampling", out var modes) && modes.ValueKind == JsonValueKind.Array &&
        modes.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String && m.GetString() == "continuous");

    internal static bool SupportsAutoStart(JsonElement notice, string capability) =>
        ReadFlag(notice, capability) && ReadInt(notice, "autoStartTimeoutMs") == TriggerTimeoutMs;

    internal static TimeSpan ReportTimeout(bool autoStart) =>
        autoStart ? TimeSpan.FromMilliseconds(TriggerTimeoutMs) + CaptureTimeout : CaptureTimeout;

    internal static (FanSequenceRequest Request, JsonElement Notice)? ReadReady(FanProbeSession session)
    {
        var candidate = NewestReadyFile(session);
        if (candidate == null) return null;
        string report = candidate.Value.Ready[..^".ready.json".Length];
        if (File.Exists(report)) return null;
        if (File.Exists(report + ".arm"))
            throw new InvalidOperationException("采集扩展已有采集请求，请等当前录制结束。");

        var file = new FileInfo(candidate.Value.Ready);
        if (file.LastWriteTimeUtc < session.StartedUtc)
            throw new InvalidDataException("采集扩展的准备信号早于本次游戏启动。");
        using var ready = JsonDocument.Parse(ReadFile(file.FullName, 8192));
        JsonElement notice = ready.RootElement;
        if (!MatchesSession(notice, session, candidate.Value.Shot) || ReadString(notice, "configurationSource") != "sidecar")
            throw new InvalidDataException("采集扩展的准备信号与本次游戏或镜头不符。");
        string? token = ReadString(notice, "token");
        if (token == null || token.Length != 32 || !token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("采集扩展的本次令牌无效。");
        TestFaultsActive = ReadTestFaults(notice);
        return (new(session, candidate.Value.Shot, token, report), notice.Clone());
    }

    internal static void PublishRequest(FanSequenceRequest request)
    {
        if (FindReady(request.Session, request.Paced60, request.AutoStart, request.ManualStop, request.RequestedFrames) != request)
            throw new InvalidOperationException("采集扩展已切换镜头，请重新点击录制。");
        string command = request.ManualStop ? "fan-manual60" : request.AutoStart ? "fan-auto60" :
            request.Paced60 ? "fan-sequence-paced60" : "fan-sequence";
        PublishRequestFile(request, command, request.RequestedFrames);
    }

    internal static void PublishRequestFile(FanSequenceRequest request, string action, int count)
    {
        WriteArmFile(request, FormattableString.Invariant($"{request.Token}:{action}:{count}") +
            (request.ManualStop ? request.ReferenceSuffix : ""), false);
    }

    internal static void WriteArmFile(FanSequenceRequest request, string command, bool replace)
    {
        string temporary = $"{request.ArmPath}.{Guid.NewGuid():N}.tmp";
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                byte[] payload = Encoding.ASCII.GetBytes(command);
                stream.Write(payload);
            }
            File.Move(temporary, request.ArmPath, overwrite: replace);
        }
        catch (IOException) when (!replace && File.Exists(request.ArmPath))
        {
            throw new InvalidOperationException("采集扩展已有采集请求，请等当前录制结束。");
        }
        finally { if (created) File.Delete(temporary); }
    }

    internal static async Task<FanSequenceRecording> AwaitReportAsync(FanSequenceRequest request, TimeSpan timeout, CancellationToken cancellation)
    {
        await AwaitReportFileAsync(request, timeout, cancellation).ConfigureAwait(false);
        return ReadCompleted(request);
    }

    internal static async Task AwaitReportFileAsync(FanSequenceRequest request, TimeSpan timeout, CancellationToken cancellation,
        Action<SequenceSignal>? progress = null, Func<bool>? cancelRequested = null, Func<bool>? stopRequested = null, Action? writing = null)
    {
        try
        {
            await PollReportAsync(request, timeout, cancellation, progress, cancelRequested, stopRequested, writing).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when ((request.AutoStart || request.ManualStop) && cancellation.IsCancellationRequested)
        {
            // On plugin unload, give the native reader time to accept the start command before replacing it.
            var grace = Stopwatch.StartNew();
            try
            {
                while (!File.Exists(request.Report) && grace.Elapsed < ReadyTimeout)
                {
                    if (request.ManualStop ? HasRecordingSignal(request) :
                        HasSignal(request, ".waiting.json", trigger: false) || HasSignal(request, ".trigger.json", trigger: true))
                    {
                        if (stopRequested?.Invoke() == true && request.ManualStop)
                            WriteArmFile(request, request.Token + ":stop-save", true);
                        else
                            WriteArmFile(request, request.Token + ":cancel", true);
                        break;
                    }
                    await Task.Delay(PollDelay).ConfigureAwait(false);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
            {
                // The collector still has its own bounded wait if the directory disappears during shutdown.
            }
            throw;
        }
    }

    private static async Task PollReportAsync(FanSequenceRequest request, TimeSpan timeout, CancellationToken cancellation,
        Action<SequenceSignal>? progress, Func<bool>? cancelRequested, Func<bool>? stopRequested, Action? writing)
    {
        var wait = Stopwatch.StartNew();
        bool waiting = false, triggered = false, sentControl = false;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(request.Report)) return;
            if (request.AutoStart)
            {
                if (!triggered && HasSignal(request, ".trigger.json", trigger: true))
                {
                    triggered = true;
                    progress?.Invoke(SequenceSignal.Capturing);
                }
                if (!triggered && !waiting && HasSignal(request, ".waiting.json", trigger: false))
                {
                    waiting = true;
                    progress?.Invoke(SequenceSignal.WaitingForEffect);
                }
            }
            // The extension keeps the frames in memory and writes them once the take is over, or the memory is full.
            if (writing != null && File.Exists(request.Report + ".frame-0.fanop"))
            {
                writing();
                writing = null;
                timeout = WriteTimeout;
                wait.Restart();
            }
            if (request.ManualStop && !triggered && HasRecordingSignal(request))
            {
                triggered = true;
                progress?.Invoke(SequenceSignal.Capturing);
            }
            if (!sentControl && (waiting || triggered))
            {
                bool cancel = cancelRequested?.Invoke() == true;
                if (cancel || (request.ManualStop && stopRequested?.Invoke() == true))
                {
                    WriteArmFile(request, request.Token + (cancel ? ":cancel" : ":stop-save"), true);
                    sentControl = true;
                }
            }
            if (NewestReadyFile(request.Session) is { } newer && newer.Shot > request.Shot)
            {
                if (File.Exists(request.Report)) return;
                throw new InvalidOperationException("采集扩展已切换镜头，本次未发布原始序列。");
            }
            await Task.Delay(PollDelay, cancellation).ConfigureAwait(false);
        } while (wait.Elapsed < timeout);
        throw new TimeoutException($"等候原始序列超时，尚未收到本次录制报告。{request.Report}");
    }

    private static bool HasSignal(FanSequenceRequest request, string suffix, bool trigger)
    {
        string path = request.Report + suffix;
        if (!File.Exists(path)) return false;
        using var json = JsonDocument.Parse(ReadFile(path, 4096));
        var signal = json.RootElement;
        return ReadString(signal, "requestToken") == request.Token &&
            (!trigger || ReadInt(signal, "triggerPresent") > 0);
    }

    private static bool HasRecordingSignal(FanSequenceRequest request)
    {
        string path = request.Report + ".recording.json";
        if (!File.Exists(path)) return false;
        using var json = JsonDocument.Parse(ReadFile(path, 4096));
        var signal = json.RootElement;
        return ReadString(signal, "requestToken") == request.Token && ReadFlag(signal, "manualStopMode") &&
            ReadInt(signal, "armPresent") >= 0;
    }

    internal static bool MatchesStart(JsonElement report, FanSequenceRequest request)
    {
        if (ReadFlag(report, "autoStart") != request.AutoStart || ReadFlag(report, "manualStopMode") != request.ManualStop)
            return false;
        if (request.ManualStop && (request.AutoStart || ReadInt(report, "requestedFrameCount") != request.RequestedFrames))
            return false;
        if (!request.AutoStart) return true;
        int armed = ReadInt(report, "requestPresent");
        int triggered = ReadInt(report, "triggerPresent");
        return armed >= 0 && (triggered > armed || (triggered == 0 && ReadString(report, "status") != "complete"));
    }

    internal static bool CompletedFrameCountMatches(JsonElement report, FanSequenceRequest request, int observed, int files)
    {
        if (observed != files) return false;
        if (!request.ManualStop) return observed == request.RequestedFrames;
        if (ReadInt(report, "frameCount") != observed || ReadInt(report, "missingRequestedFrames") != 0)
            return false;
        return ReadString(report, "stopReason") switch
        {
            "user" => observed <= request.RequestedFrames,
            "limit" => observed == request.RequestedFrames,
            _ => false,
        };
    }

    internal static FanSequenceRecording ReadCompleted(FanSequenceRequest request)
    {
        byte[] bytes = ReadFile(request.Report, 512 * 1024);
        using var json = JsonDocument.Parse(bytes);
        JsonElement report = json.RootElement;
        string schema = request.Paced60 ? OperationSchema : NativeSchema;
        if (ReadString(report, "schema") != schema || !MatchesSession(report, request.Session, request.Shot) ||
            ((request.AutoStart || request.ManualStop) && !request.Paced60) || !MatchesStart(report, request) || ReadString(report, "requestToken") != request.Token ||
            ReadInt(report, "requestedFrames") != request.RequestedFrames)
            throw new InvalidDataException("收到的蓝扇报告与本次采集请求不符。");
        if (request.Paced60 && (ReadString(report, "samplingMode") != PacedSamplingMode ||
            ReadString(report, "captureExtent") != "full_target"))
            throw new InvalidDataException("收到的蓝扇报告与本次 60 帧全画幅采集模式不符。");

        string? status = ReadString(report, "status");
        int observed = ReadInt(report, "observedFrames");
        if (request.RequestedFrames is < 2 or > MaxFrames || string.IsNullOrWhiteSpace(status) || status.Length > 128 ||
            observed < 0 || observed > request.RequestedFrames ||
            !report.TryGetProperty("frames", out var frames) || frames.ValueKind != JsonValueKind.Array ||
            frames.GetArrayLength() > observed || (status == "complete" && (!CompletedFrameCountMatches(report, request, observed, frames.GetArrayLength()) ||
                (request.Paced60 && ReadInt(report, "faultPresent") != 0))))
            throw new InvalidDataException("收到的蓝扇报告帧数或状态无效。");
        return new(request, status, Convert.ToHexString(SHA256.HashData(bytes)))
        {
            FrameCount = frames.GetArrayLength(),
            StopReason = ReadString(report, "stopReason"),
        };
    }

    private static (int Shot, string Ready)? NewestReadyFile(FanProbeSession session)
    {
        string stem = session.Stem;
        string shotPrefix = stem + "-shot-";
        (int Shot, string Ready)? latest = null;
        foreach (string ready in Directory.EnumerateFiles(session.Directory, $"{stem}*{ReadySuffix}"))
        {
            string name = Path.GetFileName(ready);
            if (!name.EndsWith(ReadySuffix, StringComparison.Ordinal)) continue;
            string header = name[..^ReadySuffix.Length];
            int shot = 1;
            if (header != stem)
            {
                if (!header.StartsWith(shotPrefix, StringComparison.Ordinal) ||
                    !int.TryParse(header.AsSpan(shotPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out shot) ||
                    shot <= 1 || header != shotPrefix + shot.ToString(CultureInfo.InvariantCulture)) continue;
            }
            if (latest == null || shot > latest.Value.Shot) latest = (shot, ready);
        }
        return latest;
    }

    internal static byte[] ReadFile(string path, int maxBytes)
    {
        var info = new FileInfo(path);
        if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new InvalidDataException($"无法读取采集文件。{info.Name}");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length <= 0 || stream.Length > maxBytes)
            throw new InvalidDataException($"采集文件大小无效。{info.Name}");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    internal static bool MatchesSession(JsonElement item, FanProbeSession session, int shot) =>
        string.Equals(ReadString(item, "hostExecutable"), FanProbeSession.Host, StringComparison.OrdinalIgnoreCase) &&
        ReadInt(item, "processId") == session.ProcessId && ReadInt(item, "sessionShot") == shot;

    internal static string? ReadString(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    internal static int ReadInt(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) ? number : -1;

    internal static bool ReadFlag(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.True;
}

