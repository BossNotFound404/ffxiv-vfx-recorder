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
    private const int EmptySamples = 3, PlayingSamples = 8;
    private readonly IGameGui verificationGameGui;
    private readonly IObjectTable verificationObjects;
    private enum VerifyPhase { Empty, AwaitPlayback, Playing, CheckScene, Analyze }
    private sealed record VerifyReceipt(int Version, string Algorithm, string Path, string GameBuild, string AssetSha256,
        Guid RunId, DateTimeOffset Completed, string Summary, string ReportSha256);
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
    private bool VerificationBusy => verificationRun != null || Volatile.Read(ref verificationStartPath) != null;
    private bool VerificationUsingScene => VerificationBusy && verificationRun?.Phase != VerifyPhase.Analyze;

    private void DrawPresetVerification(EffectPreset selected)
    {
        ImGui.Separator();
        ImGui.TextUnformatted("游戏内验证");
        if (verificationRun is { } run)
        {
            var phase = run.Phase;
            WrappedPresetText(run.StopReason.Length > 0 ? run.StopReason : phase switch
            {
                VerifyPhase.Empty => $"正在采空场 {run.Samples}/{EmptySamples}。保持机位，先不要播放特效。",
                VerifyPhase.AwaitPlayback => "空场已采好。请在 VFXEditor 循环播放当前预设，或准备连续触发。画面中央出现目标后点下方按钮，期间只播放这一项。最多等 2 分钟。",
                VerifyPhase.Playing => $"正在采播放画面 {run.Samples}/{PlayingSamples}。保持机位，让目标持续可见；短特效请重复触发。",
                VerifyPhase.CheckScene => "正在核对两组采样的机位。",
                _ => "采样完成，正在本机比较绘制。可以移动镜头了。",
            });
            if (run.StopReason.Length == 0 && phase == VerifyPhase.AwaitPlayback &&
                ImGui.Button("特效正在播放，采播放样本")) run.StartPlaying.TrySetResult();
            if (run.StopReason.Length == 0 && phase != VerifyPhase.Analyze && ImGui.Button("取消本次验证"))
                Interlocked.Exchange(ref verificationCancel, 1);
            return;
        }

        WrappedPresetText("固定机位，将目标放在画面中央 512 × 512 区域，把录制器、VFXEditor 面板和鼠标移到边缘。先清空目标，再采空场。");
        var current = verificationTarget;
        bool ready = current != null && current.Path == selected.Path;
        if (ready && current!.Last is { } last)
        {
            string method = last.Algorithm == PresetDrawComparison.LegacySchema ? " · 旧版绘制状态报告" : "";
            WrappedPresetText($"上次验证 · {last.Completed.ToLocalTime():yyyy-MM-dd HH:mm} · 游戏 {last.GameBuild}{method}");
            WrappedPresetText(last.Summary);
            string report = current.Report(last.RunId);
            if (ImGui.SmallButton("打开验证报告目录")) OpenDirectory(Path.GetDirectoryName(report)!);
            ImGui.SameLine();
            if (ImGui.SmallButton("复制报告路径")) ImGui.SetClipboardText(report);
        }
        if (ready && current!.CacheNotice.Length > 0) WrappedPresetText(current.CacheNotice);
        if (verificationLookupPath == selected.Path && verificationNotice.Length > 0) WrappedPresetText(verificationNotice);
        ImGui.BeginDisabled(!ready || !CanBegin());
        if (ImGui.Button(ready && current!.Last != null ? "重新验证，采 3 份空场" : "采 3 份空场"))
            Interlocked.CompareExchange(ref verificationStartPath, selected.Path, null);
        ImGui.EndDisabled();
        if (!IsBusy() && ImGui.SmallButton("重查本机特效与采集目录"))
            Interlocked.Exchange(ref verificationRefresh, 1);
        WrappedPresetText("报告会列出重复增加的绘制组和对应镜头。支持绘制身份的扩展会补充着色器、资源、目标及可能的颜色或深度写入线索。具体绘制归属、透明图层和 AE 导出仍待验证。");
    }

    private int verificationCancel;

    private void UpdatePresetVerification()
    {
        if (!framework.IsInFrameworkUpdateThread) return;
        if (verificationRun is { } active)
        {
            if (Interlocked.Exchange(ref verificationCancel, 0) != 0)
                StopVerification(active, "本次验证已取消。可以清空目标后重新采样。");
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
                if (!active.Work.IsCompleted) return;
                var receipt = active.Work.GetAwaiter().GetResult();
                verificationTarget = active.Target with { Last = receipt, CacheNotice = "" };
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
        }

        string? path = pickedPreset is { CaptureKind: PresetCaptureKind.Unverified } selected ? selected.Path : null;
        if (verificationLookup is { IsCompleted: true } done)
        {
            verificationLookup = null;
            try { verificationTarget = done.GetAwaiter().GetResult(); verificationNotice = ""; }
            catch (Exception ex) { verificationTarget = null; verificationNotice = VerifyFailure(ex); }
        }
        bool refresh = Interlocked.Exchange(ref verificationRefresh, 0) != 0;
        if (verificationLookup == null && (path != verificationLookupPath || refresh) && (open || path == null))
        {
            verificationLookupPath = path;
            verificationTarget = null;
            verificationNotice = path == null ? "" : "正在读取本地 AVFX、游戏版本和上次结果。";
            if (path != null)
            {
                var token = lifetime.Token;
                verificationLookup = Task.Run(() => LoadVerifyTargetAsync(path, token), token);
            }
        }

        string? requested = Interlocked.Exchange(ref verificationStartPath, null);
        if (requested == null || requested != path || verificationTarget is not { } target || target.Path != requested) return;
        try
        {
            if (!CanBegin()) throw new InvalidOperationException("请登录角色，等当前操作和切场完成，再采空场。");
            var run = new VerifyRun(target, ReadVerifyScene(), lifetime.Token);
            verificationNotice = "";
            run.Work = Task.Run(() => VerifyAsync(run));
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
        Vector3 center = player.Position + Vector3.UnitY;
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

    private bool VerifySceneStillMatches(VerifyScene scene)
    {
        if (!client.IsLoggedIn || condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51] ||
            client.TerritoryType != scene.Territory || client.MapId != scene.Map || client.Instance != scene.Instance ||
            client.IsGPosing != scene.GPose || StudioTransitioning()) return false;
        foreach (var anchor in scene.Anchors)
        {
            if (!verificationGameGui.WorldToScreen(anchor.World, out var point, out _) ||
                !(Vector2.DistanceSquared(point, anchor.Screen) <= 4)) return false;
        }
        return true;
    }

    private async Task<VerifyTarget> LoadVerifyTargetAsync(string path, CancellationToken token)
    {
        var resource = await presetData.GetFileAsync<FileResource>(path, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("本地游戏中找不到该 AVFX，请检查预设路径。");
        string sha = Convert.ToHexString(SHA256.HashData(resource.Data));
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
                saved.ReportSha256 != VerifyReportHash(target.Report(saved.RunId))) throw new InvalidDataException();
            return target with { Last = saved };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return target with { CacheNotice = "上次验证的本地索引或报告已缺失或损坏。可重新采样。" };
        }
    }

    private static async Task<VerifyReceipt> VerifyAsync(VerifyRun run)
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
        run.Phase = VerifyPhase.CheckScene;
        await run.SceneChecked.Task.WaitAsync(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        string report = target.Report(id);
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        string summary = PresetDrawComparison.Analyze(empty, playing, target.Path, report);
        if (summary.Length > 1000) summary = summary[..999] + "…";
        token.ThrowIfCancellationRequested();
        return SaveVerifyReceipt(target, id, summary, token);
    }

    private static VerifyReceipt SaveVerifyReceipt(VerifyTarget target, Guid id, string summary, CancellationToken token)
    {
        string report = target.Report(id);
        var receipt = new VerifyReceipt(1, PresetDrawComparison.Schema, target.Path, target.GameBuild, target.AssetSha256,
            id, DateTimeOffset.Now, summary, VerifyReportHash(report));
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
        return receipt;
    }

    private static string VerifyReportHash(string report) =>
        Convert.ToHexString(SHA256.HashData(FanSequenceBridge.ReadFile(report, 1024 * 1024)));

    private void DisposePresetVerification()
    {
        if (verificationLookup != null)
            _ = verificationLookup.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        if (verificationRun is { } run)
            _ = run.Work.ContinueWith(t => { _ = t.Exception; run.Stop.Dispose(); }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
