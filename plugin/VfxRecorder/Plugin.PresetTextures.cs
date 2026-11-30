using Dalamud.Bindings.ImGui;
using Lumina.Data;

namespace VfxRecorder;

public sealed partial class Plugin
{
    private readonly Dictionary<string, AuthoredTextureManifest> authoredTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PresetTextureJoin> textureJoins = new(StringComparer.Ordinal);
    private (string Path, Task<AuthoredTextureManifest> Work)? textureRead;
    private (string Path, Task<PresetTextureJoin> Work)? textureCheck;

    private void DrawPresetTextures(EffectPreset selected)
    {
        if (textureRead is { Work.IsCompleted: true } read)
        {
            try
            {
                var result = read.Work.GetAwaiter().GetResult();
                authoredTextures[read.Path] = result;
                presetInspections[read.Path] = result.Summary + $"\n已保存纹理清单，{result.ComparableSlots} / {result.TotalSlots} 个纹理槽可逐字节核对。";
                textureJoins.Remove(read.Path);
            }
            catch (Exception ex) { presetInspections[read.Path] = "无法解析本地 AVFX。" + ex.GetBaseException().Message; }
            textureRead = null;
        }
        if (textureCheck is { Work.IsCompleted: true } check)
        {
            try { textureJoins[check.Path] = check.Work.GetAwaiter().GetResult(); }
            catch (Exception ex) { presetInspections[check.Path] = "纹理核对未完成。" + ex.GetBaseException().Message; }
            textureCheck = null;
        }
        bool working = textureRead != null || textureCheck != null;
        ImGui.BeginDisabled(working);
        if (ImGui.SmallButton("解析本地特效"))
        {
            string path = selected.Path, directory = pi.ConfigDirectory.FullName;
            var token = lifetime.Token;
            authoredTextures.Remove(path);
            textureJoins.Remove(path);
            presetInspections.Remove(path);
            textureRead = (path, Task.Run(async () => {
                string versionFile = Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "ffxivgame.ver");
                string version = File.Exists(versionFile) ? (await File.ReadAllTextAsync(versionFile, token)).Trim() : "unknown";
                return await AuthoredTextureManifest.CreateAsync(path, version, directory, async (name, cancellation) =>
                    (await presetData.GetFileAsync<FileResource>(name, cancellation).ConfigureAwait(false))?.Data, token).ConfigureAwait(false);
            }, token));
        }
        ImGui.EndDisabled();
        if (textureRead?.Path == selected.Path) WrappedPresetText("正在读取所选 AVFX 引用的纹理…");
        if (presetInspections.TryGetValue(selected.Path, out var summary)) WrappedPresetText(summary);
        if (!authoredTextures.TryGetValue(selected.Path, out var manifest)) return;
        if (ImGui.SmallButton("复制纹理清单路径")) ImGui.SetClipboardText(manifest.Path);
        ImGui.SameLine();
        ImGui.BeginDisabled(working || manifest.ComparableSlots == 0);
        if (ImGui.SmallButton("核对已保存绘制的纹理…"))
        {
            var path = selected.Path;
            savedDialogs.OpenFileDialog("选择原始绘制报告 JSON（同目录须有绘制包）", ".json", (bool accepted, string report) => {
                if (!accepted || textureRead != null || textureCheck != null || lifetime.IsCancellationRequested) return;
                var assembly = pi.AssemblyLocation;
                var token = lifetime.Token;
                textureJoins.Remove(path);
                textureCheck = (path, Task.Run(() => PresetTextureJoin.CheckAsync(assembly, manifest, report, token), token));
            });
        }
        ImGui.EndDisabled();
        if (textureCheck?.Path == selected.Path) WrappedPresetText("正在核对绘制包内实际绑定的纹理…");
        if (!textureJoins.TryGetValue(selected.Path, out var previous)) return;
        WrappedPresetText(Path.GetFileName(previous.Report) + "\n" + previous.Summary);
        if (ImGui.SmallButton("复制纹理核对结果路径")) ImGui.SetClipboardText(previous.Receipt);
        ImGui.SameLine();
        if (ImGui.SmallButton("打开纹理核对目录")) OpenDirectory(Path.GetDirectoryName(previous.Receipt)!);
    }
}
