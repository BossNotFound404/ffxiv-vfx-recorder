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
| **0.8.0** | [`dev/0.8.0` 分支](https://github.com/BossNotFound404/ffxiv-vfx-recorder/tree/dev/0.8.0) | 候选版，功能已经做完，作者在国服和国际服实测过 |

0.8.0 能做什么：

- **一键录制**：选特效、调镜头、点一个按钮，自动验证、播放、录制、导出。
- **批量录制**：勾选一批特效自动录完，每个特效用自己的机位；没显示出来的会自动重放。
- **自己播放特效**：不需要 VFXEditor。地面范围可以直接填“几米”，按实战大小播放；支持连线和整套场地机关。
- **从副本录像添加预设**：选一个录像，列出敌人用过的技能、特效、点名和场地机关，勾选后加进预设。
- **素材库**：按分组自动命名、带预览图，可以搜索、核验、补导出、重录、批量删除。
- **多种输出**：H.264 或 ProRes 4444 双视频、EXR 序列、透明 PNG 单帧，附带音效和 After Effects 一键导入脚本。
- **拍摄记录**：每条素材写明镜头、大小和位置，长度用米，画面上的点可以换算成场地坐标。

和 0.7 相比改了什么、怎样升级，见[更新说明](docs/更新说明-0.8.0.md)；做不到什么，见[已知限制](docs/已知限制-0.8.md)。

---

## 怎么用

### 需要准备

- Windows，FF14 的 DX11 客户端（国服、国际服都可以）；
- [卫月 Dalamud](https://dalamud.dev/)（API 15）；
- [ReShade](https://reshade.me/) 6.8.0 **带附加组件的完整版**，或基于它的 AuroraShade；
- [ffmpeg](https://ffmpeg.org/download.html)：生成视频要用，装在常见位置会自动找到；
- 建议：[绿幕插件](https://github.com/BossNotFound404/ffxiv-green-screen)（纯色摄影棚）；
- 可选：VFXEditor。录制器自己播放不了时才用得到。

### 安装

1. 拿到插件包和 `Native` 采集扩展包，两个要用同一版。稳定版在 [Releases](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases)；0.8.0 还没有放上去，可以向作者要测试包，或者用 `tools/build_release.py` 从源码构建（需要 .NET、MSVC 和 Python，见[开发与贡献](CONTRIBUTING.md)）。
2. 插件包完整解压到一个固定的文件夹。在游戏里输入 `/xlsettings`，打开「实验性 › 开发插件位置」，添加里面的 `VfxRecorder.dll`，然后在 `/xlplugins` 里启用。
3. **退出游戏**，把 `FFxivGreenScreenDrawProbe.addon64` 放到 ReShade 所在的游戏目录。
4. 先建一个文件夹用来保存录制的原始数据，放在空间充足的硬盘上。把扩展包里的 `GreenScreenDrawProbe.lab.ini.example` 改名为 `GreenScreenDrawProbe.lab.ini` 放在扩展旁边，在 `ReportDirectory=` 后面填上这个文件夹的完整路径。
5. 进游戏后，在 ReShade 的「附加组件」页确认扩展已经载入。

### 录一个特效

1. 输入 `/vfxrec` 打开录制器，在列表里选特效。没有的用「添加特效…」加进来。
2. 点「播放一次」，把镜头调到整个特效都在画面里。地面范围可以填技能的实际范围。
3. 点「一键录制」，等到提示录好为止，中途不要动镜头和角色。
4. 打开素材文件夹。After Effects 里运行「导入通用特效序列.jsx」；用其他剪辑软件时，把 `multiply` 设为「正片叠底」、`add` 设为「相加」，叠在画面上。

### 录一批特效

在「批量录制」页逐个试播、调好镜头，勾选后点「开始批量录制」，就可以离开了。录制期间游戏不要最小化，不要动镜头和角色。

完整说明：[使用说明](docs/使用说明-0.8.md) · [批量录制](docs/批量录制-0.8.md) · [从副本录像列出特效](docs/回放特效清单-0.8.md) · [素材库](docs/素材库-0.8.md) · [音效](docs/音效-0.8.md) · [透明静态图](docs/透明静态图-0.8.md) · [拍摄记录](docs/拍摄记录-0.8.md)

---

## 仓库里有什么

| 目录 | 内容 |
|---|---|
| `plugin/VfxRecorder` | 卫月插件，就是游戏里看到的面板 |
| `tools/graphics/draw_probe` | ReShade 采集扩展（C++），在游戏绘制时记录数据 |
| `tools/graphics` | 导出工具（Python）：把录到的数据整理成视频、EXR 和 AE 脚本 |
| `docs` | 使用说明；`docs/开发记录` 是 0.3 到 0.8 的旧说明和测试数据 |

## 许可证

本项目原创代码采用 [AGPL-3.0-or-later](LICENSE)，第三方代码见 [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)。游戏名称和游戏素材归各自的权利人所有。
