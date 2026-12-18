# VFX Recorder · FF14 特效录制器

**一句话：**把 FF14 里的技能和机制特效单独“抠”出来，导出成能直接叠在攻略视频上的素材。

不用绿幕抠像，也没有抠绿留下的毛边。录制器在游戏绘制画面的那一刻，记下选中的特效对画面做了什么：哪里被压暗，哪里在发光。导出时分成两层：

- **相乘层**：特效让背景变暗、变色的部分；
- **相加层**：特效自己发出的光。

在剪辑软件里把相乘层设为“正片叠底”、相加层设为“相加”，叠在任意画面上，就能还原出特效。配合同作者的[绿幕插件](https://github.com/BossNotFound404/ffxiv-green-screen)搭一个纯色摄影棚，录起来更方便。

---

## 现在做到哪一步

| 版本 | 在哪里 | 状态 |
|---|---|---|
| **0.7.0** | `main` 分支 · [Releases](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases) | 稳定版，已发布 |
| **0.8.0-dev** | [`dev/0.8.0` 分支](https://github.com/BossNotFound404/ffxiv-vfx-recorder/tree/dev/0.8.0) | 开发中，作者在国服和国际服实测过 |

### 0.8.0-dev 已完成，并在游戏里测过

- **任何特效都走同一套流程**：选特效 → 游戏内验证 → 选要录的绘制 → 录制 → 导出。以前只支持蓝扇和分摊塔，现在任意 `.avfx` 都可以录。
- **导出格式**：H.264 或 ProRes 4444 双视频，或 EXR 序列，附带 After Effects 一键导入脚本。
- **同帧参考画面**：录制时可以同时保存游戏原画面，用来自动核对图层是否准确。实测分摊塔、蓝扇的核对结果都没有差异。
- **素材库**：导出的素材按预设分组、自动命名，例如 `素材库/绝伊甸/蓝扇形_20261216-2245/`，并附一张透明底预览图。
- **透明 PNG 单帧**：任选一帧导出透明图，可以用在 XivPlan 等攻略图里。
- **快捷键开始和停止录制**。
- **更安全的补导出**：已有的文件不会被直接覆盖，中途失败能恢复原样。

### 刚做完，还没在游戏里测

- **在面板里直接播放特效**：通过 VFXEditor 播放所选特效，可以播放一次或循环播放，不用打开 VFXEditor 的窗口。播放位置（脚下、自身、目标）会记在预设里。
- **素材库标签页**：按分组列出所有素材，显示预览图，可以搜索，并在这里核验、补导出、导出静态图。

## 接下来要做

1. **裁切**：在素材库里给录好的素材剪掉首尾空白。
2. **给旧录制补名字**：早期录的素材没有名字，按预设补上。
3. **整理两个插件的面板**：录制器和绿幕的按钮重新分组，减少翻找。
4. **减少对其他插件具体版本的依赖**：现在绿幕和这些插件绑得较紧，它们一更新就可能失效。
5. **0.8.0 正式发布**：发布前再做一次独立代码审查。
6. **研究中，暂缓**：不依赖 VFXEditor、由录制器自己播放特效。可行，但游戏每次更新都要跟着改，风险较高。

---

## 怎么用

### 需要准备

- Windows，FF14 的 DX11 客户端（国服、国际服都可以）；
- [卫月 Dalamud](https://dalamud.dev/)（API 15）；
- [ReShade](https://reshade.me/) 6.8.0 **带附加组件的完整版**，或基于它的 AuroraShade；
- 可选：**VFXEditor**（在面板里播放特效）、[绿幕插件](https://github.com/BossNotFound404/ffxiv-green-screen)（纯色摄影棚）。

### 安装（稳定版 0.7.0）

1. 在 [Releases](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases) 下载插件包和 `Native` 采集扩展包。
2. 插件包完整解压到一个固定的文件夹。在游戏里输入 `/xlsettings`，打开「实验性 › 开发插件位置」，添加里面的 `VfxRecorder.dll`，然后在 `/xlplugins` 里启用。
3. **退出游戏**，把 `FFxivGreenScreenDrawProbe.addon64` 放到 ReShade 所在的游戏目录。照 [`docs/release/GreenScreenDrawProbe.lab.ini.example`](docs/release/GreenScreenDrawProbe.lab.ini.example) 写一份 `GreenScreenDrawProbe.lab.ini` 放在旁边，在里面填好保存录制的文件夹。
4. 进游戏后，在 ReShade 的「附加组件」页确认扩展已经载入。

开发版目前没有放到 Releases。想试用的话，可以向作者要测试包，或者用 `tools/build_release.py` 从源码构建（需要 .NET、MSVC 和 Python）。

### 录一段特效（0.8.0-dev）

1. 输入 `/vfxrec` 打开录制器。**选特效**：先选分组，再选预设。预设可以自己添加，也可以导入别人分享的 JSON。
2. **验证**：固定镜头，按提示先采空场，再播放特效采样。录制器会找出这个特效实际画了哪几笔。
3. **选绘制**：一般保持默认勾选即可。
4. **录制**：点「开始录制」或按快捷键，特效播完再按一次停止。
5. **导出**：自动导出到素材库。在 After Effects 里运行目录中的「导入通用特效序列.jsx」；用其他剪辑软件时，按「导入说明.txt」叠加两个视频。

完整的操作说明见 [`docs/`](docs/)，其中 [通用录制](docs/通用录制-0.7.md) 和 [素材库](docs/素材库-0.8.md) 最常用。更早的技术细节见 [详细说明](docs/详细说明.md)。

---

## 仓库里有什么

| 目录 | 内容 |
|---|---|
| `plugin/VfxRecorder` | 卫月插件，就是游戏里看到的面板 |
| `tools/graphics/draw_probe` | ReShade 采集扩展（C++），在游戏绘制时记录数据 |
| `tools/graphics` | 导出工具（Python）：把录到的数据整理成视频、EXR 和 AE 脚本 |
| `docs` | 使用说明和设计记录 |

## 许可证

本项目原创代码采用 [AGPL-3.0-or-later](LICENSE)，第三方代码见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。游戏名称和游戏素材归各自的权利人所有。
