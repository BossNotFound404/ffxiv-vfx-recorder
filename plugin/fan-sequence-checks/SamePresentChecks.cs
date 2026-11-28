using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using VfxRecorder;
using static RoundTableStudio.FanSequenceBridge;

internal static class SamePresentChecks
{
    internal static void VerifyArchive(string identityReport, string groupReport)
    {
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var bytes = File.ReadAllBytes(groupReport);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        using var original = JsonDocument.Parse(bytes);
        using var survey = JsonDocument.Parse(File.ReadAllBytes(identityReport));
        var frame = original.RootElement;
        string session = PresetDrawIdentity.ReadSession(survey.RootElement)!;
        var keys = frame.GetProperty("drawMulti").GetProperty("requestedKeys").EnumerateArray().Select(k => k.GetString()!).ToArray();
        var families = new List<PresetPixelWitness.Candidate>();
        var plan = new List<SamePresentGroup.Witness>();
        string[] fields = ["type","elementCount","instances","blendEnabled","srcBlend","dstBlend","blendOp","srcAlphaBlend",
            "dstAlphaBlend","alphaBlendOp","writeMask","boundPsViews","psSlotsReflected"];
        foreach (var key in keys)
        {
            var row = survey.RootElement.GetProperty("events").EnumerateArray().First(r => ReadString(r, "multiDrawKey") == key);
            var id = new PresetDrawIdentity.Catalog().Read(row, ReadInt(row,"boundPsViews"), ReadInt(row,"writeMask"));
            int ordinal = ReadInt(row, "drawOrdinal"), count = ReadInt(row, "elementCount");
            families.Add(new(JsonSerializer.SerializeToElement(fields.ToDictionary(k => k, k => row.GetProperty(k))), JsonSerializer.SerializeToElement(id.ToReport(), json),
                [ordinal], [count], []) { MultiKeys = [key] });
            plan.Add(new(families.Count, key, count, identityReport, "", ordinal, 1));
        }
        SamePresentGroup.Result Check(JsonElement input) => SamePresentGroup.Check(groupReport, digest, input, session, plan.ToArray(), families);
        var actual = Check(frame);
        if (actual.Status != "contiguous_evidence" || actual.Draws?.Length != 3 || actual.Draws.Any(s => s.ChangedRgb <= 0))
            throw new Exception("Archived three-family native evidence was lost.");
        void Reject(Action<JsonNode> change)
        {
            var wrong = JsonNode.Parse(bytes)!;
            change(wrong);
            try { if (Check(JsonSerializer.SerializeToElement(wrong)).Status != "contiguous_evidence") return; }
            catch (InvalidDataException) { return; }
            throw new Exception("Invalid group evidence was accepted.");
        }
        int first = actual.Draws[0].Ordinal - 1;
        Reject(node => node["events"]![first]!["identity"]!["psId"] = 89127);
        Reject(node => node["events"]![first]!["pixelCapture"]!["afterSha256"] = new string('a',64));
        Reject(node => node["events"]![first]!["elementCount"] = 671);
        Reject(node => node["drawMulti"]!["requestedKeys"]![0] = keys[1]);
        Reject(node => node["drawMulti"]!["matchCount"] = 4);
        Reject(node => node["drawMulti"]!["transferVerified"] = true);
        Reject(node => node["drawIdentitySession"] = new string('d',32));
        var all = plan.ToArray();
        var positions = new Dictionary<string,int[]> { [keys[0]] = [1], [keys[1]] = [2], [keys[2]] = [12] };
        if (SamePresentGroup.Choose(all,[positions]).Length != 2 || SamePresentGroup.Choose([all[0]],[]).Length != 0 ||
            SamePresentGroup.Choose([all[0],all[0]],[]).Length != 0) throw new Exception("Invalid combination chosen.");
        Console.WriteLine($"Native three-family check passed ({string.Join(", ",actual.Draws.Select(r => r.ChangedRgb))} changed ROI pixels).");
    }
}
