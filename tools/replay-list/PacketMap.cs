namespace ReplayList;

// Every game version numbers its packets anew, but what is inside stays in place. So each kind is found by
// its contents, checked against the game's own tables.
internal sealed record PacketMap(ushort? Cast, ushort? Spawn, ushort? Control, IReadOnlySet<ushort> Results)
{
    internal const int CastLength = 32, SpawnLength = 656, ControlLength = 24;
    internal const int SpawnBase = 64, SpawnName = 68, SpawnOwner = 84, SpawnModel = 112;
    internal const ushort HeadMarker = 34, Tether = 35, StatusGained = 20, StatusLost = 21;
    // One, eight, sixteen, twenty-four and thirty-two targets.
    private static readonly HashSet<int> ResultLengths = [120, 632, 1208, 1784, 2360];

    internal static bool IsPlayer(uint id) => id >> 28 == 1;
    internal static bool IsNpc(uint id) => id >> 28 == 4;

    internal static PacketMap Find(ReplayFile replay, IGameTables tables)
    {
        var groups = replay.Segments.GroupBy(s => (s.Opcode, (int)s.Length)).ToDictionary(g => g.Key, g => g.ToList());

        ushort? Best(int length, double least, Func<Segment, bool> fits)
        {
            var best = groups.Where(g => g.Key.Item2 == length)
                .Select(g => (g.Key.Opcode, Hits: g.Value.Count(fits), All: g.Value.Count))
                .Where(g => g.Hits > 0 && g.Hits >= least * g.All).OrderByDescending(g => g.Hits).FirstOrDefault();
            return best.Hits > 0 ? best.Opcode : null;
        }

        var cast = Best(CastLength, 0.5, s => tables.Action(replay.U16(s.Offset)) is { CastSeconds: > 0 } a
            && Math.Abs(replay.F32(s.Offset + 8) - a.CastSeconds) < 0.31);
        var spawn = Best(SpawnLength, 0.3, s => IsNpc(s.Actor) && tables.Npc(replay.U32(s.Offset + SpawnBase), replay.U32(s.Offset + SpawnName)) is { } n
            && n.ModelRow == replay.U16(s.Offset + SpawnModel));
        // Gaining and losing a status is the most common thing this packet says.
        var control = Best(ControlLength, 0.05, s => replay.U16(s.Offset) is StatusGained or StatusLost);

        // The result of an action names the same action its actor was casting a moment before.
        var results = new HashSet<ushort>();
        if (cast is { } c)
        {
            var casting = new Dictionary<uint, (uint Action, uint Ms)>();
            var matches = new Dictionary<(ushort, int), int>();
            foreach (var s in replay.Segments)
            {
                if (s.Opcode == c && s.Length == CastLength) casting[s.Actor] = (replay.U16(s.Offset), s.Ms);
                else if (ResultLengths.Contains(s.Length) && casting.TryGetValue(s.Actor, out var last) && s.Ms - last.Ms < 15000
                    && replay.U32(s.Offset + 8) == last.Action) matches[(s.Opcode, s.Length)] = matches.GetValueOrDefault((s.Opcode, s.Length)) + 1;
            }
            foreach (var group in matches.GroupBy(m => m.Key.Item2))
            {
                var (key, hits) = group.OrderByDescending(m => m.Value).First();
                if (hits >= 0.02 * groups[key].Count) results.Add(key.Item1);
            }
        }
        return new(cast, spawn, control, results);
    }
}
