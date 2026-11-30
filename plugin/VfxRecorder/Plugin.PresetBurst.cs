using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

public sealed partial class Plugin
{
    // A follow-up belongs to the in-memory verified take. Loading a saved receipt cannot arm it.
    private sealed record BurstOffer(VerifyTarget Target, VerifyScene Scene, Guid RunId, PresetBurst.Plan Plan);
    private sealed record BurstOutput(Guid RunId, string Folder);
    private sealed class BurstTrial(BurstOffer offer, CancellationToken lifetimeToken)
    {
        internal readonly BurstOffer Offer = offer;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        internal readonly TaskCompletionSource Checked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task<string> Work = null!;
        internal volatile bool Captured, Exporting;
        internal string StopReason = "";
    }

    private volatile BurstOffer? burstOffer;
    private BurstOffer? burstRequested;
    private volatile BurstTrial? burstTrial;
    private volatile BurstOutput? burstOutput;
    private int burstCancel;

    private bool DrawBurstTrial()
    {
        if (burstTrial is not { } trial) return false;
        WrappedPresetText(trial.StopReason.Length > 0 ? trial.StopReason : trial.Exporting
            ? "四帧已封存，正在本机核对并导出 EXR 序列和 AE 导入脚本。可以移动镜头。"
            : "正在试录连续 4 帧。请保持原机位，只循环播放刚验证的特效。");
        if (ImGui.Button("取消四帧试录")) Interlocked.Exchange(ref burstCancel, 1);
        return true;
    }

    private void DrawBurstOffer(VerifyTarget target, VerifyReceipt receipt)
    {
        if (burstOutput is { } output && output.RunId == receipt.RunId)
        {
            WrappedPresetText("已导出连续 4 帧的相邻绘制组。打开目录可找到相乘、相加 EXR 序列及 import_group_sequence.jsx。取样范围以外和整段特效仍待验证。");
            if (ImGui.SmallButton("打开四帧序列目录")) OpenDirectory(output.Folder);
        }
        if (burstOffer is not { } offer || offer.RunId != receipt.RunId || target.Session != offer.Target.Session) return;
        WrappedPresetText("继续使用本次绘制组时，保持当前机位，循环播放同一个预设，让目标留在画面中央，然后试录。");
        ImGui.BeginDisabled(!CanBegin());
        if (ImGui.Button("试录连续 4 帧")) Interlocked.CompareExchange(ref burstRequested, offer, null);
        ImGui.EndDisabled();
    }

    private bool UpdateBurstTrial()
    {
        if (burstTrial is { } trial)
        {
            try
            {
                if (Interlocked.Exchange(ref burstCancel, 0) != 0)
                    StopBurst(trial, "已取消四帧试录，原有单帧验证结果仍可打开。");
                if (!trial.Exporting && !trial.Stop.IsCancellationRequested)
                {
                    if (!BurstSceneMatches(trial.Offer))
                        StopBurst(trial, "场地、预设或机位发生变化，已停止四帧试录。");
                    else if (trial.Captured)
                    {
                        trial.Exporting = true;
                        trial.Checked.TrySetResult();
                    }
                }
                if (!trial.Work.IsCompleted) return true;
                string folder = trial.Work.GetAwaiter().GetResult();
                if (!trial.Stop.IsCancellationRequested)
                {
                    burstOutput = new(trial.Offer.RunId, folder);
                    verificationNotice = "";
                }
            }
            catch (Exception e)
            {
                if (!trial.Work.IsCompleted)
                {
                    StopBurst(trial, "无法核对四帧采集的场地或机位，已停止本轮试录。");
                    return true;
                }
                verificationNotice = trial.StopReason.Length > 0 ? trial.StopReason : "四帧试录未完成。" + ShortBurstFailure(e);
                if (!trial.Stop.IsCancellationRequested) log.Warning(e, "Preset burst failed");
            }
            trial.Stop.Dispose();
            burstTrial = null;
        }
        if (burstOffer is { } offer)
        {
            bool valid;
            try { valid = BurstSceneMatches(offer); } catch { valid = false; }
            if (!valid) burstOffer = null;
        }
        var requested = Interlocked.Exchange(ref burstRequested, null);
        if (requested == null) return false;
        try
        {
            if (requested != burstOffer || !CanBegin() || !BurstSceneMatches(requested))
                throw new InvalidOperationException("本次验证的场地、预设或机位已改变，请重新验证后再试录。");
            var next = new BurstTrial(requested,lifetime.Token);
            var assembly = pi.AssemblyLocation;
            next.Work = Task.Run(() => RunBurstAsync(next, assembly));
            verificationNotice = "";
            burstTrial = next;
            return true;
        }
        catch (Exception e) { verificationNotice = ShortBurstFailure(e); return false; }
    }

    private static string ShortBurstFailure(Exception e)
    {
        string message = e.GetBaseException().Message;
        return message.Length > 220 ? message[..219] + "…" : message;
    }
    private bool BurstSceneMatches(BurstOffer offer) => verificationTarget?.Last?.RunId == offer.RunId &&
        verificationTarget.Session == offer.Target.Session && pickedPreset?.Path == offer.Target.Path && VerifySceneStillMatches(offer.Scene);

    private static void StopBurst(BurstTrial trial, string reason)
    {
        if (trial.Stop.IsCancellationRequested) return;
        trial.StopReason = reason;
        trial.Stop.Cancel();
    }
    private static async Task<string> RunBurstAsync(BurstTrial trial, FileInfo assembly)
    {
        var token = trial.Stop.Token;
        var offer = trial.Offer;
        var session = offer.Target.Session;
        if (FanSequenceBridge.CurrentSession() != session) throw new InvalidOperationException("当前游戏进程或采集目录已改变，请重新验证。");
        var tool = FrozenDrawControls.Find(assembly, "samePresentGroupSequenceV1")
            ?? throw new InvalidOperationException("缺少与本版匹配的四帧导出工具。");
        var clip = await PresetBurst.CaptureAsync(session, offer.Plan, token).ConfigureAwait(false);
        trial.Captured = true;
        await trial.Checked.Task.WaitAsync(TimeSpan.FromSeconds(10),token).ConfigureAwait(false);
        if (FanSequenceBridge.CurrentSession() != session) throw new InvalidOperationException("四帧结束时游戏进程或采集目录发生变化。");
        string folder = Path.GetDirectoryName(offer.Target.Report(offer.RunId))!;
        return await PresetBurst.ExportAsync(tool,clip,offer.Plan,folder,token).ConfigureAwait(false);
    }
}
