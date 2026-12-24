using System.Numerics;
using VfxRecorder;

// U3: the recorder's own playback against a stand-in of the game that ends the process' run, so to speak, where
// the real one would crash: an effect taken away twice, touched after its end, or written to as the wrong kind.
internal static class OwnPlaybackChecks
{
    private sealed class Game : IEffectCalls
    {
        internal sealed class Object(bool placed, string path) { internal bool Placed = placed, Started, Applied; internal string Path = path; internal Vector3 Position, Scale = Vector3.One; internal float Turn; internal nint From, To; }

        internal readonly Dictionary<nint, Object> Alive = [];
        internal readonly List<string> Order = [];
        internal bool Refuse;
        internal Action? OnGone;
        // The game gives memory back and uses it again at once: the worst case for a remembered address.
        private readonly Stack<nint> free = new([0x3000, 0x2000, 0x1000]);
        public event Action<nint>? Gone;

        private nint Make(Object made)
        {
            if (Refuse) return 0;
            nint address = free.Pop();
            Alive.Add(address, made);
            return address;
        }

        private Object Touch(nint address, bool placed) => Alive.TryGetValue(address, out var found) && found.Placed == placed ? found
            : throw new Exception("这里在真实游戏里会闪退：碰了已经不在的特效，或当成了另一类。");

        internal void End(nint address)
        {
            Touch(address, Alive.TryGetValue(address, out var o) && o.Placed);
            Gone?.Invoke(address);
            OnGone?.Invoke();
            Alive.Remove(address);
            free.Push(address);
        }

        public nint CreatePlaced(string path) => Make(new(true, path));
        public void StartPlaced(nint effect) { Touch(effect, true).Started = true; Order.Add("start"); }
        public void MovePlaced(nint effect, Vector3 position, float turn) { var o = Touch(effect, true); (o.Position, o.Turn, o.Applied) = (position, turn, false); Order.Add("move"); }
        public void ScalePlaced(nint effect, Vector3 scale) { var o = Touch(effect, true); (o.Scale, o.Applied) = (scale, false); }
        public void ApplyPlaced(nint effect) { Touch(effect, true).Applied = true; Order.Add("apply"); }
        public void RemovePlaced(nint effect) { Touch(effect, true); End(effect); }
        public nint CreateAttached(string path, nint from, nint to) => Make(new(false, path) { From = from, To = to });
        public void RemoveAttached(nint effect) { Touch(effect, false); End(effect); }
        public bool IsPlaced(nint effect) => Alive.TryGetValue(effect, out var o) && o.Placed;
        public bool IsAttached(nint effect) => Alive.TryGetValue(effect, out var o) && !o.Placed;
    }

