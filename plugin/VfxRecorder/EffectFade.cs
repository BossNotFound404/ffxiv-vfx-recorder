namespace VfxRecorder;

// Arena effects (paths under bg/) are faded out by their distance to the camera, 72 to 80 m unless
// their object says otherwise. The game's constructor leaves the four fields that say so unset, and
// fills them right after when it places such an effect itself; VFXEditor does not. What the memory
// held before then decides whether an effect seen from farther away is drawn at all (R3i).
internal static unsafe class EffectFade
{
    // Client::Graphics::Scene::VfxObject, read from the game's own code.
    internal const int Color = 0x260, Current = 0x270, Own = 0x280, DefaultEnd = 0x290, Flags = 0x248;
    internal const uint Fades = 8;
    internal const float Default = 80f, Start = 100_000f, End = 200_000f;

    internal enum Result { NotFaded, Opened, Unknown }

    // Takes the fade off an effect that was just made. Writes only if everything around the fields is
    // as this layout has it after a play, so another version of the game is left alone.
    internal static Result Open(nint address, out string before)
    {
        before = "";
        if (address == 0) return Result.NotFaded;
        byte* effect = (byte*)address;
        if ((*(uint*)(effect + Flags) & Fades) == 0) return Result.NotFaded;
        float* own = (float*)(effect + Own), current = (float*)(effect + Current);   // both: near end, near start, far start, far end
        before = FormattableString.Invariant($"own {own[0]:g4} {own[1]:g4} {own[2]:g4} {own[3]:g4}, used {current[2]:g4} {current[3]:g4}");
        if (!Expected(effect, own, current)) return Result.Unknown;
        (own[0], own[1], own[2], own[3]) = (0, 0, Start, End);
        (current[0], current[1], current[2], current[3]) = (0, 0, Start, End);
        return Result.Opened;
    }

    private static bool Expected(byte* effect, float* own, float* current)
    {
        if (*(float*)(effect + DefaultEnd) != Default) return false;
        for (int i = 0; i < 4; i++) if (((float*)(effect + Color))[i] != 1f) return false;
        if (current[2] == 0 && current[3] == 0) return true;   // still loading: worked out from its own later
        if (own[2] <= 0 && own[3] <= 0) return MathF.Abs(current[2] - Default * 0.9f) < 0.01f && current[3] == Default;
        // By their bits: what was left there need not be a number.
        return ((int*)own)[2] == ((int*)current)[2] && ((int*)own)[3] == ((int*)current)[3];
    }
}
