# Writable stencil single-draw fixture

Run from an x64 Visual Studio developer prompt with Python 3.11+, a D3D11 hardware adapter, and the x64 ReShade 6.8.0 add-on runtime. Supply the extracted native add-on and matching standalone replay executable. Choose a new, empty destination path. The fixture starts its own D3D11 test window. It uses no game or project assets.

```powershell
py -3.11 run_stencil.py C:\work\stencil-results --addon C:\build\FFxivGreenScreenDrawProbe.addon64 --reshade C:\sdk\dxgi.dll --replay C:\build\replay_draw_packet.exe
```

The fixture draws into a 2560×1440 RGBA16F surface and displays the result on its own swap chain. It saves independently read original 512×512 color crops and full 2560×1440 packed D24S8 before and after buffers. Cases exercise masked pass, stencil fail, depth fail, a nonzero reference, and a writable stencil view with a read-only depth aspect. Mutating the reference in a private copy leaves the color result unchanged in the stencil-fail case. The verifier must reject the incorrect post-stencil bytes. Other controls substitute the pre-stencil image for the post image, and the original color for the post color.

The 48 MiB limit covers sampled inputs, buffers, the pre-draw depth/stencil attachment, the full post image and packet metadata. The fixture checks both the texture-heavy case and a 24 MiB vertex buffer that pushes the sum over the limit. Both must report zero private input copies. An otherwise eligible draw with depth writes enabled must also be declined. Disabled packet capture must ignore both new arm commands.

The second session uses a typed D24S8 resource. It provides visible empty/playing controls, a scene containing both ordinary and writable-stencil draws and a scene containing the writable-stencil draw alone. Each positive must match the actual color and full post D24S8 bytes twice when replayed on the captured adapter. The first session uses a typeless R24G8 backing texture.

The output index is `results.json`. Original reports and their sidecars are in `native` and `visible`. The selection, viewport, stencil read/write masks, front/back comparison and operations, actual stencil reference, GPU readbacks, and per-case change counts can all be checked from these files. A match describes a draw with its captured inputs and attachment. Independent scene transfer and compositing require separate evidence.

To test the packaged reviewer, run `py -3.11 check_stencil_review.py VfxDrawReview.exe RGB_NEUTRAL_STENCIL_REPORT --positive VISIBLE_STENCIL_REPORT --unsupported OVER_BUDGET_REPORT`. Read the report filenames from the fixture's `results.json` under `shots`. Use `17-stencil` for the RGB-neutral sample, `16-stencil` and `18-stencil` for visible positives, and `bufferBudget` or `textureBudget` for budget refusals. The tool creates temporary copies when checking a forged reference, substituted surface, truncated post image and an edit to the last byte of the full attachment.
