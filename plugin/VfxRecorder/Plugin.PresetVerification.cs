using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Lumina.Data;
using RoundTableStudio;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private const int EmptySamples = 3, PlayingSamples = 16; // 0.6.1: 8 -> 16 to catch brief parts
    private readonly IGameGui verificationGameGui;
    private readonly IObjectTable verificationObjects;
    private enum VerifyPhase { Empty, AwaitPlayback, Playing, Pixel, Conditional, Stencil, SamePresent, CheckScene, Analyze }
    private sealed record VerifyReceipt(int Version, string Algorithm, string Path, string GameBuild, string AssetSha256,
        Guid RunId, DateTimeOffset Completed, string Summary, string ReportSha256, string? PixelFamiliesSha256 = null)
    {
        [System.Text.Json.Serialization.JsonIgnore] public string? ConditionalReport { get; init; }
        [System.Text.Json.Serialization.JsonIgnore] public string? StencilReport { get; init; }
    }
    private sealed record VerifyTarget(string Path, string GameBuild, string AssetSha256, FanProbeSession Session,
        string Folder, VerifyReceipt? Last, string CacheNotice)
    {
        internal string Report(Guid run) => System.IO.Path.Combine(Folder, run.ToString("N"), "comparison.json");
    }

    // The world anchors stay fixed between phases. Projecting several non-collinear points also
    // detects zoom and rotation around the player when their own screen position stays put.
    private sealed record CameraAnchor(Vector3 World, Vector2 Screen);
    private sealed record VerifyScene(uint Territory, uint Map, uint Instance, bool GPose, CameraAnchor[] Anchors);
    private sealed class VerifyRun(VerifyTarget target, VerifyScene scene, CancellationToken lifetime)
    {
        internal readonly VerifyTarget Target = target;
        internal readonly VerifyScene Scene = scene;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        internal readonly TaskCompletionSource StartPlaying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SceneChecked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<VerifyReceipt> Work = null!;
        internal volatile VerifyPhase Phase;
        internal volatile int Samples;
        internal volatile string StopReason = "";
        internal volatile PresetBurst.Plan? BurstPlan;
        internal bool CameraMovedAfterSampling;
        internal bool PixelChecks; // 0.6: single-draw sampling is an advanced diagnostic, off by default
    }

    // Only the framework update changes the active run or publishes a cache lookup. UI actions
    // are consumed there, before other scene work starts. IO and report comparison use workers.
    private volatile VerifyRun? verificationRun;
    private volatile VerifyTarget? verificationTarget;
    private volatile string verificationNotice = "";
    private volatile string? verificationLookupPath;
    private Task<VerifyTarget>? verificationLookup;
    private string? verificationStartPath;
    private int verificationRefresh;
    private bool VerificationBusy => verificationRun != null || Volatile.Read(ref verificationStartPath) != null ||
        burstTrial != null || Volatile.Read(ref burstRequested) != null || genericTrial != null || compactTask != null ||
        verifyAfterStop != null;   // about to start: a take now would be waited for in vain
    private bool VerificationUsingScene => verificationRun is { Phase: not VerifyPhase.Analyze } ||
        Volatile.Read(ref verificationStartPath) != null || burstTrial is { Exporting: false } || Volatile.Read(ref burstRequested) != null ||
        genericTrial is { Exporting: false };

    private void DrawPresetVerification(EffectPreset selected)
    {
        StepTitle(1, "游戏内验证");
        if (DrawBurstTrial()) return;
        if (DrawGenericTrial()) return;
        if (verificationRun is { } run)
        {
            var phase = run.Phase;
            WrappedPresetText(run.StopReason.Length > 0 ? run.StopReason : phase switch
            {
                VerifyPhase.Empty => $"正在采空场 {run.Samples}/{EmptySamples}。保持机位，先不要播放特效。",
                VerifyPhase.AwaitPlayback => "空场已采好。点「循环播放并采样」，录制器会循环播放这个预设，出现后自动采样。也可以自己播放或连续触发，画面中央出现目标后点「已在播放，采样」。期间只播放这一项，最多等 2 分钟。",
                VerifyPhase.Playing => $"正在采播放画面 {run.Samples}/{PlayingSamples}。保持机位，让目标持续可见；短特效请重复触发。",
                VerifyPhase.Pixel => run.PixelChecks ? $"正在核对候选绘制的实际像素。请保持播放和机位。已开始 {run.Samples} 次单笔取样。"
                    : "正在比较空场与播放样本……",
                VerifyPhase.Conditional => "正在尝试冻结一笔绘制的当帧输入。请继续播放并保持机位。",
                VerifyPhase.Stencil => "正在采一笔写模板绘制的前后颜色和深度模板。请继续播放并保持机位。",
                VerifyPhase.SamePresent => "正在同一帧内取样已改变 RGB 的绘制组。请继续播放并保持机位。",
                VerifyPhase.CheckScene => "正在核对两组采样的机位。",
                _ => "采样完成，正在本机整理。",
            });
            int total = phase == VerifyPhase.Empty ? EmptySamples : phase == VerifyPhase.Playing ? PlayingSamples : 0;
            if (total > 0) ImGui.ProgressBar(Math.Clamp(run.Samples / (float)total, 0, 1), new System.Numerics.Vector2(-1, 0), $"{run.Samples}/{total}");
            if (run.StopReason.Length == 0 && phase == VerifyPhase.AwaitPlayback)
            {
                // S10: the recorder plays it and samples once it is on screen.
                ImGui.BeginDisabled(!CanPlay || verifyPlaybackAt != 0);
                if (ImGui.Button("循环播放并采样")) StartVerificationPlayback(selected);
                ImGui.EndDisabled();
                ImGui.SameLine();
                if (ImGui.Button("已在播放，采样")) run.StartPlaying.TrySetResult();
            }
            if (run.StopReason.Length == 0 && phase != VerifyPhase.Analyze && ImGui.Button("取消本次验证"))
                Interlocked.Exchange(ref verificationCancel, 1);
            return;
        }

        WrappedPresetText("固定机位，让特效出现在画面中央，把录制器面板和鼠标移到边缘。点下方按钮先采空场（特效还在播放时会自动停掉），再按提示播放特效。");
        var current = verificationTarget;
        bool ready = current != null && current.Path == selected.Path;
        if (ready && current!.CacheNotice.Length > 0) WrappedPresetText(current.CacheNotice);
        if (verificationLookupPath == selected.Path && verificationNotice.Length > 0) WrappedPresetText(verificationNotice);
        ImGui.BeginDisabled(!ready || !CanBegin());
        if (ImGui.Button(ready && current!.Last != null ? "重新验证（采 3 份空场）" : "开始验证（采 3 份空场）"))
            StartVerification(selected.Path);
        ImGui.EndDisabled();
        if (ready && current!.Last is { } last)
        {
            WrappedPresetText($"上次验证 · {last.Completed.ToLocalTime():yyyy-MM-dd HH:mm}。绘制标识只在本次游戏启动内有效，重启游戏后需重新验证。");
            DrawGenericOffer(current, last);
        }
        DrawVerificationAdvanced(selected, ready ? current : null);
    }

    // 0.6: diagnostics kept from 0.4/0.5 development, folded away by default.
    private void DrawVerificationAdvanced(EffectPreset selected, VerifyTarget? current)
    {
        ImGui.Separator();
        if (!ImGui.TreeNode("高级 / 诊断###verifyAdvanced")) return;
        if (current?.Last is { } last)
        {
            string method = last.Algorithm == PresetDrawComparison.LegacySchema ? " · 旧版绘制状态报告" : "";
            WrappedPresetText($"上次验证 · 游戏 {last.GameBuild}{method}");
            WrappedPresetText(last.Summary);
            string report = current.Report(last.RunId);
            if (ImGui.SmallButton("打开验证报告目录")) OpenDirectory(Path.GetDirectoryName(report)!);
            ImGui.SameLine();
            if (ImGui.SmallButton("复制报告路径")) ImGui.SetClipboardText(report);
            if (last.ConditionalReport is { } source && ImGui.SmallButton("复制冻结输入原报告路径"))
                ImGui.SetClipboardText(source);
            if (last.StencilReport is { } stencil && ImGui.SmallButton("复制模板诊断原报告路径"))
                ImGui.SetClipboardText(stencil);
            DrawBurstOffer(current, last);
        }
        if (!IsBusy() && ImGui.SmallButton("重查本机特效与采集目录"))
            Interlocked.Exchange(ref verificationRefresh, 1);
        ImGui.TreePop();
    }

    private int verificationCancel;

    private void UpdatePresetVerification()
    {
        if (!framework.IsInFrameworkUpdateThread) return;
        if (UpdateBurstTrial()) return;
        if (UpdateGenericTrial()) return;
        if (verificationRun is { } active)
        {
            if (Interlocked.Exchange(ref verificationCancel, 0) != 0)
                StopVerification(active, "本次验证已取消。可以重新开始采样。");
            // S10: the samples are taken; the loop this verification started ends.
            if (active.Phase is VerifyPhase.CheckScene or VerifyPhase.Analyze || active.Stop.IsCancellationRequested)
                StopVerificationPlayback();
            try
            {
                if (!active.Stop.IsCancellationRequested && active.Phase != VerifyPhase.Analyze)
                {
                    if (!VerifySceneStillMatches(active.Scene))
                        StopVerification(active, "场地或机位发生变化。请固定镜头，重新从空场采样。");
                    else if (active.Phase == VerifyPhase.CheckScene)
                    {
                        active.Phase = VerifyPhase.Analyze;
                        active.SceneChecked.TrySetResult();
                    }
                }
                else if (active.Phase == VerifyPhase.Analyze && !active.CameraMovedAfterSampling)
                {
                    try { active.CameraMovedAfterSampling = !VerifySceneStillMatches(active.Scene); }
                    catch { active.CameraMovedAfterSampling = true; }
                }
                if (!active.Work.IsCompleted) return;
                var receipt = active.Work.GetAwaiter().GetResult();
                verificationTarget = active.Target with { Last = receipt, CacheNotice = "" };
                burstOffer = !active.CameraMovedAfterSampling && active.BurstPlan is { } plan
                    ? new(active.Target, active.Scene, receipt.RunId, plan) : null;
                verificationNotice = "";
            }
            catch (Exception ex)
            {
                if (!active.Work.IsCompleted)
                {
                    StopVerification(active, "无法核对当前场景。请等场地稳定后重新验证。");
                    return;
                }
                verificationNotice = active.StopReason.Length != 0 ? active.StopReason : VerifyFailure(ex);
                if (!active.Stop.IsCancellationRequested) log.Warning(ex, "Preset verification failed");
            }
            active.Stop.Dispose();
            verificationRun = null;
            StopVerificationPlayback();
        }

        string? path = pickedPreset?.Path;
        if (verificationLookup is { IsCompleted: true } done)
        {
            verificationLookup = null;
            try { verificationTarget = done.GetAwaiter().GetResult(); verificationNotice = ""; }
            catch (Exception ex) { verificationTarget = null; verificationNotice = VerifyFailure(ex); }
        }
        bool refresh = Interlocked.Exchange(ref verificationRefresh, 0) != 0;
        if (verificationLookup == null && (path != verificationLookupPath || refresh) && (open || BatchActive || path == null))
        {
            verificationLookupPath = path;
            verificationTarget = null;
            verificationNotice = path == null ? "" : "正在读取本地 AVFX、游戏版本和上次结果。";
            if (path != null)
            {
                var token = lifetime.Token;
                bool cross = MarkerOf(path)?.Turns.Length > 1;
                verificationLookup = Task.Run(() => LoadVerifyTargetAsync(path, cross, token), token);
            }
        }

        string? requested = Interlocked.Exchange(ref verificationStartPath, null);
        if (requested == null || requested != path || verificationTarget is not { } target || target.Path != requested) return;
        try
        {
            if (WorkBusy() || !SceneReady()) throw new InvalidOperationException("请登录角色，等当前操作和切场完成，再采空场。");
            var run = new VerifyRun(target, ReadVerifyScene(), lifetime.Token) { PixelChecks = shortcutSettings.PixelChecks };
            burstOffer = null;
            verificationNotice = "";
            var assembly = pi.AssemblyLocation;
            run.Work = Task.Run(() => VerifyAsync(run, assembly));
            verificationRun = run;
        }
        catch (Exception ex) { verificationNotice = VerifyFailure(ex); }
    }

    private static string VerifyFailure(Exception ex)
    {
        if (ex is TimeoutException) return "等待采样或播放确认超时。请确认采集扩展已就绪，固定机位后从空场重试。";
        string message = ex.GetBaseException().Message;
        return message.Length <= 240 && message.Any(ch => ch >= '\u4e00' && ch <= '\u9fff')
            ? message : "未能读取或保存本次验证。请检查采集目录、磁盘空间和所选 AVFX，再重试。";
    }

    private static void StopVerification(VerifyRun run, string reason)
    {
        if (run.Stop.IsCancellationRequested) return;
        run.StopReason = reason;
        run.Stop.Cancel();
    }

    private VerifyScene ReadVerifyScene()
    {
        var player = verificationObjects.LocalPlayer ?? throw new InvalidOperationException("读取不到当前角色，请等登录完成。");
        Vector3 center = PlaceOf(player.Position) + Vector3.UnitY;
        var anchors = new List<CameraAnchor>();
        foreach (var offset in new[] { Vector3.Zero, Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ })
        {
            Vector3 world = center + offset * 2;
            if (verificationGameGui.WorldToScreen(world, out var screen, out _) && float.IsFinite(screen.X) && float.IsFinite(screen.Y))
                anchors.Add(new(world, screen));
        }
        if (anchors.Count < 3) throw new InvalidOperationException("无法取得稳定的机位参照。请让镜头朝向角色附近，再采空场。");
        return new(client.TerritoryType, client.MapId, client.Instance, client.IsGPosing, anchors.ToArray());
    }

    private bool VerifySceneStillMatches(VerifyScene scene, bool camera = true)
    {
        if (!client.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType != scene.Territory || client.MapId != scene.Map || client.Instance != scene.Instance ||
            client.IsGPosing != scene.GPose || StudioTransitioning()) return false;
        if (camera) foreach (var anchor in scene.Anchors)
        {
            if (!verificationGameGui.WorldToScreen(anchor.World, out var point, out _) ||
                !(Vector2.DistanceSquared(point, anchor.Screen) <= 4)) return false;
        }
        return true;
    }

    private async Task<VerifyTarget> LoadVerifyTargetAsync(string path, bool cross, CancellationToken token)
    {
        async Task<string> HashOf(string file) => Convert.ToHexString(SHA256.HashData((await presetData.GetFileAsync<FileResource>(file, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("本地游戏中找不到该 AVFX，请检查预设路径。")).Data));
        string sha;
        if (presetLibrary?.Presets.FirstOrDefault(p => p.Path == path)?.Parts is { } parts)
        {
            // Of a set: every file and where it stands, so that a changed set is verified again.
            var all = new StringBuilder();
            foreach (var part in parts) all.Append(await HashOf(part.Path).ConfigureAwait(false)).Append(JsonSerializer.Serialize(part)).Append('\n');
            sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
        }
        else sha = await HashOf(path).ConfigureAwait(false);
        // Verified as a single bar before: that does not count for the two played now.
        if (cross) sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sha + "\ncross")));
        string gameDir = Path.GetDirectoryName(Environment.ProcessPath)!;
        string build = Encoding.UTF8.GetString(FanSequenceBridge.ReadFile(Path.Combine(gameDir, "ffxivgame.ver"), 512)).Trim('\uFEFF', '\r', '\n', ' ');
        if (build.Length is 0 or > 80 || build.Any(char.IsControl))
            throw new InvalidDataException("无法读取当前游戏版本。请检查游戏目录里的 ffxivgame.ver。");
        return ReadVerifyTarget(path, build, sha, FanSequenceBridge.CurrentSession());
    }

    private static VerifyTarget ReadVerifyTarget(string path, string build, string sha, FanProbeSession session)
    {
        // Retain the original cache location so older comparisons remain available until a new run succeeds.
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{PresetDrawComparison.LegacySchema}\n{path}\n{build}\n{sha}")));
        var target = new VerifyTarget(path, build, sha, session, Path.Combine(session.Directory, "preset-verification", key), null, "");
        string index = Path.Combine(target.Folder, "latest.json");
        if (!File.Exists(index)) return target;
        try
        {
            var saved = JsonSerializer.Deserialize<VerifyReceipt>(FanSequenceBridge.ReadFile(index, 32 * 1024));
            if (saved is not { Version: 1, Algorithm: PresetDrawComparison.Schema or PresetDrawComparison.LegacySchema } ||
                saved.Path != path || saved.GameBuild != build || saved.AssetSha256 != sha ||
                saved.RunId == Guid.Empty || string.IsNullOrWhiteSpace(saved.Summary) || saved.Summary.Length > 1000 ||
                saved.ReportSha256 != VerifyReportHash(target.Report(saved.RunId)) ||
                saved.PixelFamiliesSha256 != null && saved.PixelFamiliesSha256 !=
                    VerifyReportHash(Path.Combine(Path.GetDirectoryName(target.Report(saved.RunId))!, "pixel-families.json")))
                throw new InvalidDataException();
            return target with { Last = WithConditionalReport(target, saved) };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return target with { CacheNotice = "上次验证的本地索引或报告已缺失或损坏。可重新采样。" };
        }
    }

    private static async Task<VerifyReceipt> VerifyAsync(VerifyRun run, FileInfo assembly)
    {
        var token = run.Stop.Token;
        var target = run.Target;
        void CheckSession()
        {
            if (FanSequenceBridge.CurrentSession() != target.Session)
                throw new InvalidOperationException("采集会话或报告目录已改变。请重查本机特效与采集目录后再采样。");
        }
        CheckSession();
        string[] empty = await PresetFrameSampler.CaptureAsync(target.Session, EmptySamples, n => run.Samples = n, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        run.Phase = VerifyPhase.AwaitPlayback;
        await run.StartPlaying.Task.WaitAsync(TimeSpan.FromMinutes(2), token).ConfigureAwait(false);
        CheckSession();
        run.Samples = 0;
        run.Phase = VerifyPhase.Playing;
        string[] playing = await PresetFrameSampler.CaptureAsync(target.Session, PlayingSamples, n => run.Samples = n, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        run.Samples = 0;
        run.Phase = VerifyPhase.Pixel;
        var id = Guid.NewGuid();
        string report = target.Report(id);
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        string summary = PresetDrawComparison.Analyze(empty, playing, target.Path, report);
        async Task FinishSampling()
        {
            if (run.SceneChecked.Task.IsCompletedSuccessfully) return;
            run.Phase = VerifyPhase.CheckScene;
            await run.SceneChecked.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        }
        string witness = "";
        if (run.PixelChecks)
        {
            try
            {
                witness = await PresetPixelWitness.TryReviewAsync(target.Session, report, assembly, n => run.Samples = n, token, FinishSampling,
                    () => run.Phase = VerifyPhase.SamePresent, plan => run.BurstPlan = plan, () => run.Phase = VerifyPhase.Conditional,
                    () => run.Phase = VerifyPhase.Stencil)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                or TimeoutException or JsonException or KeyNotFoundException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                witness = $"单笔检查未完成。{ex.Message}";
            }
        }
        await FinishSampling().ConfigureAwait(false);
        if (witness.Length > 0) summary = witness + " " + summary;
        if (summary.Length > 1000) summary = summary[..999] + "…";
        token.ThrowIfCancellationRequested();
        return SaveVerifyReceipt(target, id, summary, token);
    }

    private static VerifyReceipt SaveVerifyReceipt(VerifyTarget target, Guid id, string summary, CancellationToken token)
    {
        string report = target.Report(id);
        string families = Path.Combine(Path.GetDirectoryName(report)!, "pixel-families.json");
        var receipt = new VerifyReceipt(1, PresetDrawComparison.Schema, target.Path, target.GameBuild, target.AssetSha256,
            id, DateTimeOffset.Now, summary, VerifyReportHash(report), File.Exists(families) ? VerifyReportHash(families) : null);
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(receipt);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(report)!, "receipt.json"), data);
        string temp = Path.Combine(target.Folder, id.ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temp, data);
            token.ThrowIfCancellationRequested();
            File.Move(temp, Path.Combine(target.Folder, "latest.json"), true);
        }
        finally { File.Delete(temp); }
        return WithConditionalReport(target, receipt);
    }

    private static VerifyReceipt WithConditionalReport(VerifyTarget target, VerifyReceipt receipt)
    {
        if (receipt.PixelFamiliesSha256 == null) return receipt;
        try
        {
            string detail = Path.Combine(Path.GetDirectoryName(target.Report(receipt.RunId))!, "pixel-families.json");
            byte[] bytes = FanSequenceBridge.ReadFile(detail,1024 * 1024);
            if (Convert.ToHexString(SHA256.HashData(bytes)) != receipt.PixelFamiliesSha256) return receipt;
            using var doc = JsonDocument.Parse(bytes);
            string? Source(string name)
            {
                if (!doc.RootElement.TryGetProperty(name,out var entry) || FanSequenceBridge.ReadString(entry,"path") is not { } path ||
                    !string.Equals(Path.GetDirectoryName(path),Path.GetFullPath(target.Session.Directory),StringComparison.OrdinalIgnoreCase) ||
                    !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path),@"^draws-[1-9][0-9]*-[1-9][0-9]*(?:-shot-[1-9][0-9]*)?\.json\z"))
                    return null;
                try
                {
                    return (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                        FanSequenceBridge.ReadString(entry,"reportSha256") == Convert.ToHexStringLower(SHA256.HashData(FanSequenceBridge.ReadFile(path,32*1024*1024)))
                        ? path : null;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
            }
            return receipt with { ConditionalReport = Source("conditional"), StencilReport = Source("stencil") };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
        { return receipt; }
    }

    private static string VerifyReportHash(string report) =>
        Convert.ToHexString(SHA256.HashData(FanSequenceBridge.ReadFile(report, 1024 * 1024)));

    private void DisposePresetVerification()
    {
        if (burstTrial is { } trial)
            _ = trial.Work.ContinueWith(t => { _ = t.Exception; trial.Stop.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (verificationLookup != null)
            _ = verificationLookup.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (verificationRun is { } run)
            _ = run.Work.ContinueWith(t => { _ = t.Exception; run.Stop.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
