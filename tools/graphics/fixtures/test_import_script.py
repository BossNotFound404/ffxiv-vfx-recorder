"""R3b: the AE import script with a pretend After Effects (needs Node.js)."""
import json
import shutil
import subprocess
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[1] / "generic_sequence_import.jsx"
NODE = shutil.which("node")
AE = r"""
const input = JSON.parse(require("fs").readFileSync(0, "utf8"));
const layers = [], alerts = [], comps = [];
let dialogs = 0;
class FootageItem {}
class ImportOptions { constructor(f) { this.file = f; } }
const BlendingMode = { MULTIPLY: "multiply", ADD: "add" }, KeyframeInterpolationType = { HOLD: 1 };
function File(p) { return { exists: /音效.json/.test(p) ? !!input.sounds && (!/loop/.test(p) || !input.loop || !!input.own) : !/template|gone/.test(p), name: p, parent: { fsName: "root/loop", parent: { fsName: "root" } }, fsName: p,
  open() { return true; }, read() { return typeof input.sounds === "string" ? input.sounds : JSON.stringify(input.sounds, null, 2); }, close() {} }; }
File.fileName = "x";
const $ = { fileName: "x.jsx" };
function alert(t) { alerts.push(t); }
function confirm() { return true; }
class Window {
  constructor() { dialogs++; this.radios = []; }
  add(kind, _, label) {
    const w = this, e = { value: false, label };
    if (kind === "radiobutton") w.radios.push(e);
    e.add = (k, b, l) => { const r = w.add(k, b, l); return r; };
    return e;
  }
  show() {
    if (input.cancel) return 2;
    for (const wanted of input.pick) {
      const hit = this.radios.find(r => r.label.startsWith(wanted));
      const group = this.radios.filter(r => /^(关|×)/.test(r.label) === /^(关|×)/.test(wanted));
      group.forEach(r => r.value = false); hit.value = true;
    }
    return 1;
  }
}
function property(v) { return { value: v, setValue(x) { if (!input.stuck) this.value = x; } }; }
function layer(source) {
  const l = { source, moveToEnd() { l.last = true; }, audioEnabled: true, startTime: 0, effects: [], numKeys: 0, setValuesAtTimes() {}, removeKey() {}, setInterpolationTypeAtKey() {},
    property(n) {
      if (n === "ADBE Time Remapping" && input.loop) return l.remap = l.remap || {
        set expression(x) { if (input.noExpression) throw Error("read only"); this.text = x; },
        valueAtTime(time) { return input.wrongTime ? 0 : new Function("time", "startTime", "return eval(" + JSON.stringify(this.text) + ")")(time, l.startTime); } };
      if (n !== "ADBE Effect Parade") return l;
      return { addProperty(name) {
        if (input.noLevels) throw Error("no such effect");
        const white = property(input.unit), e = { name, white, property: k => k === "ADBE Easy Levels2-0004" ? white : null,
          remove() { l.effects.splice(l.effects.indexOf(e), 1); } };
        l.effects.push(e); return e; } }; } };
  layers.push(l); return l;
}
const item = o => Object.assign({ remove() {}, openInViewer() {}, mainSource: {}, width: 64, height: 32 }, o);
const project = { numItems: 0, file: null, bitsPerChannel: 32, workingSpace: "None",
  item() { return {}; },
  importFile: o => item({ duration: input.frames / 60, file: o.file.name, hasAudio: !/mute/.test(o.file.name), wav: /wav/.test(o.file.name), remove() { this.removed = true; } }),
  items: { addFolder: n => item({ name: n, numItems: 0 }),
    addComp: (n, w, h, a, d) => { const c = item({ name: n, duration: d }); comps.push(c);
      c.layers = { addSolid: () => ({ source: item({}) }), add: s => layer(s) }; return c; } } };
const app = { project, beginUndoGroup() {}, endUndoGroup() {}, beginSuppressDialogs() {}, endSuppressDialogs() {}, findMenuCommandId() { return 0; } };
eval(input.script);
const shown = l => { const f = []; for (let t = 0; t < 400; t++) f.push(Math.floor(l.remap.valueAtTime(l.startTime + t / 60) * 60)); return f; };
console.log(JSON.stringify({ dialogs, alerts, comps: comps.map(c => [c.name, c.duration, c.workAreaDuration]),
  remaps: layers.filter(l => l.remap && l.remap.text && !input.wrongTime).map(l => ({ on: l.timeRemapEnabled, out: l.outPoint, frames: shown(l), later: (l.startTime = 7, shown(l)) })), files: layers.map(l => l.source.file), layers: layers.map(l => ({ name: l.name, start: l.startTime, on: l.audioEnabled, last: !!l.last, removed: !!l.source.removed, mode: l.blendingMode, effects: l.effects.map(e => [e.name, e.white.value]) })) }));
"""


