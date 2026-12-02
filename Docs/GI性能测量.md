# 教室 GI 性能测量

## Unity Profiler

1. 打开 `Assets/Scenes/GIScene.unity`，进入播放模式，将 Game 视图设为 1920×1080。
2. 按 `F1` 打开面板，选中 Medium 或 High。按住鼠标右键，在教室内移动相机以采集运动帧。
3. 打开 **Window → Analysis → Profiler**，在模块菜单启用 **GPU Usage**。在目标选择器中选中当前 Editor，把录制切换到 Play Mode。
4. 录制一段相机运动，选中稳定帧或尖峰帧，在 GPU 层级中展开 `Dynamic diffuse GI`。用 CPU Usage 对照同一帧，确认尖峰是否来自主线程的场景更新、提交或同步。

## 批处理消融

通过 `GiGapValidation.RunPassTimings` 在主项目运行 D3D11 批处理。报告写入 `Artifacts/GiPassTimings/report.txt`。相机在同一个体积单元内运动，每个配置计时三轮，每轮 24 帧，并取三轮平均耗时的中位数。

报告中的耗时包括场景渲染和 GPU 同步回读。用同一轮的全功能结果减去某项关闭后的结果，可估计该项在当前配置中的开销。整帧开销以全功能和关闭 GI 的差值为准。
