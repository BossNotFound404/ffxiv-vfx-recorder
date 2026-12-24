using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VfxRecorder;

internal enum PresetCaptureKind { Unverified, Fan, Tower }

// S10: where VFXEditor plays a preset: at the player's feet, on the player, or on the target.
// Link (S11a): from the player to the target, for tethers. VFXEditor has no such button.
internal enum PresetSpawn { Ground, Self, Target, Link }

// One effect of a set: where it stands, how it is turned (degrees) and how large, from the middle of the set.
internal sealed record PresetPart(string Path, double X = 0, double Y = 0, double Z = 0, double Turn = 0, double ScaleX = 1, double ScaleY = 1, double ScaleZ = 1)
{
    private const double Farthest = 1000, Largest = 1000;

    [JsonIgnore]
    internal bool Valid => new[] { X, Y, Z }.All(v => Math.Abs(v) <= Farthest) && Math.Abs(Turn) <= 360 &&
        new[] { ScaleX, ScaleY, ScaleZ }.All(v => v is > 0 and <= Largest);   // false for what is not a number

    [JsonIgnore]
    internal EffectScale Scale => new(ScaleX, ScaleY, ScaleZ);

    // For a set in the middle of `origin`, turned by `heading` radians as a character is.
    internal (System.Numerics.Vector3 Position, float Turn) Place(System.Numerics.Vector3 origin, float heading) =>
        (origin + System.Numerics.Vector3.Transform(new((float)X, (float)Y, (float)Z), System.Numerics.Quaternion.CreateFromYawPitchRoll(heading, 0, 0)),
            heading + (float)(Turn * Math.PI / 180));
}

internal sealed record EffectPreset(string Path, string Name, string Note, string Group)
{
    [JsonIgnore]
    internal PresetCaptureKind CaptureKind => Path switch
    {
        PresetLibrary.FanPath => PresetCaptureKind.Fan,
        PresetLibrary.TowerPath => PresetCaptureKind.Tower,
        _ => PresetCaptureKind.Unverified,
    };

    // S10: "ground", "self", "target" or "link"; absent in presets from before S10 and when not yet known.
    public string? Spawn { get; init; }

    // M2: played this large; metres of radius for an area marker, a factor for anything else.
    public double? Size { get; init; }
    // Of a line, whose size is its length.
    public double? Width { get; init; }
    // Upwards, when that is not the same.
    public double? Height { get; init; }

    // M2f: the effects of a set, played together. Its Path is a name of its own and no file.
    public IReadOnlyList<PresetPart>? Parts { get; init; }

    [JsonIgnore]
    internal bool IsSet => Path.StartsWith(PresetLibrary.SetFolder, StringComparison.Ordinal);

    [JsonIgnore]
    internal PresetSpawn? KnownSpawn => ParseSpawn(Spawn);

    internal static PresetSpawn? ParseSpawn(string? value) => value switch
    {
        "ground" => PresetSpawn.Ground, "self" => PresetSpawn.Self, "target" => PresetSpawn.Target, "link" => PresetSpawn.Link, _ => null,
    };

    internal static string SpawnName(PresetSpawn spawn) => spawn switch
    {
        PresetSpawn.Self => "self", PresetSpawn.Target => "target", PresetSpawn.Link => "link", _ => "ground",
    };

    internal static string SpawnLabel(PresetSpawn spawn) => spawn switch
    {
        PresetSpawn.Self => "自身", PresetSpawn.Target => "目标", PresetSpawn.Link => "自己 → 目标", _ => "脚下",
    };
}