@unittest.skipUnless(NODE, "Node.js is not installed")
class ImportScriptTests(unittest.TestCase):
    def run_script(self, formats=("h264",), pick=(), unit=1, **extra):
        frames = extra["loop"]["end"] if extra.get("loop") else 4
        config = {"width": 64, "height": 32, "previewFps": 60, "previewFrames": frames, "sourceFps": 60, "name": "x",
                  "times": [0, 1 / 60, 2 / 60, 3 / 60], "timelineSourceIndices": [0, 1, 2, 3],
                  "video": {f: {"multiply": "m", "add": "a"} for f in formats if f != "exr"}}
        if extra.get("loop"):
            config["loop"] = extra["loop"]
        if "exr" in formats:
            config["exr"] = {"multiply": "m", "add": "a"}
        script = SCRIPT.read_text(encoding="utf-8-sig").replace("/*__CAPTURE_CONFIG__*/ null", json.dumps(config))
        run = subprocess.run([NODE, "-e", AE], input=json.dumps({"script": script, "pick": list(pick), "unit": unit, "frames": frames, **extra}),
                             capture_output=True, encoding="utf-8", check=True)
        return json.loads(run.stdout)

    def test_nothing_is_added_unless_chosen(self):
        for formats in (("h264",), ("exr",), ("exr", "h264")):
            result = self.run_script(formats)
            self.assertEqual(result["dialogs"], 1)
            self.assertIn("已导入", result["alerts"][-1])
            self.assertNotIn("提亮", result["alerts"][-1])
            self.assertTrue(result["layers"] and all(not l["effects"] for l in result["layers"]))

    def test_only_the_add_layer_is_brightened_once(self):
        for formats, kind in ((("h264",), ()), (("exr",), ()), (("exr", "h264"), ("H.264",)), (("exr", "h264"), ("EXR",))):
            for gain in (1.25, 1.4, 1.6):
                for unit in (1, 255):
                    result = self.run_script(formats, (*kind, f"×{gain:g}"), unit)
                    for layer in result["layers"]:
                        if layer.get("mode") == "add":
                            self.assertEqual([e[0] for e in layer["effects"]], ["ADBE Easy Levels2"])
                            self.assertAlmostEqual(layer["effects"][0][1], unit / gain)
                        else:
                            self.assertEqual(layer["effects"], [])
                    self.assertIn(f"×{gain:g}", result["alerts"][-1])

    def test_a_failure_leaves_the_import_and_says_what_to_do(self):
        for fault in ({"noLevels": True}, {"stuck": True}):
            result = self.run_script(pick=("×1.4",), **fault)
            self.assertTrue(all(not l["effects"] for l in result["layers"]))
            self.assertIn("已导入", result["alerts"][-1])
            self.assertIn("0.714", result["alerts"][-1])
            self.assertIn("182", result["alerts"][-1])

    @staticmethod
    def sounds(*rows):
        return {"schema": "effect-audio/1", "note": "括号 (alert) 只是文字", "sounds": [
            {"file": f, "start": s, "seconds": n, "muted": m, "from": '动作 "x"'} for f, s, n, m in rows]}

    def test_sounds_are_placed_at_their_time(self):
        listed = self.sounds(("a.wav", 0, 0.05, False), ("b.wav", 0.02, 9, False), ("c.wav", -0.1, 9, True))
        for formats in (("h264",), ("exr",)):
            result = self.run_script(formats, sounds=listed)
            placed = [l for l in result["layers"] if (l.get("name") or "").startswith("音效")]
            self.assertEqual([(l["start"], l["on"], l["last"]) for l in placed], [(0, True, True), (0.02, True, True), (-0.1, False, True)])
            self.assertIn("已放入 3 个音效，其中 1 个是备选", result["alerts"][-1])
            self.assertIn("被截掉", result["alerts"][-1])
            self.assertNotIn("比画面早", result["alerts"][-1])   # the early one is off
        early = self.run_script(sounds=self.sounds(("a.wav", -1.6, 2, False)))
        self.assertIn("比画面早 1.6 秒", early["alerts"][-1])
        without = self.run_script()
        self.assertNotIn("音效", without["alerts"][-1])

    def test_bad_sounds_leave_the_picture(self):
        for listed in (self.sounds(("gone.wav", 0, 1, False)), self.sounds(("mute.wav", 0, 1, False)), "{\"schema\": alert(1)}", "[", {"schema": "other/1"}):
            result = self.run_script(sounds=listed)
            self.assertEqual(len(result["alerts"]), 1)
            self.assertIn("已导入", result["alerts"][-1])
            self.assertIn("没有导入", result["alerts"][-1])
            self.assertEqual([l.get("mode") for l in result["layers"]], ["multiply", "add"])

    LOOP = {"start": 47, "end": 167, "seconds": 60}

    def test_a_loop_runs_in_once_and_then_repeats(self):
        result = self.run_script(loop=self.LOOP)
        self.assertEqual([l["mode"] for l in result["layers"]], ["multiply", "add"])
        self.assertEqual([c[1] for c in result["comps"]], [60])
        self.assertAlmostEqual(result["comps"][0][2], (47 + 3 * 120) / 60)     # previews the run-in and three rounds
        wanted = list(range(167)) + [47 + i % 120 for i in range(400 - 167)]
        self.assertEqual(len(result["remaps"]), 2)
        for remap in result["remaps"]:
            self.assertEqual((remap["on"], remap["out"]), (True, 60))
            self.assertEqual(remap["frames"], wanted)
            self.assertEqual(remap["later"], wanted)      # moved along the time line it still begins at its beginning
        text = result["alerts"][-1]
        self.assertIn("每 2 秒循环一次", text)
        self.assertIn("往右拖", text)
        self.assertNotIn("注意", text)

    def test_a_loop_that_ae_does_not_take_is_told(self):
        for fault in ({"noExpression": True}, {"wrongTime": True}):
            result = self.run_script(loop=self.LOOP, **fault)
            self.assertEqual([l["mode"] for l in result["layers"]], ["multiply", "add"])
            self.assertIn("没能设置循环", result["alerts"][-1])
            self.assertNotIn("往右拖", result["alerts"][-1])

    def test_a_loop_takes_the_sounds_of_the_take(self):
        result = self.run_script(loop=self.LOOP, sounds=self.sounds(("a.wav", 0.5, 2, False)))
        self.assertIn("root/04-audio/a.wav", result["files"])
        self.assertIn("只在开头放一遍", result["alerts"][-1])
        # The loop has a list of its own when one of the sounds goes on with it.
        mixed = self.sounds(("a.wav", 0, 60, False), ("b.wav", 0, 2, False))
        mixed["sounds"][0]["loops"] = True
        result = self.run_script(loop=self.LOOP, sounds=mixed, own=True)
        self.assertIn("root/loop/04-audio/a.wav", result["files"])
        self.assertIn("1 个跟着循环一直响，其余只在开头放一遍", result["alerts"][-1])
        mixed["sounds"].pop()
        only = self.run_script(loop=self.LOOP, sounds=mixed, own=True)["alerts"][-1]
        self.assertIn("跟着循环一直响", only)
        self.assertNotIn("只在开头", only)
        result = self.run_script(loop=self.LOOP, sounds=mixed)       # that of the take is only as long as the take
        self.assertIn("只在开头放一遍", result["alerts"][-1])
        plain = self.run_script(sounds=self.sounds(("a.wav", 0, 0.05, False)))
        self.assertIn("root/loop/04-audio/a.wav", plain["files"])
        self.assertNotIn("只在开头", plain["alerts"][-1])

    def test_cancel_imports_nothing(self):
        self.assertEqual(self.run_script(cancel=True)["layers"], [])


if __name__ == "__main__":
    unittest.main()
