namespace VfxRecorder;

// Batch: verifies, records and exports a list of presets one after another (R3). Only the order of
// things and what happens when one goes wrong; everything done in the game is behind IBatchHost.
internal enum BatchStep { None, Select, Clear, Aim, Verify, Plan, Record, Export }
internal enum BatchStatus { Waiting, Running, Done, Failed }

internal sealed class BatchItem(string path, string name, string group)
{
    internal readonly string Path = path, Name = name, Group = group;
    internal BatchStatus Status;
    internal string Note = "";
    internal string? Folder { get; set; }
}

// Done: this step is finished. Error: this effect cannot be recorded, go on with the next one.
// Scene: something outside is in the way; the batch waits and does this effect again.
// Again: play this effect once more, from an empty screen (R3g). Retake: only this step once more (R3i).
// The host decides how often.
internal readonly record struct BatchPoll(bool Done, string? Error = null, string? Scene = null, bool Again = false, bool Retake = false)
{
    internal static readonly BatchPoll Waiting = new(false), Finished = new(true);
    internal static BatchPoll Failed(string error) => new(false, error);
    internal static BatchPoll Interrupted(string scene) => new(false, Scene: scene);
    internal static readonly BatchPoll Replay = new(false, Again: true), Redo = new(false, Retake: true);
}

internal interface IBatchHost
{
    long Now { get; }                       // milliseconds
    bool Idle { get; }                      // nothing of an earlier step is still running
    bool Recorded { get; }                  // the take is complete and only being written to the disk
    string? SceneProblem();                 // the camera, the place or the character is not what it was at the start
    string? SpaceProblem();                 // no room for another recording
    void Begin(BatchStep step, BatchItem item);
    BatchPoll Poll(BatchStep step, BatchItem item);
    void Abort(BatchStep step);             // stop what the step started; Idle tells when it has ended
}

internal sealed class BatchQueue(IBatchHost host, IReadOnlyList<BatchItem> items)
{
    internal const int FailuresInARow = 3;
    // Steps with waits of their own end by themselves; these are for what never answers. A take is waited for up to
    // 90 seconds, and up to 5 minutes more while it is written (FanSequenceBridge.WriteTimeout).
    private static long Limit(BatchStep step) => step switch
    {
        BatchStep.Select => 30_000, BatchStep.Clear => 15_000, BatchStep.Aim => 15_000, BatchStep.Plan => 60_000,
        BatchStep.Verify => 240_000, BatchStep.Record => 420_000, _ => long.MaxValue,
    };
    private const long SettleLimit = 60_000;

    private long since;
    private int failures;
    private bool settling, abandoned;

    internal IReadOnlyList<BatchItem> Items => items;
    internal BatchStep Step { get; private set; }
    internal BatchItem? Current { get; private set; }
    internal string? Paused { get; private set; }
    internal bool Stopping { get; private set; }
    internal bool Finished { get; private set; }
    // From here on it needs neither the scene nor the camera, but the next effect does.
    private bool Recorded => Step == BatchStep.Export || Step == BatchStep.Record && host.Recorded;
    internal bool NeedsScene => !Finished && Paused == null && (!Recorded || !Stopping && items.Any(i => i.Status == BatchStatus.Waiting));

    // What is already recorded is still written and exported.
    internal void Stop() => Stopping = true;
    // Unless the take itself is not wanted.
    internal void Abandon() => Stopping = abandoned = true;

    internal void Resume()
    {
        if (Paused == null) return;
        Paused = null;
        failures = 0;
        since = host.Now;
    }

    internal void Update()
    {
        if (Finished) return;
        if (settling)
        {
            if (host.Idle) settling = false;
            else if (host.Now - since > SettleLimit && Stopping) Finished = true;
            else if (host.Now - since > SettleLimit && Paused == null) Paused = "上一步没有正常结束。请等面板空闲后再继续，或停止批量录制。";
            if (settling) return;
        }
        if (Current == null) { Next(); return; }
        if (Stopping && (!Recorded || abandoned && Step == BatchStep.Record)) { Leave(BatchStatus.Waiting, "已停止，还没有录。"); return; }
        if (!Recorded && host.SceneProblem() is { } moved) { Interrupt(moved + "正在录的这个会重新录。"); return; }
        var poll = host.Poll(Step, Current);
        if (poll.Scene is { } scene) Interrupt(scene);
        else if (poll.Error is { } error) Fail(error);
        else if (poll.Again) Enter(BatchStep.Clear);
        else if (poll.Retake) Enter(Step);
        else if (poll.Done) Advance();
        else if (host.Now - since > Limit(Step)) Fail(Step switch
        {
            BatchStep.Select => "读取预设超时。", BatchStep.Clear => "上一个特效没有清掉。", BatchStep.Aim => "镜头没有摆好。", BatchStep.Verify => "验证超时。",
            BatchStep.Plan => "整理验证结果超时。", _ => "录制超时。",
        });
    }

    private void Next()
    {
        if (Stopping) { Finished = true; return; }
        if (Paused != null) return;
        if (items.FirstOrDefault(i => i.Status == BatchStatus.Waiting) is not { } next) { Finished = true; return; }
        if ((host.SceneProblem() ?? host.SpaceProblem()) is { } problem) { Paused = problem; return; }
        Current = next;
        next.Status = BatchStatus.Running;
        next.Note = "";
        Enter(BatchStep.Select);
    }

    private void Enter(BatchStep step)
    {
        Step = step;
        since = host.Now;
        try { host.Begin(step, Current!); }
        catch (Exception error) { Fail(error.GetBaseException().Message); }
    }

    private void Advance()
    {
        if (Step != BatchStep.Export) { Enter(Step + 1); return; }
        failures = 0;
        Current!.Status = BatchStatus.Done;
        (Current, Step) = (null, BatchStep.None);
        (settling, since) = (true, host.Now);
    }

    // Not the effect's fault: it is done again once the scene is back.
    private void Interrupt(string reason)
    {
        Leave(BatchStatus.Waiting, "");
        Paused = reason;
    }

    private void Fail(string error)
    {
        Leave(BatchStatus.Failed, error);
        // One effect can be odd; several in a row mean that something else is wrong.
        if (++failures >= FailuresInARow && items.Any(i => i.Status == BatchStatus.Waiting))
            Paused = $"连续 {failures} 个没有录成，先停在这里。请看下面的原因，处理好再继续。";
    }

    private void Leave(BatchStatus status, string note)
    {
        host.Abort(Step);
        Current!.Status = status;
        Current.Note = note;
        (Current, Step) = (null, BatchStep.None);
        (settling, since) = (true, host.Now);
    }
}
