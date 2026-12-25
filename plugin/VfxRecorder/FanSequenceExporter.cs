using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RoundTableStudio;

internal static class FanSequenceExporter
{
    internal const string Importer = "导入蓝扇序列.jsx";
    private const string ExeName = "GreenScreenFanExport.exe";
    private const string CapabilityFile = "fan-export-capabilities.json";
    private const string PacedCapability = "fan-paced-operation-export-v2";
    private const int LogLimit = 4096;
    private static readonly TimeSpan ExportTimeout = TimeSpan.FromMinutes(15);

    internal static string PluginDirectory(FileInfo? pluginAssembly)
    {
        // FileInfo.FullName would expand a relative path against the game's working directory.
        if (pluginAssembly == null || !Path.IsPathFullyQualified(pluginAssembly.ToString()) ||
            !string.Equals(pluginAssembly.Extension, ".dll", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(pluginAssembly.DirectoryName))
            throw new InvalidOperationException("卫月未提供有效的特效录制插件 DLL 绝对路径。请检查卫月中的插件安装路径。");
        return pluginAssembly.DirectoryName;
    }

    // The exporters share one folder, and with it one copy of the Python runtime.
    internal static string ToolsDirectory(FileInfo? pluginAssembly) => Path.Combine(PluginDirectory(pluginAssembly), "Tools");

    internal static string ToolPath(FileInfo? pluginAssembly) => Path.Combine(ToolsDirectory(pluginAssembly), ExeName);

    internal static string OutputPath(FanSequenceRecording recording) =>
        Path.Combine(recording.Request.Session.Directory, Path.GetFileNameWithoutExtension(recording.Request.Report) + "-AE");

    internal static bool SupportsPaced60(string exe) => HasCapability(exe, CapabilityFile, PacedCapability);

    internal static bool SupportsAutoStart(string exe) => HasCapability(exe, CapabilityFile, PacedCapability, "autoStartPreroll");

    internal static bool HasCapability(string exe, string capabilityFile, string protocol, string? requiredFlag = null)
    {
        try
        {
            if (!File.Exists(exe) || (File.GetAttributes(exe) & FileAttributes.ReparsePoint) != 0) return false;
            string marker = Path.Combine(Path.GetDirectoryName(exe)!, capabilityFile);
            if (!File.Exists(marker)) return false;
            using var json = JsonDocument.Parse(FanSequenceBridge.ReadFile(marker, 4096));
            if (FanSequenceBridge.ReadString(json.RootElement, "protocol") != protocol ||
                (requiredFlag != null && !FanSequenceBridge.ReadFlag(json.RootElement, requiredFlag))) return false;
            string? expected = FanSequenceBridge.ReadString(json.RootElement, "exeSha256");
            if (expected == null || expected.Length != 64 || !expected.All(char.IsAsciiHexDigit)) return false;
            using var executable = new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
            return executable.Length is > 0 and <= 16 * 1024 * 1024 &&
                string.Equals(expected, Convert.ToHexString(SHA256.HashData(executable)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    internal static async Task<string> ExportAsync(string exe, FanSequenceRecording recording, CancellationToken cancellation)
    {
        if (!recording.CanExport || FanSequenceBridge.ReadCompleted(recording.Request) != recording)
            throw new InvalidDataException("蓝扇原始序列已改变或不可整理。");

        string output = OutputPath(recording);
        if (Directory.Exists(output)) return ConfirmOutput(recording, output);
        if (!File.Exists(exe))
            throw new FileNotFoundException($"插件目录缺少蓝扇 AE 整理工具。{exe}");
        if (recording.Request.AutoStart && !SupportsAutoStart(exe))
            throw new InvalidOperationException("请使用支持等待蓝扇出现的新版整理工具，再点「重试整理」。");
        if (recording.Request.Paced60 && !SupportsPaced60(exe))
            throw new InvalidOperationException("当前蓝扇 AE 整理工具未验证支持 60 帧全画幅原始序列。");

        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add("--index");
        start.ArgumentList.Add(recording.Request.Report);
        start.ArgumentList.Add("--out");
        start.ArgumentList.Add(output);
        if (recording.Request.Paced60) start.ArgumentList.Add("--paced-operations");

        await RunToolAsync(start, "蓝扇 AE 整理", cancellation).ConfigureAwait(false);
        return ConfirmOutput(recording, output);
    }

    internal static async Task RunToolAsync(ProcessStartInfo start, string operation, CancellationToken cancellation)
    {
        var result = await RunToolForResultAsync(start, operation, cancellation).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            string diagnostic = string.IsNullOrWhiteSpace(result.Error) ? result.Output : result.Error;
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(diagnostic)
                ? $"{operation}工具退出，代码 {result.ExitCode}。" : diagnostic.Trim());
        }
    }

    internal static async Task<(int ExitCode, string Output, string Error)> RunToolForResultAsync(
        ProcessStartInfo start, string operation, CancellationToken cancellation, TimeSpan? limit = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(limit ?? ExportTimeout);
        deadline.Token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"无法启动{operation}工具。");
        Task<string> standardOutput = ReadDiagnosticsAsync(process.StandardOutput, deadline.Token);
        Task<string> standardError = ReadDiagnosticsAsync(process.StandardError, deadline.Token);
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), standardOutput, standardError).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            using var exitWait = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(exitWait.Token).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            throw new TimeoutException($"{operation}超过 {(limit ?? ExportTimeout).TotalMinutes:0} 分钟。");
        }
        return (process.ExitCode, standardOutput.Result, standardError.Result);
    }

    internal static string ConfirmOutput(FanSequenceRecording recording, string output)
    {
        var directory = new DirectoryInfo(output);
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"找不到本次录制的 AE 整理目录。{output}");
        using var json = JsonDocument.Parse(FanSequenceBridge.ReadFile(Path.Combine(output, "sequence.json"), 16 * 1024 * 1024));
        JsonElement manifest = json.RootElement;
        string schema = recording.Request.Paced60 ? PacedCapability : "fan-ae-sequence-v1";
        if (FanSequenceBridge.ReadString(manifest, "schema") != schema ||
            !FanSequenceBridge.MatchesSession(manifest, recording.Request.Session, recording.Request.Shot) ||
            FanSequenceBridge.ReadString(manifest, "nativeIndexFile") != Path.GetFileName(recording.Request.Report) ||
            !string.Equals(FanSequenceBridge.ReadString(manifest, "nativeIndexSha256"), recording.IndexSha256, StringComparison.OrdinalIgnoreCase) ||
            !HasArtifact(Path.Combine(output, Importer)) ||
            (recording.Request.Paced60 ? !MatchesPacedArtifacts(recording, output, manifest)
                                      : !HasArtifact(Path.Combine(output, "clean-plate.png"))))
            throw new InvalidDataException($"AE 整理结果与本次蓝扇录制不符或缺少文件。{output}");
        return output;
    }

    private static bool MatchesPacedArtifacts(FanSequenceRecording recording, string output, JsonElement manifest)
    {
        if (FanSequenceBridge.ReadString(manifest, "format") != "full-native-fan-ae-v2" ||
            FanSequenceBridge.ReadString(manifest, "requestToken") != recording.Request.Token ||
            FanSequenceBridge.ReadString(manifest, "samplingMode") != FanSequenceBridge.PacedSamplingMode ||
            FanSequenceBridge.ReadString(manifest, "importer") != Importer ||
            !manifest.TryGetProperty("wholeCycle", out var cycle) || cycle.ValueKind != JsonValueKind.True ||
            !manifest.TryGetProperty("sourceFrames", out var frames) || frames.ValueKind != JsonValueKind.Array ||
            frames.GetArrayLength() < 3 || frames.GetArrayLength() > recording.Request.RequestedFrames)
            return false;
        byte[] bytes = FanSequenceBridge.ReadFile(recording.Request.Report, 512 * 1024);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), recording.IndexSha256, StringComparison.OrdinalIgnoreCase))
            return false;
        using var json = JsonDocument.Parse(bytes);
        var source = json.RootElement;
        int width = FanSequenceBridge.ReadInt(manifest, "width");
        int height = FanSequenceBridge.ReadInt(manifest, "height");
        if (width < 1 || height < 1 || width != FanSequenceBridge.ReadInt(source, "fullTargetWidth") ||
            height != FanSequenceBridge.ReadInt(source, "fullTargetHeight"))
            return false;
        var originals = source.GetProperty("frames");
        int previous = -1;
        string[] timingFields = ["present", "qpc", "scheduleSlot", "selectionQpc"];
        foreach (var (frame, i) in frames.EnumerateArray().Select((frame, i) => (frame, i)))
        {
            int index = FanSequenceBridge.ReadInt(frame, "index");
            string? hash = FanSequenceBridge.ReadString(frame, "sha256");
            if (index < 0 || index >= originals.GetArrayLength() || (i != 0 && index != previous + 1) ||
                hash == null || hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
                return false;
            var original = originals[index];
            if (original.ValueKind != JsonValueKind.Object) return false;
            foreach (string field in timingFields)
                if (!original.TryGetProperty(field, out var value) || !frame.TryGetProperty(field, out var exported) ||
                    value.ValueKind != JsonValueKind.Number || exported.ValueKind != JsonValueKind.Number ||
                    !value.TryGetInt64(out long expected) || !exported.TryGetInt64(out long actual) || actual != expected)
                    return false;
            string tag = FormattableString.Invariant($"{i + 1:000000}");
            if (!HasArtifact(Path.Combine(output, "01-multiply", $"multiply_{tag}.exr")) ||
                !HasArtifact(Path.Combine(output, "02-add", $"add_{tag}.exr")) ||
                !HasArtifact(Path.Combine(output, "coverage", $"coverage_{tag}.png")))
                return false;
            previous = index;
        }
        return true;
    }

    private static bool HasArtifact(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 && file.Length > 0;
    }

    private static async Task<string> ReadDiagnosticsAsync(StreamReader reader, CancellationToken cancellation)
    {
        var output = new StringBuilder();
        var buffer = new char[1024];
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false)) > 0)
        {
            output.Append(buffer, 0, count);
            if (output.Length > LogLimit) output.Remove(0, output.Length - LogLimit);
        }
        return output.ToString();
    }
}

