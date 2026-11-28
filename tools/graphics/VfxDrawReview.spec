# Package the offline reviewer alongside the managed plugin.
from importlib.metadata import distribution
from pathlib import Path
import hashlib
import json
import os
import shutil
import sys
from PyInstaller.utils.hooks import copy_metadata

here = Path(SPECPATH)
datas = [(str(Path(sys.base_prefix) / "LICENSE.txt"), "licenses/python")]
importer = here / "import_group_sequence.jsx"
datas.append((str(importer), "."))
for dependency in ("numpy", "OpenEXR", "Pillow"):
    datas += copy_metadata(dependency)
installer = distribution("pyinstaller")
license_path = installer.locate_file(f"pyinstaller-{installer.version}.dist-info/licenses/COPYING.txt")
datas.append((str(license_path), "licenses/pyinstaller"))
a = Analysis([str(here / "draw_review_main.py")], pathex=[str(here)], datas=datas,
             hiddenimports=["Imath"], excludes=["tkinter", "matplotlib", "pytest", "scipy"])
a.binaries = [item for item in a.binaries
              if not Path(item[0]).name.lower().startswith("api-ms-win-") and Path(item[0]).name.lower() != "ucrtbase.dll"]
pyz = PYZ(a.pure)
exe = EXE(pyz, a.scripts, [], exclude_binaries=True, name="VfxDrawReview", console=True, upx=False)
collect = COLLECT(exe, a.binaries, a.datas, name="DrawReview", upx=False)
folder = Path(collect.name)
replay = folder / "replay_draw_packet.exe"
replay_source = Path(os.environ.get("VFXRECORDER_REPLAY_EXE", here.parent.parent / "artifacts/replay/replay_draw_packet.exe"))
shutil.copyfile(replay_source, replay)
(folder / "draw-review-capabilities.json").write_text(json.dumps({
    "protocol": "draw-pair-review-v1",
    "exeSha256": hashlib.sha256((folder / "VfxDrawReview.exe").read_bytes()).hexdigest(),
    "frozenControlV1": True,
    "conditionalFrozenOriginalV1": True,
    "conditionalFrozenStencilV1": True,
    "textureJoinV1": True,
    "samePresentGroupReviewV1": True,
    "samePresentGroupSequenceV1": True,
    "groupSequenceImporterSha256": hashlib.sha256(importer.read_bytes()).hexdigest(),
    "replayExeSha256": hashlib.sha256(replay.read_bytes()).hexdigest(),
}) + "\n", encoding="utf-8")
