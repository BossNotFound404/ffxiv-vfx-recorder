using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RoundTableStudio;
using VfxRecorder;

if (args is ["--check-conditional", var conditionalSource, var ordinarySource, var expectedNative, var conditionalPackage, var conditionalOutput])
{
    await ConditionalInputChecks.Run(conditionalSource, ordinarySource, expectedNative,conditionalPackage,conditionalOutput);
    return 0;
}

if (args is ["--check-same-present", var keySurvey, var groupReport])
{
    SamePresentChecks.VerifyArchive(Path.GetFullPath(keySurvey), Path.GetFullPath(groupReport));
    return 0;
}

if (args is ["--exercise-draw-review", var drawPackage, var drawReport, var expectedStatus])
{
    var assembly = new FileInfo(Path.Combine(Path.GetFullPath(drawPackage), "VfxRecorder.dll"));
    var item = await SavedDrawReview.RunAsync(assembly, Path.GetFullPath(drawReport), CancellationToken.None);
    Require(item.Status == expectedStatus, $"Expected {expectedStatus}, got {item.Status}: {item.Reason}");
    Console.WriteLine($"{item.Status} {item.ValidPixels}/{item.TotalPixels} {item.Folder}");
    return 0;
}

if (args is ["--check-pixel-witness", var inputs, var comparisonFile])
{
    using var index = JsonDocument.Parse(File.ReadAllBytes(inputs));
    string[] Files(string key) => index.RootElement.GetProperty(key).EnumerateArray().Select(j => j.GetString()!).ToArray();
    PresetDrawComparison.Analyze(Files("empty"), Files("playing"), "local-fixture.avfx", comparisonFile);
    using var c = JsonDocument.Parse(File.ReadAllBytes(comparisonFile));
    var groups = PresetPixelWitness.Candidates(c.RootElement);
    var id = PresetDrawIdentity.ReadSession(c.RootElement) ?? throw new InvalidDataException("Missing comparison identity");
    var observed = new List<int>();
    foreach (var framePath in Files("paired"))
    {
        using var f = JsonDocument.Parse(File.ReadAllBytes(framePath));
        var frame = f.RootElement;
        int ordinal = frame.GetProperty("drawPair").GetProperty("requestedOrdinal").GetInt32();
        Require(!PresetPixelWitness.Matches(frame, groups, id + "0", ordinal), "Accepted another session");
        Require(!PresetPixelWitness.Matches(frame, groups, id, ordinal + 1), "Accepted a different ordinal");
        if (PresetPixelWitness.Matches(frame, groups, id, ordinal)) observed.Add(frame.GetProperty("sessionShot").GetInt32());
    }
    var expected = index.RootElement.GetProperty("expected").EnumerateArray().Select(v => v.GetInt32()).ToArray();
    Console.WriteLine($"Eligible groups {groups.Length}, measured shots {string.Join(", ", observed)}");
    Require(observed.SequenceEqual(expected) && expected.Length > 0, "Confirmed shots differed from independent pixel evidence");
    return 0;
}

if (args is ["--check-preset-draws", var firstReport, var resultFile])
{
    PresetDrawComparisonChecks.CheckReference(firstReport, resultFile);
    return 0;
}

if (args is ["--check-review", var raw, var manifest, var materials])
{
    var take = SavedRecording.Open(raw);
    var review = RecordingReview.Read(raw, take.Fan?.IndexSha256 ?? take.Tower!.IndexSha256, take.Tower != null, manifest);
    using var selected = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(materials, "sequence.json")));
    var range = selected.RootElement.GetProperty("sourceRangeInclusive");
    review.CheckExport(materials, range[0].GetInt32(), range[1].GetInt32());
    Console.WriteLine($"PASS {review.Seconds.Length} source frames, {review.ScrubSheets.Length} scrub sheets, {range} inclusive");
    return 0;
}
if (args is ["--exercise-cut", var package, var sourcePath, var firstArg, var lastArg])
{
    var take = SavedRecording.Open(sourcePath);
    var assembly = new FileInfo(Path.Combine(Path.GetFullPath(package), "VfxRecorder.dll"));
    var review = await RecordingReview.PrepareAsync(assembly, sourcePath, take.Fan?.IndexSha256 ?? take.Tower!.IndexSha256,
        take.Tower != null, CancellationToken.None);
    var output = await review.ExportAsync(assembly, int.Parse(firstArg), int.Parse(lastArg), CancellationToken.None);
    Console.WriteLine($"PASS packaged review + selected export {Path.GetFileName(output)}");
    return 0;
}

if (args.Length != 0)
    return await RunExporterFixture(args);

