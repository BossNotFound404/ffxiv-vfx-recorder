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
const layers = [], alerts = [];
let dialogs = 0;
class FootageItem {}
class ImportOptions { constructor(f) { this.file = f; } }
const BlendingMode = { MULTIPLY: "multiply", ADD: "add" }, KeyframeInterpolationType = { HOLD: 1 };
function File(p) { return { exists: !/template/.test(p), name: p, parent: { fsName: "root" }, fsName: p }; }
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
  const l = { source, effects: [], numKeys: 0, setValuesAtTimes() {}, removeKey() {}, setInterpolationTypeAtKey() {},
    property(n) {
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
  importFile: o => item({ duration: 4 / 60 }),
  items: { addFolder: n => item({ name: n, numItems: 0 }),
    addComp: (n, w, h, a, d) => { const c = item({ name: n, duration: d });
      c.layers = { addSolid: () => ({ source: item({}) }), add: s => layer(s) }; return c; } } };
const app = { project, beginUndoGroup() {}, endUndoGroup() {}, beginSuppressDialogs() {}, endSuppressDialogs() {}, findMenuCommandId() { return 0; } };
eval(input.script);
console.log(JSON.stringify({ dialogs, alerts, layers: layers.map(l => ({ name: l.name, mode: l.blendingMode, effects: l.effects.map(e => [e.name, e.white.value]) })) }));
"""


@unittest.skipUnless(NODE, "Node.js is not installed")
class ImportScriptTests(unittest.TestCase):
    def run_script(self, formats=("h264",), pick=(), unit=1, **extra):
        config = {"width": 64, "height": 32, "previewFps": 60, "previewFrames": 4, "sourceFps": 60, "name": "x",
                  "times": [0, 1 / 60, 2 / 60, 3 / 60], "timelineSourceIndices": [0, 1, 2, 3],
                  "video": {f: {"multiply": "m", "add": "a"} for f in formats if f != "exr"}}
        if "exr" in formats:
            config["exr"] = {"multiply": "m", "add": "a"}
        script = SCRIPT.read_text(encoding="utf-8-sig").replace("/*__CAPTURE_CONFIG__*/ null", json.dumps(config))
        run = subprocess.run([NODE, "-e", AE], input=json.dumps({"script": script, "pick": list(pick), "unit": unit, **extra}),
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

    def test_cancel_imports_nothing(self):
        self.assertEqual(self.run_script(cancel=True)["layers"], [])


if __name__ == "__main__":
    unittest.main()
