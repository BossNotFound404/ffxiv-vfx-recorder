(function () {
    var cfg = /*__CAPTURE_CONFIG__*/ null;
    if (!cfg) { alert("请运行导出文件夹中的「导入蓝扇序列.jsx」。"); return; }
    var root = File($.fileName).parent;
    var project = app.project || app.newProject();
    var seqFps = cfg.sourceFps || 30, screenFps = cfg.previewFps || 60;
    var count = cfg.times.length;
    var group, importedItems = [];
    app.beginUndoGroup("导入实机蓝扇序列");
    try {
        if (project.numItems === 0 && !project.file) {
            project.bitsPerChannel = 32;
            project.workingSpace = "sRGB IEC61966-2.1";
            project.linearizeWorkingSpace = true;
        }
        if (project.bitsPerChannel !== 32 || !project.linearizeWorkingSpace || project.workingSpace !== "sRGB IEC61966-2.1") {
            throw Error("请在 32 bpc、已线性化的 sRGB IEC61966-2.1 工程内运行，或新建一个空工程再运行。");
        }
        group = project.items.addFolder("蓝扇 · 游戏连续帧");
        function footage(key) {
            var file = File(root.fsName + "/" + cfg.paths[key]);
            if (!file.exists) throw Error("找不到素材 " + cfg.paths[key]);
            var opts = new ImportOptions(file);
            opts.sequence = (key !== "plate" && count > 1);
            var item = project.importFile(opts);
            importedItems.push(item);
            item.parentFolder = group;
            if (item.width !== cfg.width || item.height !== cfg.height || item.footageMissing) {
                throw Error("素材尺寸或路径异常 " + file.name);
            }
            if (opts.sequence) {
                item.mainSource.conformFrameRate = seqFps;
                if (Math.round(item.duration * seqFps) !== count) throw Error("序列帧数不符 " + file.name);
            }
            return item;
        }
        var plate = cfg.paths.plate ? footage("plate") : null;
        var black = cfg.paths.black ? footage("black") : null;
        var mult = footage("multiply"), add = footage("add");
        var game = cfg.paths.game ? footage("game") : null;
        function comp(name, duration, fps) {
            var c = project.items.addComp(name, cfg.width, cfg.height, 1, duration, fps);
            importedItems.push(c);
            c.parentFolder = group;
            return c;
        }
        // Each source frame has its own index in the editable comp, including blank presents.
        var edit = comp("02 逐帧核对与换底", count / seqFps, seqFps);
        if (plate) {
            edit.layers.add(plate).name = "底图（可替换）";
        } else {
            var background = edit.layers.addSolid([0.18, 0.18, 0.18], "预览灰底（可替换）", cfg.width, cfg.height, 1);
            importedItems.push(background.source);
            background.source.parentFolder = group;
        }
        if (black) edit.layers.add(black).name = "暗底 · 游戏逐帧遮挡";
        var m = edit.layers.add(mult); m.name = "颜色响应"; m.blendingMode = BlendingMode.MULTIPLY;
        var a = edit.layers.add(add); a.name = "扇面颜色与电纹"; a.blendingMode = BlendingMode.ADD;
        if (game) {
            var ref = edit.layers.add(game);
            ref.name = "游戏同帧原画（开关眼睛对照）";
            ref.enabled = false;
        }
        var realtime = comp("01 实速预览", (cfg.previewFrames || Math.ceil(cfg.duration * screenFps)) / screenFps, screenFps);
        var layer = realtime.layers.add(edit);
        layer.name = game ? "双击查看分层与游戏原画" : "双击逐帧查看或换底";
        layer.timeRemapEnabled = true;
        layer.outPoint = realtime.duration;
        var remap = layer.property("ADBE Time Remapping");
        // Keep the first key until replacement so AE retains the remap property.
        while (remap.numKeys > 1) remap.removeKey(remap.numKeys);
        var times = cfg.times, values = [];
        if (cfg.timelineSourceIndices) {
            var frameMap = cfg.timelineSourceIndices, previous = -1;
            if (frameMap.length !== cfg.previewFrames || frameMap[0] !== 0) throw Error("预览帧映射无效。");
            times = [];
            for (var tick = 0; tick < frameMap.length; tick++) {
                var sourceIndex = frameMap[tick];
                if (sourceIndex < previous || sourceIndex >= count || sourceIndex !== Math.floor(sourceIndex)) {
                    throw Error("预览帧映射无效。");
                }
                if (sourceIndex !== previous) {
                    times.push(tick / screenFps);
                    values.push((sourceIndex + 0.5) / seqFps);
                    previous = sourceIndex;
                }
            }
        } else {
            for (var i = 0; i < count; i++) values.push((i + 0.5) / seqFps);
        }
        remap.setValuesAtTimes(times, values);
        for (var j = 1; j <= remap.numKeys; j++) {
            remap.setInterpolationTypeAtKey(j, KeyframeInterpolationType.HOLD, KeyframeInterpolationType.HOLD);
        }
        realtime.openInViewer();
    } catch (error) {
        for (var index = importedItems.length - 1; index >= 0; index--) {
            try { importedItems[index].remove(); } catch (ignored) {}
        }
        if (group) { try { group.remove(); } catch (ignoredGroup) {} }
        alert("蓝扇导入未完成。" + "\n" + error.toString());
    } finally {
        app.endUndoGroup();
    }
})();