var workspace = Directory.CreateTempSubdirectory("fan-sequence-check-");
try
{
    string folder = Directory.CreateDirectory(Path.Combine(workspace.FullName, "报告 路径")).FullName;
    PresetLibraryChecks.Run(folder);
    PlaybackChecks.Run(folder);
    StandinChecks.Run();
    ShotChecks.Run(folder);
    BatchChecks.Run();
    SoundChecks.Run(folder);
    PreviewCameraChecks.Run(folder);
    GenericSequenceChecks.Run(folder);
    PresetDrawComparisonChecks.Run(folder);
    await PresetFrameSamplerChecks.RunAsync(folder);
    await PresetPixelWitnessFlowChecks.RunAsync(folder);
    SavedRecordingChecks.Run(folder);
    await SavedDrawReviewChecks.RunAsync(folder);
    await CheckTowerImporter(folder);
    var session = new FanProbeSession(148815, DateTime.UtcNow.AddMinutes(-2), folder);
    string profile = Path.Combine(workspace.FullName, "GreenScreenDrawProbe.lab.ini");
    File.WriteAllText(profile, $"\uFEFF[Other]\nReportDirectory=ignored\n[Capture]\nFanCast=1\n  ReportDirectory = {folder}\n");
    Require(FanSequenceBridge.ReadReportDirectory(profile) == folder, "Parsed the capture report folder.");
    File.AppendAllText(profile, $"ReportDirectory={folder}\n");
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadReportDirectory(profile)), "重复");

    var retired = WriteReady(session, 1);
    var invalidName = retired with { Report = Path.Combine(folder, session.Stem + "-shot-0038.json") };
    File.Copy(retired.Report + ".ready.json", invalidName.Report + ".ready.json");
    WriteReady(session with { StartedUtc = session.StartedUtc.AddHours(-1) }, 19);
    WriteReady(session with { ProcessId = 37737 }, 99);
    Require(FanSequenceBridge.FindReady(session) == retired, "Ignored previous process and malformed shot filenames.");

    var fresh = WriteReady(session, 2);
    await RejectAsync<InvalidOperationException>(() => Publish(retired), "切换镜头");
    Require(!File.Exists(retired.ArmPath), "Never armed a retired readiness file.");
    File.SetLastWriteTimeUtc(fresh.Report + ".ready.json", session.StartedUtc.AddSeconds(-10));
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.FindReady(session)), "早于");
    WriteReady(session, 2, bindsToken: false);
    await RejectAsync<InvalidOperationException>(() => Task.FromResult(FanSequenceBridge.FindReady(session)), "不支持");
    WriteReady(session, 2);

    int claimed = 0, busy = 0;
    await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
    {
        try { await Publish(fresh); Interlocked.Increment(ref claimed); }
        catch (InvalidOperationException error) when (error.Message.Contains("已有采集")) { Interlocked.Increment(ref busy); }
    })));
    Require(claimed == 1 && busy == 1, "Exactly one contender owns the shot.");
    Require(File.ReadAllText(fresh.ArmPath) == fresh.Token + ":fan-sequence:240", "Armed the correct request with no BOM.");
    Require(Directory.GetFiles(folder, "*.tmp").Length == 0, "No temporary request files left.");
    await RejectAsync<InvalidOperationException>(() => Task.FromResult(FanSequenceBridge.FindReady(session)), "已有采集");

    await RejectAsync<TimeoutException>(() => FanSequenceBridge.AwaitReportAsync(fresh, TimeSpan.FromMilliseconds(40), default), "超时");
    using (var canceled = new CancellationTokenSource())
    {
        canceled.Cancel();
        await RejectAsync<OperationCanceledException>(() => FanSequenceBridge.AwaitReportAsync(fresh, TimeSpan.FromSeconds(5), canceled.Token));
    }
    var next = WriteReady(session, 3);
    await RejectAsync<InvalidOperationException>(() => FanSequenceBridge.AwaitReportAsync(fresh, TimeSpan.FromSeconds(1), default), "切换镜头");
    Require(!File.Exists(next.ArmPath), "Did not arm a different shot while waiting.");

    WriteCompleted(fresh with { Token = retired.Token }, "complete", 240);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(fresh)), "不符");
    WriteCompleted(fresh with { Shot = 1 }, "complete", 240);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(fresh)), "不符");
    WriteCompleted(fresh with { Session = session with { ProcessId = 1234 } }, "complete", 240);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(fresh)), "不符");
    WriteCompleted(fresh, "complete", 239);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(fresh)), "帧数");
    WriteCompleted(fresh, "staging_queue_exhausted", 13);
    Require(!FanSequenceBridge.ReadCompleted(fresh).CanExport, "Unknown native fault stays native-only.");
    WriteCompleted(fresh, "fan_draw_budget_exhausted", 105);
    Require(FanSequenceBridge.ReadCompleted(fresh).CanExport, "Only the supported prefix is eligible for tool validation.");
    WriteCompleted(fresh, "complete", 240);
    var recording = await FanSequenceBridge.AwaitReportAsync(fresh, TimeSpan.FromSeconds(1), default);
    Require(recording.CanExport && recording.Request == fresh, "Used only the matching publication when a newer shot is ready.");

    using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
    {
        var cue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<FanSequenceRecording> active = FanSequenceBridge.RecordAsync(session, () => cue.SetResult(), deadline.Token);
        await cue.Task.WaitAsync(deadline.Token);
        Require(File.Exists(next.ArmPath) && !active.IsCompleted, "Cast cue follows request publication and precedes completion.");
        WriteCompleted(next, "complete", 240);
        Require((await active).Request == next, "Recorder returns the intended native shot.");
    }

    string pluginFolder = Directory.CreateDirectory(Path.Combine(workspace.FullName, "插件 安装目录")).FullName;
    var pluginAssembly = new FileInfo(Path.Combine(pluginFolder, "VfxRecorder.dll"));
    string fixtureExe = FanSequenceExporter.ToolPath(pluginAssembly);
    Require(fixtureExe == Path.Combine(pluginFolder, "Tools", "GreenScreenFanExport.exe"),
        "Resolve the exporter beside the host-supplied plugin DLL in a different directory from the test process.");
    // 0.8.1: the three exporters share one folder, and with it one Python runtime.
    var sharedPlugin = new FileInfo(Path.Combine(workspace.FullName, "共用", "VfxRecorder.dll"));
    string sharedTools = Directory.CreateDirectory(Path.Combine(sharedPlugin.DirectoryName!, "Tools")).FullName;
    string Sha(string file) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)));
    string Shared(string name) { string path = Path.Combine(sharedTools, name); File.WriteAllText(path, name); return path; }
    string sharedTower = Shared("VfxTowerExport.exe"), sharedReview = Shared("VfxDrawReview.exe"), sharedReplay = Shared("replay_draw_packet.exe");
    File.WriteAllText(Path.Combine(sharedTools, "tower-export-capabilities.json"),
        $$"""{"protocol":"tower-paced-operation-export-v1","exeSha256":"{{Sha(sharedTower)}}"}""");
    File.WriteAllText(Path.Combine(sharedTools, "draw-review-capabilities.json"),
        $$"""{"protocol":"draw-pair-review-v1","frozenControlV1":true,"exeSha256":"{{Sha(sharedReview)}}","replayExeSha256":"{{Sha(sharedReplay)}}"}""");
    Require(TowerSequence.ToolPath(sharedPlugin) == sharedTower, "The tower exporter is in the shared folder.");
    Require(VfxRecorder.FrozenDrawControls.Find(sharedPlugin) is { } controls && controls.Tool == sharedReview && controls.Replay == sharedReplay,
        "The draw reviewer and its replay program are in the shared folder.");
    await RejectAsync<InvalidDataException>(() => GenericSequence.ScanExportsAsync(sharedPlugin, workspace.FullName, CancellationToken.None), "Tools 文件夹");
    foreach (FileInfo? invalid in new FileInfo?[] { null, new("VfxRecorder.dll"), new(pluginFolder) })
        await RejectAsync<InvalidOperationException>(() => Task.FromResult(FanSequenceExporter.ToolPath(invalid)), "插件 DLL 绝对路径");
    await RejectAsync<FileNotFoundException>(() => FanSequenceExporter.ExportAsync(fixtureExe, recording, default), "缺少");
    Require(File.Exists(recording.Request.Report), "Original capture survives missing export tools.");

    string fixtureHost = Environment.ProcessPath!;
    Require(Path.GetFileName(fixtureHost) == "FanSequenceChecks.exe", "Run via test apphost, so it can stand in for the fixed exporter executable.");
    string toolFolder = Directory.CreateDirectory(Path.GetDirectoryName(fixtureExe)!).FullName;
    File.Copy(fixtureHost, fixtureExe);
    foreach (string file in new[] { "FanSequenceChecks.dll", "FanSequenceChecks.deps.json", "FanSequenceChecks.runtimeconfig.json" })
        File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(toolFolder, file));
    string output = FanSequenceExporter.OutputPath(recording);
    Environment.SetEnvironmentVariable("FAN_SEQUENCE_CHECK_EXPORTER", "error");
    await RejectAsync<InvalidOperationException>(() => FanSequenceExporter.ExportAsync(fixtureExe, recording, default), "模拟导出错误");
    Require(!Directory.Exists(output), "Tool error did not create a success result.");

    Environment.SetEnvironmentVariable("FAN_SEQUENCE_CHECK_EXPORTER", "hang");
    using (var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
    {
        var exporting = FanSequenceExporter.ExportAsync(fixtureExe, recording, stop.Token);
        string pidFile = output + ".fixture.pid";
        while (!File.Exists(pidFile)) await Task.Delay(40, stop.Token);
        int pid = int.Parse(File.ReadAllText(pidFile));
        using var process = Process.GetProcessById(pid);
        stop.Cancel();
        await RejectAsync<OperationCanceledException>(() => exporting);
        Require(process.HasExited, "Cancel waited for exporter exit.");
    }

    Environment.SetEnvironmentVariable("FAN_SEQUENCE_CHECK_EXPORTER", "ok");
    Require(await FanSequenceExporter.ExportAsync(fixtureExe, recording, default) == output,
        "Launch and validate a complete export in a path with spaces and Chinese characters.");

    var pacedSession = session with { ProcessId = 2929 };
    var paced = WriteReady(pacedSession, 1, paced60: true);
    var unmarkedExporter = FanSequenceExporter.SupportsPaced60(fixtureExe);
    Require(!unmarkedExporter && FanSequenceBridge.FindReady(pacedSession, unmarkedExporter) == paced with { Paced60 = false },
        "Old exporter stays on the original request even for a capable collector.");
    string capability = Path.Combine(toolFolder, "fan-export-capabilities.json");
    void WriteCapability(string hash, bool auto = false) => File.WriteAllText(capability, JsonSerializer.Serialize(new
    {
        protocol = "fan-paced-operation-export-v2",
        exeSha256 = hash,
        autoStartPreroll = auto,
    }));
    WriteCapability(new string('0', 64));
    Require(!FanSequenceExporter.SupportsPaced60(fixtureExe), "A stale marker cannot certify a different executable.");
    string exeHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(fixtureExe)));
    WriteCapability(exeHash);
    Require(FanSequenceExporter.SupportsPaced60(fixtureExe) && FanSequenceBridge.FindReady(pacedSession, true) == paced &&
        FanSequenceBridge.FindReady(session, true) == null, "Verified bundled exporter and collector use only their ready shot.");
    var olderSession = session with { ProcessId = 3939 };
    var older = WriteReady(olderSession, 1);
    Require(FanSequenceBridge.FindReady(olderSession, true) == older, "New exporter still accepts a legacy collector.");
    Require(!FanSequenceExporter.SupportsAutoStart(fixtureExe), "A paced exporter alone cannot certify auto-start support.");
    WriteCapability(exeHash, true);
    Require(FanSequenceExporter.SupportsAutoStart(fixtureExe), "An auto-start-capable exporter must match its marker.");
    await RejectAsync<InvalidOperationException>(() => Task.FromResult(FanSequenceBridge.FindReady(olderSession, true, true)), "立即录一段");
    await CheckAutoStart(session);
    await CheckWriting(session);
    await CheckManualStop(session);

    await Publish(paced);
    Require(File.ReadAllText(paced.ArmPath) == paced.Token + ":fan-sequence-paced60:240", "Published the paced request.");
    WriteCompleted(paced with { Paced60 = false }, "complete", 240);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(paced)), "不符");
    WriteCompleted(paced, "fan_draw_budget_exhausted", 10);
    Require(!FanSequenceBridge.ReadCompleted(paced).CanExport, "Paced mode requires a complete native recording.");
    WriteCompleted(paced, "complete", 240);
    var pacedRecording = FanSequenceBridge.ReadCompleted(paced);
    string pacedOutput = FanSequenceExporter.OutputPath(pacedRecording);
    File.Delete(capability);
    await RejectAsync<InvalidOperationException>(() => FanSequenceExporter.ExportAsync(fixtureExe, pacedRecording, default), "未验证");
    Require(!Directory.Exists(pacedOutput), "Paced reports never reach an unmarked exporter.");
    WriteCapability(exeHash);
    Require(await FanSequenceExporter.ExportAsync(fixtureExe, pacedRecording, default) == pacedOutput,
        "Paced export used the existing import script name and verified its output against native Present metadata.");
    string pacedManifest = Path.Combine(pacedOutput, "sequence.json");
    string intact = File.ReadAllText(pacedManifest);
    File.WriteAllText(pacedManifest, intact.Replace("\"qpc\":10050", "\"qpc\":10051", StringComparison.Ordinal));
    await RejectAsync<InvalidDataException>(() => FanSequenceExporter.ExportAsync(fixtureExe, pacedRecording, default), "不符");
    File.WriteAllText(pacedManifest, intact);
    File.Delete(Path.Combine(pacedOutput, "coverage", "coverage_000002.png"));
    await RejectAsync<InvalidDataException>(() => FanSequenceExporter.ExportAsync(fixtureExe, pacedRecording, default), "缺少文件");

    File.Delete(fixtureExe);
    Require(await FanSequenceExporter.ExportAsync(fixtureExe, recording, default) == output,
        "Recovered exact pre-existing publication without starting another process.");
    string importer = Path.Combine(output, FanSequenceExporter.Importer);
    File.Delete(importer);
    await RejectAsync<InvalidDataException>(() => FanSequenceExporter.ExportAsync(fixtureExe, recording, default), "缺少文件");
    Require(!File.Exists(importer), "Invalid existing exports are never silently overwritten.");
    WriteCompleted(fresh, "fan_draw_budget_exhausted", 105);
    await RejectAsync<InvalidDataException>(() => FanSequenceExporter.ExportAsync(fixtureExe, recording, default), "改变");
    Console.WriteLine("Fan sequence bridge and exporter checks passed.");
    return 0;
}
finally { workspace.Delete(recursive: true); }

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task RejectAsync<T>(Func<Task> action, string? contains = null) where T : Exception
{
    try { await action(); }
    catch (T error) when (contains == null || error.Message.Contains(contains)) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name} with message containing '{contains}'.");
}

