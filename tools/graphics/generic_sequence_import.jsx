// 0.7 generic effect importer for After Effects. The exporter fills in the configuration.
// Layers are composited in display values: background * Multiply + Add.
(function () {
    var cfg = /*__CAPTURE_CONFIG__*/ null;
    if (!cfg) { alert("请运行导出目录中的「导入通用特效序列.jsx」。"); return; }
    var root = File($.fileName).parent;
    var project = app.project || app.newProject();
    var isNew = project.numItems === 0 && !project.file;
    var LABELS = { exr: "EXR 序列（完整精度）", prores: "ProRes 4444 双视频", h264: "H.264 双视频" };
    var PREFERENCE = ["exr", "prores", "h264"];
    var notes = [], created = [], group = null;
    var TAKE = cfg.name ? cfg.name + " · " : "";   // S9: several imported takes stay apart in the project

    function available() {
        var list = [];
        for (var i = 0; i < PREFERENCE.length; i++) {
            var f = PREFERENCE[i];
            if ((f === "exr" && cfg.exr) || (f !== "exr" && cfg.video && cfg.video[f])) list.push(f);
        }
        return list;
    }

    function choose(list) {
        if (list.length === 1) return list[0];
        var w = new Window("dialog", "选择导入的素材");
        w.orientation = "column"; w.alignChildren = "left";
        w.add("statictext", undefined, "导出目录里有多种格式，请选择放入合成的一种：");
        var radios = [];
        for (var i = 0; i < list.length; i++) radios.push(w.add("radiobutton", undefined, LABELS[list[i]]));
        radios[0].value = true;
        var buttons = w.add("group");
        buttons.add("button", undefined, "确定", { name: "ok" });
        buttons.add("button", undefined, "取消", { name: "cancel" });
        if (w.show() !== 1) return null;
        for (var j = 0; j < list.length; j++) if (radios[j].value) return list[j];
        return list[0];
    }

    // Working space None, no linearizing, no 1.0-gamma blending: the 0.7 research
    // found that only this combination matches the game (AE's linear workflow is ~20/255 too bright).
    function colorReady() {
        try {
            return (project.workingSpace === "None" || project.workingSpace === "") &&
                !project.linearizeWorkingSpace && !project.linearBlending;
        } catch (e) { return false; }
    }
    // Only change what differs: assigning "None" again makes AE 2025 warn that the
    // profile "None" is missing (83 :: 0), although the setting is applied.
    function applyColor() {
        if (project.bitsPerChannel !== 32) project.bitsPerChannel = 32;
        var space = "";
        try { space = project.workingSpace; } catch (e0) {}
        if (space !== "None" && space !== "") {
            app.beginSuppressDialogs();
            try {
                try { project.workingSpace = "None"; } catch (e1) { project.workingSpace = ""; }
            } finally { app.endSuppressDialogs(false); }
        }
        if (project.linearizeWorkingSpace) project.linearizeWorkingSpace = false;
        try { if (project.linearBlending) project.linearBlending = false; }
        catch (e2) { notes.push("无法关闭「使用 1.0 灰度系数混合颜色」，请在项目设置中手动关闭。"); }
    }

    function deselectAll() {
        for (var i = 1; i <= project.numItems; i++) project.item(i).selected = false;
    }
    function menu(names) {
        for (var i = 0; i < names.length; i++) {
            var id = app.findMenuCommandId(names[i]);
            if (id) return id;
        }
        return 0;
    }

    // "Interpret As Linear Light" is not scriptable. Copy it from a template item
    // that is already set to Off, using Remember / Apply Interpretation (verified in AE 2025).
    // Average of the centre of an item at t = 0, read through an expression.
    function reading(item) {
        var tag = "__vfxrec_probe_" + new Date().getTime();
        var view = project.items.addComp(tag, item.width, item.height, 1, 1, 30);
        var holder = project.items.addComp(tag + "_h", 10, 10, 1, 1, 30);
        try {
            view.layers.add(item);
            var slider = holder.layers.addNull().property("ADBE Effect Parade").addProperty("ADBE Slider Control").property(1);
            slider.expression = 'var v = comp("' + tag + '").layer(1).sampleImage([' + item.width / 2 + ',' + item.height / 2 +
                '], [2, 2], true, 0); v[0] * 1000000;';
            return slider.valueAtTime(0, false) / 1000000;
        } finally {
            holder.remove();
            view.remove();
        }
    }
    function isOff(value) { return Math.abs(value - 0.2) < 0.01; }  // template image is flat 0.2; On reads about 0.51

    // "Interpret As Linear Light" is not scriptable. Copy it from a template item
    // that is already set to Off, using Remember / Apply Interpretation, and verify
    // the result on a probe copy of the template image (0.7.0-dev test: the menu
    // commands can silently do nothing when AE starts from its Home screen).
    function linearLightOff(items, fps) {
        if (!cfg.exrTemplate) return false;
        var file = File(root.fsName + "/" + cfg.exrTemplate);
        var image = File(root.fsName + "/" + cfg.exrTemplate.replace(/\.aep$/, ".exr"));
        if (!file.exists || !image.exists) return false;
        var remember = menu(["记住解释", "记住解释素材", "Remember Interpretation"]);
        var apply = menu(["应用解释", "应用解释素材", "Apply Interpretation"]);
        if (!remember || !apply) return false;
        var folder = null, probe = null, ok = false;
        try {
            app.beginSuppressDialogs();
            try { folder = project.importFile(new ImportOptions(file)); }
            finally { app.endSuppressDialogs(false); }
            var template = null;
            for (var i = 1; i <= folder.numItems; i++) {
                var item = folder.item(i);
                if (item instanceof FootageItem && item.name.indexOf("EXR线性光关") === 0) template = item;
            }
            probe = project.importFile(new ImportOptions(image));
            if (template && isOff(reading(template))) {
                if (isOff(reading(probe))) {
                    ok = true;  // this AE already imports EXR with linear light off
                } else {
                    for (var attempt = 0; attempt < 2 && !ok; attempt++) {
                        if (attempt > 0) { try { template.openInViewer(); } catch (ignoredViewer) {} }
                        deselectAll();
                        template.selected = true;
                        app.executeCommand(remember);
                        deselectAll();
                        for (var k = 0; k < items.length; k++) items[k].selected = true;
                        probe.selected = true;
                        app.executeCommand(apply);
                        deselectAll();
                        ok = isOff(reading(probe));
                    }
                }
            }
        } catch (e) {
            ok = false;
        } finally {
            for (var m = 0; m < items.length; m++) { try { items[m].mainSource.conformFrameRate = fps; } catch (ignoredFps) {} }
            if (probe) { try { probe.remove(); } catch (ignoredProbe) {} }
            if (folder) { try { folder.remove(); } catch (ignored) {} }
        }
        return ok;
    }

    function importFile(rel, sequence) {
        var file = File(root.fsName + "/" + rel);
        if (!file.exists) throw Error("找不到素材 " + rel);
        var options = new ImportOptions(file);
        options.sequence = sequence;
        var item = project.importFile(options);
        created.push(item);
        item.parentFolder = group;
        if (item.width !== cfg.width || item.height !== cfg.height || item.footageMissing) throw Error("素材尺寸或路径异常 " + file.name);
        return item;
    }
    function comp(name, duration, fps) {
        var c = project.items.addComp(name, cfg.width, cfg.height, 1, duration, fps);
        created.push(c);
        c.parentFolder = group;
        return c;
    }
    function background(c) {
        var solid = c.layers.addSolid([0.18, 0.18, 0.18], "预览灰底（可替换）", cfg.width, cfg.height, 1, c.duration);
        created.push(solid.source);
        solid.source.parentFolder = group;
        return solid;
    }

    var formats = available();
    if (!formats.length) { alert("导出目录中没有可导入的素材。"); return; }
    var chosen = choose(formats);
    if (!chosen) return;

    app.beginUndoGroup("导入通用特效");
    try {
        if (isNew) {
            applyColor();
        } else if (!colorReady()) {
            if (confirm("当前工程的色彩设置与特效素材不一致：\n工作色彩空间应为「无」，不线性化，不使用 1.0 灰度系数混合。\n\n" +
                "是否切换？切换会影响本工程中其他图层的混合方式。\n选「否」则保持现状，特效会偏淡偏亮。")) {
                applyColor();
            } else {
                notes.push("未切换工程色彩设置，特效会偏淡偏亮。");
            }
        }
        group = project.items.addFolder((TAKE || "通用特效 · ") + LABELS[chosen]);
        var screenFps = cfg.previewFps || 60;
        var previewDuration = cfg.previewFrames / screenFps;
        var realtime;
        if (chosen !== "exr") {
            var paths = cfg.video[chosen];
            var mult = importFile(paths.multiply, false), add = importFile(paths.add, false);
            mult.mainSource.conformFrameRate = screenFps;
            add.mainSource.conformFrameRate = screenFps;
            if (Math.abs(mult.duration * screenFps - cfg.previewFrames) > 0.5 || Math.abs(add.duration * screenFps - cfg.previewFrames) > 0.5)
                throw Error("视频帧数与记录不符。");
            realtime = comp(TAKE + "01 实速预览", previewDuration, screenFps);
            background(realtime);
            var m = realtime.layers.add(mult); m.name = "multiply（相乘）"; m.blendingMode = BlendingMode.MULTIPLY;
            var a = realtime.layers.add(add); a.name = "add（相加）"; a.blendingMode = BlendingMode.ADD;
        } else {
            var seqFps = cfg.sourceFps || screenFps, count = cfg.times.length;
            var mx = importFile(cfg.exr.multiply, count > 1), ax = importFile(cfg.exr.add, count > 1);
            if (count > 1) {
                mx.mainSource.conformFrameRate = seqFps;
                ax.mainSource.conformFrameRate = seqFps;
            }
            if (!linearLightOff([mx, ax], seqFps)) {
                notes.push("未能自动把 EXR 设为「线性光：关」。请在项目面板中对 multiply 和 add 两个序列：右键 › 解释素材 › 主要 › 颜色 › 线性光设为「关」，否则特效会发灰发淡。");
            }
            if (count > 1 && (Math.round(mx.duration * seqFps) !== count || Math.round(ax.duration * seqFps) !== count))
                throw Error("序列帧数不符。");
            var edit = comp(TAKE + "02 逐帧核对与换底", count / seqFps, seqFps);
            background(edit);
            var em = edit.layers.add(mx); em.name = "multiply（相乘）"; em.blendingMode = BlendingMode.MULTIPLY;
            var ea = edit.layers.add(ax); ea.name = "add（相加）"; ea.blendingMode = BlendingMode.ADD;
            realtime = comp(TAKE + "01 实速预览", previewDuration, screenFps);
            var layer = realtime.layers.add(edit);
            layer.name = "双击逐帧查看或换底";
            layer.timeRemapEnabled = true;
            layer.outPoint = realtime.duration;
            var remap = layer.property("ADBE Time Remapping");
            while (remap.numKeys > 1) remap.removeKey(remap.numKeys);
            var times = [], values = [];
            if (cfg.timelineSourceIndices) {
                var map = cfg.timelineSourceIndices, previous = -1;
                if (map.length !== cfg.previewFrames || map[0] !== 0) throw Error("预览帧映射无效。");
                for (var tick = 0; tick < map.length; tick++) {
                    var source = map[tick];
                    if (source < previous || source >= count || source !== Math.floor(source)) throw Error("预览帧映射无效。");
                    if (source !== previous) {
                        times.push(tick / screenFps);
                        values.push((source + 0.5) / seqFps);
                        previous = source;
                    }
                }
            } else {
                times = cfg.times;
                for (var i = 0; i < count; i++) values.push((i + 0.5) / seqFps);
            }
            remap.setValuesAtTimes(times, values);
            for (var j = 1; j <= remap.numKeys; j++)
                remap.setInterpolationTypeAtKey(j, KeyframeInterpolationType.HOLD, KeyframeInterpolationType.HOLD);
        }
        realtime.openInViewer();
    } catch (error) {
        for (var index = created.length - 1; index >= 0; index--) {
            try { created[index].remove(); } catch (ignored) {}
        }
        if (group) { try { group.remove(); } catch (ignoredGroup) {} }
        alert("导入未完成。\n" + error.toString());
        return;
    } finally {
        app.endUndoGroup();
    }
    alert("已导入「" + LABELS[chosen] + "」，打开了合成「" + TAKE + "01 实速预览」。把灰底换成你的画面即可。" +
        (notes.length ? "\n\n注意：\n" + notes.join("\n") : ""));
})();
