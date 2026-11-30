# Conditional single-draw hardware fixture

This Windows fixture uses authored HLSL, two independently rendered backgrounds, an immutable tint, a writable scene-color texture and a 2560 × 1440 D24S8 target. The completed FP16 render is also shown on the local swapchain. No game files or game process are involved. The temporary test executable is named for the recorder's supported host.

In an x64 Visual Studio developer command prompt with the Windows SDK, Python 3.11 or newer, a hardware D3D11 adapter, and the official 64-bit ReShade DXGI DLL with add-on support, run the following command in this directory. Supply the actual paths of your locally built or released components and a new writable output directory.

```cmd
py -3.11 -B run_fixture.py NEW_OUTPUT --addon PATH_TO_ADDON --reshade PATH_TO_DXGI_DLL --replay PATH_TO_REPLAY_EXE
```

The runner builds an isolated local host, exercises enabled and disabled profiles, and writes `results.json`. Its `shots` entries give the original report filenames in `enabled`. Expect a few hundred MiB of local evidence. The tests cover two stable empty and two stable playing swapchain captures, actual keyed RGB witnesses followed by conditional requests, stencil and budget refusals with their inventories, an ordinal request, missing selectors, and a strict baseline. The independent renders and the saved native crops must match byte for byte. Each of the two scenes and a vertex-texture control must reproduce all 2,097,152 baseline RGBA bytes. Finally, the fixture verifies that freezing the original scene-color input changes the result on the independently rendered second background.

Run the packaged reviewer on the generated reports from PowerShell in the fixture's source directory. Substitute your paths for the first two values.

```powershell
$sample = Resolve-Path NEW_OUTPUT
$reviewer = Resolve-Path PATH_TO_VFXDRAWREVIEW_EXE
$shots = (Get-Content -Raw -Encoding utf8 "$sample/results.json" | ConvertFrom-Json).shots
function ReportPath($name) { Join-Path "$sample/enabled" $shots.$name }
py -3.11 -B check_offline.py $reviewer (ReportPath sceneDiagnostic) --positive (ReportPath alternateDiagnostic) --positive (ReportPath vertexDiagnostic) --unsupported (ReportPath stencilDiagnostic) --unsupported (ReportPath budgetDiagnostic) --unsupported (ReportPath strictRefusal)
```

The checker tests altered identities, source digests, GPU bindings, a rehashed packet header and a rehashed wrong after pixel, as well as protection for an existing receipt. It writes mutation inputs in a temporary directory.