static Task Publish(FanSequenceRequest request)
{
    FanSequenceBridge.PublishRequest(request);
    return Task.CompletedTask;
}

// A take that fills the picture is written for longer than it was recorded: over a minute for 6 GB.
static async Task CheckWriting(FanProbeSession baseSession)
{
    var session = baseSession with { ProcessId = 61616 };
    var request = WriteReady(session, 1, paced60: true, auto: true) with { ManualStop = true };
    var limit = TimeSpan.FromSeconds(1);
    await RejectAsync<TimeoutException>(() => FanSequenceBridge.AwaitReportFileAsync(request, limit, CancellationToken.None, writing: () => throw new InvalidOperationException()), "超时");
    int writing = 0;
    var wait = FanSequenceBridge.AwaitReportFileAsync(request, limit, CancellationToken.None, writing: () => Interlocked.Increment(ref writing));
    await Task.Delay(3 * FanSequenceBridge.PollDelay);
    Require(Volatile.Read(ref writing) == 0, "Nothing is being written while the effect is still recorded.");
    File.WriteAllBytes(request.Report + ".frame-0.fanop", []);
    await Task.Delay(limit + 3 * FanSequenceBridge.PollDelay);
    Require(Volatile.Read(ref writing) == 1 && !wait.IsCompleted, "The first frame file ends the recording, is told once, and the rest may take its time.");
    WriteCompleted(request, "complete", 240);
    await wait.WaitAsync(limit);
}

