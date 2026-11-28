// node test_import_group_sequence.cjs [exported-package-directory] [--packaged]
// Uses an AE scripting mock. With a package it also reads every real EXR header and digest.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");
const crypto = require("node:crypto");
const source = fs.readFileSync(path.join(__dirname, "../..", "import_group_sequence.jsx"), "utf8");
const directory = process.argv[2] ? path.resolve(process.argv[2]) : null;
const packaged = process.argv.includes("--packaged");
const scriptBytes = packaged ? fs.readFileSync(path.join(directory, "import_group_sequence.jsx"), "utf8") : source;
if (packaged) assert.equal(scriptBytes, source, "Exported package includes a different importer");
const script = new vm.Script(scriptBytes, {filename: "import_group_sequence.jsx"});
const example = {
    schema: "same-present-group-sequence-v1", count: 3, contentSha256: "c".repeat(64),
    crop: {targetWidth: 1920, targetHeight: 1080, x: 37, y: 81, width: 511, height: 301},
    timeline: {displayFps: 60, qpcFrequency: 10000000, originQpc: "922337203685400001",
        endQpcExclusive: "922337203687660001", offsetsSeconds: [0, 0.081, 0.135], durationSeconds: 0.226, interpolation: "hold"},
    frames: [0n, 810000n, 1350000n].map((delta, i) => ({present: 17+i, qpc: String(922337203685400001n+delta)})),
    paths: {multiply: "multiply/000001.exr", add: "add/000001.exr"},
    description: 'JSON 读取测试 "路径"、换行\n和反斜线\\，含转义与科学计数。',
};
const filename = i => String(i + 1).padStart(6, "0") + ".exr";
const colorSpace = "sRGB IEC61966-2.1";
function mock(cfg, {nativeJson = true, directory = null} = {}) {
    const records = [], messages = [];
    const state = {root: "/镜头 1/组甲", groups: 0, views: 0, relinks: 0, missing: null, extra: false,
        wrongRole: "", badCount: false, json: JSON.stringify(cfg), closed: 0, manifestExists: true};
    const names = {};
    for (const role of ["add", "multiply"]) {
        names[role] = directory ? fs.readdirSync(path.join(directory, role)).filter(n => /\.exr$/i.test(n))
            : Array.from({length: cfg.count}, (_, i) => filename(i));
    }
    function File(name) {
        const parent = path.posix.dirname(name), base = path.posix.basename(name);
        const role = path.posix.basename(parent);
        return {
            name: base, fsName: name,
            get exists() {
                return name.startsWith(state.root + "/") && (base === "sequence.json" ? state.manifestExists
                    : names[role]?.includes(base) && role + "/" + base !== state.missing);
            },
            open(mode) {assert.equal(mode, "r"); assert.equal(base, "sequence.json"); return this.exists;},
            read() {assert.equal(this.encoding, "UTF-8"); return "\uFEFF" + state.json;},
            close() {state.closed++;},
            parent: {fsName: parent, displayName: role, getFiles(mask) {
                assert.equal(mask, "*.exr");
                const list = names[role].filter(n => role + "/" + n !== state.missing);
                if (state.extra) list.push("unexpected.exr");
                return list.map(n => File(parent + "/" + n));
            }},
        };
    }
    function track(item) {
        item.remove = () => records.splice(records.indexOf(item), 1);
        records.push(item);
        return item;
    }
    function makeLayer(comp, item) {
        const keys = [], properties = {};
        const prop = name => ({property: prop, addProperty: prop, setValue(list) {properties[name] = Array.from(list);}});
        const remap = {get numKeys() {return keys.length;}, removeKey(i) {keys.splice(i - 1, 1);},
            setValuesAtTimes(times, values) {
                assert.equal(keys.length, 1); assert.equal(times[0], keys[0].time);
                keys.splice(0, 1, ...Array.from(times, (time, i) => ({time, value: values[i]})));
            },
            setInterpolationTypeAtKey(i, left, right) {keys[i - 1].hold = left === "hold" && right === "hold";},
        };
        const layer = {keys, properties, source: item,
            set frameBlending(on) {throw Error("frameBlending is read-only");},
            set timeRemapEnabled(on) {
                assert(on && cfg.count > 1);
                keys.push({time: 0, value: 0}, {time: cfg.count / 60, value: cfg.count / 60});
            },
            property: name => name === "ADBE Time Remapping" ? remap : prop(name)};
        comp.stack.unshift(layer);
        return layer;
    }
    class CompItem {
        constructor(name, width, height, par, duration, fps) {
            Object.assign(this, {name, width, height, par, duration, fps, stack: []});
            this.layers = {add: item => makeLayer(this, item), addShape: () => makeLayer(this, null)};
        }
        get numLayers() {return this.stack.length;}
        layer(i) {return this.stack[i - 1];}
        openInViewer() {state.views++;}
    }
    const project = {file: null, bitsPerChannel: 8, workingSpace: "", linearizeWorkingSpace: false,
        get numItems() {return records.length;}, item: i => records[i - 1],
        items: {addFolder: name => track({name}), addComp: (...args) => track(new CompItem(...args))},
        importFile(options) {
            assert.equal(options.sequence, cfg.count > 1);
            const role = path.posix.basename(options.file.parent.fsName);
            return track({file: options.file, width: cfg.crop.width + Number(state.wrongRole === role),
                height: cfg.crop.height, duration: (cfg.count + Number(state.badCount)) / 60, mainSource: {},
                get footageMissing() {return !this.file.exists;},
                replaceWithSequence(f, sort) {assert(cfg.count > 1 && !sort); this.file = f; state.relinks++;},
                replace(f) {assert.equal(cfg.count, 1); this.file = f; state.relinks++;}});
        },
    };
    function run() {
        const context = {File, CompItem, ImportOptions: function(file) {this.file = file;},
            app: {project, beginUndoGroup() {state.groups++;}, endUndoGroup() {state.groups--;}},
            KeyframeInterpolationType: {HOLD: "hold"}, FrameBlendingType: {NO_FRAME_BLEND: "none"},
            BlendingMode: {MULTIPLY: "multiply", ADD: "add"}, alert: m => messages.push(m),
            $: {fileName: state.root + "/import_group_sequence.jsx"}};
        if (!nativeJson) context.JSON = undefined;
        script.runInNewContext(context);
        assert.equal(state.groups, 0);
    }
    return {run, state, records, messages, project};
}
function positive(cfg, options) {
    const t = mock(cfg, options), {timeline, crop} = cfg;
    t.run();
    assert.deepEqual(t.messages, []);
    assert.equal(t.state.closed, 1);
    assert.deepEqual([t.project.bitsPerChannel, t.project.workingSpace, t.project.linearizeWorkingSpace], [32, colorSpace, true]);
    assert.equal(t.records.length, 4);
    const comp = t.records.find(r => r.stack), [add, mult, bg] = comp.stack;
    const ticks = Math.ceil(timeline.durationSeconds * 60 - 1e-9);
    assert.deepEqual([comp.width, comp.height, comp.fps, comp.duration], [crop.targetWidth, crop.targetHeight, 60, ticks / 60]);
    assert.deepEqual([add.blendingMode, mult.blendingMode, bg.source], ["add", "multiply", null]);
    assert.deepEqual(bg.properties["ADBE Vector Rect Size"], [crop.targetWidth, crop.targetHeight]);
    assert.deepEqual(bg.properties["ADBE Position"], [crop.targetWidth / 2, crop.targetHeight / 2]);
    assert.equal(bg.outPoint, comp.duration);
    const display = [];
    for (let tick = 0; tick < ticks; tick++) display.push(timeline.offsetsSeconds.findLastIndex(v => v <= tick / 60 + 1e-12));
    assert.equal(new Set(display).size, cfg.count);
    for (const layer of [add, mult]) {
        assert.equal(layer.frameBlendingType, "none"); assert.equal(layer.motionBlur, false);
        assert.equal(layer.outPoint, comp.duration);
        assert.deepEqual(layer.properties["ADBE Position"], [crop.x + crop.width / 2, crop.y + crop.height / 2]);
        if (cfg.count === 1) {assert.equal(layer.keys.length, 0); continue;}
        assert.equal(layer.source.mainSource.conformFrameRate, 60);
        assert.deepEqual(layer.keys.map(k => k.time), timeline.offsetsSeconds);
        assert(layer.keys.every(k => k.hold));
        assert.deepEqual(display, display.map((_, tick) =>
            Math.floor(layer.keys.findLast(k => k.time <= tick / 60 + 1e-12).value * 60)));
    }
    mult.name = "用户改名";
    t.run();
    t.state.root = "/移动后/同帧组 乙";
    t.run();
    assert.deepEqual(t.messages, []); assert.equal(t.records.length, 4); assert.equal(t.state.views, 3);
    assert.equal(t.state.relinks, 2); assert.equal(mult.name, "用户改名");
    return display;
}
function rejects(change, pattern, saved = false) {
    const t = mock(example, {nativeJson: false});
    if (saved) t.project.file = {};
    change(t);
    t.run();
    assert.match(t.messages[0], pattern); assert.equal(t.records.length, 0);
    assert.deepEqual([t.project.bitsPerChannel, t.project.workingSpace, t.project.linearizeWorkingSpace], [8, "", false]);
}
function changeJson(change) {
    return t => {const doc = JSON.parse(t.state.json); change(doc); t.state.json = JSON.stringify(doc);};
}
const display = positive(example, {nativeJson: true});
assert.deepEqual(display, [0,0,0,0,0,1,1,1,1,2,2,2,2,2]);
positive(example, {nativeJson: false});
positive({...example, count: 1, frames: example.frames.slice(0, 1),
    timeline: {...example.timeline, endQpcExclusive: "922337203685600001", offsetsSeconds: [0], durationSeconds: 0.02}},
    {nativeJson: false});
