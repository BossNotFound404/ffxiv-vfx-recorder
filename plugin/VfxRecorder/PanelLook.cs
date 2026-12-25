using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace VfxRecorder;

// One look for the recorder and the studio: the same file in both, apart from the namespace. It sets the
// shape and color of controls only; the window's own colors stay those the player chose for all plugins.
internal static class PanelLook
{
    internal static readonly Vector4 Heading = new(0.55f, 0.8f, 1f, 1), Good = new(0.5f, 0.9f, 0.5f, 1), Attention = new(1f, 0.68f, 0.28f, 1);
    private static readonly Vector4 Accent = new(0.16f, 0.45f, 0.72f, 1), Danger = new(0.62f, 0.22f, 0.2f, 1);

    private static readonly (ImGuiCol Slot, Vector4 Color)[] Colors =
    [
        (ImGuiCol.Button, new(0.22f, 0.26f, 0.32f, 1)), (ImGuiCol.ButtonHovered, new(0.3f, 0.36f, 0.44f, 1)), (ImGuiCol.ButtonActive, new(0.18f, 0.22f, 0.27f, 1)),
        (ImGuiCol.FrameBg, new(0.14f, 0.165f, 0.2f, 1)), (ImGuiCol.FrameBgHovered, new(0.19f, 0.225f, 0.27f, 1)), (ImGuiCol.FrameBgActive, new(0.22f, 0.26f, 0.32f, 1)),
        (ImGuiCol.Header, new(0.15f, 0.27f, 0.39f, 1)), (ImGuiCol.HeaderHovered, new(0.21f, 0.4f, 0.59f, 1)), (ImGuiCol.HeaderActive, new(0.16f, 0.45f, 0.72f, 1)),
        (ImGuiCol.Tab, new(0.14f, 0.165f, 0.2f, 1)), (ImGuiCol.TabHovered, new(0.21f, 0.4f, 0.59f, 1)), (ImGuiCol.TabActive, new(0.16f, 0.45f, 0.72f, 1)),
        (ImGuiCol.CheckMark, new(0.45f, 0.75f, 1f, 1)), (ImGuiCol.SliderGrab, new(0.3f, 0.6f, 0.9f, 1)), (ImGuiCol.SliderGrabActive, new(0.45f, 0.75f, 1f, 1)),
        (ImGuiCol.Separator, new(0.28f, 0.32f, 0.38f, 1)), (ImGuiCol.Border, new(0.28f, 0.32f, 0.38f, 1)),
    ];

    // Before the window begins, so that its margins are the same too.
    internal static void Push()
    {
        foreach (var (slot, color) in Colors) ImGui.PushStyleColor(slot, color);
        // The sizes are for letters of 17 pixels; a player who enlarges the interface gets larger margins as well.
        float scale = MathF.Max(1, ImGui.GetFontSize() / 17);
        Vector2 Space(float x, float y) => new(MathF.Round(x * scale), MathF.Round(y * scale));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Space(10, 8));
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, Space(8, 3));
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, Space(8, 5));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 4 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.GrabRounding, 4 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.TabRounding, 4 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ChildRounding, 5 * scale);
    }

    internal static void Pop()
    {
        ImGui.PopStyleVar(7);
        ImGui.PopStyleColor(Colors.Length);
    }

    // The title of a part of a page, with a line to its right.
    internal static void Section(string title)
    {
        ImGui.Dummy(new Vector2(0, 1));
        ImGui.TextColored(Heading, title);
        var (from, to) = (ImGui.GetItemRectMin(), ImGui.GetItemRectMax());
        float right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X, middle = MathF.Floor((from.Y + to.Y) / 2);
        if (right > to.X + 10) ImGui.GetWindowDrawList().AddRectFilled(new Vector2(to.X + 10, middle), new Vector2(right, middle + 1), ImGui.GetColorU32(ImGuiCol.Separator));
    }

    // The one button of a page that does what the page is for.
    internal static bool Primary(string label, Vector2 size = default) => Colored(label, size, Accent);

    // What cannot be taken back.
    internal static bool Delete(string label) => Colored(label, default, Danger);

    private static bool Colored(string label, Vector2 size, Vector4 color)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, color);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Vector4.Lerp(color, Vector4.One, 0.15f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, color with { X = color.X * 0.8f, Y = color.Y * 0.8f, Z = color.Z * 0.8f });
        bool pressed = ImGui.Button(label, size);
        ImGui.PopStyleColor(3);
        return pressed;
    }
}
