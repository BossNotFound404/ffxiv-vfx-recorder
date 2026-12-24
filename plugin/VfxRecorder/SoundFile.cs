using System.Buffers.Binary;

namespace VfxRecorder;

internal sealed record Pcm(int Rate, int Channels, float[] Samples)
{
    internal double Seconds => Samples.Length / (double)Channels / Rate;
}

// R8: one of the game's sound files (.scd): a list of sounds, each playing one or more pieces of audio
// along a track of commands (volume, pitch, waiting). Decodes MS-ADPCM, which is what effects use.
internal sealed class SoundFile
{
    internal const int Rate = 48000;
    private const double MaxSeconds = 120;
    private readonly byte[] b;
    private readonly int soundCount, trackCount, audioCount, sounds, tracks, audios;

    internal SoundFile(byte[] data)
    {
        b = data;
        try
        {
            if (b.Length < 0x50 || !b.AsSpan(0, 8).SequenceEqual("SEDBSSCF"u8)) throw new InvalidDataException("不是声音文件。");
            int head = U16(0x0E);
            (soundCount, trackCount, audioCount) = (U16(head), U16(head + 2), U16(head + 4));
            (sounds, tracks, audios) = (head + 0x20, I32(head + 8), I32(head + 12));
        }
        catch (ArgumentOutOfRangeException) { throw new InvalidDataException("声音文件不完整。"); }
    }