rejects(t => {t.state.manifestExists = false;}, /无法读取/);
rejects(t => {t.state.missing = "add/000002.exr";}, /缺少素材/);
rejects(t => {t.state.extra = true;}, /数量/);
rejects(t => {t.state.wrongRole = "add";}, /尺寸/);
rejects(t => {t.state.badCount = true;}, /帧数/);
rejects(() => {}, /32 bpc/, true);
rejects(changeJson(d => {d.timeline.offsetsSeconds = [0, 0.081, 0.081];}), /时间顺序/);
rejects(changeJson(d => {d.timeline.offsetsSeconds = [0, 0.001, 0.002];}), /预览中完全不可见/);
rejects(changeJson(d => {d.timeline.durationSeconds = 0.135;}), /时间顺序/);
rejects(changeJson(d => {d.timeline.offsetsSeconds = [1, 2, 3];}), /时间表/);
rejects(changeJson(d => {d.timeline.offsetsSeconds[1] = 0.020;}), /原始计时/);
rejects(changeJson(d => {d.timeline.qpcFrequency *= 2;}), /原始计时/);
rejects(changeJson(d => {d.timeline.durationSeconds += 0.05;}), /原始计时/);
rejects(changeJson(d => {d.timeline.endQpcExclusive = d.frames[2].qpc;}), /原始计时/);
rejects(changeJson(d => {d.frames[1].qpc = String(BigInt(d.frames[1].qpc) + 1n);}), /原始计时/);
rejects(changeJson(d => {delete d.frames[1].qpc;}), /原始计时/);
rejects(changeJson(d => {d.frames[2].present += 1;}), /原始计时/);
rejects(changeJson(d => {d.paths.add = "../elsewhere/000001.exr";}), /路径/);
rejects(changeJson(d => {d.crop.x = d.crop.targetWidth;}), /采样区/);
rejects(t => {t.state.json = '(function(){ throw "executed"; })()';}, /格式错误/);
rejects(t => {t.state.json = '{"x":"\\uNOPE"}';}, /格式错误/);

