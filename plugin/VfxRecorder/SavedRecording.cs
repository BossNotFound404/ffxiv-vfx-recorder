using System.Text.Json;
using RoundTableStudio;

namespace VfxRecorder;

internal sealed record SavedRecording(FanSequenceRecording? Fan, TowerRecording? Tower)
{
    internal static SavedRecording Open(string path)
    {
        string file = Path.GetFullPath(path);
        if (!string.Equals(Path.GetExtension(file), ".json", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择原始录制的 JSON 索引。");
        using var document = JsonDocument.Parse(FanSequenceBridge.ReadFile(file, 4 * 1024 * 1024));
        var header = document.RootElement;
        string? schema = FanSequenceBridge.ReadString(header, "schema");
        if (schema is not ("fan-native-operation-sequence-v2" or "fan-native-sequence-v1" or "tower-native-operation-sequence-v1"))
            throw new InvalidDataException("请选择原始录制目录中的 draws 索引。AE 素材目录中的 sequence.json 是整理结果。");

        int processId = FanSequenceBridge.ReadInt(header, "processId");
        int shot = FanSequenceBridge.ReadInt(header, "sessionShot");
        string? token = FanSequenceBridge.ReadString(header, "requestToken");
        if (processId < 1 || shot < 1 || token == null || token.Length != 32 || !token.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("这份原始索引缺少有效的录制标识。");

        // Offline validation checks the recorded host, PID, shot and token. No running session is consulted.
        var session = new FanProbeSession(processId, default, Path.GetDirectoryName(file)!);
        var request = new FanSequenceRequest(session, shot, token, file, schema == "fan-native-operation-sequence-v2")
        {
            AutoStart = FanSequenceBridge.ReadFlag(header, "autoStart"),
            ManualStop = FanSequenceBridge.ReadFlag(header, "manualStopMode"),
        };
        int count = FanSequenceBridge.ReadInt(header, "requestedFrames");
        if (schema == "tower-native-operation-sequence-v1")
        {
            if (count is < TowerSequence.MinFrames or > TowerSequence.MaxFrames)
                throw new InvalidDataException("分摊塔索引的采样帧数无效。");
            return new(null, TowerSequence.ReadCompleted(request with { RequestedFrames = count }, count));
        }
        if (count is < 2 or > FanSequenceBridge.MaxFrames)
            throw new InvalidDataException("蓝扇索引的采样帧数无效。");
        return new(FanSequenceBridge.ReadCompleted(request with { RequestedFrames = count }), null);
    }
}