    internal static void Run()
    {
        var game = new Game();
        OwnPlayback.Character? self = new(1, 0x10, new(1, 2, 3), 0.5f), target = null;
        using var own = new OwnPlayback(game, s => s == PresetSpawn.Target ? target : self, path => path != "vfx/missing.avfx");
        void Refused(Action play, string says)
        {
            int before = game.Alive.Count, listed = own.Spawned().Count;
            try { play(); }
            catch (InvalidOperationException e) when (e.Message.Contains(says)) { Require(game.Alive.Count == before && own.Spawned().Count == listed, "被拒绝的播放不应留下东西。"); return; }
            throw new InvalidOperationException("应拒绝播放：" + says);
        }

        own.Play("vfx/a.avfx", PresetSpawn.Ground);
        var (key, path, spawn) = own.Spawned().Single();
        nint address = own.EffectAddress(key);
        var made = game.Alive[address];
        Require(path == "vfx/a.avfx" && spawn == PresetSpawn.Ground && made is { Started: true, Applied: true, Turn: 0.5f } && made.Position == new Vector3(1, 2, 3) &&
            game.Order.SequenceEqual(["start", "move", "apply"]), "脚下的特效应放在角色的位置并朝向角色的方向。");
        own.Resize(key, new(5, 1, 6));
        Require(made.Scale == new Vector3(5, 1, 6) && made.Applied && made.Position == new Vector3(1, 2, 3), "改大小应生效且不移动。");
        own.Arrange(key, new(7, 8, 9), 1, new(2, 2, 2));
        Require(made.Position == new Vector3(7, 8, 9) && made is { Turn: 1, Applied: true } && made.Scale == new Vector3(2), "应能摆放部件。");

        // The game ends it, and gives its memory to somebody else's effect at once.
        game.End(address);
        Require(own.Spawned().Count == 0 && !own.IsActive, "自己播完的特效应从列表里消失。");
        nint foreign = game.CreatePlaced("vfx/foreign.avfx");
        Require(foreign == address, "模拟环境应重用内存。");
        own.Resize(key, new(9, 9, 9));
        own.Arrange(key, default, 0, new(9, 9, 9));
        Require(own.EffectAddress(key) == 0 && !own.Remove(key), "已经播完的特效不应再被碰。");
        own.Clear();
        Require(game.Alive.Count == 1 && game.Alive[foreign].Scale == Vector3.One, "不应碰到别人的特效。");
        game.End(foreign);

        // On a character: no size, no position, and never taken for one in the scene.
        own.Play("vfx/b.avfx", PresetSpawn.Self);
        var hung = own.Spawned().Single();
        Require(hung.Spawn == PresetSpawn.Self && own.EffectAddress(hung.Key) == 0 && game.Alive.Values.Single() is { From: 0x10, To: 0x10 }, "应挂在自己身上。");
        own.Resize(hung.Key, new(5, 5, 5));
        own.Arrange(hung.Key, default, 0, new(5, 5, 5));
        Refused(() => own.Play("vfx/c.avfx", PresetSpawn.Target), "选中");
        target = new(2, 0x20, default, 0);
        own.Play("vfx/c.avfx", PresetSpawn.Target);
        own.Play("vfx/a.avfx", PresetSpawn.Ground);
        own.DropLost(c => c.Id != 2);
        Require(own.Spawned().Select(s => s.Spawn).SequenceEqual([PresetSpawn.Self, (PresetSpawn?)PresetSpawn.Ground]) && game.Alive.Count == 2, "目标不在了，只应清掉挂在它身上的。");
        own.Clear();
        own.Clear();
        Require(game.Alive.Count == 0, "停止应清掉自己放的全部特效，重复停止无害。");

        // Tethers: one at a time, between two different characters.
        Refused(() => own.PlayLink("vfx/l.avfx", 0x10, 0), "选中");
        Refused(() => own.PlayLink("vfx/l.avfx", 0x10, 0x10), "选中");
        Refused(() => own.PlayLink("vfx/missing.avfx", 0x10, 0x20), "没有这个");
        Require(own.PlayLink("vfx/l.avfx", 0x10, 0x20) && own.PlayLink("vfx/m.avfx", 0x10, 0x20) && own.Spawned() is [{ Path: "vfx/m.avfx", Spawn: null }] &&
            game.Alive.Values.Single() is { From: 0x10, To: 0x20 }, "同时只应有一条连线。");
        own.Play("vfx/a.avfx", PresetSpawn.Ground);
        own.ClearLinks();
        Require(own.Spawned() is [{ Spawn: PresetSpawn.Ground }] && game.Alive.Count == 1, "清连线不应动别的。");

        Refused(() => own.Play("vfx/missing.avfx", PresetSpawn.Ground), "没有这个");
        game.Refuse = true;
        foreach (var way in new[] { PresetSpawn.Ground, PresetSpawn.Self, PresetSpawn.Target }) Refused(() => own.Play("vfx/a.avfx", way), "没有放出");
        Require(!own.PlayLink("vfx/l.avfx", 0x10, 0x20), "游戏没放出连线时应如实返回。");
        game.Refuse = false;
        self = null;
        Refused(() => own.Play("vfx/a.avfx", PresetSpawn.Ground), "角色");

        // Told of an end in the middle of clearing, and from another thread: neither may block or upset it.
        self = new(1, 0x10, default, 0);
        own.Play("vfx/a.avfx", PresetSpawn.Ground);
        game.OnGone = () => { if (!Task.Run(() => own.Spawned().Count).Wait(2000)) throw new Exception("调用游戏时不应占着锁。"); };
        own.Clear();
        game.OnGone = null;
        Require(game.Alive.Count == 0, "应全部清掉。");

        // Another end while clearing takes the next one along, as a parent does its child.
        own.Play("vfx/a.avfx", PresetSpawn.Ground);
        own.Play("vfx/b.avfx", PresetSpawn.Ground);
        nint second = own.EffectAddress(own.Spawned()[1].Key);
        bool once = true;
        game.OnGone = () => { if (once) { once = false; game.End(second); } };
        own.Clear();
        game.OnGone = null;
        Require(game.Alive.Count == 0, "清除途中另一个先没了，也不应重复删除。");

        own.Play("vfx/b.avfx", PresetSpawn.Self);
        own.Dispose();
        Require(game.Alive.Count == 0, "停用时应清掉自己放的。");
        Console.WriteLine("Own playback checks passed.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
