# 连续四帧硬件回归

本夹具自行生成动画、材质及两套背景。由渲染循环推动三种绘制随帧改变，实际加载与主包配套的原生扩展。采集期间前景不做额外读回；采完后逐个状态重绘，原底的四个层间节点必须与对应的原始报告逐字节匹配。独立背景用于检查最终导出的每帧。

在 x64 Native Tools Command Prompt 使用 Python 3.11、Windows SDK、ReShade 6.8 完整扩展版的 x64 DXGI DLL 和构建所得原生扩展。下文用 `FIXTURE` 代表本目录，用 `OUT` 代表新的本地工作目录。测试程序与源代码、日志及图像均写入该目录。安装源码根目录 requirements.txt 所列的包后可运行数值检查。可选 AE 脚本模拟使用 Node。

~~~text
python FIXTURE/run_burst.py OUT --addon PATH/FFxivGreenScreenDrawProbe.addon64 --reshade PATH/dxgi.dll
DrawReview/VfxDrawReview.exe group-sequence OUT/native/clip-<实际标识>.json -o OUT/sequence
python FIXTURE/check_holdout.py OUT/native/clip-<实际标识>.json OUT/sequence --phase-map OUT/phase-map.json -o OUT/ground-check.json
python FIXTURE/test_sequence.py OUT/native/clip-<实际标识>.json -o OUT/rejections.json
node FIXTURE/test_import_group_sequence.cjs OUT/sequence --packaged
~~~

每个 GPU 状态的独立背景应覆盖全采样区。故意把相邻帧当成当前帧时，检查必须出现超限像素。AE 模拟还检查两套 EXR 的摘要、尺寸和通道、实际脚本、按时切换、丢帧拒绝及回滚。真实游戏试播和在 AE 中目视验收需另外进行。
