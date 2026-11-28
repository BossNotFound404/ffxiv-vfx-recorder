using System.Security.Cryptography;
using System.Text.Json;
using RoundTableStudio;
using VfxRecorder;
using static RoundTableStudio.FanSequenceBridge;

internal static class ConditionalInputChecks
{
    internal static async Task Run(string requestedReport, string measuredReport, string expectedNative, string package, string output)
    {
        string source = Path.GetFullPath(requestedReport), original = Path.GetFullPath(measuredReport);
        string directory = Path.GetFullPath(output);
        if (Directory.Exists(directory)) throw new IOException("A fresh test folder is required.");
        Directory.CreateDirectory(directory);
        using var pair = JsonDocument.Parse(File.ReadAllBytes(original));
        using var doc = JsonDocument.Parse(File.ReadAllBytes(source));
        var sample = pair.RootElement;
        var frame = doc.RootElement;
        string sessionId = PresetDrawIdentity.ReadSession(frame)!;
        int ordinal = ReadInt(sample.GetProperty("drawPair"),"directDrawOrdinalCaptured");
        var row = sample.GetProperty("events")[ordinal - 1];
        string key = ReadString(row,"multiDrawKey")!;
        var fields = new[] {"type","elementCount","instances","blendEnabled","srcBlend","dstBlend","blendOp","srcAlphaBlend",
            "dstAlphaBlend","alphaBlendOp","writeMask","boundPsViews","psSlotsReflected"};
        var id = new PresetDrawIdentity.Catalog().Read(row,ReadInt(row,"boundPsViews"),ReadInt(row,"writeMask"));
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var c = new PresetPixelWitness.Candidate(JsonSerializer.SerializeToElement(fields.ToDictionary(k => k,k => row.GetProperty(k))),
            JsonSerializer.SerializeToElement(id.ToReport(),json),[ordinal],[ReadInt(row,"elementCount")],[key]) { MultiKeys = [key] };
        int changed = PresetPixelWitness.CountNativeRgbChanges(original,sample,ordinal);
        bool stencil = ReadFlag(frame.GetProperty("drawPair"),"stencilDiagnosticRequested");
        bool neutral = expectedNative == "neutral_not_scheduled", corruptPost = expectedNative == "corrupt_post";
        Need((neutral ? changed == 0 : changed > 0) && PresetDrawIdentity.ReadSession(sample) == sessionId && SamePresentGroup.HasWitnessCoverage(sample,row),
            "This fixture needs real changed RGB and matching native identity.");
        var pick = new SamePresentGroup.Witness(1,key,c.Counts[0],original,Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(original))),ordinal,changed)
            { StencilDiagnosticEligible = FrozenInputsDiagnostic.IsStencilWitness(row) };
        if (stencil) Need(pick.StencilDiagnosticEligible,"Writer identity or single output missing.");
        if (neutral)
        {
            Need(stencil && FrozenInputsDiagnostic.Choose([pick],[c],[]) == null,"RGB-neutral draw obtained visual witness eligibility.");
            Console.WriteLine("RGB-neutral writer cannot become a visual witness.");
            return;
        }
        Need(FrozenInputsDiagnostic.Choose([pick],[c],[]) == pick &&
            FrozenInputsDiagnostic.Choose([pick with { ChangedRgb = 0 }],[c],[]) == null,"Unmeasured witness selected.");
        var other = pick with { Family = 2, Key = "0000000000000002" };
        var third = pick with { Family = 3, Key = "0000000000000003" };
        var alternate = pick with { Key = "0000000000000004" };
        Need(SamePresentGroup.Choose([pick,other,third],[new() { [key]=[2] },new() { [other.Key]=[1] }]).Length == 0,
            "Keys that never coexisted were scheduled.");
        Need(SamePresentGroup.Choose([pick,other,third,alternate],[new() { [key]=[3,4,5,6,7], [other.Key]=[20], [third.Key]=[23] },
            new() { [alternate.Key]=[8], [other.Key]=[9] }]).ToHashSet().SetEquals([alternate,other]),"Missed measured adjacent alternate.");
        Need(SamePresentGroup.Choose([pick,alternate],[new() { [key]=[1],[alternate.Key]=[2] }]).Length == 0,
            "Two variants of the same family were scheduled.");
        int shot = ReadInt(frame,"sessionShot"), previous = ReadInt(frame,"present") - 1;
        var filename = Path.GetFileName(source);
        var parts = filename.Split('-');
        var session = new FanProbeSession(ReadInt(frame,"processId"),DateTime.FromFileTimeUtc(long.Parse(parts[2].Split('.')[0])),directory);
        var target = Path.Combine(directory,filename);
        File.Copy(source+".ready.json",target+".ready.json");
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(source)!, filename+".draw-*"))
            File.Copy(file,Path.Combine(directory,Path.GetFileName(file)));
        if (corruptPost) {
            using var write = File.Open(Directory.GetFiles(directory,"*.post.d24s8").Single(),FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            int first=write.ReadByte(); write.Position=0; write.WriteByte((byte)(first^1));
        }
        var disabled = await FrozenInputsDiagnostic.CollectAsync(false,session,sessionId,pick,[c],shot-1,previous,null,default);
        var absent = await FrozenInputsDiagnostic.CollectAsync(true,session,sessionId,null,[c],shot-1,previous,null,default);
        Need(disabled.Status == "unavailable" && absent.Status == "no_witness" && !File.Exists(target+".arm"),"Unexpected arm.");
        int armed = 0;
        var read = await FrozenInputsDiagnostic.CollectAsync(true,session,sessionId,pick,[c],shot-1,previous,() => {
            armed++;
            string expected = File.ReadAllText(source+".arm");
            Need(File.ReadAllText(target+".arm") == expected,"Managed arm must match the original native keyed arm exactly.");
            File.WriteAllBytes(target,File.ReadAllBytes(source));
        },default,stencil);
        if (corruptPost)
        {
            Need(armed==1 && read.Status=="incomplete" && read.Original=="not_tested" && read.ReportSha256!=null &&
                !Directory.EnumerateFiles(directory,"receipt.json",SearchOption.AllDirectories).Any(),"Modified post plane was accepted.");
            Console.WriteLine("Modified captured D24S8 retained original report and produced no verified receipt.");
            return;
        }
        Need(armed == 1 && read.ReportSha256 == Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))) &&
            read.Family == 1 && read.Ordinal > 0 && read.ChangedRgb > 0 && read.NativeStatus == expectedNative &&
            read.InventoryStatus == "complete" && read.TextureBindings >= 1 && read.DepthInspected,
            "Native evidence or before-refusal inventory lost: "+JsonSerializer.Serialize(read));
        var tool = new FileInfo(Path.Combine(Path.GetFullPath(package),"VfxRecorder.dll"));
        var reviewed = await FrozenInputsDiagnostic.ReviewAsync(read,tool,directory,default);
        bool success = expectedNative is "captured_frozen_inputs" or "captured_frozen_stencil_inputs";
        Need(read.Status == (success ? expectedNative : "inventory_only") &&
            reviewed.Original == (success ? FrozenDrawControls.Find(tool,stencil?"conditionalFrozenStencilV1":"conditionalFrozenOriginalV1")==null?"tool_unavailable":
                stencil?"color_and_stencil_exact":"baseline_exact" : "not_tested"),
            "Unexpected review result: "+JsonSerializer.Serialize(reviewed));
        if(stencil) Need(reviewed.Stencil && reviewed.ChangedStencil>0 && reviewed.PostBytes>0 && reviewed.ReceiptSha256!=null,"Template proof missing.");
        File.WriteAllBytes(Path.Combine(directory,"managed-result.json"),JsonSerializer.SerializeToUtf8Bytes(reviewed,json));
        Console.WriteLine($"{reviewed.Status}; {reviewed.Original}; {read.ChangedRgb} changed RGB; {reviewed.InventoryStatus}; {reviewed.TextureBindings} reflected slots");
    }

    private static void Need(bool condition,string issue) { if (!condition) throw new InvalidDataException(issue); }
}
