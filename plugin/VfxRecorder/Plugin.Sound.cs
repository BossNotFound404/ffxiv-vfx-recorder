using Dalamud.Bindings.ImGui;
using RoundTableStudio;

namespace VfxRecorder;

// R8: sounds next to the exported layers, with every export and for takes made before. Read from the
// game's files on another thread; the layers are never touched.
public sealed partial class Plugin
{
    private sealed record SoundWork(int Total, CancellationTokenSource Stop) { internal volatile int Done; }

    private Task<string>? soundTask;
    private SoundWork? soundWork;
    private string soundNotice = "";
    private Dictionary<string, int> soundCounts = new(StringComparer.OrdinalIgnoreCase);   // folder -> sounds, for the entries listed
    private object? soundCountsOf;

    private static string SqpackFolder => Path.Combine(GameFolder, "sqpack");

    // After an export, on its thread. The take is complete by now: whatever happens here is only told.
    private string AddSounds(string folder, EffectPreset preset, CancellationToken token)
    {
        try
        {
            using var source = new GameSounds(SqpackFolder);
            var (name, effects) = SoundExport.Describe(folder, _ => preset.Parts?.Select(p => p.Path).ToArray());
            return SoundExport.Write(folder, name, effects, source, token).Note;
        }
        catch (OperationCanceledException) { return "已取消。"; }
        catch (Exception error)
        {
            log.Warning(error, "Sounds were not exported");
            return "没有导出：" + ShortBurstFailure(error);
        }
    }

    private void StartSounds(IReadOnlyList<GenericSequence.ExportEntry> entries)
    {
        var parts = presetLibrary?.Presets.Where(p => p.Parts != null).ToDictionary(p => p.Path, p => (IReadOnlyList<string>)p.Parts!.Select(x => x.Path).ToArray()) ?? [];
        var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var work = soundWork = new(entries.Count, stop);
        soundNotice = "";
        soundTask = Task.Run(() =>
        {
            using var source = new GameSounds(SqpackFolder);
            string template = ImportScript();
            int made = 0;
            var without = new List<string>();
            var notes = new List<string>();
            foreach (var entry in entries)
            {
                if (stop.IsCancellationRequested) break;
                try
                {
                    var (name, effects) = SoundExport.Describe(entry.Folder, path => parts.GetValueOrDefault(path));
                    var result = SoundExport.Write(entry.Folder, name, effects, source, stop.Token);
                    if (result.Files > 0)
                    {
                        made++;
                        if (!SoundExport.UpdateImporter(entry.Folder, GenericSequence.Importer, template)) notes.Add(entry.Name + "：导入脚本没能更新，请手动把 WAV 拖进 AE。");
                        else if (entries.Count == 1) notes.Add(result.Note);
                    }
                    else if (entries.Count == 1) notes.Add(result.Note);
                    else without.Add(entry.Name);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception error)
                {
                    log.Warning(error, "Sounds were not exported");
                    notes.Add(entry.Name + "：" + ShortBurstFailure(error));
                }
                work.Done++;
            }
            return (stop.IsCancellationRequested ? "已停止。" : "") + $"补音效：{made} 个素材有了音效。" +
                (without.Count > 0 ? $"{without.Count} 个没有找到声音（场地机关的声音这一版还不支持）。" : "") + string.Join("；", notes.Take(5));
        });
    }

    private static string ImportScript()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream("generic_sequence_import.jsx") ?? throw new InvalidOperationException("插件里缺少导入脚本。");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void PollSounds()
    {
        if (soundTask is { IsCompleted: true } done)
        {
            try { soundNotice = done.GetAwaiter().GetResult(); }
            catch (Exception error)
            {
                soundNotice = lifetime.IsCancellationRequested ? "" : "没有补音效。" + ShortBurstFailure(error);
                log.Warning(error, "Sounds were not exported");
            }
            soundWork?.Stop.Dispose();
            (soundTask, soundWork, soundCountsOf) = (null, null, null);
        }
        if (ReferenceEquals(soundCountsOf, reexportEntries)) return;
        soundCountsOf = reexportEntries;
        soundCounts = new(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in reexportEntries)
            if (SoundExport.Files(entry.Folder) is { Length: > 0 } files) soundCounts[entry.Folder] = files.Length;
    }

    private void DrawSoundBatch(IReadOnlyList<GenericSequence.ExportEntry> shown, bool busy)
    {
        if (soundWork is { } work)
        {
            ImGui.ProgressBar(work.Done / (float)Math.Max(1, work.Total), new(-120, 0), $"正在补音效 {work.Done} / {work.Total}");
            ImGui.SameLine();
            if (ImGui.SmallButton("停止###soundStop")) work.Stop.Cancel();
            return;
        }
        var without = shown.Where(e => e.ManifestReadable && e.Interrupted == null && !soundCounts.ContainsKey(e.Folder)).ToArray();
        ImGui.BeginDisabled(busy || without.Length == 0);
        if (ImGui.SmallButton($"给列出的素材补音效（{without.Length} 个还没有）###soundAll")) StartSounds(without);
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("从游戏文件里读出特效的声音，放进素材文件夹的 04-audio，不用重录，不改画面。第一次要多等几秒。");
        if (soundNotice.Length > 0) WrappedPresetText(soundNotice);
    }

    private void DrawSoundButton(GenericSequence.ExportEntry entry)
    {
        ImGui.SameLine();
        if (ImGui.SmallButton(soundCounts.ContainsKey(entry.Folder) ? "重做音效###sound" : "补音效###sound")) StartSounds([entry]);
    }
}
