using System.Security.Cryptography;
using System.Text.Json;
using VfxRecorder;

internal static class SavedDrawReviewChecks
{
    internal static async Task RunAsync(string directory)
    {
        string folder = Directory.CreateDirectory(Path.Combine(directory, "单条绘制")).FullName;
        const string source = "原始绘制.json";
        string sourceHash = new string('0', 64);
        string[] layers = ["01-multiply.exr", "02-add.exr"];
        var hashes = new Dictionary<string, string>();
        var manifest = new Dictionary<string, object>
        {
            ["schema"] = "draw-pair-review-v1", ["status"] = "complete", ["sourceSha256"] = sourceHash,
            ["reason"] = "测试", ["validPixels"] = 4, ["totalPixels"] = 4, ["outputSha256"] = hashes,
        };
        async Task<SavedDrawReview> Read()
        {
            File.WriteAllText(Path.Combine(folder, "review.json"), JsonSerializer.Serialize(manifest));
            return await SavedDrawReview.ReadResultAsync(source, sourceHash, folder, default);
        }
        async Task ExpectInvalid()
        {
            try { await Read(); }
            catch (InvalidDataException) { return; }
            throw new InvalidOperationException("应拒绝未与逐绘制结果相符的文件。");
        }

        foreach (string name in layers)
        {
            byte[] data = System.Text.Encoding.UTF8.GetBytes(name);
            File.WriteAllBytes(Path.Combine(folder, name), data);
            hashes[name] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        }
        if ((await Read()).Status != "complete") throw new InvalidOperationException("未识别完整绘制。");
        manifest["sourceSha256"] = new string('f', 64);
        await ExpectInvalid();
        manifest["sourceSha256"] = sourceHash;
        File.AppendAllText(Path.Combine(folder, layers[1]), "damage");
        await ExpectInvalid();
        manifest["status"] = "partial";
        manifest["validPixels"] = 3;
        await ExpectInvalid();
        foreach (string name in layers) File.Delete(Path.Combine(folder, name));
        hashes.Clear();
        if ((await Read()).ValidPixels != 3) throw new InvalidOperationException("未识别部分恢复。");
        manifest["validPixels"] = 0;
        await ExpectInvalid();
        manifest["status"] = "unsupported";
        manifest["validPixels"] = 4;
        if ((await Read()).Status != "unsupported") throw new InvalidOperationException("未识别不支持的绘制。");
        manifest["status"] = "complete";
        await ExpectInvalid();
    }
}
