using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

// 0.5.0-dev: whole-viewport generic recording of the draws found by the
// latest same-session preset verification. Unlike the four-frame trial it
// does not require the camera to stay put: draw keys are session-scoped and
// independent of the camera.
public sealed partial class Plugin
{
    private sealed record GenericOutput(Guid RunId, string Folder, int Frames, int[] Mismatch);
    private sealed class GenericTrial(Guid runId, FanProbeSession session, string[] keys, int frames, CancellationToken lifetimeToken)
    {
        internal readonly Guid RunId = runId;
        internal readonly FanProbeSession Session = session;
        internal readonly string[] Keys = keys;
        internal readonly int Frames = frames;
        internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        internal Task<GenericOutput> Work = null!;
        internal volatile bool Recording, Exporting, SaveRequested;
    }

    private volatile GenericTrial? genericTrial;
    private volatile GenericOutput? genericOutput;
    private (Guid RunId, GenericSequence.Plan Plan)? genericPlan;
    private string genericNotice = "";
    private HashSet<string> genericChecked = [];
    private float genericSeconds = GenericSequence.DefaultFrames / 60f;
    private int genericStart, genericCancel;

    private bool DrawGenericTrial()
    {
        if (genericTrial is not { } trial) return false;
        WrappedPresetText(trial.Exporting ? "通用录制已结束，正在本机整理 EXR 序列和 AE 导入脚本。可以移动镜头。"
            : trial.Recording ? $"正在通用录制（最多 {trial.Frames / 60f:0.#} 秒）。播放特效，录够后点「停止并保存」。"
            : "正在向采集扩展发送通用录制请求……");
        if (trial.Recording && !trial.Exporting && !trial.SaveRequested && ImGui.Button("停止并保存")) trial.SaveRequested = true;
        if (!trial.Exporting)
        {
            ImGui.SameLine();
            if (ImGui.Button("取消通用录制")) Interlocked.Exchange(ref genericCancel, 1);
        }
        return true;
    }

    private void DrawGenericOffer(VerifyTarget target, VerifyReceipt receipt)
    {
        ImGui.Separator();
        ImGui.TextUnformatted("通用试录（实验 · 0.5.0-dev）");
        if (genericOutput is { } output && output.RunId == receipt.RunId)
        {
            string check = output.Mismatch.Length == 0 ? "灰底自检全部通过。"
                : $"灰底自检有 {output.Mismatch.Length} 帧不符合相乘 + 相加模型（见 sequence.json 的 affineMismatchSourceFrames）。";
            WrappedPresetText($"已导出 {output.Frames} 帧全画幅相乘、相加 EXR 序列。{check}在 AE 中运行「{GenericSequence.Importer}」。");
            if (ImGui.SmallButton("打开通用序列目录")) OpenDirectory(output.Folder);
        }
        if (genericPlan is not { } plan || plan.RunId != receipt.RunId)
        {
            try
            {
                genericPlan = (receipt.RunId, GenericSequence.Collect(target.Report(receipt.RunId), target.Session));
                genericChecked = genericPlan.Value.Plan.Defaults().ToHashSet();
                genericNotice = "";
            }
            catch (Exception e)
            {
                genericPlan = null;
                if (genericNotice.Length == 0) genericNotice = ShortBurstFailure(e);
                WrappedPresetText(genericNotice);
                return;
            }
            plan = genericPlan.Value;
        }
        var candidates = plan.Plan.Keys;
        WrappedPresetText($"播放时出现、空场里没有的绘制共 {candidates.Length} 个标识。默认勾选在至少两张变化样本中出现的完整混合绘制；" +
            "不混合或只写部分颜色通道的多半是特效灯光重新照亮的场景，勾上会把原地面带进图层。最多 16 个。");
        if (ImGui.TreeNode($"候选标识（已选 {genericChecked.Count}）###genericKeys"))
        {
            foreach (var key in candidates)
            {
                bool on = genericChecked.Contains(key.Key);
                ImGui.BeginDisabled(!on && genericChecked.Count >= GenericSequence.MaxKeys);
                if (ImGui.Checkbox(key.Label + "###" + key.Key, ref on))
                {
                    if (on) genericChecked.Add(key.Key); else genericChecked.Remove(key.Key);
                }
                ImGui.EndDisabled();
            }
            if (ImGui.SmallButton("恢复默认勾选")) genericChecked = plan.Plan.Defaults().ToHashSet();
            ImGui.TreePop();
        }
        ImGui.SetNextItemWidth(160);
        ImGui.SliderFloat("最长秒数", ref genericSeconds, 1f, GenericSequence.MaxFrames / 60f, "%.1f");
        string[] keys = candidates.Where(k => genericChecked.Contains(k.Key)).Select(k => k.Key).ToArray();
        if (genericNotice.Length > 0) WrappedPresetText(genericNotice);
        ImGui.BeginDisabled(keys.Length == 0 || !CanBegin());
        if (ImGui.Button($"通用试录（{keys.Length} 组标识）")) Interlocked.Exchange(ref genericStart, 1);
        ImGui.EndDisabled();
    }