static async Task CheckAutoStart(FanProbeSession baseSession)
{
    var session = baseSession with { ProcessId = 41414 };
    var request = WriteReady(session, 1, paced60: true, auto: true);
    await RejectAsync<InvalidOperationException>(() => Task.FromResult(FanSequenceBridge.FindReady(session, false, true)), "立即录一段");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
    var armed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var triggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    int cancel = 0;
    var capture = FanSequenceBridge.RecordAsync(session, () => armed.SetResult(), deadline.Token,
        pacedExporterAvailable: true, autoStart: true, progress: signal =>
        {
            if (signal == SequenceSignal.WaitingForEffect) waiting.SetResult();
            else triggered.SetResult();
        }, cancelRequested: () => Volatile.Read(ref cancel) != 0);
    await armed.Task.WaitAsync(deadline.Token);
    Require(File.ReadAllText(request.ArmPath) == request.Token + ":fan-auto60:240", "A new collector receives the fan auto request.");
    void Signal(string name, string token, int present = 0)
    {
        string path = request.Report + name;
        File.WriteAllText(path + ".part", JsonSerializer.Serialize(new { requestToken = token, triggerPresent = present }));
        File.Move(path + ".part", path, true);
    }
    Signal(".waiting.json", new string('f', 32));
    Signal(".trigger.json", new string('f', 32), 22);
    await Task.Delay(3 * FanSequenceBridge.PollDelay, deadline.Token);
    Require(!waiting.Task.IsCompleted && !triggered.Task.IsCompleted, "Stale notices never tell a user to cast or claim a match.");
    Signal(".waiting.json", request.Token);
    await waiting.Task.WaitAsync(deadline.Token);
    Require(!triggered.Task.IsCompleted && !capture.IsCompleted, "Confirmed idle is distinct from capture.");
    Signal(".trigger.json", request.Token, 22);
    await triggered.Task.WaitAsync(deadline.Token);
    Volatile.Write(ref cancel, 1);
    while (File.ReadAllText(request.ArmPath) != request.Token + ":cancel") await Task.Delay(30, deadline.Token);
    Require(!capture.IsCompleted, "A cancel request waits for the matching native result.");
    WriteCompleted(request, "cancelled", 1);
    Require((await capture).Status == "cancelled", "The native cancellation is acknowledged.");

    WriteCompleted(request, "operation_trigger_timeout", 0);
    Require(!FanSequenceBridge.ReadCompleted(request).CanExport, "A wait with no match is never exported.");
    WriteCompleted(request with { AutoStart = false }, "complete", 240);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(request)), "不符");
    WriteCompleted(request, "complete", 240);
    Require(FanSequenceBridge.ReadCompleted(request).CanExport, "A matching complete auto-start report can proceed to the exporter.");

    var tower = WriteReady(session, 2, auto: true);
    var towerArmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var towerCapture = TowerSequence.RecordAsync(session, 65, _ => towerArmed.SetResult(), deadline.Token, autoStart: true);
    await towerArmed.Task.WaitAsync(deadline.Token);
    Require(File.ReadAllText(tower.ArmPath) == tower.Token + ":tower-auto60:65", "The tower uses its own command and chosen length.");
    File.WriteAllText(tower.Report, JsonSerializer.Serialize(new
    {
        schema = "tower-native-operation-sequence-v1", hostExecutable = FanProbeSession.Host, processId = session.ProcessId,
        sessionShot = tower.Shot, requestToken = tower.Token, requestedFrames = 65, observedFrames = 0, frames = Array.Empty<int>(),
        captureExtent = "full_target", samplingMode = "paced_qpc", status = "operation_trigger_timeout",
        autoStart = true, requestPresent = 10, triggerPresent = 0, asset = "vfx/omen/eff/m0119_trap_01t.avfx",
        assetSha256 = "84cac894154232a3c63c39282341160de63c130126919c25a178eb59038cbfc5",
        assetIdentification = "isolated_selected_preview_with_ordered_draw_signatures",
    }));
    Require((await towerCapture).Status == "operation_trigger_timeout", "A tower with no match has an actionable terminal result.");
    var unload = WriteReady(session, 3, paced60: true, auto: true);
    FanSequenceBridge.PublishRequest(unload);
    using var unloading = new CancellationTokenSource();
    var wait = FanSequenceBridge.AwaitReportFileAsync(unload, TimeSpan.FromSeconds(10), unloading.Token);
    unloading.Cancel();
    await Task.Delay(50, deadline.Token);
    Require(File.ReadAllText(unload.ArmPath) == unload.Token + ":fan-auto60:240", "Unload does not replace a start request before acknowledgement.");
    File.WriteAllText(unload.Report + ".waiting.json", JsonSerializer.Serialize(new { requestToken = unload.Token }));
    await RejectAsync<OperationCanceledException>(() => wait);
    Require(File.ReadAllText(unload.ArmPath) == unload.Token + ":cancel", "Unload asks the acknowledged native wait to finish.");
}