internal sealed class PresetLibrary
{
    internal const string FanPath = "vfx/monster/gimmick3/eff/n4gb_b_g02c0a1.avfx";
    internal const string TowerPath = "vfx/omen/eff/m0119_trap_01t.avfx";
    internal const string DefaultGroup = "未分组";
    internal const string SetFolder = "vfx/scene_set/";
    internal const int MaxParts = 64;
    internal const int MaxPathLength = 512, MaxNameLength = 128, MaxNoteLength = 2048, MaxGroupLength = 80;
    private const int MaxFileBytes = 8 * 1024 * 1024, MaxPresets = 5000, MaxGroups = 1000;
    private const string StoreSchema = "vfx-recorder-preset-library", PackSchema = "vfx-recorder-preset-pack";
    private static readonly StringComparer GroupComparer = StringComparer.OrdinalIgnoreCase;
    // SqPack top-level categories, corresponding to Lumina's Repository.CategoryNameToIdMap.
    private static readonly HashSet<string> GameCategories = new(StringComparer.Ordinal)
    {
        "common", "bgcommon", "bg", "cut", "chara", "shader", "ui", "sound", "vfx", "ui_script",
        "exd", "game_script", "music", "sqpack_test", "debug",
    };
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Document(string Schema, int Version, List<string> Groups, List<EffectPreset> Presets, string? SelectedPath);
    private readonly string storeFile;
    private readonly object sync = new();
    private volatile Document state = new(StoreSchema, 1, [DefaultGroup], [Builtin(false), Builtin(true)], FanPath);
    private byte[]? storeHash;
    private bool backupOnSave;
    private readonly bool readOnly;
    internal string LoadWarning { get; private set; } = "";
    internal IReadOnlyList<string> Groups => state.Groups;
    internal IReadOnlyList<EffectPreset> Presets => state.Presets;
    internal string SelectedPath => state.SelectedPath!;

    internal static EffectPreset Builtin(bool tower) => tower
        ? new(TowerPath, "分摊塔", "", DefaultGroup) : new(FanPath, "蓝扇形", "", DefaultGroup);

    internal PresetLibrary(string directory)
    {
        storeFile = Path.GetFullPath(Path.Combine(directory, "effect-presets.json"));
        try
        {
            byte[] bytes = ReadBytes(storeFile);
            storeHash = SHA256.HashData(bytes);
            state = ReadDocument(bytes, StoreSchema);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            backupOnSave = storeHash != null && error is InvalidDataException;
            readOnly = !backupOnSave;
            LoadWarning = backupOnSave
                ? $"本地预设库读取失败，已显示初始预设。下次保存会在原目录备份旧文件。{error.Message}"
                : $"本地预设库暂时只读，请检查文件后重新加载插件。{error.Message}";
        }
    }

