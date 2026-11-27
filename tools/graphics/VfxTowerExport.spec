# Build with the same Python environment as the fan export backend.
from importlib.metadata import distribution
from pathlib import Path
import hashlib
import json
import sys
from PyInstaller.utils.hooks import copy_metadata

here = Path(SPECPATH)
data = [(str(here / "tower_sequence_import.jsx"), "."),
        (str(Path(sys.base_prefix) / "LICENSE.txt"), "licenses/python")]
for name in ("numpy", "OpenEXR", "Pillow"):
    data += copy_metadata(name)
pyinstaller = distribution("pyinstaller")
license_path = pyinstaller.locate_file("pyinstaller-" + pyinstaller.version + ".dist-info/licenses/COPYING.txt")
data.append((str(license_path), "licenses/pyinstaller"))

a = Analysis([str(here / "pack_tower_operations.py")], pathex=[str(here)], datas=data,
             hiddenimports=["Imath"], excludes=["tkinter", "matplotlib", "pytest", "scipy"])
# Windows 10/11 supplies its Universal CRT. Avoid redistributing copies
# discovered on the build machine through PATH or another installed application.
def system_crt(entry):
    name = Path(entry[0]).name.lower()
    return name.startswith("api-ms-win-") or name == "ucrtbase.dll"

a.binaries = [entry for entry in a.binaries if not system_crt(entry)]
pyz = PYZ(a.pure)
exe = EXE(pyz, a.scripts, [], exclude_binaries=True, name="VfxTowerExport", console=True, upx=False)
collect = COLLECT(exe, a.binaries, a.datas, name="TowerExport", upx=False)
bundle = Path(collect.name)
capabilities = {"protocol": "tower-paced-operation-export-v1",
                "manualReviewV1": True,
                "exeSha256": hashlib.sha256((bundle / "VfxTowerExport.exe").read_bytes()).hexdigest()}
(bundle / "tower-export-capabilities.json").write_text(json.dumps(capabilities) + "\n", encoding="utf-8")