static async Task CheckTowerImporter(string directory)
{
    string index = Path.Combine(directory, "tower-import-fixture.json");
    File.WriteAllText(index, "{}");
    var tower = new TowerRecording(index, "complete", 2, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(index))));
    string output = Directory.CreateDirectory(TowerSequence.OutputPath(tower)).FullName;
    var manifest = new Dictionary<string, object>
    {
        ["schema"] = "tower-paced-operation-export-v1", ["nativeIndex"] = Path.GetFileName(index),
        ["nativeIndexSha256"] = tower.IndexSha256, ["recordedFrames"] = tower.FrameCount,
    };
    void SaveManifest() => File.WriteAllText(Path.Combine(output, "sequence.json"), JsonSerializer.Serialize(manifest));
    SaveManifest();
    foreach (var (folder, prefix, ext) in new[] { ("01-multiply", "multiply", "exr"), ("02-add", "add", "exr"), ("coverage", "coverage", "png") })
    {
        string layer = Directory.CreateDirectory(Path.Combine(output, folder)).FullName;
        for (int i = 1; i <= 2; ++i) File.WriteAllBytes(Path.Combine(layer, $"{prefix}_{i:D6}.{ext}"), [1]);
    }
    bool hasImporter = true;
    await TowerSequence.ExportAsync(null, tower, default, available => hasImporter = available);
    Require(!hasImporter, "An intact legacy tower export is available for manual import.");
    manifest["importer"] = TowerSequence.Importer;
    SaveManifest();
    await RejectAsync<InvalidDataException>(() => TowerSequence.ExportAsync(null, tower, default), "脚本");
    File.WriteAllText(Path.Combine(output, TowerSequence.Importer), "fixture");
    await TowerSequence.ExportAsync(null, tower, default, available => hasImporter = available);
    Require(hasImporter, "The declared tower script must actually exist before suggesting it.");
}