    private bool UpdateGenericTrial()
    {
        if (genericTrial is { } trial)
        {
            if (Interlocked.Exchange(ref genericCancel, 0) != 0 && !trial.Stop.IsCancellationRequested) trial.Stop.Cancel();
            if (!trial.Work.IsCompleted) return true;
            try
            {
                genericOutput = trial.Work.GetAwaiter().GetResult();
                genericNotice = "";
            }
            catch (Exception e)
            {
                genericNotice = trial.Stop.IsCancellationRequested ? "已取消通用录制。" : "通用试录未完成。" + ShortBurstFailure(e);
                if (!trial.Stop.IsCancellationRequested) log.Warning(e, "Generic trial failed");
            }
            trial.Stop.Dispose();
            genericTrial = null;
            return false;
        }
        if (Interlocked.Exchange(ref genericStart, 0) == 0) return false;
        try
        {
            var target = verificationTarget ?? throw new InvalidOperationException("请先完成一次验证。");
            var receipt = target.Last ?? throw new InvalidOperationException("请先完成一次验证。");
            if (genericPlan is not { } plan || plan.RunId != receipt.RunId || !CanBegin())
                throw new InvalidOperationException("验证结果已变化，请重新打开预设。");
            if (FanSequenceBridge.CurrentSession() != target.Session)
                throw new InvalidOperationException("当前游戏进程或采集目录已改变，请在本次登录中重新验证。");
            string[] keys = plan.Plan.Keys.Where(k => genericChecked.Contains(k.Key)).Select(k => k.Key)
                .Take(GenericSequence.MaxKeys).ToArray();
            if (keys.Length == 0) throw new InvalidOperationException("请至少勾选一个候选标识。");
            int frames = Math.Clamp((int)MathF.Round(genericSeconds * 60), 2, GenericSequence.MaxFrames);
            var next = new GenericTrial(receipt.RunId, target.Session, keys, frames, lifetime.Token);
            var assembly = pi.AssemblyLocation;
            next.Work = Task.Run(async () =>
            {
                var take = await GenericSequence.RecordAsync(next.Session, next.Keys, next.Frames, next.Stop.Token,
                    () => next.SaveRequested, () => next.Recording = true).ConfigureAwait(false);
                next.Exporting = true;
                string folder = await GenericSequence.ExportAsync(assembly, take, next.Stop.Token).ConfigureAwait(false);
                return new GenericOutput(next.RunId, folder, take.Frames, take.AffineMismatchFrames);
            });
            genericNotice = "";
            genericTrial = next;
            return true;
        }
        catch (Exception e)
        {
            genericNotice = ShortBurstFailure(e);
            return false;
        }
    }
}