function checkRealMedia(directory, cfg) {
    let verified = 0;
    for (const role of ["add", "multiply"]) {
        for (let i = 0; i < cfg.count; i++) {
            const bytes = fs.readFileSync(path.join(directory, role, filename(i)));
            assert.equal(bytes.readUInt32LE(0), 20000630);
            assert.equal(crypto.createHash("sha256").update(bytes).digest("hex"), cfg.frames[i].layers[role]);
            let index = 8;
            function string() {
                const end = bytes.indexOf(0, index);
                assert(end >= index);
                const value = bytes.toString("ascii", index, end); index = end + 1; return value;
            }
            const attrs = {};
            while (bytes[index]) {
                const name = string(), type = string(), size = bytes.readUInt32LE(index);
                index += 4; assert(index + size <= bytes.length);
                attrs[name] = {type, data: bytes.subarray(index, index + size)}; index += size;
            }
            const win = attrs.dataWindow.data;
            assert.equal(attrs.dataWindow.type, "box2i");
            assert.equal(win.readInt32LE(8) - win.readInt32LE(0) + 1, cfg.crop.width);
            assert.equal(win.readInt32LE(12) - win.readInt32LE(4) + 1, cfg.crop.height);
            assert.equal(attrs.channels.type, "chlist");
            const channels = [], channelBytes = attrs.channels.data;
            for (let offset = 0; offset < channelBytes.length && channelBytes[offset];) {
                const end = channelBytes.indexOf(0, offset); assert(end > offset);
                channels.push(channelBytes.toString("ascii", offset, end));
                assert([1,2].includes(channelBytes.readInt32LE(end + 1))); offset = end + 17;
            }
            assert.deepEqual(channels.sort(), ["B", "G", "R"]);
            verified++;
        }
    }
    return verified;
}
const info = {synthetic: "passed", nativeJsonAndFallback: true, negativeCases: 21};
if (directory) {
    const cfg = JSON.parse(fs.readFileSync(path.join(directory, "sequence.json"), "utf8"));
    const verified = checkRealMedia(directory, cfg);
    const states = positive(cfg, {directory, nativeJson: false});
    assert.deepEqual(states, positive(cfg, {directory, nativeJson: true}));
    Object.assign(info, {packagedImporter: packaged, importerSha256: crypto.createHash("sha256").update(scriptBytes).digest("hex"),
        contentSha256: cfg.contentSha256, count: cfg.count, exrFilesVerified: verified,
        offsetsSeconds: cfg.timeline.offsetsSeconds, exclusiveEndSeconds: cfg.timeline.durationSeconds,
        previewTicks: states.length, sourceIndices: states});
}
console.log(JSON.stringify(info, null, 2));