// Every recorder finds its shot through ReadReady, which must also update the lab warning (S6f).
static void CheckLabWarning(FanProbeSession baseSession)
{
    var recorders = new (string Name, Action<FanProbeSession> Find)[]
    {
        ("蓝扇", s => FanSequenceBridge.FindReady(s, manualStop: true)),
        ("分摊塔", s => TowerSequence.FindReady(s, 12, false, true)),
        ("通用特效", s => FanSequenceBridge.ReadReady(s)),
    };
    int process = 53530;
    foreach (var (name, find) in recorders)
        foreach (bool active in new[] { true, false })
        {
            var session = baseSession with { ProcessId = process++ };
            string marker = WriteReady(session, 1, paced60: true, manual: true).Report + ".ready.json";
            if (active)
                File.WriteAllText(marker, File.ReadAllText(marker).Replace("{\"hostExecutable\"", "{\"testFaultsActive\":true,\"hostExecutable\""));
            FanSequenceBridge.TestFaultsActive = !active;
            find(session);
            Require(FanSequenceBridge.TestFaultsActive == active, $"{name}录制前应{(active ? "显示" : "清除")}实验室警告。");
        }
}

static FanSequenceRequest WriteReady(FanProbeSession session, int shot, bool bindsToken = true, bool paced60 = false, bool auto = false, bool manual = false)
{
    string token = shot.ToString("x32");
    string report = Path.Combine(session.Directory, session.Stem + (shot == 1 ? "" : $"-shot-{shot}") + ".json");
    File.WriteAllText(report + ".ready.json", JsonSerializer.Serialize(new
    {
        hostExecutable = FanProbeSession.Host,
        processId = session.ProcessId,
        sessionShot = shot,
        configurationSource = "sidecar",
        fanCastSupported = true,
        fanSequenceSupported = true,
        fanSequenceMaxFrames = 360,
        fanSequenceRequestTokenBound = bindsToken,
        fanSequencePaced60Supported = paced60,
        fanAutoStartSupported = auto,
        towerAutoStartSupported = auto,
        fanManualStopSupported = manual,
        towerManualStopSupported = manual,
        towerGroundPaced60Supported = true,
        towerGroundPaced60MaxFrames = 900,
        autoStartTimeoutMs = auto ? FanSequenceBridge.TriggerTimeoutMs : 0,
        token,
    }));
    return new(session, shot, token, report, paced60, auto, ManualStop: manual);
}

