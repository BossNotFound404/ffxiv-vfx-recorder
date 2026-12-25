using VfxRecorder;

// The order of a batch, and what it does when something goes wrong, with a pretend game.
internal static class BatchChecks
{
    private sealed class Game : IBatchHost
    {
        internal long Clock;
        internal string? Scene, Space;
        internal bool Stuck, Written;
        internal readonly List<string> Log = [];
        internal Func<BatchStep, BatchItem, BatchPoll> Answer = (_, _) => BatchPoll.Finished;
        internal Action<BatchStep, BatchItem> OnBegin = (_, _) => { };
        private bool working;
        public long Now => Clock;
        public bool Idle => !working && !Stuck;
        public bool Recorded => Written;
        public string? SceneProblem() => Scene;
        public string? SpaceProblem() => Space;
        public void Begin(BatchStep step, BatchItem item)
        {
            if (step == BatchStep.Select) Require(!working, "上一个没有结束就开始了下一个。");
            working = true;
            Log.Add(step + ":" + item.Path);
            OnBegin(step, item);
        }
        public BatchPoll Poll(BatchStep step, BatchItem item)
        {
            var answer = Answer(step, item);
            if (step == BatchStep.Export && (answer.Done || answer.Error != null)) working = false;
            return answer;
        }
        public void Abort(BatchStep step) { Log.Add("abort:" + step); working = false; }
    }

    private static BatchItem[] Items(int count) => Enumerable.Range(1, count).Select(i => new BatchItem("e" + i, "特效" + i, "组")).ToArray();

    private static void Run(BatchQueue queue, Game game, int updates = 400)
    {
        for (int i = 0; i < updates && !queue.Finished && queue.Paused == null; i++) { game.Clock += 100; queue.Update(); }
    }

