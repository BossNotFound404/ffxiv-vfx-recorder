# 开发与贡献

开发预览使用 Windows 10/11 x64。以下命令均从仓库根目录执行。三个部分可独立构建，离线测试使用程序生成的图像和索引。

## 卫月插件

安装 .NET 10 SDK，准备同一发行版的 Dalamud API 15 程序集目录，其中应含 `Dalamud.dll`、`Dalamud.Bindings.ImGui.dll` 和读取本地 AVFX 所需的 `Lumina.dll`。插件项目默认读取 `%APPDATA%\XIVLauncher\addon\Hooks\dev`，其他位置通过 `DalamudLibPath` 指定。参考构建使用 API 15.0.4.1。[Dalamud 插件开发指南](https://dalamud.dev/plugin-development/getting-started)

```powershell
$api = 'D:\SDK\Dalamud-API15'
dotnet build plugin/VfxRecorder -c Release "-p:DalamudLibPath=$api"
dotnet run --project plugin/fan-sequence-checks -c Release
```

从 `plugin/VfxRecorder/bin/Release/net10.0-windows` 取 `VfxRecorder.dll`、`VfxRecorder.json` 和 `VfxRecorder.deps.json`。游戏内引用的卫月程序集由宿主提供。桥接测试会构造一次临时会话，覆盖令牌不匹配、超时、原始录制保存、整理器报错与导入文件校验。

## 原生采集扩展与旧格式回放器

安装 Visual Studio 的「使用 C++ 的桌面开发」工作负载、MSVC 和 Windows SDK。在上游 v6.8.0 源码包中找到 `include/reshade.hpp`；这一版使用 add-on API 20。构建仅需要上游的完整 `include` 目录。[ReShade v6.8.0 源码包](https://github.com/crosire/reshade/archive/refs/tags/v6.8.0.zip) · [SDK 头文件](https://github.com/crosire/reshade/tree/v6.8.0/include)

在 **x64 Native Tools Command Prompt for Visual Studio** 进入仓库目录，替换第一条命令中的 SDK 目录。生成的采集扩展在 `artifacts\native`，回放器在 `artifacts\replay`。

```bat
tools\graphics\draw_probe\build_addon.cmd "D:\SDK\reshade-6.8.0\include" artifacts\native
tools\graphics\draw_probe\build_replay_draw_packet.cmd artifacts\replay
```

安装 `FFxivGreenScreenDrawProbe.addon64` 时保留原文件名，卫月插件按该名称查找当前进程已加载的扩展。宿主使用支持完整扩展的 ReShade 6.8.0 x64 和 D3D11。录制前的配置与操作见[安装说明](README.md#安装)。本项目的资源识别表仅保存路径、格式、哈希及绘制特征。

## 离线整理器

Windows x64 参考构建使用官方 CPython 3.11.3、NumPy 2.4.6、Pillow 13.0.0、OpenEXR 3.5.5、PyInstaller 6.16.0。安装在独立环境，避免打包时拾取其他应用的同名运行库。以下命令在 PowerShell 中运行。[CPython 3.11.3](https://www.python.org/downloads/release/python-3113/)

```powershell
py -3.11 -m venv .venv
.\.venv\Scripts\python.exe -m pip install -r requirements-build.txt
$env:PYTHONPATH = (Resolve-Path tools/graphics).Path
.\.venv\Scripts\python.exe -X utf8 -m unittest discover -s tools/graphics/fixtures
.\.venv\Scripts\python.exe -m PyInstaller tools/graphics/GreenScreenFanExport.spec
.\.venv\Scripts\python.exe -m PyInstaller tools/graphics/VfxTowerExport.spec
.\.venv\Scripts\python.exe -m PyInstaller tools/graphics/VfxDrawReview.spec
Copy-Item artifacts/replay/replay_draw_packet.exe dist/FanExport/
.\.venv\Scripts\python.exe -c "import sys; from pathlib import Path; sys.path.insert(0, 'tools'); import build_release as b; b.share_runtime([Path('dist') / w for w in b.WORKERS], Path('dist/Tools'))"
.\dist\Tools\GreenScreenFanExport.exe --help
.\dist\Tools\VfxTowerExport.exe --help
.\dist\Tools\VfxDrawReview.exe --help
```

三个工具共用一份 Python 运行库：上面的 `share_runtime` 把三个目录合成 `dist/Tools`，同名文件内容不同时会停下。将完整的 `dist/Tools` 放在插件 DLL 旁，里面有工具、运行库和记录协议版本及工具 SHA-256 的 JSON。保留它的名称和目录结构，插件会在启动工具前核验协议。分发整理器时，请随附 wheel 自带的许可证、PyInstaller 启动器例外、Python 许可证，以及 `docs/windows-export-notices` 的补充声明。在安装包中将补充声明保存为 `third-party/`。

直接从源码整理现有记录时，只需安装 `requirements.txt` 内的依赖，然后运行：

```powershell
.\.venv\Scripts\python.exe -X utf8 tools/graphics/export_fan_ae.py --index 'D:\VfxCaptures\fan.json' --out 'D:\VfxCaptures\fan-AE' --paced-operations
.\.venv\Scripts\python.exe -X utf8 tools/graphics/pack_tower_operations.py 'D:\VfxCaptures\tower.json' 'D:\VfxCaptures\tower-AE'
```

对于旧版中央取样蓝扇记录，把第一条命令的 `--paced-operations` 改成 `--replay-exe artifacts/replay/replay_draw_packet.exe`，保留同一次录制的绘制包及前后像素。

## 提交改动

### 复查陌生 AVFX 的绘制诊断

在 x64 Native Tools Command Prompt 中运行 `tools\graphics\fixtures\check_draw_identity.cmd artifacts\identity-check`，可在 Windows 的 D3D11 软件设备上核对着色器和视图编号、共享深度资源与绑定数量上限。运行前面的托管回归可核对旧版、缺项、混用扩展会话和外形相同的两个候选组。

对于已能通过原始绘制逐字节回放的单笔样本，用回放器的 `--rgb-controls` 输出原混合黑、白、灰、绿及彩色图案。运行 `python tools/graphics/check_rgb_affine.py CONTROL_DIRECTORY` 检验逐通道的“底图 × 增益 + 相加层”。给出 `--original-before` 和 `--original-after` 可以额外对照同帧的原始像素。该工具按底图 Alpha 分开报告，输出固定 Alpha 的单笔 RGB 结果。完整动画、后处理与目标归属需要另外验证。

### 报告问题与变更协议

已保存的原生单笔冻结输入报告可用 `VfxDrawReview.exe conditional-review REPORT -o NEW_DIRECTORY` 复查。工具在原始适配器上回放并比较中央 RGBA16F 的全部字节，通过后发布 `receipt.json`。命令使用相邻、摘要与能力标记相符的回放器。源码提供 [GPU 夹具和离线拒绝测试](tools/graphics/fixtures/conditional_draw/README.md)。

写模板的原始报告使用 `VfxDrawReview.exe stencil-review REPORT -o NEW_DIRECTORY`。此入口同时核对源文件、完整模板状态、预算预检、两次复位回放的颜色与全幅绘制后 D24S8，并从原始字节重新统计颜色和模板的变化。硬件复现及更改动态参考值的回归见[模板诊断夹具](tools/graphics/fixtures/conditional_stencil/README.md)。

连续四帧回归使用自生成的三个活动绘制组，在真实 D3D11 Present 上核对时间、固定几何、整组原底及每帧的独立换底。运行方式见[四帧硬件回归](tools/graphics/fixtures/same_present_sequence/README.md)。测试驱动只随源码提供；操作面板与导出器读取本地采集器封存的文件。

在 Issue 里写明工具版本、特效、分辨率、采样方式、错误文本，标明问题出现在会话识别、采集、整理还是 AE 导入。请用合成样例重现，提交前移除本机路径、会话令牌、游戏文件和第三方安装包。

修改采集或导出协议时，请同步更新原生扩展、卫月解析器、对应的整理器，并用合成数据覆盖拒绝错误输入的路径。涉及实际成像的改动可记录游戏版本、实测步骤、帧数、输出尺寸和 AE 的观察结果。通过该项目提交的原创代码使用 AGPL-3.0-or-later。第三方代码须注明来源及适用条款。