static void WriteCompleted(FanSequenceRequest request, string status, int observed, string? stopReason = null)
{
    string staging = request.Report + ".fixture.part";
    File.WriteAllText(staging, JsonSerializer.Serialize(new
    {
        schema = request.Paced60 ? "fan-native-operation-sequence-v2" : "fan-native-sequence-v1",
        captureExtent = request.Paced60 ? "full_target" : null,
        samplingMode = request.Paced60 ? "paced_qpc" : null,
        fullTargetWidth = 2560,
        fullTargetHeight = 1440,
        hostExecutable = FanProbeSession.Host,
        processId = request.Session.ProcessId,
        sessionShot = request.Shot,
        requestToken = request.Token,
        autoStart = request.AutoStart,
        requestPresent = 10,
        triggerPresent = status == "operation_trigger_timeout" ? 0 : 22,
        requestedFrames = request.RequestedFrames,
        manualStopMode = request.ManualStop,
        requestedFrameCount = request.RequestedFrames,
        frameCount = observed,
        missingRequestedFrames = 0,
        stopReason,
        faultPresent = 0,
        status,
        observedFrames = observed,
        frames = Enumerable.Range(0, observed).Select(i => new
        {
            index = i,
            present = i * 2 + 100,
            qpc = i * 50 + 10000,
            scheduleSlot = i,
            selectionQpc = i * 50 + 9975,
        }),
    }));
    File.Move(staging, request.Report, overwrite: true);
}

static async Task CheckManualStop(FanProbeSession baseSession)
{
    CheckLabWarning(baseSession);
    var session = baseSession with { ProcessId = 51515 };
    _ = WriteReady(session, 1, paced60: true);
    await RejectAsync<InvalidOperationException>(() => Task.FromResult(FanSequenceBridge.FindReady(session, manualStop: true)), "手动录制");
    await RejectAsync<InvalidOperationException>(() => Task.FromResult(TowerSequence.FindReady(session, 12, false, true)), "手动录制");
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var capturing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var request = WriteReady(session, 2, paced60: true, manual: true) with { RequestedFrames = 12 };
    var take = FanSequenceBridge.RecordAsync(session, () => started.SetResult(), deadline.Token,
        progress: _ => capturing.SetResult(), manualStop: true, stopRequested: () => true, count: 12);
    await started.Task.WaitAsync(deadline.Token);
    void Signal(FanSequenceRequest current, string token)
    {
        string path = current.Report + ".recording.json";
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { requestToken = token, manualStopMode = true, armPresent = 8 }));
        File.Move(path + ".tmp", path, true);
    }
    Signal(request, new string('f', 32));
    await Task.Delay(FanSequenceBridge.PollDelay * 3, deadline.Token);
    Require(!capturing.Task.IsCompleted && File.ReadAllText(request.ArmPath) == request.Token + ":fan-manual60:12",
        "An early Stop waits for a token-bound recording marker before replacing the start request.");
    Signal(request, request.Token);
    await capturing.Task.WaitAsync(deadline.Token);
    while (File.ReadAllText(request.ArmPath) != request.Token + ":stop-save") await Task.Delay(30, deadline.Token);
    WriteCompleted(request, "complete", 3, "user");
    var saved = await take.WaitAsync(deadline.Token);
    Require(saved is { CanExport: true, FrameCount: 3, StopReason: "user" } && saved.Request.RequestedFrames == 12,
        "A user-stopped fan preserves the actual frames and original cap.");
    Require(VfxRecorder.SavedRecording.Open(request.Report).Fan is { FrameCount: 3, Request.ManualStop: true },
        "A saved user-stopped recording reopens offline.");
    WriteCompleted(request, "complete", 3, "limit");
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(request)), "帧数");
    WriteCompleted(request, "complete", 12, "limit");
    Require(FanSequenceBridge.ReadCompleted(request) is { StopReason: "limit", FrameCount: 12 }, "The cap is a distinct stop reason.");
    WriteCompleted(request, "complete", 3, "cancel");
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(request)), "帧数");
    WriteCompleted(request with { ManualStop = false }, "complete", 12);
    await RejectAsync<InvalidDataException>(() => Task.FromResult(FanSequenceBridge.ReadCompleted(request)), "不符");
    var tower = WriteReady(session, 3, manual: true) with { RequestedFrames = 12 };
    var towerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var towerTake = TowerSequence.RecordAsync(session, 12, _ => towerStarted.SetResult(), deadline.Token,
        manualStop: true, stopRequested: () => true);
    await towerStarted.Task.WaitAsync(deadline.Token);
    Require(File.ReadAllText(tower.ArmPath) == tower.Token + ":tower-manual60:12", "Tower publishes its own manual request.");
    Signal(tower, tower.Token);
    while (File.ReadAllText(tower.ArmPath) != tower.Token + ":stop-save") await Task.Delay(30, deadline.Token);
    var files = Enumerable.Range(0, 2).Select(i => new { index = i, file = $"{Path.GetFileName(tower.Report)}.frame-{i}.fanop", bytes = 1 }).ToArray();
    foreach (var item in files) File.WriteAllBytes(Path.Combine(session.Directory, item.file), [0]);
    File.WriteAllText(tower.Report + ".tmp", JsonSerializer.Serialize(new
    {
        schema = "tower-native-operation-sequence-v1", hostExecutable = FanProbeSession.Host, processId = session.ProcessId,
        sessionShot = tower.Shot, requestToken = tower.Token, requestedFrames = 12, requestedFrameCount = 12, observedFrames = 2,
        frameCount = 2, missingRequestedFrames = 0, frames = files, faultPresent = 0, stopReason = "user", manualStopMode = true,
        captureExtent = "full_target", samplingMode = "paced_qpc", status = "complete", asset = "vfx/omen/eff/m0119_trap_01t.avfx",
        assetSha256 = "84cac894154232a3c63c39282341160de63c130126919c25a178eb59038cbfc5",
        assetIdentification = "isolated_selected_preview_with_ordered_draw_signatures",
    }));
    File.Move(tower.Report + ".tmp", tower.Report);
    Require(await towerTake is { CanExport: true, FrameCount: 2, ManualStop: true, StopReason: "user" } &&
        VfxRecorder.SavedRecording.Open(tower.Report).Tower is { FrameCount: 2 }, "A short tower reopens with actual media files.");
    var cancel = WriteReady(session, 4, paced60: true, manual: true);
    var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = FanSequenceBridge.RecordAsync(session, () => cancelStarted.SetResult(), deadline.Token,
        manualStop: true, cancelRequested: () => true);
    await cancelStarted.Task.WaitAsync(deadline.Token);
    Signal(cancel, cancel.Token);
    while (File.ReadAllText(cancel.ArmPath) != cancel.Token + ":cancel") await Task.Delay(30, deadline.Token);
    WriteCompleted(cancel, "cancelled", 0);
    Require(!(await cancelled).CanExport, "Cancel never claims a saved take.");
}