    private int U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(at, 2));
    private int I32(int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at, 4));
    private float F32(int at) => BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(at, 4));

    private int Entry(int table, int count, int number)
    {
        if (number < 0 || number >= count) throw new InvalidDataException($"声音文件里没有第 {number} 个。");
        int at = I32(table + 4 * number);
        return at > 0 && at < b.Length ? at : throw new InvalidDataException($"声音文件里第 {number} 个是空的。");
    }

    // The mixed sound, or one of several when the game picks one of them each time.
    // One that loops is repeated for the seconds asked for; without them it plays once.
    internal Pcm[] Render(int number, double loopFor = 0)
    {
        try
        {
            var (type, volume, parts, loops) = Sound(number);
            var played = parts.Select(p => (Audio: loops && loopFor > 0 ? Repeat(p.Audio, loopFor) : Decode(p.Audio), Track: Commands(p.Track))).Select(p => Play(p.Audio, p.Track, volume)).ToArray();
            return type is 2 or 4 or 5 or 12 or 13 || played.Length == 1 ? played : [Mix(played)];
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException) { throw new InvalidDataException("声音文件不完整。"); }
    }

    internal bool Loops(int number)
    {
        try { return Sound(number).Loops; }
        catch (Exception e) when (e is ArgumentOutOfRangeException or IndexOutOfRangeException) { throw new InvalidDataException("声音文件不完整。"); }
    }

    // The audio says between which two samples it goes round, the last one included.
    private Pcm Repeat(int number, double seconds)
    {
        var once = Decode(number);
        int at = Entry(audios, audioCount, number), frames = once.Samples.Length / once.Channels, from = I32(at + 16), to = I32(at + 20) + 1;
        if (to == 1) (from, to) = (0, frames);
        if (from < 0 || to > frames || to - from < once.Rate / 100) throw new InvalidDataException("声音的循环位置不合理。");
        var samples = new float[Math.Max(to, (int)Math.Ceiling(Math.Min(seconds, MaxSeconds) * once.Rate)) * once.Channels];
        for (int i = 0; i < samples.Length / once.Channels; i++)
            for (int c = 0, source = i < to ? i : from + (i - from) % (to - from); c < once.Channels; c++) samples[i * once.Channels + c] = once.Samples[source * once.Channels + c];
        return once with { Samples = samples };
    }

    // Comes in, and is gone again the given time after the stop. Never cut hard, which would click.
    internal static Pcm Shape(Pcm sound, double fadeIn, double stop, double fadeOut)
    {
        fadeOut = Math.Max(fadeOut, 0.02);
        int frames = (int)Math.Min(sound.Samples.Length / sound.Channels, Math.Ceiling((stop + fadeOut) * sound.Rate));
        var samples = sound.Samples[..(frames * sound.Channels)];
        for (int i = 0; i < samples.Length; i++)
        {
            double at = i / sound.Channels / (double)sound.Rate;
            samples[i] *= (float)((at < fadeIn ? at / fadeIn : 1) * (at > stop ? Math.Max(0, 1 - (at - stop) / fadeOut) : 1));
        }
        return sound with { Samples = samples };
    }

    private (int Type, float Volume, (int Track, int Audio)[] Parts, bool Loops) Sound(int number)
    {
        int at = Entry(sounds, soundCount, number), count = b[at], type = b[at + 3], flags = I32(at + 4);
        float volume = F32(at + 8);
        if (!(volume is >= 0 and <= 4)) throw new InvalidDataException("声音的音量不合理。");
        at += 16;
        // Optional blocks, each with its own size: routing, ducking, acceleration, atomos, extra.
        if ((flags & 0x100) != 0) at += Size(I32(at));
        foreach (int flag in new[] { 0x400, 0x800, 0x8000, 0x2000 })
            if ((flags & flag) != 0) at += Size(U16(at + 2));
        int step = type is 2 or 4 or 12 or 13 ? 8 : 4;
        var parts = new (int, int)[count];
        for (int i = 0; i < count; i++, at += step) parts[i] = (U16(at), U16(at + 2));
        if (count == 0 || parts.Any(p => p.Item1 >= trackCount || p.Item2 >= audioCount)) throw new InvalidDataException("这种声音还不支持。");
        return (type, volume, parts, (flags & 1) != 0);

        static int Size(int size) => size is >= 4 and <= 0x400 ? size : throw new InvalidDataException("这种声音还不支持。");
    }

    // Volume and pitch as lines over milliseconds, and how long the track waits before it plays.
    private sealed class Track
    {
        internal double Wait, Now;
        internal bool Started;
        internal readonly List<(double At, double Value)> Volume = [], Pitch = [];

        internal void Set(List<(double At, double Value)> line, double value, double over)
        {
            double last = line.Count > 0 ? line[^1].Value : 1;
            if (over > 0) line.Add((Now, line.Count > 0 ? At(line, Now) : last));
            line.Add((Now + Math.Max(0, over), value));
        }

        internal static double At(List<(double At, double Value)> line, double time)
        {
            if (line.Count == 0) return 1;
            int next = line.FindIndex(p => p.At > time);
            if (next < 0) return line[^1].Value;
            if (next == 0) return line[0].Value;
            var (a, c) = (line[next - 1], line[next]);
            return a.Value + (c.Value - a.Value) * (time - a.At) / (c.At - a.At);
        }
    }

    // How many bytes follow each command. What is not listed has a length of its own and ends the reading:
    // everything that matters here stands before it.
    private static int Length(int command) => command switch
    {
        1 or 2 or 6 or 8 or 9 or 10 or 13 or 18 or 20 or 22 or 24 or 25 or 26 or 27 or 28 or 30 or 31 or 33 or 34 or 35 or 37 or 39 or 50 or 51 => 8,
        3 or 5 or 17 or 19 or 21 or 23 or 29 or 32 or 48 or 60 or 62 => 4, 4 or 55 or 56 => 12, 43 or 59 => 16, 47 => 2,
        7 or 11 or 12 or 14 or 36 or 38 or 40 or 41 or 42 or 45 or 46 or 49 or 52 or 54 => 0, _ => -1,
    };

    private Track Commands(int number)
    {
        var track = new Track();
        int at = Entry(tracks, trackCount, number);
        for (int i = 0; i < 200 && at + 2 <= b.Length; i++)
        {
            int command = U16(at);
            at += 2;
            if (command == 61 || command == 63) { at = SkipPoints(at, command == 63); continue; }
            int length = Length(command);
            if (length < 0 || at + length > b.Length) break;   // 0, 16 and 53 are the ends
            if (command is 1 or 2 && float.IsFinite(F32(at)) && F32(at) is >= 0 and <= 8 and var value)
                track.Set(command == 1 ? track.Volume : track.Pitch, value, Math.Min(I32(at + 4), 60_000));
            else if (command == 3) track.Now += Math.Clamp(I32(at), 0, 60_000);
            else if (command == 7 && !track.Started) (track.Started, track.Wait) = (true, track.Now);
            at += length;
        }
        return track;
    }

    private int SkipPoints(int at, bool channels)
    {
        if (!channels) return at + 6 + 4 * U16(at + 4);
        int count = U16(at + 4);
        at += 6;
        for (int i = 0; i < count; i++) at = SkipPoints(at, false);
        return at;
    }

    private static Pcm Play(Pcm audio, Track track, float volume)
    {
        const int Half = 16, Phases = 512;
        int frames = audio.Samples.Length / audio.Channels, wait = (int)Math.Round(track.Wait * Rate / 1000);
        var output = new List<float>(wait * audio.Channels + (int)Math.Min(MaxSeconds * Rate, frames * (double)Rate / audio.Rate + 64) * audio.Channels);
        output.AddRange(new float[wait * audio.Channels]);
        double position = 0;
        double[][]? kernel = null;
        double kernelStep = 0;
        for (int n = wait; position < frames && n < MaxSeconds * Rate; n++)
        {
            double ms = n * 1000.0 / Rate, step = Math.Clamp(Track.At(track.Pitch, ms), 0.05, 8) * audio.Rate / Rate;
            if (kernel == null || Math.Abs(step / kernelStep - 1) > 0.02) (kernel, kernelStep) = (Kernel(Math.Min(1, 1 / step), Half, Phases), step);
            int whole = (int)position;
            double[] weights = kernel[(int)((position - whole) * Phases)];
            float gain = volume * (float)Track.At(track.Volume, ms);
            for (int c = 0; c < audio.Channels; c++)
            {
                double sum = 0;
                for (int k = 0; k < 2 * Half; k++)
                    if (whole + k - Half + 1 is >= 0 and var from && from < frames) sum += audio.Samples[from * audio.Channels + c] * weights[k];
                output.Add((float)sum * gain);
            }
            position += step;
        }
        return new(Rate, audio.Channels, output.ToArray());
    }

    // Windowed sinc, one row for every fraction between two samples; each row adds up to one.
    private static double[][] Kernel(double cutoff, int half, int phases)
    {
        var rows = new double[phases][];
        for (int p = 0; p < phases; p++)
        {
            var row = rows[p] = new double[2 * half];
            for (int k = 0; k < row.Length; k++)
            {
                double x = k - half + 1 - (p + 0.5) / phases, w = Math.Cos(Math.PI * x / (2 * half));
                row[k] = (Math.Abs(x) < 1e-9 ? cutoff : Math.Sin(Math.PI * x * cutoff) / (Math.PI * x)) * w * w;
            }
            double sum = row.Sum();
            for (int k = 0; k < row.Length; k++) row[k] /= sum;
        }
        return rows;
    }

    private static Pcm Mix(Pcm[] parts)
    {
        int channels = parts.Max(p => p.Channels);
        var mixed = new float[parts.Max(p => p.Samples.Length / p.Channels) * channels];
        foreach (var p in parts)
            for (int i = 0; i < p.Samples.Length / p.Channels; i++)
                for (int c = 0; c < channels; c++) mixed[i * channels + c] += p.Samples[i * p.Channels + Math.Min(c, p.Channels - 1)];
        return new(Rate, channels, mixed);
    }

    internal Pcm Decode(int number)
    {
        int at = Entry(audios, audioCount, number), length = I32(at), channels = I32(at + 4), format = I32(at + 12), first = I32(at + 24), flags = I32(at + 28);
        if (format != 12) throw new InvalidDataException(format == -1 ? "这个声音是空的。" : $"还不支持这种声音格式（{format}）。");
        int data = checked(at + 32 + first), wave = at + 32;
        if ((flags & 1) != 0) wave += I32(wave + 4);   // markers come first
        int rate = I32(wave + 4), block = U16(wave + 12), perBlock = U16(wave + 18), pairs = U16(wave + 20);
        if (U16(wave) != 2 || U16(wave + 2) != channels || channels is < 1 or > 2 || rate is < 4000 or > 192000 || length <= 0 || data > b.Length - length ||
            pairs is < 7 or > 256 || block < 7 * channels || perBlock != 2 + (block - 7 * channels) * 2 / channels) throw new InvalidDataException("声音数据和预期不一样。");
        var a = new int[pairs];
        var c2 = new int[pairs];
        for (int i = 0; i < pairs; i++) (a[i], c2[i]) = ((short)U16(wave + 22 + 4 * i), (short)U16(wave + 24 + 4 * i));
        if ((long)length / block * perBlock > MaxSeconds * rate) throw new InvalidDataException("声音太长。");
        var samples = new List<float>(length / block * perBlock * channels);
        var (one, two, delta, pair) = (new int[channels], new int[channels], new int[channels], new int[channels]);
        for (int start = data; start + 7 * channels <= data + length; start += block)
        {
            int p = start, end = Math.Min(start + block, data + length);
            for (int c = 0; c < channels; c++) if ((pair[c] = b[p++]) >= pairs) throw new InvalidDataException("声音数据和预期不一样。");
            for (int c = 0; c < channels; c++, p += 2) delta[c] = (short)U16(p);
            for (int c = 0; c < channels; c++, p += 2) one[c] = (short)U16(p);
            for (int c = 0; c < channels; c++, p += 2) two[c] = (short)U16(p);
            for (int c = 0; c < channels; c++) samples.Add(two[c] / 32768f);
            for (int c = 0; c < channels; c++) samples.Add(one[c] / 32768f);
            for (int channel = 0; p < end; p++)
                for (int shift = 4; shift >= 0; shift -= 4)
                {
                    int nibble = b[p] >> shift & 15, signed = nibble >= 8 ? nibble - 16 : nibble;
                    int next = Math.Clamp((one[channel] * a[pair[channel]] + two[channel] * c2[pair[channel]]) / 256 + signed * delta[channel], short.MinValue, short.MaxValue);
                    (two[channel], one[channel]) = (one[channel], next);
                    delta[channel] = Math.Max(16, Adapt[nibble] * delta[channel] / 256);
                    samples.Add(next / 32768f);
                    channel = (channel + 1) % channels;
                }
        }
        return new(rate, channels, samples.ToArray());
    }

    private static readonly int[] Adapt = [230, 230, 230, 230, 307, 409, 512, 614, 768, 614, 512, 409, 307, 230, 230, 230];

    // 16-bit WAV. Several pieces together can be louder than a file holds: then the whole is turned down.
    internal static byte[] Wav(Pcm sound)
    {
        float peak = sound.Samples.Length == 0 ? 0 : sound.Samples.Max(Math.Abs), gain = peak > 0.999f ? 0.999f / peak : 1;
        int size = sound.Samples.Length * 2;
        var wav = new byte[44 + size];
        "RIFF"u8.CopyTo(wav);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        "data"u8.CopyTo(wav.AsSpan(36));
        void Put(int at, int value) => BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(at), value);
        Put(4, 36 + size); Put(16, 16); Put(20, 1 | sound.Channels << 16); Put(24, sound.Rate);
        Put(28, sound.Rate * sound.Channels * 2); Put(32, sound.Channels * 2 | 16 << 16); Put(40, size);
        for (int i = 0; i < sound.Samples.Length; i++)
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + 2 * i), (short)Math.Round(sound.Samples[i] * gain * 32767));
        return wav;
    }
}
