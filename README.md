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
| **0.9.0** | `main` 分支 · [Releases](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases) | 稳定版，作者在国服实测过；国际服只测过较早的开发版 |
| 0.8.1 | [v0.8.1](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases/tag/v0.8.1) | 上一个稳定版，不能做循环 |

能做什么：

- **一键录制**：选特效、调镜头、点一个按钮，自动验证、播放、录制、导出。
- **批量录制**：勾选一批特效自动录完，每个特效用自己的机位；没显示出来的会自动重放。
- **自己播放特效**：不需要 VFXEditor。地面范围可以直接填“几米”，按实战大小播放；支持连线和整套场地机关。
- **从副本录像添加预设**：选一个录像，列出敌人用过的技能、特效、点名和场地机关，勾选后加进预设。
- **素材库**：按分组自动命名、带预览图，可以搜索、核验、补导出、重录、批量删除。
- **做成循环**：地面范围、塔、场地机关这类一直播放的特效，可以做成无缝循环，在 AE 里拖多长都行。
- **多种输出**：H.264 或 ProRes 4444 双视频、EXR 序列、透明 PNG 单帧，附带音效和 After Effects 一键导入脚本。
- **拍摄记录**：每条素材写明镜头、大小和位置，长度用米，画面上的点可以换算成场地坐标。

改了什么、怎样升级，见 [0.9.0](docs/更新说明-0.9.0.md)、[0.8.1](docs/更新说明-0.8.1.md) 和 [0.8.0](docs/更新说明-0.8.0.md) 的更新说明；做不到什么，见[已知限制](docs/已知限制-0.8.md)。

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

要装两样：录制器插件，和放在游戏目录里的采集扩展。插件可以用链接安装，扩展要自己下载。

| [Releases](https://github.com/BossNotFound404/ffxiv-vfx-recorder/releases) 里的文件 | 是什么 | 装在哪 |
|---|---|---|
| `VfxRecorder-v0.9.0-win-x64.zip` | 录制器插件和导出工具。用链接安装的不用下载 | 一个固定的文件夹 |
| `VfxRecorder-Native-v0.9.0-win-x64.zip` | 采集扩展。装过 0.8.0 或 0.8.1 的不用换 | 游戏目录 |

**一、装插件**

用链接安装，以后可以直接在卫月里更新：

1. 在游戏里输入 `/xlsettings`，打开「实验性功能」，在「自定义插件仓库」里填入下面的链接，点右边的加号，再保存。

   ```
   https://raw.githubusercontent.com/BossNotFound404/ffxiv-green-screen/main/repo.json
   ```

2. 输入 `/xlplugins`，搜索 `VFX Recorder` 并安装。绿幕插件也在这个链接里，搜索 `Green Screen`。

插件约 39 MB，卫月最多等 100 秒。网络慢、装不上时改用手动安装：

1. 下载插件包，完整解压到一个固定的文件夹。
2. 在 `/xlsettings` 的「实验性功能 › 开发版插件位置」里添加其中的 `VfxRecorder.dll`，然后在 `/xlplugins` 里启用。

两种方法只用一种。以前手动装过、想改用链接的，先在 `/xlplugins` 里把旧的关掉，再把「开发版插件位置」里的那一行删掉，保存后重开游戏，然后安装。设置、预设和素材都会保留。

**二、装采集扩展**

1. **退出游戏**，把扩展包里的 `FFxivGreenScreenDrawProbe.addon64` 放到游戏目录，和 `ffxiv_dx11.exe` 在一起。升级时先把旧的移到别处备份。
2. 第一次安装时，在空间充足的硬盘上建一个文件夹，用来保存录制的原始数据。把扩展包里的 `GreenScreenDrawProbe.lab.ini.example` 也放到游戏目录，改名为 `GreenScreenDrawProbe.lab.ini`，在 `ReportDirectory=` 后面填上这个文件夹的完整路径。
3. 进游戏后，在 ReShade 的「附加组件」页确认扩展已经载入。录制器面板顶上的「采集扩展」圆点是绿色就可以录了。

扩展包里的 `安装说明.txt` 有更细的步骤，以及怎样升级和卸载。

**三、装摄影棚（建议）**

在纯色棚里录最干净。绿幕插件可以用上面的链接安装；第一次用还要下载棚包生成程序，做法见[绿幕安装说明](https://github.com/BossNotFound404/ffxiv-green-screen/blob/main/docs/install.md)。

想从源码构建的，见[开发与贡献](CONTRIBUTING.md)。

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
