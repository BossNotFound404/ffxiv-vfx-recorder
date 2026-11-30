# PyInstaller spec for the optional Windows exporter shipped beside the plugin.
from pathlib import Path
import hashlib
import json
import os
import shutil
import sys
from PyInstaller.utils.hooks import copy_metadata

here = Path(SPECPATH)
data = [(str(here / "fan_sequence_import.jsx"), "."), (str(Path(sys.base_prefix) / "LICENSE.txt"), "licenses/python")]
# 0.7: generic importer and the AE template that carries "Interpret As Linear Light: Off".
data.append((str(here / "generic_sequence_import.jsx"), "."))
for name in ("exr-linear-off-template.aep", "exr-linear-off-template.exr"):
    if (here / "ae" / name).is_file():
        data.append((str(here / "ae" / name), "ae"))
for dependency in ("numpy", "OpenEXR", "Pillow"):
    data += copy_metadata(dependency)
from importlib.metadata import distribution
boot_license = distribution("pyinstaller").locate_file("pyinstaller-" + distribution("pyinstaller").version + ".dist-info/licenses/COPYING.txt")
data.append((str(boot_license), "licenses/pyinstaller"))

a = Analysis([str(here / "export_fan_ae.py")], pathex=[str(here)],
             datas=data, hiddenimports=["Imath"], excludes=["tkinter", "matplotlib", "pytest", "scipy"])
# Windows 10/11 supplies its Universal CRT. Avoid redistributing copies
# discovered on the build machine through PATH or another installed application.
def system_crt(entry):
    name = Path(entry[0]).name.lower()
    return name.startswith("api-ms-win-") or name == "ucrtbase.dll"

a.binaries = [entry for entry in a.binaries if not system_crt(entry)]
pyz = PYZ(a.pure)
exe = EXE(pyz, a.scripts, [], exclude_binaries=True, name="GreenScreenFanExport", console=True, upx=False)
collect = COLLECT(exe, a.binaries, a.datas, name="FanExport", upx=False)
bundle = Path(collect.name)
replay_source = Path(os.environ.get("VFXRECORDER_REPLAY_EXE", here.parent.parent / "artifacts/replay/replay_draw_packet.exe"))
shutil.copyfile(replay_source, bundle / "replay_draw_packet.exe")
(bundle / "fan-export-capabilities.json").write_text(json.dumps({
    "protocol": "fan-paced-operation-export-v2",
    "autoStartPreroll": True,
    "manualReviewV1": True,
    "exeSha256": hashlib.sha256((bundle / "GreenScreenFanExport.exe").read_bytes()).hexdigest(),
}) + "\n", encoding="utf-8")
