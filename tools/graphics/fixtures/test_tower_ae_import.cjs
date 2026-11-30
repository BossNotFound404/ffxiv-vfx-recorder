// Exercise the generated JSX against an exported package without opening After Effects.
const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const vm = require("node:vm");

const directory = path.resolve(process.argv[2]);
const report = JSON.parse(fs.readFileSync(path.join(directory, "sequence.json"), "utf8"));
const script = fs.readFileSync(path.join(directory, report.importer), "utf8");
const count = report.sourceFrames.length;
const {crop, timelineSourceIndices: frameMap} = report;

function mock() {
    const records = [], messages = [];
    const state = {root: "/路径 A/分摊塔", hidden: "", wrongWidth: false, groups: 0, views: 0};
    function File(name) {
        const fromPackage = name.startsWith(state.root + "/");
        const actual = path.join(directory, name.slice(state.root.length + 1));
        const parent = path.posix.dirname(name);
        return {
            name: path.posix.basename(name), fsName: name,
            get exists() {
                return name.startsWith(state.root + "/") && !name.endsWith(state.hidden || "/") && fs.existsSync(actual);
            },
            parent: {fsName: parent, getFiles(mask) {
                assert(fromPackage);
                const [prefix, ext] = mask.split("*");
                return fs.readdirSync(path.dirname(actual))
                    .filter(n => n.startsWith(prefix) && n.endsWith(ext) && n !== state.hidden)
                    .map(n => File(parent + "/" + n));
            }},
        };
    }
    function track(item) {
        item.remove = () => records.splice(records.indexOf(item), 1);
        records.push(item);
        return item;
    }
    function newLayer(comp, source) {
        const keys = [], props = {};
        function prop(name) {
            return {property: prop, addProperty: prop, setValue: v => {props[name] = Array.from(v);}};
        }
        const remap = {
            get numKeys() {return keys.length;}, removeKey(i) {keys.splice(i - 1, 1);},
            setValuesAtTimes(times, values) {
                assert.equal(keys.length, 1);
                assert.equal(times[0], keys[0].time);
                keys.splice(0, 1, ...times.map((time, i) => ({time, value: values[i]})));
            },
            setInterpolationTypeAtKey(i, left, right) {keys[i - 1].hold = left === "hold" && right === "hold";},
        };
        const l = {source, keys, props, enabled: true,
            property: name => name === "ADBE Time Remapping" ? remap : prop(name),
            set timeRemapEnabled(on) {
                assert(on && count > 1);
                keys.push({time: 0, value: 0}, {time: count / 60, value: count / 60});
            }};
        comp.stack.unshift(l);
        return l;
    }
    class CompItem {
        constructor(name, width, height, par, duration, rate) {
            Object.assign(this, {name, width, height, par, duration, rate, stack: []});
            this.layers = {add: item => newLayer(this, item), addShape: () => newLayer(this, null)};
        }
        get numLayers() {return this.stack.length;}
        layer(i) {return this.stack[i - 1];}
        openInViewer() {state.views++;}
    }
    function ImportOptions(file) {this.file = file;}
    const project = {
        file: null, bitsPerChannel: 8, workingSpace: "", linearizeWorkingSpace: false,
        get numItems() {return records.length;}, item: i => records[i - 1],
        items: {addFolder: name => track({name}), addComp: (...args) => track(new CompItem(...args))},
        importFile(opts) {
            assert.equal(opts.sequence, count > 1);
            return track({file: opts.file, width: crop.width + Number(state.wrongWidth), height: crop.height,
                duration: count / 60, mainSource: {}, get footageMissing() {return !this.file.exists;},
                replaceWithSequence(f, alphabetical) {assert(count > 1 && !alphabetical); this.file = f;},
                replace(f) {assert.equal(count, 1); this.file = f;}});
        },
    };
    function run() {
        const app = {project, beginUndoGroup() {state.groups++;}, endUndoGroup() {state.groups--;}};
        vm.runInNewContext(script, {File, CompItem, ImportOptions, alert: m => messages.push(m), app,
            $: {fileName: state.root + "/" + report.importer},
            BlendingMode: {NORMAL: "normal", MULTIPLY: "multiply", ADD: "add"},
            KeyframeInterpolationType: {HOLD: "hold"}});
        assert.equal(state.groups, 0);
    }
    return {state, records, messages, project, run};
}

const test = mock();
test.run();
assert.deepEqual(test.messages, []);
assert.equal(test.records.length, 5);
assert.equal(test.project.bitsPerChannel, 32);
assert.equal(test.project.workingSpace, "sRGB IEC61966-2.1");
assert(test.project.linearizeWorkingSpace);
const comp = test.records.find(p => p.stack);
assert.deepEqual([comp.width, comp.height, comp.rate, comp.duration], [report.width, report.height, 60, frameMap.length / 60]);
const [ref, add, gain, bg] = comp.stack;
assert.deepEqual([ref.blendingMode, add.blendingMode, gain.blendingMode], ["normal", "add", "multiply"]);
assert(!ref.enabled && ref.guideLayer && add.enabled && gain.enabled);
assert.deepEqual(bg.props["ADBE Vector Rect Size"], [report.width, report.height]);
for (const layer of [ref, add, gain]) {
    assert.equal(layer.outPoint, comp.duration);
    assert.deepEqual(layer.props["ADBE Position"], [crop.x + crop.width / 2, crop.y + crop.height / 2]);
    if (count > 1) assert.equal(layer.source.mainSource.conformFrameRate, 60);
    for (let tick = 0; tick < frameMap.length; tick++) {
        const key = layer.keys.findLast(k => k.time <= (tick + 0.25) / 60);
        if (key) assert(key.hold);
        assert.equal(key ? Math.floor(key.value * 60) : tick, frameMap[tick]);
    }
}
gain.name = "自定义图层名称";
test.run();
test.state.root = "/新位置/镜头 6";
test.run();
assert.deepEqual(test.messages, []);
assert.equal(test.state.views, 3);
assert.equal(test.records.length, 5);
assert.equal(gain.name, "自定义图层名称");
for (const layer of [ref, add, gain]) assert(layer.source.file.fsName.startsWith(test.state.root + "/"));

const missing = mock();
missing.state.hidden = count > 1 ? "add_000002.exr" : "add_000001.exr";
missing.run();
assert.match(missing.messages[0], /缺少/);
assert.equal(missing.records.length, 0);
const saved = mock();
saved.project.file = {};
saved.run();
assert.match(saved.messages[0], /32 bpc/);
assert.equal(saved.project.bitsPerChannel, 8);
assert.equal(saved.records.length, 0);
const broken = mock();
broken.state.wrongWidth = true;
broken.run();
assert.match(broken.messages[0], /尺寸/);
assert.equal(broken.records.length, 0);
assert.equal(broken.project.bitsPerChannel, 8);
console.log("PASS " + count + " source frames, " + frameMap.length + " timeline frames, repeat and relink");
