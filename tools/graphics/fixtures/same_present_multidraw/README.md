# Same-Present multilayer D3D11 fixture

This fixture tests whether a selected sequence of effect draws can share two linear RGB EXRs while unrelated scene draws remain in their original order. It runs its own small D3D11 process and generates all geometry, shaders and backgrounds locally.

## Run

Use Windows with D3D11 feature level 11.1 hardware, Visual Studio x64 C++ build tools, the Windows SDK and a Python environment with NumPy, OpenEXR and Pillow. From the repository root, pass a new output directory.

```powershell
python tools/graphics/fixtures/same_present_multidraw/run_fixture.py .\multidraw-local-test
```

The command builds and runs a hidden-window GPU fixture, checks the resulting files, and writes `output/results.json`. The raw RGBA binary16 files, compiled shader bytecode and per-draw trace stay in the requested directory. A failed run raises an error. An existing output directory is preserved.

## Evidence

Each of six scenarios has nine actual GPU presents. Within an observed present, the fixture reads back the target before and after each draw. It checks the bound render target, vertex and pixel shaders, blend state, sample mask and scissor rectangle through the D3D11 context. A second patterned background is independently rendered with the original effect and unrelated draws. A separate target-disabled render measures the background with unrelated draws still present.

Three cases should produce the same pair of EXRs byte for byte. Their target families are contiguous, separated by a proved zero-write draw, or separated by a draw whose hardware scissor cannot intersect the preceding targets. In each accepted case, `01-multiply.exr` and `02-add.exr` reconstruct linear RGB as `background × multiply + add`. The files carry float32 RGB channels.

Three further cases must be rejected. An overlapping unrelated draw cannot be moved across the subject, a draw invisible on the reference can become visible on the new ground, and refraction can read a copy of the current scene. The checker also exercises mixed Present IDs, render-target changes, a missing ordinal and a plane borrowed from another take. It compares adjacent planes byte for byte and checks the final output of the same present.

The experiment exercises a single synthetic frame at a time. Target membership and shader dependencies come from its known local source. For game captures, the generic native pair protocol currently records one requested draw per present. Two independently verified draws from different presents cannot establish a single ordered multi-draw scene. General-purpose export requires a complete same-present span, identified targets and intervening operations, independently verified transfers for all selected draws, and evidence that unrelated draws can retain their ordering on a changed background.