    internal static void Run()
    {
        var game = new Game();
        var items = Items(10);
        var queue = new BatchQueue(game, items);
        Run(queue, game);
        string[] steps = ["Select", "Clear", "Aim", "Verify", "Plan", "Record", "Export"];
        Require(queue.Finished && items.All(i => i.Status == BatchStatus.Done) &&
            game.Log.SequenceEqual(items.SelectMany(i => steps.Select(s => s + ":" + i.Path))), "十个应按顺序各走一遍七步。");

        // One that fails is left out; the others are recorded.
        game = new Game { Answer = (step, item) => step == BatchStep.Verify && item.Path == "e2" ? BatchPoll.Failed("没有播放出来") : BatchPoll.Finished };
        queue = new BatchQueue(game, items = Items(4));
        Run(queue, game);
        Require(queue.Finished && items[1] is { Status: BatchStatus.Failed, Note: "没有播放出来" } && items.Count(i => i.Status == BatchStatus.Done) == 3 &&
            game.Log.Contains("abort:Verify") && !game.Log.Contains("Record:e2"), "失败的应跳过并留下原因。");

        // Three in a row: something else is wrong. Not when there is nothing left to save.
        game = new Game { Answer = (step, _) => step == BatchStep.Record ? BatchPoll.Failed("x") : BatchPoll.Finished };
        queue = new BatchQueue(game, items = Items(5));
        Run(queue, game);
        Require(queue.Paused != null && !queue.Finished && !queue.NeedsScene && items.Count(i => i.Status == BatchStatus.Failed) == 3, "连续三个失败应暂停。");
        queue.Resume();
        Run(queue, game);
        Require(queue.Finished && queue.Paused == null && items.All(i => i.Status == BatchStatus.Failed), "继续后应录完剩下的。");
        game = new Game { Answer = (step, item) => step == BatchStep.Export && item.Path is "e1" or "e2" or "e4" or "e5" ? BatchPoll.Failed("x") : BatchPoll.Finished };
        queue = new BatchQueue(game, items = Items(6));
        Run(queue, game);
        Require(queue.Finished && queue.Paused == null, "中间有成功的，不算连续失败。");

        // What a step finds in the way is not a failure either, however often.
        bool pushedAway = true;
        game = new Game();
        game.Answer = (step, _) => step == BatchStep.Aim && pushedAway ? BatchPoll.Interrupted("镜头在动") : BatchPoll.Finished;
        queue = new BatchQueue(game, items = Items(3));
        for (int i = 0; i < 4; i++)
        {
            Run(queue, game);
            Require(queue.Paused == "镜头在动" && items.All(x => x.Status == BatchStatus.Waiting) && !game.Log.Contains("Verify:e1"), "镜头自己在动时应暂停等待。");
            queue.Resume();
        }
        pushedAway = false;
        Run(queue, game);
        Require(queue.Finished && items.All(i => i.Status == BatchStatus.Done), "镜头停住后应从同一个继续录完。");

        // R3i: verified once, only the take is done again.
        game = new Game();
        game.Answer = (step, item) => step == BatchStep.Record && item.Path == "e2" && game.Log.Count(l => l == "Record:e2") < 3 ? BatchPoll.Redo : BatchPoll.Finished;
        queue = new BatchQueue(game, items = Items(3));
        Run(queue, game);
        Require(queue.Finished && items.All(i => i.Status == BatchStatus.Done) && game.Log.Count(l => l == "Record:e2") == 3 && game.Log.Count(l => l == "Verify:e2") == 1 &&
            game.Log.Count(l => l == "Clear:e2") == 1 && game.Log.Count(l => l == "Export:e2") == 1, "录空时应只重录，不重新验证。");
        // R3g: an effect that did not come up is played again from an empty screen; then it counts as any other.
        foreach (var at in new[] { BatchStep.Plan, BatchStep.Record })
        {
            game = new Game();
            game.Answer = (step, item) => step == at && item.Path == "e2" && game.Log.Count(l => l == at + ":e2") < 3 ? BatchPoll.Replay : BatchPoll.Finished;
            queue = new BatchQueue(game, items = Items(3));
            Run(queue, game);
            Require(queue.Finished && items.All(i => i.Status == BatchStatus.Done) && game.Log.Count(l => l == "Clear:e2") == 3 && game.Log.Count(l => l == "Verify:e2") == 3 &&
                game.Log.Count(l => l == "Select:e2") == 1 && game.Log.Count(l => l == "Clear:e3") == 1, "没有显示出来的应清场后重放：" + at);
        }
        game = new Game();
        queue = new BatchQueue(game, items = Items(2));
        game.Answer = (step, _) => { if (step != BatchStep.Plan) return BatchPoll.Finished; queue.Stop(); return BatchPoll.Replay; };
        Run(queue, game);
        Require(queue.Finished && items.All(i => i.Status == BatchStatus.Waiting), "重放时也应能停止。");

        // The camera moves while recording: stopped, and the same effect again after that.
        game = new Game();
        queue = new BatchQueue(game, items = Items(3));
        game.Answer = (step, item) =>
        {
            if (step == BatchStep.Record && item.Path == "e2" && game.Log.Count(l => l == "Record:e2") == 1) { game.Scene = "动了"; return BatchPoll.Waiting; }
            return BatchPoll.Finished;
        };
        Run(queue, game);
        Require(queue.Paused == "动了正在录的这个会重新录。" && items[1].Status == BatchStatus.Waiting && game.Log[^1] == "abort:Record", "机位变化应放弃这一个并暂停。");
        queue.Resume();
        Run(queue, game);
        Require(queue.Paused == "动了" && items[1].Status == BatchStatus.Waiting, "机位没有还原时不应继续。");
        game.Scene = null;
        queue.Resume();
        Run(queue, game);
        Require(queue.Finished && items.All(i => i.Status == BatchStatus.Done) && game.Log.Count(l => l == "Record:e2") == 2 && game.Log.Count(l => l == "Record:e1") == 1,
            "还原后应重录这一个，已录好的不重录。");

        // Exporting does not need the camera; the next effect does.
        game = new Game();
        queue = new BatchQueue(game, items = Items(2));
        game.Answer = (step, _) => { if (step == BatchStep.Export) game.Scene = "动了"; return BatchPoll.Finished; };
        Run(queue, game);
        Require(items[0].Status == BatchStatus.Done && items[1].Status == BatchStatus.Waiting && queue.Paused == "动了", "导出时动镜头不应毁掉已录好的。");

        // Stop: the take being made is dropped, one being exported is kept.
        foreach (var step in new[] { BatchStep.Verify, BatchStep.Record, BatchStep.Export })
        {
            game = new Game();
            queue = new BatchQueue(game, items = Items(3));
            int waits = 0;
            game.Answer = (now, _) =>
            {
                if (now != step) return BatchPoll.Finished;
                if (waits == 0) queue.Stop();
                return waits++ < 3 ? BatchPoll.Waiting : BatchPoll.Finished;
            };
            Run(queue, game);
            Require(queue.Finished && items[0].Status == (step == BatchStep.Export ? BatchStatus.Done : BatchStatus.Waiting) &&
                items[1].Status == BatchStatus.Waiting && !game.Log.Contains("Select:e2"), "停止不对：" + step);
        }

        // Once a take is complete and only being written, neither the camera nor stopping costs it (found by the review before the release).
        foreach (bool stop in new[] { false, true })
        {
            game = new Game();
            queue = new BatchQueue(game, items = Items(2));
            int writes = 0;
            bool needed = true;
            game.Answer = (step, _) =>
            {
                game.Written = step == BatchStep.Record && ++writes < 5;
                if (!game.Written) return BatchPoll.Finished;
                if (stop) queue.Stop(); else game.Scene = "动了";
                needed = queue.NeedsScene;
                return BatchPoll.Waiting;
            };
            Run(queue, game);
            Require(items[0].Status == BatchStatus.Done && items[1].Status == BatchStatus.Waiting && game.Log.Count(l => l == "Record:e1") == 1 &&
                !game.Log.Any(l => l.StartsWith("abort")) && (stop ? queue.Finished && !needed : queue.Paused == "动了" && needed), "写进硬盘时动镜头或停止，不应丢掉已录完的：" + (stop ? "停止" : "动镜头"));
        }
        // Giving one take up is something else: gone while it is written, as before; what is being exported is finished.
        foreach (bool writing in new[] { true, false })
        {
            game = new Game();
            queue = new BatchQueue(game, items = Items(1));
            int polls = 0;
            game.Answer = (step, _) =>
            {
                if (step != (writing ? BatchStep.Record : BatchStep.Export)) return BatchPoll.Finished;
                game.Written = writing;
                queue.Abandon();
                return polls++ < 3 ? BatchPoll.Waiting : BatchPoll.Finished;
            };
            Run(queue, game);
            Require(queue.Finished && items[0].Status == (writing ? BatchStatus.Waiting : BatchStatus.Done) && game.Log.Contains("abort:Record") == writing, "放弃这次录制不对：" + (writing ? "写硬盘" : "导出"));
        }
        // Not shown after all: played again only from where it was tried.
        game = new Game();
        queue = new BatchQueue(game, items = Items(1));
        game.Answer = (step, _) =>
        {
            if (step != BatchStep.Record || game.Log.Count(l => l == "Record:e1") > 1) return BatchPoll.Finished;
            if (game.Written) { game.Written = false; return BatchPoll.Redo; }
            (game.Written, game.Scene) = (true, "动了");
            return BatchPoll.Waiting;
        };
        Run(queue, game);
        Require(queue.Paused == "动了正在录的这个会重新录。" && items[0].Status == BatchStatus.Waiting, "重录前应检查机位。");

        // A take that fills the picture is written to a slow disk for minutes, as long as the recorder itself waits for it.
        long begun = 0;
        game = new Game { OnBegin = (step, _) => { if (step == BatchStep.Record) begun = game!.Clock; } };
        game.Answer = (step, _) => step == BatchStep.Record && game.Clock - begun < 390_000 ? BatchPoll.Waiting : BatchPoll.Finished;
        queue = new BatchQueue(game, items = Items(1));
        Run(queue, game, 5000);
        Require(items[0].Status == BatchStatus.Done, "写硬盘很久的录制不应当作没有回应：" + items[0].Note);

        // Nothing waits for ever.
        foreach (var step in new[] { BatchStep.Select, BatchStep.Clear, BatchStep.Aim, BatchStep.Verify, BatchStep.Plan, BatchStep.Record })
        {
            game = new Game { Answer = (now, item) => now == step && item.Path == "e1" ? BatchPoll.Waiting : BatchPoll.Finished };
            queue = new BatchQueue(game, items = Items(2));
            Run(queue, game, 5000);
            Require(queue.Finished && items[0].Status == BatchStatus.Failed && items[0].Note.Contains("时") | items[0].Note.Contains("清掉") | items[0].Note.Contains("摆好") && items[1].Status == BatchStatus.Done, "没有回应时应超时跳过：" + step);
        }
        game = new Game { Answer = (step, _) => step == BatchStep.Verify ? BatchPoll.Failed("x") : BatchPoll.Finished };
        queue = new BatchQueue(game, items = Items(2));
        game.OnBegin = (_, _) => game.Stuck = true;
        Run(queue, game, 5000);
        Require(queue.Paused != null && !game.Log.Contains("Select:e2"), "上一步没有结束时不应开始下一个。");
        queue.Stop();
        for (int i = 0; i < 700; i++) { game.Clock += 100; queue.Update(); }
        Require(queue.Finished, "卡住时也应能停止。");

        // No room: before a take, not in the middle of one.
        game = new Game { Space = "满了" };
        queue = new BatchQueue(game, items = Items(1));
        Run(queue, game);
        Require(queue.Paused == "满了" && game.Log.Count == 0, "空间不足时不应开始。");
        game.Space = null;
        queue.Resume();
        Run(queue, game);
        Require(queue.Finished && items[0].Status == BatchStatus.Done, "腾出空间后应能继续。");

        // A step that cannot even start.
        game = new Game { OnBegin = (step, item) => { if (step == BatchStep.Select && item.Path == "e1") throw new InvalidOperationException("预设没了"); } };
        queue = new BatchQueue(game, items = Items(2));
        Run(queue, game);
        Require(queue.Finished && items[0].Note == "预设没了" && items[1].Status == BatchStatus.Done, "开始时出错应跳过。");
        // Finding an effect: every word somewhere, in any order and case.
        var fire = new EffectPreset("vfx/omen/eff/a_x0m.avfx", "地面火圈", "P2 开场", "妖星乱舞");
        Require(EffectSearch.Matches(fire, "") && EffectSearch.Matches(fire, "  ") && EffectSearch.Matches(fire, "火圈 p2") &&
            EffectSearch.Matches(fire, "X0M") && EffectSearch.Matches(fire, "乱舞　火") && !EffectSearch.Matches(fire, "火圈 p3"), "搜索应匹配名字、备注、分组和路径里的每个词。");
        Console.WriteLine("Batch checks passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
