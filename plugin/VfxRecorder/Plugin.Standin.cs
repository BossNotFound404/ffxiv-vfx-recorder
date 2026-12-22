using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Ipc;
using Lumina.Excel.Sheets;

namespace VfxRecorder;

// S11c: the far end of a tether in the studio, where nobody can be selected.
public sealed partial class Plugin
{
    private const uint StudioTerritory = 448, SomeInn = 177;
    private readonly Standin standin = new(new GameStandinActors());
    private int standinRequest;   // 1 place, 2 remove
    private uint standinTerritory;
    private string standinNotice = "";
    private float? standinFade;   // asked for on the panel
    private ICallGateProvider<object>? standinLeaving;

    private bool ChangingArea => condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];

    private bool StandinAllowed => client.IsLoggedIn && !ChangingArea && !client.IsGPosing && verificationObjects.LocalPlayer != null &&
        !condition[ConditionFlag.InCombat] && !condition[ConditionFlag.BoundByDuty] && !condition[ConditionFlag.BoundByDuty56] &&
        !condition[ConditionFlag.BoundByDuty95] && (client.TerritoryType == StudioTerritory || IsInn(client.TerritoryType));

    private bool IsInn(uint territory)
    {
        var sheet = presetData.GetExcelSheet<TerritoryType>();
        return sheet.TryGetRow(territory, out var row) && row.TerritoryIntendedUse.RowId == sheet.GetRow(SomeInn).TerritoryIntendedUse.RowId;
    }

    // The studio plugin calls this right before it changes the scene, while everything still exists.
    private void RegisterStandin()
    {
        standin.Opacity = shortcutSettings.StandinOpacity;
        standinLeaving = pi.GetIpcProvider<object>("VfxRecorder.SceneLeaving");
        standinLeaving.RegisterAction(() => RemoveStandin(""));
    }

    private void DrawStandin(bool busy)
    {
        var player = verificationObjects.LocalPlayer;
        // Live, in the game's metres: the same numbers the record of the shot keeps, so that they can be
        // held against the range of an action. Actions reach from hitbox to hitbox.
        string Reach(Vector3 end, float radius)
        {
            float flat = Vector2.Distance(new(player!.Position.X, player.Position.Z), new(end.X, end.Z));
            return FormattableString.Invariant($"中心距离 {flat:0.00} 米，去掉双方判定圈 {Math.Max(0, flat - player.HitboxRadius - radius):0.00} 米");
        }
        WrappedPresetText(player == null ? "终点：等角色载入。" : standin.Exists ? $"终点：替身。{Reach(standin.Position, player.HitboxRadius)}。"
            : targets.Target is { } end && end.Address != player.Address ? $"终点：选中的目标。{Reach(end.Position, end.HitboxRadius)}。"
            : "终点：选中的目标。棚里没有目标时，可以放一个只有自己看得见的替身。");
        bool allowed = StandinAllowed;
        ImGui.BeginDisabled(busy || !allowed);
        if (ImGui.Button(standin.Exists ? "把替身移到我脚下" : "把替身放在我脚下")) standinRequest = 1;
        ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("站到想要的终点点这里，再走到起点播放。替身是你自己的模样，不会录进素材，别人也看不到。\n" +
                (allowed ? "退棚、换区、下线、进合影模式或关闭插件时自动移除。" : "只能在旅馆或摄影棚里使用，战斗、副本和合影模式中不可用。"));
        ImGui.SameLine();
        ImGui.BeginDisabled(busy || !standin.Exists);
        if (ImGui.Button("移除替身")) standinRequest = 2;
        ImGui.EndDisabled();
        float opacity = shortcutSettings.StandinOpacity;
        ImGui.BeginDisabled(busy);
        ImGui.SetNextItemWidth(160);
        if (ImGui.SliderFloat("替身透明度", ref opacity, Standin.LeastOpacity, 1, "%.2f", ImGuiSliderFlags.AlwaysClamp)) FadeStandin(opacity);
        if (ImGui.IsItemDeactivatedAfterEdit()) pi.SavePluginConfig(shortcutSettings);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("只改变替身本身，连线的亮度不变。用 OBS 直接录屏时设为 0.01，画面里就只剩连线。");
        ImGui.SameLine();
        if (ImGui.SmallButton("隐去")) { FadeStandin(Standin.LeastOpacity); pi.SavePluginConfig(shortcutSettings); }
        ImGui.SameLine();
        if (ImGui.SmallButton("不透明")) { FadeStandin(1); pi.SavePluginConfig(shortcutSettings); }
        ImGui.EndDisabled();
        if (standinNotice.Length > 0) WrappedPresetText(standinNotice);
    }

    private void FadeStandin(float opacity)
    {
        shortcutSettings.StandinOpacity = opacity;
        standinFade = opacity;
    }

    // Framework thread, before playback uses it.
    private void UpdateStandin()
    {
        int request = Interlocked.Exchange(ref standinRequest, 0);
        if (standinFade is { } fade) { standinFade = null; standin.Opacity = fade; }
        if (request == 0 && !standin.Exists) return;
        try
        {
            if (standin.Exists && (!client.IsLoggedIn || ChangingArea || client.IsGPosing || client.TerritoryType != standinTerritory ||
                    verificationObjects.LocalPlayer == null))
            {
                RemoveStandin("场景变化，替身已移除。");
                return;
            }
            if (request == 2) RemoveStandin("");
            else if (request == 1)
            {
                if (IsBusy()) return;
                if (!StandinAllowed || verificationObjects.LocalPlayer is not { } player)
                    throw new InvalidOperationException("替身只能在旅馆或摄影棚里使用。");
                RemoveStandin("");
                standin.Place(player.Address, player.Position, player.Rotation, Environment.TickCount64);
                standinTerritory = client.TerritoryType;
            }
            if (standin.Exists && !standin.Alive) DropLink();
            if (standin.Tick(Environment.TickCount64) is { } notice) standinNotice = notice;
        }
        catch (Exception error)
        {
            standinNotice = error.GetBaseException().Message;
            log.Warning(error, "The stand-in could not be placed or removed");
        }
    }

    // The tether refers to the stand-in: it always goes first.
    private void RemoveStandin(string notice)
    {
        standinNotice = notice;
        if (!standin.Exists) return;
        DropLink();
        standin.Remove();
    }

    private void DropLink()
    {
        if (linkEnds is not { To.Standin: true }) return;
        linkEnds = null;
        loopPath = null;
        Editor()?.ClearLinks();
    }
}