    internal static string NormalizePath(string path)
    {
        string value = (path ?? "").Trim().Replace('\\', '/').ToLowerInvariant();
        var segments = value.Split('/');
        if (value.Length > MaxPathLength || segments.Length < 2 || !GameCategories.Contains(segments[0]) ||
            segments.Any(s => s.Length == 0 || s is "." or "..") ||
            !value.EndsWith(".avfx", StringComparison.Ordinal) || segments[^1].Length <= ".avfx".Length ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '_' or '-' or '.')))
            throw new InvalidDataException("请填写游戏内 AVFX 相对路径，例如 " + TowerPath + "。");
        return value;
    }

    private static string Label(string? value, int limit, string field)
    {
        string trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > limit || trimmed.Any(char.IsControl))
            throw new InvalidDataException($"{field}须为 1 至 {limit} 个字符的单行文字。");
        return trimmed;
    }

    private static EffectPreset Normalize(EffectPreset p)
    {
        string note = (p.Note ?? "").ReplaceLineEndings("\n");
        if (note.Length > MaxNoteLength || note.Any(c => char.IsControl(c) && c is not ('\n' or '\t')))
            throw new InvalidDataException($"备注最多 {MaxNoteLength} 个字符，可换行。");
        string path = NormalizePath(p.Path);
        return new(path, Label(p.Name, MaxNameLength, "预设名称"), note,
            Label(p.Group, MaxGroupLength, "分组名称")) { Spawn = EffectPreset.ParseSpawn(p.Spawn) is { } s ? EffectPreset.SpawnName(s) : null,
            Size = EffectSize.Valid(p.Size), Width = EffectSize.Valid(p.Width), Height = EffectSize.Valid(p.Height),
            Parts = path.StartsWith(SetFolder, StringComparison.Ordinal) ? KnownParts(p.Parts) : null };
    }

    // All of them or none: a set with one part missing would look finished.
    private static IReadOnlyList<PresetPart>? KnownParts(IReadOnlyList<PresetPart>? parts)
    {
        if (parts is not { Count: > 0 and <= MaxParts } || parts.Any(p => p is not { Valid: true })) return null;
        try { return parts.Select(p => p with { Path = NormalizePath(p.Path) }).ToArray(); }
        catch (InvalidDataException) { return null; }
    }

    private static string? FindGroup(Document doc, string name) => doc.Groups.Find(g => GroupComparer.Equals(g, name));

    private static string RequireGroup(Document doc, string name) =>
        FindGroup(doc, Label(name, MaxGroupLength, "分组名称")) ?? throw new InvalidDataException("找不到该分组。");

    internal void Select(string path)
    {
        string key = NormalizePath(path);
        lock (sync)
        {
            if (state.SelectedPath == key) return;
            if (!state.Presets.Any(p => p.Path == key)) throw new InvalidDataException("找不到该预设。");
            Commit(state with { SelectedPath = key });
        }
    }

    internal void SavePreset(string path, string name, string note, string group, bool select = false)
    {
        var input = Normalize(new(path, name, note, group));
        lock (sync)
        {
            var item = input with { Group = RequireGroup(state, input.Group) };
            var items = new List<EffectPreset>(state.Presets);
            int index = items.FindIndex(p => p.Path == item.Path);
            if (index < 0) items.Add(item);
            else items[index] = item with { Spawn = items[index].Spawn, Size = items[index].Size, Width = items[index].Width, Height = items[index].Height, Parts = items[index].Parts };   // the form does not show it (S10)
            Commit(state with { Presets = items, SelectedPath = select || state.SelectedPath == "" ? item.Path : state.SelectedPath });
        }
    }

    // S10: how this effect is played, as chosen on the panel or seen in VFXEditor.
    internal void SetSpawn(string path, PresetSpawn spawn)
    {
        string key = NormalizePath(path);
        lock (sync)
        {
            var items = new List<EffectPreset>(state.Presets);
            int index = items.FindIndex(p => p.Path == key);
            if (index < 0) throw new InvalidDataException("找不到该预设。");
            if (items[index].KnownSpawn == spawn) return;
            items[index] = items[index] with { Spawn = EffectPreset.SpawnName(spawn) };
            Commit(state with { Presets = items });
        }
    }

    internal void SetSize(string path, double size, double? width, double? height)
    {
        string key = NormalizePath(path);
        double valid = EffectSize.Valid(size) ?? throw new InvalidDataException("特效大小无效。");
        lock (sync)
        {
            var items = new List<EffectPreset>(state.Presets);
            int index = items.FindIndex(p => p.Path == key);
            if (index < 0) throw new InvalidDataException("找不到该预设。");
            double? wide = EffectSize.Valid(width), tall = EffectSize.Valid(height);
            if (items[index].Size == valid && items[index].Width == wide && items[index].Height == tall) return;
            items[index] = items[index] with { Size = valid, Width = wide, Height = tall };
            Commit(state with { Presets = items });
        }
    }

    internal void RemovePreset(string path)
    {
        string key = NormalizePath(path);
        lock (sync)
        {
            var items = new List<EffectPreset>(state.Presets);
            if (items.RemoveAll(p => p.Path == key) == 0) throw new InvalidDataException("找不到该预设。");
            Commit(state with { Presets = items, SelectedPath = state.SelectedPath == key ? items.FirstOrDefault()?.Path ?? "" : state.SelectedPath });
        }
    }

    internal void AddGroup(string name)
    {
        string group = Label(name, MaxGroupLength, "分组名称");
        lock (sync)
        {
            if (FindGroup(state, group) != null) throw new InvalidDataException("分组名称已存在。");
            Commit(state with { Groups = [.. state.Groups, group] });
        }
    }

    internal void RenameGroup(string oldName, string newName)
    {
        string target = Label(newName, MaxGroupLength, "分组名称");
        lock (sync)
        {
            string source = RequireGroup(state, oldName);
            if (source == DefaultGroup) throw new InvalidDataException("「未分组」是固定分组。");
            if (source == target) return;
            if (FindGroup(state, target) is { } existing && existing != source) throw new InvalidDataException("分组名称已存在。");
            Commit(state with
            {
                Groups = state.Groups.Select(g => g == source ? target : g).ToList(),
                Presets = state.Presets.Select(p => p.Group == source ? p with { Group = target } : p).ToList(),
            });
        }
    }

    internal void DeleteGroup(string name)
    {
        lock (sync)
        {
            string source = RequireGroup(state, name);
            if (source == DefaultGroup) throw new InvalidDataException("「未分组」是固定分组。");
            Commit(state with
            {
                Groups = state.Groups.Where(g => g != source).ToList(),
                Presets = state.Presets.Select(p => p.Group == source ? p with { Group = DefaultGroup } : p).ToList(),
            });
        }
    }

    internal string ImportFile(string file)
    {
        var pack = ReadDocument(ReadBytes(ShareFilePath(file)), PackSchema);
        lock (sync)
        {
            var groups = new List<string>(state.Groups);
            var canonical = groups.ToDictionary(g => g, GroupComparer);
            foreach (var group in pack.Groups)
                if (canonical.TryAdd(group, group)) groups.Add(group);
            var items = new List<EffectPreset>(state.Presets);
            var paths = items.Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var p in pack.Presets)
                if (paths.Add(p.Path)) items.Add(p with { Group = canonical[p.Group] });
            int added = items.Count - state.Presets.Count, addedGroups = groups.Count - state.Groups.Count;
            if (added != 0 || addedGroups != 0)
                Commit(state with { Groups = groups, Presets = items, SelectedPath = state.SelectedPath == "" ? items.FirstOrDefault()?.Path ?? "" : state.SelectedPath });
            return $"已添加 {added} 个预设、{addedGroups} 个分组。跳过 {pack.Presets.Count - added} 个重复路径。";
        }
    }

    // R7: all of them or, when one is not valid, none. A path that is there already is left as it is.
    // The library as it was stays beside it.
    internal (string Group, IReadOnlyList<EffectPreset> Added) AddAll(string group, IEnumerable<EffectPreset> presets)
    {
        string name = Label(group, MaxGroupLength, "分组名称");
        lock (sync)
        {
            string target = FindGroup(state, name) ?? name;
            var paths = state.Presets.Select(p => p.Path).ToHashSet(StringComparer.Ordinal);
            var added = presets.Select(p => Normalize(p with { Group = target })).Where(p => paths.Add(p.Path)).ToList();
            if (added.Any(p => p.IsSet && p.Parts == null)) throw new InvalidDataException("有整套预设的部件无效。");
            if (added.Count == 0) return (target, added);
            if (!readOnly && File.Exists(storeFile))
                File.Copy(storeFile, $"{storeFile}.before-{DateTime.Now:yyyyMMdd-HHmmss-fff}.bak", overwrite: false);
            Commit(state with { Groups = state.Groups.Contains(target) ? state.Groups : [.. state.Groups, target], Presets = [.. state.Presets, .. added],
                SelectedPath = state.SelectedPath == "" ? added[0].Path : state.SelectedPath });
            return (target, added);
        }
    }

    internal void ExportFile(string file, IEnumerable<string> paths, IEnumerable<string>? groups = null)
    {
        string destination = ShareFilePath(file);
        if (string.Equals(destination, storeFile, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请将分享文件保存到本地预设库以外的文件。");
        var snapshot = state;
        var keys = paths.Select(NormalizePath).ToHashSet(StringComparer.Ordinal);
        var items = snapshot.Presets.Where(p => keys.Contains(p.Path)).ToList();
        if (items.Count != keys.Count) throw new InvalidDataException("待导出的预设已不存在。");
        var groupNames = items.Select(p => p.Group).ToHashSet(GroupComparer);
        foreach (string group in groups ?? []) groupNames.Add(RequireGroup(snapshot, group));
        var pack = new Document(PackSchema, 1, snapshot.Groups.Where(groupNames.Contains).ToList(), items, null);
        AtomicWrite(destination, Serialize(pack), null, overwrite: false);
    }

    private static string ShareFilePath(string file)
    {
        string path = Path.GetFullPath(file);
        if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(path).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("请选择 .json 预设包文件。");
        return path;
    }

    private static byte[] ReadBytes(string file)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > MaxFileBytes) throw new InvalidDataException("预设文件超过 8 MiB。");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static Document ReadDocument(byte[] bytes, string schema)
    {
        Document doc;
        try
        {
            int start = bytes.AsSpan().StartsWith(System.Text.Encoding.UTF8.Preamble) ? System.Text.Encoding.UTF8.Preamble.Length : 0;
            using var parsed = JsonDocument.Parse(bytes.AsMemory(start));
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var type) ||
                type.ValueKind != JsonValueKind.String || type.GetString() != schema)
                throw new InvalidDataException("该文件类型与预设库操作不匹配。");
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number))
                throw new InvalidDataException("预设文件缺少有效的版本号。");
            // A later version can change the shape of every other field. Recognize
            // it before interpreting its payload so an older plugin stays read-only.
            if (number != 1) throw new NotSupportedException($"尚不支持版本 {number} 的预设文件。");
            doc = root.Deserialize<Document>(Json) ?? throw new InvalidDataException("预设文件为空。");
        }
        catch (JsonException error) { throw new InvalidDataException("无法解析预设 JSON。", error); }
        if (doc.Groups == null || doc.Presets == null || doc.Groups.Count > MaxGroups || doc.Presets.Count > MaxPresets)
            throw new InvalidDataException("预设文件的分组或预设列表无效。");
        var groups = new Dictionary<string, string>(GroupComparer);
        foreach (string g in doc.Groups)
        {
            string group = Label(g, MaxGroupLength, "分组名称");
            groups.TryAdd(group, group);
        }
        var items = new List<EffectPreset>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in doc.Presets)
        {
            var p = Normalize(entry ?? throw new InvalidDataException("预设条目为空。"));
            if (!groups.TryGetValue(p.Group, out string? group)) throw new InvalidDataException("预设引用了文件中不存在的分组。");
            if (schema == StoreSchema && !seen.Add(p.Path)) throw new InvalidDataException("本地库包含重复路径。");
            items.Add(p with { Group = group });
        }
        string? selected = null;
        if (schema == StoreSchema)
        {
            if (!groups.ContainsKey(DefaultGroup)) throw new InvalidDataException("本地库缺少「未分组」。");
            selected = doc.SelectedPath == "" && items.Count == 0 ? "" : NormalizePath(doc.SelectedPath ?? "");
            if (items.Count != 0 && !seen.Contains(selected)) throw new InvalidDataException("本地库选中的预设不存在。");
            if (items.Count == 0 && selected != "") throw new InvalidDataException("本地库的选择无效。");
        }
        return new(schema, 1, groups.Values.ToList(), items, selected);
    }

    private static byte[] Serialize(Document doc)
    {
        if (doc.Presets.Count > MaxPresets || doc.Groups.Count > MaxGroups)
            throw new InvalidDataException($"每个预设库最多保存 {MaxPresets} 个预设和 {MaxGroups} 个分组。");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(doc, Json);
        if (bytes.Length > MaxFileBytes) throw new InvalidDataException("预设文件超过 8 MiB。");
        return bytes;
    }

    // Publish a new snapshot only after its file has been committed. Separate plugin
    // instances sharing a config directory must never silently overwrite newer edits.
    private void Commit(Document next)
    {
        if (readOnly) throw new InvalidOperationException(LoadWarning);
        byte[] bytes = Serialize(next);
        Directory.CreateDirectory(Path.GetDirectoryName(storeFile)!);
        using var writer = new FileStream(storeFile + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        byte[]? currentHash = null;
        try { currentHash = SHA256.HashData(ReadBytes(storeFile)); }
        catch (FileNotFoundException) { }
        if (!(storeHash == null && currentHash == null) &&
            (storeHash == null || currentHash == null || !storeHash.AsSpan().SequenceEqual(currentHash)))
            throw new IOException("其他实例已修改本地预设库。请重新加载插件后再保存。");
        string? backup = backupOnSave ? storeFile + "." + Guid.NewGuid().ToString("N") + ".bak" : null;
        AtomicWrite(storeFile, bytes, backup, overwrite: true);
        storeHash = SHA256.HashData(bytes);
        state = next;
        if (backup != null) LoadWarning = $"旧预设库已备份到 {backup}";
        backupOnSave = false;
    }

    private static void AtomicWrite(string file, byte[] bytes, string? backup, bool overwrite)
    {
        string temp = Path.Combine(Path.GetDirectoryName(file)!, ".presets-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(bytes);
                output.Flush(true);
            }
            if (backup != null) File.Copy(file, backup, overwrite: false);
            File.Move(temp, file, overwrite);
        }
        catch (IOException error) when (!overwrite && File.Exists(file))
        { throw new IOException("目标文件已存在，请另选文件名保存预设包。", error); }
        finally { File.Delete(temp); }
    }
}