static async Task<int> RunExporterFixture(string[] fixtureArgs)
{
    bool paced = fixtureArgs is ["--index", _, "--out", _, "--paced-operations"];
    Require(paced || fixtureArgs is ["--index", _, "--out", _], "Expected fixed named arguments and optional paced switch.");
    string index = fixtureArgs[1], output = fixtureArgs[3];
    string mode = Environment.GetEnvironmentVariable("FAN_SEQUENCE_CHECK_EXPORTER") ?? "";
    if (mode == "error")
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Console.Error.WriteLine(new string('x', 100_000));
        Console.Error.WriteLine("模拟导出错误");
        return 1;
    }
    if (mode == "hang")
    {
        string marker = output + ".fixture.pid";
        File.WriteAllText(marker + ".tmp", Environment.ProcessId.ToString());
        File.Move(marker + ".tmp", marker);
        await Task.Delay(TimeSpan.FromMinutes(1));
        return 1;
    }
    Require(mode == "ok", "Unknown fixture mode.");
    Directory.CreateDirectory(output);
    var bytes = File.ReadAllBytes(index);
    using var json = JsonDocument.Parse(bytes);
    var sourceFrames = paced ? json.RootElement.GetProperty("frames").EnumerateArray().Take(3).Select(f => new
    {
        index = f.GetProperty("index").GetInt32(),
        present = f.GetProperty("present").GetInt32(),
        qpc = f.GetProperty("qpc").GetInt64(),
        scheduleSlot = f.GetProperty("scheduleSlot").GetInt32(),
        selectionQpc = f.GetProperty("selectionQpc").GetInt64(),
        sha256 = new string('a', 64),
    }).ToArray() : null;
    File.WriteAllText(Path.Combine(output, "sequence.json"), JsonSerializer.Serialize(new
    {
        schema = paced ? "fan-paced-operation-export-v2" : "fan-ae-sequence-v1",
        format = paced ? "full-native-fan-ae-v2" : null,
        wholeCycle = paced,
        importer = FanSequenceExporter.Importer,
        samplingMode = paced ? "paced_qpc" : null,
        requestToken = json.RootElement.GetProperty("requestToken").GetString(),
        hostExecutable = FanProbeSession.Host,
        processId = json.RootElement.GetProperty("processId").GetInt32(),
        sessionShot = json.RootElement.GetProperty("sessionShot").GetInt32(),
        nativeIndexFile = Path.GetFileName(index),
        nativeIndexSha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
        width = 2560,
        height = 1440,
        sourceFrames,
    }));
    File.WriteAllText(Path.Combine(output, FanSequenceExporter.Importer), "Fixture importer");
    if (paced)
    {
        foreach (var (directory, prefix, extension) in new[]
                 { ("01-multiply", "multiply", "exr"), ("02-add", "add", "exr"), ("coverage", "coverage", "png") })
        {
            string folder = Directory.CreateDirectory(Path.Combine(output, directory)).FullName;
            for (int i = 1; i <= 3; i++)
                File.WriteAllText(Path.Combine(folder, $"{prefix}_{i:000000}.{extension}"), "Fixture frame");
        }
    }
    else File.WriteAllText(Path.Combine(output, "clean-plate.png"), "Fixture plate");
    return 0;
}
