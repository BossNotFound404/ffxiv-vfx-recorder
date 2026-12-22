using System.Numerics;
using VfxRecorder;

// The life of a tether's stand-in against a game that runs out of slots, never loads the model,
// fails half-way or gives the slot to somebody else. Nothing made here may be left or deleted twice.
internal static class StandinChecks
{
    private sealed class Game : IStandinActors
    {
        internal readonly Dictionary<uint, nint> Slots = [];
        internal readonly HashSet<nint> Mine = [], Visible = [];
        internal bool Full, Ready = true, FailDress;
        internal int Foreign;   // deletions of a character the recorder did not make
        private nint next = 0x1000;

        public bool TryCreate(out uint index, out nint address)
        {
            (index, address) = (uint.MaxValue, 0);
            if (Full) return false;
            for (index = 0; Slots.ContainsKey(index); index++) { }
            address = Slots[index] = next += 0x10;
            Mine.Add(address);
            return true;
        }
        public nint AddressAt(uint index) => Slots.GetValueOrDefault(index);
        public void Dress(nint address, nint source, Vector3 position, float rotation)
        {
            if (FailDress) throw new InvalidOperationException("复制外观失败");
        }
        public bool ReadyToDraw(nint address) => Ready;
        public void Show(nint address) => Visible.Add(address);
        internal readonly Dictionary<nint, float> Opacity = [];
        public void Fade(nint address, float opacity) => Opacity[address] = opacity;
        public void Delete(uint index)
        {
            if (!Slots.Remove(index, out nint gone) || !Mine.Contains(gone)) Foreign++;
        }
        internal void GiveAway(uint index) => Slots[index] = next += 0x10;
        internal int Left => Slots.Values.Count(Mine.Contains);
    }

    internal static void Run()
    {
        var game = new Game { Ready = false };
        var standin = new Standin(game);
        standin.Remove();
        standin.Place(1, new(1, 2, 3), 0, 0);
        Require(standin is { Exists: true, Shown: false, Alive: true } && standin.Tick(10) == null && game.Visible.Count == 0, "模型没准备好时不应显示。");
        game.Ready = true;
        Require(standin.Tick(20) == null && standin.Shown && game.Visible.Contains(standin.Address), "准备好后应显示。");
        standin.Place(1, new(4, 5, 6), 0, 30);
        Require(game.Left == 1 && standin.Position == new Vector3(4, 5, 6) && !standin.Shown, "重新放置时应只留一个替身。");
        standin.Remove();
        standin.Remove();
        Require(game.Left == 0 && !standin.Exists && game.Foreign == 0, "移除应删除替身，重复移除不应再删。");

        standin.Opacity = 0.3f;
        standin.Place(1, default, 0, 40);
        Require(game.Opacity[standin.Address] == 0.3f, "新替身应沿用设好的透明度。");
        standin.Opacity = 0;
        Require(game.Opacity[standin.Address] == Standin.LeastOpacity, "透明度最低为 0.01。");
        standin.Opacity = float.NaN;
        Require(game.Opacity[standin.Address] == 1, "无效的透明度应按不透明处理。");
        int faded = game.Opacity.Count;
        standin.Remove();
        standin.Opacity = 0.5f;
        Require(game.Opacity.Count == faded, "没有替身时不应改动别的角色。");

        game.Ready = false;
        standin.Place(1, default, 0, 100);
        Require(standin.Tick(100 + Standin.LoadLimitMs - 1) == null && standin.Tick(100 + Standin.LoadLimitMs) != null &&
            !standin.Exists && game.Left == 0, "一直加载不出来的替身应移除。");

        standin.Place(1, default, 0, 0);
        game.GiveAway(0);
        Require(!standin.Alive && standin.Tick(1) != null && !standin.Exists && game.Slots.Count == 1 && game.Foreign == 0, "编号被别的角色占用时不应删除它。");
        standin.Place(1, default, 0, 0);
        game.GiveAway(1);
        standin.Remove();
        Require(game.Slots.Count == 2 && game.Foreign == 0, "移除时也不应删除别的角色。");
        game.Slots.Clear();

        game.FailDress = true;
        Refused(() => standin.Place(1, default, 0, 0));
        Require(!standin.Exists && game.Left == 0, "创建到一半失败时应清理干净。");
        (game.FailDress, game.Full) = (false, true);
        Refused(() => standin.Place(1, default, 0, 0));
        Refused(() => standin.Place(0, default, 0, 0));
        Require(!standin.Exists && game.Left == 0, "没有空位或角色未载入时不应留下记录。");

        var random = new Random(11);
        game.Full = false;
        for (int i = 0; i < 20000; i++)
        {
            (game.Ready, game.FailDress, game.Full) = (random.Next(3) > 0, random.Next(10) == 0, random.Next(20) == 0);
            switch (random.Next(5))
            {
                case 0: try { standin.Place(1, default, 0, i); } catch (InvalidOperationException) { } break;
                case 1: standin.Remove(); break;
                case 2 when standin.Alive && random.Next(4) == 0: game.GiveAway(game.Slots.First(s => s.Value == standin.Address).Key); break;
                default: standin.Tick(i * 100L); break;
            }
            Require(game.Left == (standin.Alive ? 1 : 0) && game.Foreign == 0, $"第 {i} 步后留下了多余的替身，或删错了角色。");
        }
        Console.WriteLine("Stand-in checks passed.");
    }

    private static void Refused(Action action)
    {
        try { action(); }
        catch (InvalidOperationException) { return; }
        throw new Exception("应当拒绝。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
