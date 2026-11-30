(function () {
    var cfg = /*__CAPTURE_CONFIG__*/ null;
    if (!cfg) { alert("请运行录制目录中的「导入分摊塔序列.jsx」。"); return; }
    var root = File($.fileName).parent;
    var roles = ["multiply", "add", "coverage"];
    var files = {}, times = [], values = [];
    var project, group, comp, oldColor;
    var created = [], began = false;
    var colorSpace = "sRGB IEC61966-2.1";

    function checkMedia(role) {
        var first = File(root.fsName + "/" + cfg.paths[role]);
        var suffix = first.name.substring(first.name.lastIndexOf("."));
        if (!first.exists) throw Error("缺少序列首帧 " + first.fsName);
        var found = first.parent.getFiles(role + "_*" + suffix), names = {};
        for (var j = 0; j < found.length; j++) names[found[j].name] = true;
        for (var n = 1; n <= cfg.count; n++) {
            var name = role + "_" + ("000000" + n).slice(-6) + suffix;
            if (!names[name]) throw Error("缺少素材 " + first.parent.fsName + "/" + name);
        }
        if (found.length !== cfg.count) throw Error("序列文件数量不符 " + first.parent.fsName);
        files[role] = first;
    }

    function interpret(item, role) {
        if (item.footageMissing || item.width !== cfg.crop.width || item.height !== cfg.crop.height)
            throw Error("素材离线或尺寸不符 " + cfg.paths[role]);
        if (cfg.count > 1) {
            item.mainSource.conformFrameRate = cfg.fps;
            if (Math.round(item.duration * cfg.fps) !== cfg.count) throw Error("素材帧数不符 " + cfg.paths[role]);
        }
    }

    function addPass(role, label, blend) {
        var opts = new ImportOptions(files[role]);
        opts.sequence = cfg.count > 1;
        var item = project.importFile(opts);
        created.push(item);
        item.parentFolder = group;
        item.comment = cfg.id + "/" + role;
        interpret(item, role);
        var layer = comp.layers.add(item);
        layer.name = label;
        layer.blendingMode = blend;
        layer.startTime = 0;
        layer.inPoint = 0;
        layer.property("ADBE Transform Group").property("ADBE Position").setValue(
            [cfg.crop.x + cfg.crop.width / 2, cfg.crop.y + cfg.crop.height / 2]);
        if (cfg.count > 1 && cfg.frameMap.length !== cfg.count) {
            layer.timeRemapEnabled = true;
            layer.outPoint = comp.duration;
            var remap = layer.property("ADBE Time Remapping");
            while (remap.numKeys > 1) remap.removeKey(remap.numKeys);
            remap.setValuesAtTimes(times, values);
            for (var i = 1; i <= remap.numKeys; i++)
                remap.setInterpolationTypeAtKey(i, KeyframeInterpolationType.HOLD, KeyframeInterpolationType.HOLD);
        }
        layer.outPoint = comp.duration;
        return layer;
    }

    function reopen(existing) {
        for (var j = 1; j <= existing.numLayers; j++) {
            var source = existing.layer(j).source;
            if (!source || (!source.footageMissing && (!source.file || source.file.exists))) continue;
            for (var k = 0; k < roles.length; k++) {
                var role = roles[k];
                if (source.comment !== cfg.id + "/" + role) continue;
                if (cfg.count > 1) source.replaceWithSequence(files[role], false);
                else source.replace(files[role]);
                interpret(source, role);
            }
        }
        existing.openInViewer();
    }

    try {
        for (var i = 0; i < roles.length; i++) checkMedia(roles[i]);
        // Use integer 60 Hz schedule slots. A missing sample repeats the previous source index.
        var previous = -1;
        for (var tick = 0; tick < cfg.frameMap.length; tick++) {
            var frame = cfg.frameMap[tick];
            if (frame === previous && previous >= 0) continue;
            if (frame !== previous + 1 || frame >= cfg.count) throw Error("源帧时间映射不连续。");
            times.push(tick / cfg.fps);
            values.push((frame + 0.5) / cfg.fps);
            previous = frame;
        }
        if (previous !== cfg.count - 1) throw Error("源帧时间映射不完整。");

        project = app.project || app.newProject();
        app.beginUndoGroup("导入分摊塔序列");
        began = true;
        if (!project.file && project.numItems === 0) {
            oldColor = [project.bitsPerChannel, project.workingSpace, project.linearizeWorkingSpace];
            project.bitsPerChannel = 32;
            project.workingSpace = colorSpace;
            project.linearizeWorkingSpace = true;
        }
        if (project.bitsPerChannel !== 32 || project.workingSpace !== colorSpace || !project.linearizeWorkingSpace)
            throw Error("请使用空工程，或在项目设置中选择 32 bpc、sRGB IEC61966-2.1 并启用「线性化工作空间」。");
        for (i = 1; i <= project.numItems; i++) {
            var existing = project.item(i);
            if (existing instanceof CompItem && existing.comment === cfg.id) { reopen(existing); return; }
        }
        group = project.items.addFolder("分摊塔 · " + cfg.take);
        created.push(group);
        comp = project.items.addComp("分摊塔 · " + cfg.take, cfg.width, cfg.height, 1, cfg.frameMap.length / cfg.fps, cfg.fps);
        created.push(comp);
        comp.parentFolder = group;
        // A shape supplies an opaque, replaceable plate without creating a project solids folder.
        var bg = comp.layers.addShape();
        bg.name = "预览灰底（可替换）";
        bg.startTime = 0;
        bg.outPoint = comp.duration;
        var content = bg.property("ADBE Root Vectors Group");
        content.addProperty("ADBE Vector Shape - Rect").property("ADBE Vector Rect Size").setValue([cfg.width, cfg.height]);
        content.addProperty("ADBE Vector Graphic - Fill").property("ADBE Vector Fill Color").setValue([0.18, 0.18, 0.18, 1]);
        bg.property("ADBE Transform Group").property("ADBE Anchor Point").setValue([0, 0]);
        bg.property("ADBE Transform Group").property("ADBE Position").setValue([cfg.width / 2, cfg.height / 2]);
        addPass("multiply", "Multiply · 相乘（含遮挡）", BlendingMode.MULTIPLY);
        addPass("add", "Add · 相加", BlendingMode.ADD);
        var ref = addPass("coverage", "Coverage · 遮挡参考", BlendingMode.NORMAL);
        ref.enabled = false;
        ref.guideLayer = true;
        comp.comment = cfg.id;
        comp.openInViewer();
    } catch (error) {
        for (var index = created.length - 1; index >= 0; index--) {
            try { created[index].remove(); } catch (removed) {}
        }
        if (oldColor) {
            project.linearizeWorkingSpace = oldColor[2];
            project.workingSpace = oldColor[1];
            project.bitsPerChannel = oldColor[0];
        }
        alert("分摊塔导入未完成。\n" + error.toString());
    } finally {
        if (began) app.endUndoGroup();
    }
}());
