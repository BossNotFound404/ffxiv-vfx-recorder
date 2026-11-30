# 同一帧多标识采集的硬件回归测试

此测试使用一个 320 × 180 的本地 D3D11 程序，渲染裂纹、加法亮点及烟层。它实际加载原生扩展，向扩展发出请求，再核对局部 FP16 读回、冻结包及私有回放。测试程序自行生成全部背景、着色器和材质，可以在未安装游戏的机器上运行。

## 准备

使用支持 D3D11 feature level 11.1 的 Windows x64 设备，准备 Visual Studio 的 x64 C++ 构建工具、Windows SDK、64 位 Python 3.10 或更高版本，以及支持 add-on 的 ReShade 6.8.0 x64 DXGI DLL。Python 仅使用标准库。所有命令在 x64 Native Tools Command Prompt 中从源码根目录执行。

已经具有同一版本的 `FFxivGreenScreenDrawProbe.addon64` 和 `replay_draw_packet.exe` 时，可以直接运行下面的测试命令。要从源代码生成这两个文件，请把下面的 `deps\reshade-sdk\include` 替换为 ReShade 6.8.0 SDK 中包含 `reshade.hpp` 的目录。

```cmd
tools\graphics\draw_probe\build_addon.cmd deps\reshade-sdk\include build\multikey
tools\graphics\draw_probe\build_replay_draw_packet.cmd build\multikey
```

## 运行

将示例中的 `deps\ReShade64.dll` 换为准备好的 ReShade DXGI DLL 路径，选择一个尚未存在的本机输出目录。

```cmd
python tools\graphics\fixtures\same_present_multikey\run_fixture.py results\multikey --reshade deps\ReShade64.dll --addon build\multikey\FFxivGreenScreenDrawProbe.addon64 --replay build\multikey\replay_draw_packet.exe
```

程序会在输出目录中编译测试窗口、创建两个独立会话并生成 `results.json`。会话内的测试程序以 `ffxiv_dx11.exe` 命名，以触发扩展已有的进程名检查。全部配置、原生报告、原始图像和包都写入新目录。若等待第一份就绪标记超时，请查看对应会话目录中的 `ReShade.log` 和 `stderr.txt`。

## 结果

正例从同一次 Present 中采集三笔绘制，再在另一张真实纹理覆盖的地面上绘制同样三笔。测试逐字节核对两个背景上各笔的前后读回，并把每个私有包单独回放在实际第二背景上，核对 GPU 独立渲染的结果。还会把三笔局部转换合成一次，要求两个背景间全部 57,600 个像素显色不同，最终最大线性 RGB 误差小于 0.002。

反例覆盖插入其他绘制、插入不改变最终字节的往返复制、混用 RT、可变场景纹理、不可变纹理超过单笔 8 MiB 限额、四笔匹配上限、畸形指令、跨会话标识、禁用私有包，以及原有单标识和序号采集。原生报告的 `transferVerified` 在所有情形中保持为 `false`。独立的同帧换底验证结果在 `results.json` 的 `heldOut` 字段中，仅适用于此测试场景。

## 可选的合组 EXR 复验

完成上述硬件测试后，可在装有项目 `requirements.txt` 中 NumPy 和 OpenEXR 的 Python 环境中调用发布包内的 `DrawReview\VfxDrawReview.exe`。使用上一步的同一个回放程序，选择另一个新输出目录。示例中的 `release` 为已解压的主包目录。

```cmd
python tools\graphics\fixtures\same_present_multikey\check_group_export.py results\multikey\results.json results\group-export --review release\DrawReview\VfxDrawReview.exe --replay build\multikey\replay_draw_packet.exe
```

脚本先调用 `group-review` 导出乘法、加法两张 EXR，再用命令输出的回执 SHA‑256 调用 `--audit`，重新核对原报告、逐笔对照和 EXR。最后按像素计算第二张真实背景乘以乘法图层、加上加法图层的结果，与三笔连续绘制在该背景上的 GPU 输出比较。数值结果保存在 `checked-group-export.json`，两张 EXR 和原始回执在 `group-review` 子目录中。独立变更背景的实测仅来自此受控样例；常规采集回执仍只记录其自身拥有的证据。
