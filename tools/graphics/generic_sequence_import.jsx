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
    // R3b: the game brightens the picture after the point these layers are taken from, by an amount that
    // differs from place to place. Off unless chosen; faint effects are better without it.
    var GAINS = [
        { label: "关（素材原样）", gain: 1 },
        { label: "×1.25（底图是明亮的地图）", gain: 1.25 },
        { label: "×1.4（一般情况）", gain: 1.4 },
        { label: "×1.6（底图是中灰棚）", gain: 1.6 }
    ];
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
        var w = new Window("dialog", "导入通用特效");
        w.orientation = "column"; w.alignChildren = "left";
        var radios = [];
        if (list.length > 1) {
            var kinds = w.add("panel", undefined, "导出目录里有多种格式，选择放入合成的一种");
            kinds.alignChildren = "left";
            for (var i = 0; i < list.length; i++) radios.push(kinds.add("radiobutton", undefined, LABELS[list[i]]));
            radios[0].value = true;
        }
        var panel = w.add("panel", undefined, "相加层提亮（特效看起来偏暗时使用）");
        panel.alignChildren = "left";
        var gains = [];
        for (var g = 0; g < GAINS.length; g++) gains.push(panel.add("radiobutton", undefined, GAINS[g].label));
        gains[0].value = true;
        var buttons = w.add("group");
        buttons.add("button", undefined, "确定", { name: "ok" });
        buttons.add("button", undefined, "取消", { name: "cancel" });
        if (w.show() !== 1) return null;
        var result = { format: list[0], gain: 1 };
        for (var j = 0; j < radios.length; j++) if (radios[j].value) result.format = list[j];
        for (var h = 0; h < gains.length; h++) if (gains[h].value) result.gain = GAINS[h].gain;
        return result;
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

    // Levels with a lower input white multiplies the layer. Found by its internal name, which is the same
    // in every language, and read back: a wrong property must not pass for a brightened layer.
    function brighten(layer, gain) {
        if (gain === 1) return "";
        var levels = null;
        try {
            levels = layer.property("ADBE Effect Parade").addProperty("ADBE Easy Levels2");
            var white = levels.property("ADBE Easy Levels2-0004");
            var target = white.value / gain;
            white.setValue(target);
            if (!(Math.abs(white.value - target) < 0.001 * Math.max(1, target))) throw Error("数值没有写入");
            return "\n相加层已提亮 ×" + gain + "。换成你的画面后，可在 add 层的「色阶」里改「输入白色」，或删掉这个效果恢复原样。";
        } catch (e) {
            if (levels) { try { levels.remove(); } catch (ignored) {} }
            notes.push("没能自动提亮相加层。请给 add 层手动加「色阶」，把「输入白色」设为 " + (1 / gain).toFixed(3) +
                "（按 0–255 显示时为 " + Math.round(255 / gain) + "）。");
            return "";
        }
    }

    // A loop: the run-in once, then frames start .. end - 1 for as long as the layer is. One expression for
    // both layers, read back at the join: a wrong one must not pass for a loop.
    function shorter(seconds) { return Math.round(seconds * 100) / 100; }
    function repeat(layers, target, fps) {
        var from = cfg.loop.start, to = cfg.loop.end;
        try {
            for (var i = 0; i < layers.length; i++) {
                layers[i].timeRemapEnabled = true;
                var remap = layers[i].property("ADBE Time Remapping");
                remap.expression = "var f = Math.max(0, Math.floor((time - startTime) * " + fps + " + 0.01)); " +
                    "((f < " + to + " ? f : " + from + " + (f - " + to + ") % " + (to - from) + ") + 0.5) / " + fps + ";";
                layers[i].outPoint = target.duration;
                var ticks = [0, to - 1, to, to + (to - from)], wanted = [0, to - 1, from, from];
                for (var k = 0; k < ticks.length; k++)
                    if (Math.abs(remap.valueAtTime(ticks[k] / fps, false) - (wanted[k] + 0.5) / fps) > 0.1 / fps) throw Error("读回的时间不对");
            }
            target.workAreaStart = 0;
            target.workAreaDuration = Math.min(target.duration, (from + 3 * (to - from)) / fps);
            return "\n先放一遍起势（" + shorter(from / fps) + " 秒），之后每 " + shorter((to - from) / fps) + " 秒循环一次。\n" +
                "multiply 和 add 两层往右拖多长都行。合成现在是 " + target.duration + " 秒，要更长时先在「合成设置」里改长。";
        } catch (e) {
            for (var j = 0; j < layers.length; j++) { try { layers[j].timeRemapEnabled = false; } catch (ignored) {} }
            notes.push("没能设置循环，图层只会放一遍。" + e.message);
            return "";
        }
    }

    // R8: the recorder may have put the effect's sounds next to the layers. A sound that cannot be
    // imported is told and leaves the picture as it is.
    // A loop has a folder of its own inside the take's, and sounds of its own only when one goes on with it.
    var sounds = root.fsName + "/04-audio/", lasting = !!cfg.loop && File(sounds + "音效.json").exists;
    if (cfg.loop && !lasting) sounds = root.parent.fsName + "/04-audio/";
    function soundList() {
        var list = File(sounds + "音效.json");
        if (!list.exists) return [];
        var text = "";
        list.encoding = "UTF-8";
        if (!list.open("r")) throw Error("读不到音效清单。");
        try { text = list.read(); } finally { list.close(); }
        // This script has no JSON: only plain data gets as far as eval.
        var bare = text.replace(/"(?:[^"\\]|\\.)*"/g, "").replace(/true|false|null/g, "");
        if (/[^\s\d.,:{}\[\]eE+\-]/.test(bare)) throw Error("音效清单的内容不对。");
        var data = eval("(" + text + ")");
        if (data.schema !== "effect-audio/1") throw Error("音效清单的版本不认识。");
        return data.sounds;
    }
    function addSounds(target) {
        var list, added = 0, off = 0, on = 0, cut = false, early = 0;
        try { list = soundList(); } catch (e) { notes.push("音效没有导入。" + e.message); return ""; }
        for (var i = 0; i < list.length; i++) {
            var item = null;
            try {
                var file = File(sounds + list[i].file);
                if (!file.exists) throw Error("找不到文件");
                item = project.importFile(new ImportOptions(file));
                if (!item.hasAudio) throw Error("里面没有声音");
                item.parentFolder = group;
                var layer = target.layers.add(item);
                created.push(item);
                layer.name = "音效 " + (i + 1) + (list[i].later ? "（消失或变化时，已关）" : list[i].muted ? "（备选，已关）" : "");
                layer.startTime = list[i].start;
                if (list[i].muted) { layer.audioEnabled = false; off++; }
                else if (list[i].start + list[i].seconds > target.duration + 0.1) cut = true;
                if (!list[i].muted) early = Math.min(early, list[i].start);
                layer.moveToEnd();
                if (lasting && list[i].loops) on++;
                added++;
            } catch (e1) {
                if (item) { try { item.remove(); } catch (ignoredItem) {} }
                notes.push("音效 " + (i + 1) + " 没有导入：" + e1.message);
            }
        }
        if (early < -0.05) notes.push("有音效比画面早 " + (-early).toFixed(1) + " 秒开始，开头在合成里被截掉了。需要完整的声音时，请把全部图层一起往后移。");
        if (cut) notes.push("有音效比画面长，超出的部分在合成末尾被截掉了。需要完整的声音时，请把合成拉长。");
        return added ? "\n已放入 " + added + " 个音效" + (!cfg.loop ? "" : on === 0 ? "，只在开头放一遍" : on === added ? "，跟着循环一直响" : "，" + on + " 个跟着循环一直响，其余只在开头放一遍") + (off ? "，其中 " + off + " 个是备选，默认关闭，可点图层前的喇叭打开试听" : "") + "。" : "";
    }

    var formats = available();
    if (!formats.length) { alert("导出目录中没有可导入的素材。"); return; }
    var choice = choose(formats);
    if (!choice) return;
    var chosen = choice.format, brightened = "", sounded = "", looped = "";
    var MAIN = cfg.loop ? "01 循环" : "01 实速预览";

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
            realtime = comp(TAKE + MAIN, cfg.loop ? cfg.loop.seconds : previewDuration, screenFps);
            background(realtime);
            var m = realtime.layers.add(mult); m.name = "multiply（相乘）"; m.blendingMode = BlendingMode.MULTIPLY;
            var a = realtime.layers.add(add); a.name = "add（相加）"; a.blendingMode = BlendingMode.ADD;
            brightened = brighten(a, choice.gain);
            if (cfg.loop) looped = repeat([m, a], realtime, screenFps);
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
            brightened = brighten(ea, choice.gain);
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
        sounded = addSounds(realtime);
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
    alert("已导入「" + LABELS[chosen] + "」，打开了合成「" + TAKE + MAIN + "」。把灰底换成你的画面即可。" + looped + brightened + sounded +
        (notes.length ? "\n\n注意：\n" + notes.join("\n") : ""));
})();
