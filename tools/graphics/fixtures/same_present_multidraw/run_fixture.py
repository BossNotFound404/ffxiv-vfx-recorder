"""Generate all inputs locally, run the D3D11 fixture and inspect its real FP16 outputs."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys

sys.dont_write_bytecode = True
from analyze import validate_hardware_run


def compiler_environment():
    env = os.environ.copy()
    env.pop("MULTIDRAW_VCVARS", None)
    if shutil.which("cl.exe") and env.get("VSCMD_ARG_TGT_ARCH", "").lower() in {"amd64", "x64"}:
        return env
    where = Path(os.environ["ProgramFiles(x86)"]) / "Microsoft Visual Studio" / "Installer" / "vswhere.exe"
    if not where.is_file():
        raise RuntimeError("Use an x64 Visual Studio developer prompt with the C++ build tools and Windows SDK installed.")
    found = subprocess.run([str(where), "-latest", "-products", "*", "-requires",
                            "Microsoft.VisualStudio.Component.VC.Tools.x86.x64", "-utf8", "-find",
                            r"VC\Auxiliary\Build\vcvars64.bat"], check=True, capture_output=True, encoding="utf-8-sig")
    scripts = found.stdout.strip().splitlines()
    if not scripts or not Path(scripts[0]).is_file():
        raise RuntimeError("Visual Studio could not locate the x64 C++ toolchain.")
    env["MULTIDRAW_VCVARS"] = scripts[0]
    return env


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New output directory for the build, native captures and EXR pairs")
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("This native D3D11 fixture requires Windows.")
    out = args.output.resolve()
    if out.exists():
        parser.error("Choose a new output directory.")
    env = compiler_environment()
    out.mkdir(parents=True)
    env["TEMP"] = env["TMP"] = str(out / "temp")
    (out / "temp").mkdir()
    source = Path(__file__).resolve().parent
    for name in ("fixture.cpp", "fixture.hlsl", "build.cmd"):
        shutil.copyfile(source / name, out / name)
    subprocess.run([env["COMSPEC"], "/d", "/c", "build.cmd"], cwd=out, env=env, check=True, timeout=120)
    rendered = subprocess.run([str(out / "fixture.exe")], cwd=out, env=env,
                              capture_output=True, text=True, errors="replace", timeout=120)
    if rendered.returncode:
        raise RuntimeError(f"Native D3D11 fixture exited with {rendered.returncode}. {rendered.stderr.strip()}")
    adapter = rendered.stdout.strip()
    if not adapter.startswith("Hardware fixture adapter:"):
        raise RuntimeError("Missing native adapter identity.")
    result = validate_hardware_run(out, adapter)
    for case in result["cases"]:
        decision = "accepted" if case["admitted"] else "rejected"
        error = case["singleEffectOverUnderlay"]["maxLinearRgbError"]
        print(f'{case["case"]:>12}  {decision:>8}  max RGB error {error:.6f}')
    print(out / "output" / "results.json")


if __name__ == "__main__":
    main()
