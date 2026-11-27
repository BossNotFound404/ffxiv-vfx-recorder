# VFX Recorder · FF14 特效录制器

把游戏里的一次蓝扇或 m0119 分摊塔地面预览录成可换底的 After Effects 素材。在固定机位录制，工具会保留原始逐帧数据，再把特效拆成相乘、相加两组 EXR。当前版本针对国际服 Windows DX11 客户端和下列两个特效做了识别。

| 特效 | 录制范围 | 交给 AE 的素材 |
| --- | --- | --- |
| 蓝扇 `n4gb_b_g02c0a1` | 全视口，按 60 Hz 采 240 帧，整理器选取含起势和收尾的一轮 | 两组 EXR、覆盖范围 PNG、计时记录、中文导入脚本 |
| 分摊塔 `m0119_trap_01t` | 单独播放选中的地面预览，可设 2–900 帧，默认 4 秒 | 两组按特效范围裁切的 EXR、覆盖范围 PNG、裁切位置和原画幅尺寸 |

### 下载与安装

在 [Releases](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases) 选择同一版本。Windows 10/11 x64 上已有原始录制时，直接下载主包，解压后即可用两个离线整理器。要从游戏新录一次，准备好卫月 API 15、ReShade 6.8.0 完整扩展版和下表的两个 ZIP。[Dalamud](https://github.com/goatcorp/Dalamud) · [ReShade](https://reshade.me/)

| 开发预览包 | 安装位置 |
| --- | --- |
| `VfxRecorder-v0.1.0-preview.1-win-x64.zip` | 完整解压到独立目录。打开 `/xlsettings` → 实验性 → 开发插件位置，添加 `VfxRecorder.dll`，在 `/xlplugins` 中启用。保留 DLL 旁的 `FanExport` 和 `TowerExport`。 |
| `VfxRecorder-Native-v0.1.0-preview.1-win-x64.zip` | 将 `FFxivGreenScreenDrawProbe.addon64` 放入 ReShade 的扩展搜索目录，并在同目录按下文配置报告位置。重新启动客户端，在 ReShade 的 Add-ons 页确认扩展已载入。 |

在本机固定磁盘新建一个可写目录，用于保存原始录制。下面以 `D:\VfxCaptures` 为例。用 UTF-8 将以下内容保存为采集扩展旁的 `GreenScreenDrawProbe.lab.ini`，把 `ReportDirectory` 换成刚建好的目录的绝对路径。使用配置文件时，启动环境应清除手动调试时设置过的 `GREEN_SCREEN_DRAW_REPORT`。

```ini
[Capture]
ReportDirectory=D:\VfxCaptures
FanCast=1
WholeTower=1
DrawPacket=0
```

### 录一段特效

1. 登录角色，固定机位，让要录的特效完整落在画面里。录分摊塔时只播放 `vfx/omen/eff/m0119_trap_01t.avfx` 的地面预览。相同素材的多个实例会影响绘制识别。可用 1920 × 1080 起步，塔的单边上限是 3072 像素，总面积上限是 4,194,304 像素。
2. 输入 `/vfxrec`。蓝扇点「录制蓝扇」，塔选时长或固定帧数，再点「录制分摊塔」。等界面出现「已发出采集请求」后开始施放或播放，前后各留空场。窗口负责向本次游戏会话提交请求。
3. 录制结束后点「打开 AE 素材目录」。面板也能打开原始录制目录、复制原始索引路径，或在整理失败后重试。请一起保存索引 JSON 和它引用的逐帧文件。

若提示找不到采集扩展，检查本次启动的 DX11 客户端、扩展文件名和 Add-ons 页。若已载入却找不到镜头，检查配置目录里是否出现本次的 `*.ready.json`。蓝扇全画幅需要 `fanSequencePaced60Supported` 和相邻的完整 `FanExport`；塔需要 `towerGroundPaced60Supported`。蓝扇也兼容旧的中央采样格式。需要重录这种旧格式时，把配置中的 `DrawPacket` 设为 `1` 后重启客户端；整理它需要原始绘制包和主包附带的回放器。

### 导入 After Effects

- **蓝扇**　在 AE 中选择「文件 → 脚本 → 运行脚本文件」，打开输出目录里的 `导入蓝扇序列.jsx`。在生成的合成中替换底图，按记录的节奏播放。
- **分摊塔**　按 60 fps 导入 `01-multiply` 和 `02-add` 两个 EXR 序列。按 `sequence.json` 的 `width`、`height` 建合成，在底图上依次叠加「相乘」和「相加」图层。两层位置取 `cropPlacement.centerX`、`centerY`，缩放 100%。若 `previewGrid.missingScheduleSlots` 有值，按 `timelineSourceIndices` 里从零起算的源帧序号，对两层使用相同的时间重映射，在缺采时点保持前一帧。`coverage` 用于核对影响范围。两组数值来自线性场景颜色，游戏后处理可能改变最终辉光。

已有原始录制可在主包解压目录打开 PowerShell，选择一个新的输出目录。

```powershell
.\FanExport\GreenScreenFanExport.exe --index 'D:\VfxCaptures\fan.json' --out 'D:\VfxCaptures\fan-AE' --paced-operations
.\TowerExport\VfxTowerExport.exe 'D:\VfxCaptures\tower.json' 'D:\VfxCaptures\tower-AE'
```

蓝扇索引的 `samplingMode` 为 `paced_qpc` 时使用上面的命令。对于早期 `fan-native-sequence-v1` 索引，省略 `--paced-operations`。

面板还提供「RenderDoc 单帧（实验）」。在已经启用 RenderDoc 应用内 API 的会话中，点「记录一帧游戏绘制」即可保存一份 RDC，再从界面打开其目录。这项独立功能用于检查一帧的绘制。[RenderDoc 应用内 API](https://renderdoc.org/docs/in_application_api.html)

### 源码、构建与许可

`plugin/VfxRecorder` 是卫月面板和会话协议，`tools/graphics/draw_probe` 是本项目的原生采集扩展和旧格式回放器，`tools/graphics` 包含两个离线整理器和 AE 导入脚本。使用上游 ReShade SDK 可重建原生组件，Windows 构建步骤及合成数据测试见[开发与贡献](CONTRIBUTING.md)。

本项目原创程序采用 AGPL-3.0-or-later。分发所含第三方代码、运行库时应一并保留相应的声明。游戏名称及游戏素材归各自权利人所有。[项目许可证](LICENSE) · [第三方声明](THIRD-PARTY-NOTICES.txt) · [整理器运行库声明](docs/windows-export-notices/README.txt)
