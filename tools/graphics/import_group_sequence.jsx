// Run this script beside sequence.json using File > Scripts > Run Script File.
(function () {
    var root = File($.fileName).parent, project, comp, folder, oldColor;
    var created = [], began = false, colorSpace = "sRGB IEC61966-2.1";
    var cfg, crop, timeline, id, media = {}, values = [];

    // Some ExtendScript installations have no global JSON object. Parse data without eval.
    function parseJson(data) {
        if (typeof JSON !== "undefined" && typeof JSON.parse === "function") return JSON.parse(data);
        var cursor = 0, literal = /(?:true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)/g;
        function invalid() { throw Error("sequence.json 格式错误，字符 " + cursor); }
        function whitespace() { while (cursor < data.length && /[ \t\r\n]/.test(data.charAt(cursor))) cursor++; }
        function stringValue() {
            var result = "", c, hex, escapes = {'"':'"', "\\":"\\", "/":"/", b:"\b", f:"\f", n:"\n", r:"\r", t:"\t"};
            cursor++;
            while (cursor < data.length) {
                c = data.charAt(cursor++);
                if (c === '"') return result;
                if (c === "\\") {
                    c = data.charAt(cursor++);
                    if (c === "u") {
                        hex = data.substr(cursor, 4);
                        if (!/^[a-fA-F0-9]{4}$/.test(hex)) invalid();
                        result += String.fromCharCode(parseInt(hex, 16));
                        cursor += 4;
                    } else {
                        if (!Object.prototype.hasOwnProperty.call(escapes, c)) invalid();
                        result += escapes[c];
                    }
                } else {
                    if (c.charCodeAt(0) < 32) invalid();
                    result += c;
                }
            }
            invalid();
        }
        function value(depth) {
            whitespace();
            if (depth > 64) invalid();
            var c = data.charAt(cursor), out, isArray, end, name, token;
            if (c === '"') return stringValue();
            if (c === "[" || c === "{") {
                isArray = c === "["; end = isArray ? "]" : "}";
                out = isArray ? [] : {}; cursor++; whitespace();
                if (data.charAt(cursor) === end) { cursor++; return out; }
                while (true) {
                    if (isArray) out.push(value(depth + 1));
                    else {
                        if (data.charAt(cursor) !== '"') invalid();
                        name = stringValue(); whitespace();
                        if (name === "__proto__" || name === "prototype" || name === "constructor" ||
                            data.charAt(cursor++) !== ":") invalid();
                        out[name] = value(depth + 1);
                    }
                    whitespace(); c = data.charAt(cursor++);
                    if (c === end) return out;
                    if (c !== ",") invalid();
                    whitespace();
                }
            }
            literal.lastIndex = cursor;
            token = literal.exec(data);
            if (!token || token.index !== cursor) invalid();
            cursor = literal.lastIndex;
            if (token[0] === "null") return null;
            if (token[0] === "true") return true;
            if (token[0] === "false") return false;
            return Number(token[0]);
        }
        var result = value(0);
        whitespace();
        if (cursor !== data.length) invalid();
        return result;
    }

    function readManifest() {
        var file = File(root.fsName + "/sequence.json");
        file.encoding = "UTF-8";
        if (!file.exists || !file.open("r")) throw Error("无法读取 " + file.fsName);
        var text;
        try { text = file.read(); } finally { file.close(); }
        return parseJson(text.replace(/^\uFEFF/, ""));
    }
    function isNumber(value) { return typeof value === "number" && isFinite(value); }
    function integer(value, lo, hi) {
        return isNumber(value) && value === Math.floor(value) && value >= lo && value <= hi;
    }
    function counterSeconds(tick, origin, frequency) {
        // Subtract decimal counters before converting to Number. Absolute QPC values can exceed 2^53.
        var counter = /^(0|[1-9][0-9]{0,18})$/, i, j, digit, borrow = 0, delta = "";
        if (typeof tick !== "string" || !counter.test(tick) || !counter.test(origin) ||
            tick.length < origin.length || (tick.length === origin.length && tick < origin))
            throw Error("原始计时记录无效。");
        for (i = tick.length - 1, j = origin.length - 1; i >= 0; i--, j--) {
            digit = Number(tick.charAt(i)) - (j < 0 ? 0 : Number(origin.charAt(j))) - borrow;
            borrow = digit < 0 ? 1 : 0;
            delta = String(digit + 10 * borrow) + delta;
        }
        var elapsed = Number(delta);
        if (!integer(elapsed, 0, 9007199254740991)) throw Error("原始计时间隔超限。");
        return elapsed / frequency;
    }
    function checkManifest() {
        if (!cfg || cfg.schema !== "same-present-group-sequence-v1" || !integer(cfg.count, 1, 999999) ||
            typeof cfg.contentSha256 !== "string" || !/^[a-f0-9]{64}$/.test(cfg.contentSha256) || !cfg.paths)
            throw Error("无法识别同帧绘制组序列。");
        id = cfg.schema + "/" + cfg.contentSha256;
        crop = cfg.crop;
        if (!crop || !integer(crop.targetWidth, 4, 30000) || !integer(crop.targetHeight, 4, 30000) ||
            !integer(crop.width, 1, crop.targetWidth) || !integer(crop.height, 1, crop.targetHeight) ||
            !integer(crop.x, 0, crop.targetWidth - crop.width) || !integer(crop.y, 0, crop.targetHeight - crop.height))
            throw Error("采样区或原始画布尺寸无效。");
        timeline = cfg.timeline;
        if (!timeline || timeline.displayFps !== 60 || timeline.interpolation !== "hold" ||
            !integer(timeline.qpcFrequency, 1, 9007199254740991) || typeof timeline.originQpc !== "string" ||
            !/^[0-9]+$/.test(timeline.originQpc) || !(timeline.offsetsSeconds instanceof Array) ||
            timeline.offsetsSeconds.length !== cfg.count || timeline.offsetsSeconds[0] !== 0 ||
            !isNumber(timeline.durationSeconds) || timeline.durationSeconds <= 0 || timeline.durationSeconds > 10800)
            throw Error("采集时间表无效。");
        var times = timeline.offsetsSeconds, next, i;
        for (i = 0; i < cfg.count; i++) {
            next = i + 1 < cfg.count ? times[i + 1] : timeline.durationSeconds;
            if (!isNumber(times[i]) || !isNumber(next) || next <= times[i] ||
                Math.ceil(times[i] * timeline.displayFps - 1e-9) >= Math.ceil(next * timeline.displayFps - 1e-9))
                throw Error("采样时间顺序有误，或有状态在 60 fps 预览中完全不可见。");
            values.push((i + 0.5) / timeline.displayFps);
        }
        if (!(cfg.frames instanceof Array) || cfg.frames.length !== cfg.count ||
            !cfg.frames[0] || cfg.frames[0].qpc !== timeline.originQpc)
            throw Error("原始计时记录缺帧或起点不一致。");
        for (i = 0; i < cfg.count; i++) {
            var frame = cfg.frames[i];
            if (!frame || !integer(frame.present, 1, 9007199254740991) ||
                (i > 0 && frame.present !== cfg.frames[i - 1].present + 1) ||
                counterSeconds(frame.qpc, timeline.originQpc, timeline.qpcFrequency) !== times[i])
                throw Error("原始计时记录与播放时间不一致。");
        }
        if (counterSeconds(timeline.endQpcExclusive, timeline.originQpc, timeline.qpcFrequency) !== timeline.durationSeconds)
            throw Error("原始计时记录与结束时间不一致。");
    }
    function checkFiles(role) {
        if (cfg.paths[role] !== role + "/000001.exr") throw Error("序列首帧路径无效 " + role);
        var first = File(root.fsName + "/" + cfg.paths[role]);
        if (!first.exists) throw Error("缺少序列首帧 " + first.fsName);
        var found = first.parent.getFiles("*.exr"), names = {}, i, name;
        for (i = 0; i < found.length; i++) names[found[i].name] = true;
        for (i = 1; i <= cfg.count; i++) {
            name = ("000000" + i).slice(-6) + ".exr";
            if (!names[name]) throw Error("缺少素材 " + first.parent.fsName + "/" + name);
        }
        if (found.length !== cfg.count) throw Error("EXR 数量与序列清单不符 " + first.parent.fsName);
        media[role] = first;
    }
    function interpret(item, role) {
        if (item.footageMissing || item.width !== crop.width || item.height !== crop.height)
            throw Error("EXR 离线或采样尺寸不符 " + cfg.paths[role]);
        if (cfg.count > 1) {
            item.mainSource.conformFrameRate = timeline.displayFps;
            if (Math.round(item.duration * timeline.displayFps) !== cfg.count)
                throw Error("AE 识别的帧数与清单不符 " + cfg.paths[role]);
        }
    }
    function reopen(existing) {
        var roles = ["multiply", "add"];
        for (var i = 1; i <= existing.numLayers; i++) {
            var source = existing.layer(i).source;
            if (!source || (!source.footageMissing && (!source.file || source.file.exists))) continue;
            for (var r = 0; r < roles.length; r++) {
                var role = roles[r];
                if (source.comment !== id + "/" + role) continue;
                if (cfg.count > 1) source.replaceWithSequence(media[role], false);
                else source.replace(media[role]);
                interpret(source, role);
            }
        }
        existing.openInViewer();
    }
    function addPass(role, label, blend) {
        var options = new ImportOptions(media[role]);
        options.sequence = cfg.count > 1;
        var item = project.importFile(options);
        created.push(item);
        item.parentFolder = folder;
        item.name = label;
        item.comment = id + "/" + role;
        interpret(item, role);
        var layer = comp.layers.add(item);
        layer.name = label;
        layer.blendingMode = blend;
        layer.startTime = layer.inPoint = 0;
        layer.frameBlendingType = FrameBlendingType.NO_FRAME_BLEND;
        layer.motionBlur = false;
        layer.property("ADBE Transform Group").property("ADBE Position").setValue(
            [crop.x + crop.width / 2, crop.y + crop.height / 2]);
        if (cfg.count > 1) {
            layer.timeRemapEnabled = true;
            layer.outPoint = comp.duration;
            var remap = layer.property("ADBE Time Remapping");
            while (remap.numKeys > 1) remap.removeKey(remap.numKeys);
            remap.setValuesAtTimes(timeline.offsetsSeconds, values);
            for (var n = 1; n <= remap.numKeys; n++)
                remap.setInterpolationTypeAtKey(n, KeyframeInterpolationType.HOLD, KeyframeInterpolationType.HOLD);
        }
        layer.outPoint = comp.duration;
    }
    function addPlate() {
        var bg = comp.layers.addShape();
        bg.name = "预览灰底（可替换）";
        bg.startTime = 0;
        bg.outPoint = comp.duration;
        var content = bg.property("ADBE Root Vectors Group");
        content.addProperty("ADBE Vector Shape - Rect").property("ADBE Vector Rect Size").setValue(
            [crop.targetWidth, crop.targetHeight]);
        content.addProperty("ADBE Vector Graphic - Fill").property("ADBE Vector Fill Color").setValue([0.18, 0.18, 0.18, 1]);
        bg.property("ADBE Transform Group").property("ADBE Anchor Point").setValue([0, 0]);
        bg.property("ADBE Transform Group").property("ADBE Position").setValue([crop.targetWidth / 2, crop.targetHeight / 2]);
    }
    try {
        cfg = readManifest();
        checkManifest();
        checkFiles("multiply");
        checkFiles("add");
        project = app.project || app.newProject();
        app.beginUndoGroup("导入同帧绘制组采样序列");
        began = true;
        if (!project.file && project.numItems === 0) {
            oldColor = [project.bitsPerChannel, project.workingSpace, project.linearizeWorkingSpace];
            project.bitsPerChannel = 32;
            project.workingSpace = colorSpace;
            project.linearizeWorkingSpace = true;
        }
        if (project.bitsPerChannel !== 32 || project.workingSpace !== colorSpace || !project.linearizeWorkingSpace)
            throw Error("请使用空工程，或在项目设置中选择 32 bpc、sRGB IEC61966-2.1 并启用「线性化工作空间」。");
        for (var index = 1; index <= project.numItems; index++) {
            var existing = project.item(index);
            if (existing instanceof CompItem && existing.comment === id) { reopen(existing); return; }
        }
        var title = "同帧绘制组 · " + root.displayName;
        folder = project.items.addFolder(title);
        created.push(folder);
        // Include the final display tick strictly before the measured, exclusive end.
        var duration = Math.ceil(timeline.durationSeconds * timeline.displayFps - 1e-9) / timeline.displayFps;
        comp = project.items.addComp(title, crop.targetWidth, crop.targetHeight, 1, duration, timeline.displayFps);
        created.push(comp);
        comp.parentFolder = folder;
        comp.comment = id;
        addPlate();
        addPass("multiply", "Multiply · 相乘", BlendingMode.MULTIPLY);
        addPass("add", "Add · 相加", BlendingMode.ADD);
        comp.openInViewer();
    } catch (error) {
        for (var i = created.length - 1; i >= 0; i--) {
            try { created[i].remove(); } catch (cleanupError) {}
        }
        if (oldColor) {
            project.linearizeWorkingSpace = oldColor[2];
            project.workingSpace = oldColor[1];
            project.bitsPerChannel = oldColor[0];
        }
        alert("同帧绘制组序列导入未完成。\n" + error.toString());
    } finally {
        if (began) app.endUndoGroup();
    }
}());
