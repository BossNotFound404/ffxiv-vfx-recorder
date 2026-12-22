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
        standinLeaving = pi.GetIpcProvider<object>("VfxRecorder.SceneLeaving");
        standinLeaving.RegisterAction(() => RemoveStandin(""));
    }

    private void DrawStandin(bool busy)
    {
        var player = verificationObjects.LocalPlayer;
        WrappedPresetText(!standin.Exists ? "终点：选中的目标。棚里没有目标时，可以放一个只有自己看得见的替身。"
            : player == null ? "终点：替身。" : FormattableString.Invariant($"终点：替身，距离 {Vector3.Distance(player.Position, standin.Position):0.0} 米。"));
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
        if (standinNotice.Length > 0) WrappedPresetText(standinNotice);
    }

    // Framework thread, before playback uses it.
    private void UpdateStandin()
    {
        int request = Interlocked.Exchange(ref standinRequest, 0);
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
