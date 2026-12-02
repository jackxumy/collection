# 教室动态全局光照（Dynamic GI）改进任务书

> **读者**：接手本项目 GI 改进工作的 AI 编码代理（以及审阅它的工程师）。
> **用法**：把本文件整体作为任务提示词交给执行模型。执行模型必须先完整阅读第 0–5 节，再按第 7 节的工作包顺序推进；每完成一个工作包，按第 8 节格式汇报并等待确认。
> **状态基线日期**：2026-12-02。若代码与本文描述不一致，以代码为准，并在汇报中指出差异。

---

## 0. 你的角色与目标

你是一名图形渲染工程师，负责把 Unity 2022.3 + URP 14 项目中自研的教室动态 GI 系统提升到“工业级”：

1. **运动稳定**：相机移动时不出现马赛克、闪烁、整体亮度跳变（当前最紧迫的用户问题）。
2. **精度可信**：与仓库内置的路径追踪参考对比，偏差和误差在目标范围内。
3. **性能可控**：每个 Pass 有可测的 GPU 开销和预算。
4. **动态鲁棒**：移动物体、改光源、相机漫游不出现卡顿尖峰或拖影。

**原则：先测量，后修改，再验收。** 没有测量数据支持的“优化”一律不算完成。每个改动必须给出“改前 / 改后”的同一指标对比。

---

## 1. 硬性规则（必须遵守）

### 1.1 不可违反

1. **不要创建项目镜像或验证副本**（不要复制出 `.Verification` 之类的目录）。只在主项目 `E:\unityworks\collection` 上运行批处理验证。
2. **运行 Unity 批处理前确认没有 Unity 进程占用本项目**（检查方法见 2.2）。若被占用，停止并请用户关闭 Editor，**不要结束用户的 Unity 进程，不要删除锁文件**。
3. **不要修改项目级共享设置**来“修好”教室：`ProjectSettings/*`、`Assets/Settings/URP-*.asset` 是海洋场景等共用的。需要教室专用的渲染参数时，按 `ClassroomShadowSettings` 的方式“在本相机渲染期间临时覆盖、渲染后恢复”。
4. **每次批处理运行后执行** `git status --short ProjectSettings Assets/Settings`。若出现本次任务之外的新修改，说明运行写入了项目设置，必须排查并用 `git checkout -- <文件>` 还原（仅还原你造成的修改；先确认该文件在任务开始时是干净的）。
5. **不要提交（commit）**，除非用户明确要求。
6. **路径追踪参考模式（`referenceMode` / `DYNAMIC_GI_REFERENCE`）是校准基准**：任何新功能都必须在参考模式下被跳过或保持无影响，否则所有精度数据作废。
7. **场景文件**：只允许通过 Unity API（编辑器脚本 + `EditorSceneManager.SaveScene`）修改 `Assets/Scenes/GIScene.unity`。修改前先把场景复制备份到 `%TEMP%`，并在汇报中写明备份路径。
8. **一次只改一个变量**：每个工作包内部的子步骤分别测量，不要把多个改动合在一起再测。

### 1.2 编辑文件时的注意事项（本项目踩过的坑）

- 大多数 `.cs/.shader/.hlsl/.compute` 是 **CRLF** 行尾，少数是 LF。编辑前用 `file <路径>` 查看，保持原有行尾。
- **不要用 `sed -i` 修改 CRLF 文件**（Git Bash 下会把整个文件改成 LF）。
- **不要用 bash heredoc 写包含 `\n` 转义的源码**（heredoc 会把 `\n` 变成真实换行，导致 C# 字符串断行编译失败）。优先使用编辑工具做精确替换；需要批量补丁时，把 Python 脚本写入临时文件再执行。
- 修改后不要重复读取同一文件“确认”；以编译 / 验证结果为准。

---

## 2. 环境与验证工具

### 2.1 基本信息

| 项 | 值 |
|---|---|
| 项目根目录 | `E:\unityworks\collection` |
| Unity | 2022.3.62f3，`D:\unity\unity\2022.3.62f3\Editor\Unity.exe` |
| 渲染 | URP 14，Forward，D3D11（批处理默认后端） |
| GPU（测量机） | NVIDIA GeForce RTX 4060 Laptop |
| 场景 | `Assets/Scenes/GIScene.unity`，主相机 `Main Camera`（带 `DynamicGlobalIllumination`、`ClassroomShadowSettings`、`ClassroomFlyCamera` 等组件） |
| 验证脚本 | `Assets/GI/DynamicGI/Editor/GiGapValidation.cs` |

### 2.2 检查 Unity 是否占用项目（PowerShell）

```powershell
Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" | ForEach-Object { $_.ProcessId; $_.CommandLine }
```

若命令行含 `-projectPath ... E:\unityworks\collection`（或用户的交互式 Editor 打开了本项目），不要启动批处理。

### 2.3 启动批处理验证（固定写法）

在 Git Bash 中：

```bash
LOG="E:\\unityworks\\collection\\Artifacts\\GiGap-$(date +%Y%m%d-%H%M%S).log"
powershell -NoProfile -Command "\$p = Start-Process -FilePath 'D:\unity\unity\2022.3.62f3\Editor\Unity.exe' -ArgumentList @('-batchmode','-quit','-projectPath','\"E:\unityworks\collection\"','-executeMethod','GiGapValidation.Run','-logFile','\"$LOG\"') -WindowStyle Hidden -PassThru; \$p.WaitForExit(); 'exit ' + \$p.ExitCode"
grep -h "GI_GAP_VALIDATION_OK\|Exception\|error CS" "$LOG" | head
cat E:/unityworks/collection/Artifacts/GiGap/report.txt
```

要点：

- **不要加 `-nographics`**（需要 GPU 渲染）。
- 用 `Start-Process` + `WaitForExit()`；`Start-Process -Wait` 可能因子编译进程而挂起。
- 长时间运行请放到后台执行，完成后再读取结果，不要轮询睡眠。
- 日志里 `NotSupportedException: Delegates cannot be marshalled...` 是 Unity 批处理退出时的已知噪声，可忽略。
- Shader 编译错误只会通过验证脚本打印的 `GI_GAP_SHADER_MESSAGE` 行暴露；`warning` 级别的 “potentially uninitialized variable” 是已有遗留警告，不要把它当作新问题，但不要新增警告。

### 2.4 现有验证入口

| 入口 | 用时 | 成功标记 | 输出 | 用途 |
|---|---|---|---|---|
| `GiGapValidation.Run` | 约 7 分钟 | `GI_GAP_VALIDATION_OK` | `Artifacts/GiGap/report.txt` + PNG | 全量：GI 开关、天空 / 反射重复计算、开销、动态物体、Cluster、**路径追踪参考对比**、屏幕探针变体 |
| `GiGapValidation.RunFlicker` | 约 2 分钟 | `GI_FLICKER_OK` | `Artifacts/GiFlicker/report.txt`、`flicker-heat.png`（红色 = 萤火虫） | 静态视角闪烁 / 萤火虫普查，按 GI 组成部分归因 |
| `GiGapValidation.RunShadowCloseup` | 约 1 分钟 | `GI_SHADOW_OK` | `Artifacts/GiShadow/*.png` | 保存视角放大 2.5 倍的阴影 / GI 变体对比图 |

其余要点：

- 测量分辨率 960×540，保存的 Main Camera 位姿，后处理关闭，线性 HDR 回读；**云层已冻结**（`SkyEnvironment.cloudSpeed = 0`，否则窗外天光随时间变化）。
- `report.txt` 中 `[Reference] <名称>: mean bias X, relative RMSE Y, worst 1/16-screen tile bias Z` 的含义：只对 GI 部分（indirect-only、关闭反射）与 8 次反弹路径追踪参考比较的平均偏差、相对均方根误差、16 宫格中最差格的偏差。
- `MeasureScreenProbes` 末尾有 `per-pixel rays again (state check)`：它必须与开头的 `per-pixel rays` 基本一致（±0.5%）。若不一致，说明有状态泄漏（见 5.1），所有后续数据作废。
- 批处理中的毫秒数包含回读同步，只能做同一次运行内的相对比较；不同运行之间波动可达 ±30%。

### 2.5 结果是否可信的检查清单

每次运行后逐项确认：

1. 日志含成功标记，退出码 0，无 `error CS`、无新的 `GI_GAP_SHADER_MESSAGE ... error`。
2. `report.txt` 的修改时间是本次运行。
3. 状态检查行与第一行一致。
4. `git status --short ProjectSettings Assets/Settings` 无新增修改。

---

## 3. 系统结构（代码地图）

### 3.1 文件职责

| 文件 | 行数 | 职责 |
|---|---|---|
| `Assets/GI/DynamicGI/DynamicGlobalIllumination.cs` | 55 | 相机组件：全部 GI 参数（见 3.4） |
| `Assets/GI/DynamicGI/DynamicGIRendererFeature.cs` | 376 | URP Renderer Feature：分配资源、设置全局变量、按顺序执行各 Pass（见 3.2） |
| `Assets/GI/DynamicGI/DynamicGI.shader` | 514 | 全屏 Pass：0 Gather、1 Resolve、2 Upsample、3 Screen geometry、4 Full resolution temporal |
| `Assets/GI/DynamicGI/GiTrace.hlsl` | 395 | 两级 BVH 遍历、材质采样、RIS 直接光、命中点辐射 `GiHitRadiance`、路径追踪 `GiIntegrate`、GGX 采样 |
| `Assets/GI/DynamicGI/GiHybrid.hlsl` | 148 | 混合光线：屏幕辅助近场 BVH → 远场距离场 → 天空；屏幕 / 体素辐射缓存查询 |
| `Assets/GI/DynamicGI/GiVolume.hlsl` / `GiVolume.cs` / `Resources/GiVolume.compute` | 158 / 280 / 328 | 相机中心 3 级 clipmap：体素化、3D JFA 距离场、双面表面辐射缓存、逐帧注入（多次反弹靠帧反馈） |
| `Assets/GI/DynamicGI/GiScene.cs` / `GiBvhBuilder.cs` | 644 / 178 | 收集网格与灯光，构建 BLAS / TLAS，材质图集，天空立方体 |
| `Assets/GI/DynamicGI/GiScreenProbes.cs` / `GiScreenProbeCommon.hlsl` / `Resources/GiScreenProbes.compute` | 309 / 140 / 614 | Lumen 式屏幕探针 + 世界空间辐射缓存（**默认关闭**，见 7.5） |
| `Assets/GI/LtcAreaLighting/LtcAreaLighting.hlsl` | 144 | 材质端：在 `_DynamicGIEnabled` 时读取 `_DynamicGIDiffuseFull/_DynamicGISpecularFull`（`.rgb`，点采样） |
| `Assets/GI/DynamicGI/Cluster/*` | — | Nanite-lite Cluster 渲染（GPU 剔除），通过 `ClusterRenderer.SetGiInputs` 拿到 GI 纹理 |
| `Assets/GI/DynamicGI/ClassroomShadowSettings.cs` | 58 | 仅在该相机渲染期间把太阳阴影距离改为 25 m（修复窗框阴影弯曲） |
| `Assets/GI/DynamicGI/ClassroomFlyCamera.cs` | 55 | 交互漫游：WASD/QE 移动（2.5 m/s），右键视角 |
| `Assets/GI/DynamicGI/Editor/GiGapValidation.cs` | 1060 | 全部验证入口 |

### 3.2 每帧执行顺序（`GiPass.Execute`）

时机：`RenderPassEvent.AfterRenderingPrePasses`（深度和法线预通道之后，不透明物体着色之前）。

1. `Scene.Bind`：收集网格与灯光、需要时重建 / 更新 BVH，绑定场景缓冲为全局变量。
2. 资源分配（见 3.3）。**GI 采样间距** = `max(clamp(probeSpacing,2,8), ceil(max(屏宽,屏高) / maximumProbeDimension))`（[DynamicGIRendererFeature.cs:153-156](../Assets/GI/DynamicGI/DynamicGIRendererFeature.cs#L153-L156)）。
3. 计算 `configuration` 哈希。`useHistory = !resized && historyValid && 同一相机 && configuration 相同 && 几何 Revision 相同`。**新增任何影响结果的设置都必须加入该哈希**，否则切换设置时会混入旧历史。
4. `volume.Update`：clipmap 放置；若几何变化或任一级滚动，则**整体重建**（见问题 B），然后注入（逐帧、隔帧交错）。
5. 设置全局变量（见 3.5）。
6. （仅 `screenProbes`）Pass 3 复制几何到 compute 可读 RT，再执行 `GiScreenProbes.Execute`。
7. Pass 0 **Gather** → `samples / samplesSpecular`（低分辨率）。
8. Pass 1 **Resolve**（低分辨率 3×3 边缘感知空间滤波 + YCoCg 方差裁剪时域）→ `history[current]`。
9. Pass 2 **Upsample**（4×4 双边上采样，几何不匹配时取最佳匹配采样）→ `upsampled / upsampledSpecular`（全分辨率）。
10. Pass 4 **FullTemporal**（全分辨率时域，3×3 裁剪）→ `fullHistory[fullCurrent]`，即材质读取的 `_DynamicGIDiffuseFull`。
11. 设置 `_DynamicGIEnabled = 1`；记录本帧矩阵供下一帧重投影。

### 3.3 渲染资源

| 名称 | 分辨率 | 格式 | 内容 |
|---|---|---|---|
| `_DynamicGIProbe` | 低分辨率 | RGBA16F | rgb = 辐照度 / π（已去除接收面反照率），a = 视空间深度 |
| `_DynamicGIProbeSpecular` | 低分辨率 | RGBA16F | rgb = 预滤波反射辐射，a = 粗糙度 |
| `Dynamic GI History 0/1` | 低分辨率 | RGBA16F | Resolve 输出；a = 深度 |
| `Dynamic GI Specular History 0/1` | 低分辨率 | RGBA16F | a = 历史长度（帧数） |
| `_DynamicGIUpsampled(Specular)` | 全分辨率 | B10G11R11 | 上采样中间结果 |
| `_DynamicGIDiffuseFull0/1`、`_DynamicGISpecularFull0/1` | 全分辨率 | RGBA16F | 全分辨率时域历史；漫反射 a = 深度，反射 a = 历史长度 |
| `_GiScreenPosition` / `_GiScreenNormal` | 全分辨率 | RGBA32F / RGBA16F | 仅屏幕探针路径 |
| GiVolume 体积 | 128×128×(128×3) | R16F（SDF）、RGBA16F（正反面辐射 ×2 套）、R32_UInt（反照率、法线、JFA 种子） | 3 级沿 Z 方向堆叠 |

### 3.4 `DynamicGlobalIllumination` 参数（场景中的当前值）

`intensity 1.45`、`bounces 3`、`raysPerProbe 6`、`probeSpacing 4`、`maximumProbeDimension 320`、`traceDistance 45`、`roughReflections 1`、`screenTraces true`、`distanceFieldTracing true`、`nearTraceDistance 3`、`volumeResolution 128`、`volumeLevels 3`、`volumeExtent 16`、`screenProbes false`（其余探针参数为默认值）、`indirectOnly false`、`referenceMode false`（隐藏）。

### 3.5 关键全局变量

| 变量 | 含义 |
|---|---|
| `_DynamicGIProbeSize` | 低分辨率宽、高、倒数 |
| `_GiScreenSize` | 全分辨率宽、高、倒数 |
| `_DynamicGIPreviousVP / _DynamicGIPreviousView / _DynamicGIPreviousCamera` | 上一帧矩阵与相机位置（重投影） |
| `_DynamicGIUseHistory` | 低分辨率历史是否可用 |
| `_DynamicGIStaticView` | 当前 VP 与上一帧 **完全相等** 时为 1（任何移动都为 0） |
| `_DynamicGIFullHistoryValid` | 全分辨率历史是否可用 |
| `_DynamicGIFrame` | 帧序号（随机数种子） |
| `_DynamicGIDebugCache` | 调试：bit0 关闭屏幕缓存，bit1 关闭体素缓存 |
| `_GiWorldDebug` | 调试：1 = 屏幕探针短精确段 + 逐光线远场 |

---

## 4. 当前基线（2026-12-02，960×540）

| 指标 | 数值 |
|---|---|
| 漫反射 GI 偏差 / RMSE / 最差格 | −5.7% / 6.0% / 9.0% |
| 含反射的偏差 / RMSE / 最差格 | −7.2% / 7.3% / 13.9% |
| 反射能量（参考 / 实时） | 0.0003 / 0.0007（实时约为参考的 2 倍） |
| 静态帧间闪烁（全图） | 0.09% |
| 萤火虫（RunFlicker，全图） | 97 像素（0.019%） |
| GI 帧开销增量（含同步） | 约 13 ms |
| 移动一个物体 1 mm 的首帧 | 50–120 ms |
| 屏幕探针（关闭）：无世界探针 / 有世界探针 | +3.8%（RMSE 8.7%）/ +23%（RMSE 13.8%） |

**任何改动都不得让静态指标退化超过**：偏差绝对值 +0.5 个百分点、RMSE +0.3 个百分点、闪烁 +0.05 个百分点、萤火虫 +50 像素。

---

## 5. 已知陷阱（务必阅读）

### 5.1 着色器

1. **HLSL 的 `&&` / `||` / `?:` 不短路**，两侧都会求值。带 `out` 参数或副作用的函数不能放在右侧作为“守卫”。错误示例（曾导致所有后续测量偏亮约 11%）：
   ```hlsl
   bool probed = enabled && GiScreenProbeIrradiance(..., irradiance); // 错：enabled 为 0 时 irradiance 仍被写入
   ```
   正确写法：
   ```hlsl
   bool probed = false;
   if (enabled)
       probed = GiScreenProbeIrradiance(..., irradiance);
   ```
2. **Compute Shader 不要依赖全局变量**：所有常量、纹理、缓冲都用 `SetComputeXxxParam` / `SetComputeTextureParam` / `SetComputeBufferParam` 显式绑定。Kernel 用到但未绑定的资源会在 Dispatch 时报错。
3. **整数向量全局变量**：用 `SetGlobalVector` 设置 `int4` 不可靠。声明为 `float4`，在着色器里转成 `(int4)`（参见 `GiGrid()`）。
4. `GroupMemoryBarrierWithGroupSync` 必须处在整组一致的控制流中。不要在 barrier 之前按线程 `return`；用 `bool active` 包住工作，barrier 放在条件外。
5. 不要用 `length`、`distance` 等内置函数名作为变量名。
6. 整数除法 / 取模在 GPU 上慢，且编译器会警告；可用无符号数（`uint`）或位运算。
7. 参考模式通过 `DYNAMIC_GI_REFERENCE` 关键字实现（Pass 0、1、4 有该变体）。新增 Pass 若参与 GI 输出，也要声明该关键字，并在参考模式下直通。

### 5.2 C# / Unity

1. **编辑器或批处理中修改 `QualitySettings.renderPipeline` 等项目设置，会在退出时被写入 `ProjectSettings`**。需要场景级覆盖时，在 `RenderPipelineManager.beginCameraRendering` 中设置，在 `endCameraRendering` 中恢复。
2. `UniversalRenderPipelineAsset.cascade4Split` 在 URP 14 中只读。
3. `_DynamicGIStaticView` 用矩阵**精确相等**判断，相机任何移动都会让它为 0。
4. 关闭再启用 `DynamicGlobalIllumination` 组件会释放并重建 `GiScene`（约 2 秒 CPU），但**不会**重置 `GiPass` 内的历史与体积；彻底重置需重新 `Create()` Renderer Feature。
5. 资源越界写入在 D3D11 上会被静默丢弃，不会报错。缓冲大小要在代码中显式校验。

### 5.3 测量

1. 静态视角指标掩盖运动问题：**相机移动相关的修复必须用运动测试（7.1 A0）验收**。
2. 同一次运行内的对比才可靠；跨运行比较以偏差 / RMSE 为主，毫秒数仅作参考。
3. 960×540 时采样间距为 4；用户的 1080p Game 视图间距为 6，1440p 为 8。运动测试应同时跑 960×540 与 1920×1080。

---

## 6. 问题清单与根因

### 问题 A（最高优先级）：相机移动时画面像马赛克

用户描述：只要相机移动，屏幕就像马赛克一样。

**已由代码确认的原因**：

| 编号 | 原因 | 位置 |
|---|---|---|
| A-1 | GI 分辨率随窗口变大而变粗：1080p 时为 6×6 像素一块，1440p 为 8×8。块就是“马赛克格子” | [DynamicGIRendererFeature.cs:153-156](../Assets/GI/DynamicGI/DynamicGIRendererFeature.cs#L153-L156) |
| A-2 | 每个块固定在中心采样，从不抖动；相机移动时采样网格钉在屏幕上，块边界可见 | [DynamicGI.shader:121](../Assets/GI/DynamicGI/DynamicGI.shader#L121)（`Gather` 使用低分辨率像素中心） |
| A-3 | 两级时域都按相机速度主动缩短历史（低分辨率最短 8 帧，全分辨率最短 4 帧），并收紧颜色裁剪到 1.25σ | [DynamicGI.shader:290-294](../Assets/GI/DynamicGI/DynamicGI.shader#L290-L294)、[DynamicGI.shader:447-451](../Assets/GI/DynamicGI/DynamicGI.shader#L447-L451) |
| A-4 | FullTemporal 的 3×3 方差取自上采样后的图像，块内近似常数，低估真实噪声，历史被裁剪回块状的当前帧 | [DynamicGI.shader:399](../Assets/GI/DynamicGI/DynamicGI.shader#L399) 起 |
| A-5 | 相机每移动约 2 m（第 0 级步长 = 1/8 级 = 2 m；第 1 级 4 m；第 2 级 8 m），距离场与辐射缓存**整体清零重建**，多次反弹需要几十帧重新收敛：亮度跳变 + 卡顿 | [GiVolume.cs:121](../Assets/GI/DynamicGI/GiVolume.cs#L121)、[GiVolume.cs:208](../Assets/GI/DynamicGI/GiVolume.cs#L208) |

**待测量确认的放大因素**：屏幕空间辐射缓存在运动时有效区域缩小；没有物体运动矢量；反射的时域权重下限偏高（[DynamicGI.shader:298](../Assets/GI/DynamicGI/DynamicGI.shader#L298)）。

### 问题 B：体积在相机滚动或几何变化时整体重建

任一实例变换变化 → `GeometryVersion` 改变（[GiScene.cs:77](../Assets/GI/DynamicGI/GiScene.cs#L77)）→ 全量体素化 60 万三角形 + 完整 JFA + 辐射清零。移动一张纸 1 mm，首帧 50–120 ms。

### 问题 C：性能

GI 在 960×540 下约 13 ms（含同步），且没有分 Pass 的 GPU 计时。开销主要来自：片元着色器中的软件 BVH 遍历（发散严重）、每个命中点再发 1 条阴影光线（RIS 直接光）+ 1 次距离场追踪（缓存查询）、距离场追踪最多 96 步。

### 问题 D：精度残差

漫反射整体偏暗 −5.7%；光泽反射能量约为参考的 2 倍；体素中的小发光体面积被放大。

### 问题 E：Lumen 式屏幕探针尚未达标

偏亮 +3.8%；加世界探针后 +23%。已隔离：只把精确 BVH 段从 3 m 缩到 1.73 m、远场逐光线追踪，就已 +17%。所以主要误差来自“探针光线更早交给距离场远场”，而非世界探针查询本身。原因尚未找到。

---

## 7. 工作包（按顺序执行）

每个工作包的结构：目标 → 涉及文件 → 实施步骤 → 验证方法 → 验收标准 → 停止条件。**完成一个工作包后汇报并等待确认，再开始下一个。**

---

### 7.1 工作包 A：运动质量（解决马赛克）

#### A0. 建立运动测试（必须最先完成，本步不改渲染代码）

**目标**：把“移动时像马赛克”变成可重复的数字。

**新增**：`GiGapValidation.RunMotion()`，成功标记 `GI_MOTION_OK`，输出 `Artifacts/GiMotion/report.txt` 和若干 PNG。

**步骤**：

1. 场景准备：复用 `RunFlicker` 的准备代码（打开场景、找到相机和 GI 组件、冻结云层、关闭后处理）。分辨率做成参数，**分别运行 960×540 和 1920×1080**。
2. 相机路径（确定性，不依赖 `Time`）：从保存位姿出发，共 180 帧，按 60 fps 步长：
   - 第 0–59 帧：沿相机右向平移 1.5 m/s；
   - 第 60–119 帧：原地偏航 30°/s；
   - 第 120–179 帧：沿前向前进 1.5 m/s。
   每帧设置 `camera.transform` 后调用 `camera.Render()`。
3. 在第 30、90、150、179 帧（检查点）回读图像。同一检查点分别记录：
   - **运动图像**：沿路径连续渲染到达该帧时的结果；
   - **静止参考**：路径跑完后，把相机放回该检查点位姿，连续渲染 64 帧后回读。
4. 每个检查点计算以下指标（只对 GI 部分：`indirectOnly = true`，另做一遍完整图像）：
   - **块状度 `B`**：令 `s` 为当前 GI 采样间距（按 3.2 的公式计算）。对亮度图 `L` 计算横向梯度 `g(x,y) = |L(x+1,y) − L(x,y)|` 与纵向梯度。`B = mean(g 位于 x+1 是 s 的整数倍处) / mean(g 位于其余位置)`。排除几何边缘：用同位姿 GI 关闭的图像，在其梯度大于其 90 百分位处剔除。无马赛克时 `B≈1`。
   - **运动误差 `E`**：运动图像相对静止参考的相对 RMSE（同 `RelativeRmse`）。
   - **静止误差 `E0`**：静止参考自身连续两帧之间的相对 RMSE（噪声底）。
5. 每帧记录耗时（包含 `ReadPixels` 同步，与 `TimeFrames` 一致），输出 P50、P95、P99、最大值，以及路径中 `GiVolume.RebuildCount` 的增量（通过反射读取 Feature → GiPass → volume，或在 GiPass 上增加只读诊断属性）。
6. 保存第 90 帧的运动图像、静止参考和差异图（放大 4 倍对比），方便肉眼确认马赛克。

**验收**：A0 只要求能稳定复现问题。连续运行两次，两次的 `B` 与 `E` 相差 < 10%，并且在当前代码上 `B` 明显大于 1（预计 1.3 以上），以此证明测试“看得见”马赛克。

#### A1. 采样位置抖动

**目标**：消除“钉在屏幕上的网格”，并让静止时的时域累积重建块内细节。

**涉及**：`DynamicGI.shader`（Gather、Resolve、Upsample）、`DynamicGIRendererFeature.cs`。

**步骤**：

1. 每帧生成一个全局子像素偏移 `o = floor(Halton(2,3)[frame % 16] × s)`，再按块做 Cranley-Patterson 旋转：`o_block = (o + hash2(blockXY) × s) mod s`，避免规则图案。通过全局变量传入帧偏移，块哈希在着色器内计算。
2. Gather：采样像素 = `blockOrigin + o_block`（全分辨率像素坐标），用该像素的 uv 调用 `GiReceiver`。**参考模式下不抖动**（`#if GI_REFERENCE` 时 `o_block = s/2`）。
3. 新增一个低分辨率 MRT（例如 `R16G16_UNorm`，名为 `_DynamicGISampleOffset`），保存 `o_block / s`。Gather 改为输出 3 个目标（注意 `SystemInfo.supportedRenderTargetCount`）。
4. Resolve：中心与邻居的 `GiReceiver` 都使用各自的抖动采样位置（`blockOrigin + offset`），而不是块中心。
5. Upsample：每个候选采样的空间权重按“全分辨率像素到该采样实际位置的距离”计算；几何权重用该采样实际位置的深度和法线。
6. 低分辨率历史仍按块存储（代表该块的时间平均值），无需改格式。

**验证**：RunFlicker（静态不退化）、RunMotion（`B` 下降）、Run（精度不退化）。

#### A2. 以几何一致性为主的时域 + 方差引导的空间滤波

**目标**：相机移动本身不再导致历史丢弃；只有真正的遮挡变化才丢历史；历史短的像素自动加大空间滤波。

**涉及**：`DynamicGI.shader`（Resolve、FullTemporal，新增 Pass）、`DynamicGIRendererFeature.cs`。

**步骤**：

1. **历史有效性**：
   - 低分辨率历史增加法线：新增 `R16G16` 历史纹理，保存八面体编码的法线（双缓冲，与 `history[]` 同步交换）。
   - 有效性 = 深度一致（现有 `FetchHistory` 的深度置信度）× 法线一致（`dot(n, n_prev) > 0.9`）× 在屏幕内。
   - **删除按运动速度缩短最大历史长度的逻辑**：最大历史长度统一为 32（静止时可为 64）。按速度收紧裁剪系数的逻辑改为按“历史有效性”调整：有效性低时收紧。
2. **方差估计（SVGF 做法）**：
   - 新增低分辨率矩纹理 `R16G16F`：保存亮度一阶矩 `μ1` 和二阶矩 `μ2`，与历史一起累积。
   - 方差 `σ² = max(0, μ2 − μ1²)`。历史长度 < 4 时，改用 3×3 空间邻域估计的方差。
3. **新增 à-trous 空间滤波 Pass**（低分辨率，Resolve 之后、Upsample 之前，3 次迭代，步长 1、2、4）：
   - 5×5 B3 样条核 `h = [1/16, 1/4, 3/8, 1/4, 1/16]`；
   - 边缘停止权重：`w = h × exp(−|Δz| / (σz × |∇z| × step + ε)) × max(0, dot(n, n'))^128 × exp(−|ΔL| / (σL × sqrt(gaussian3x3(σ²)) + ε))`，建议 `σz = 1`、`σL = 4`；
   - 方差随迭代按 `w²` 一起滤波；
   - **按历史长度调节强度**：历史长度 ≥ 16 的像素只做第 1 次迭代或直接跳过；历史短的像素做满 3 次。
   - 参考模式下跳过本 Pass。
4. **FullTemporal 的裁剪框**改为来自低分辨率：取覆盖该像素的 2×2 低分辨率滤波结果的 min / max，再按低分辨率方差扩展 `γ × σ`（γ 静止 2.5、遮挡变化时 1.0），替代全分辨率 3×3 方差。全分辨率历史的最大长度同样不按速度缩短。

**验证**：RunMotion 的 `B` 与 `E`；RunFlicker；Run（精度和光照变化响应：`after +2% on 'Point.001'` 一行不得变差）。

#### A3. GI 分辨率与窗口解耦

**目标**：画质由档位决定，而不是由窗口大小决定。

**步骤**：

1. 在 `DynamicGlobalIllumination` 新增枚举 `GiQuality { Low, Medium, High, Epic }`，对应采样间距 4 / 3 / 2 / 2，每块光线数 4 / 6 / 6 / 8，体积分辨率 64 / 96 / 128 / 128（初值，按测量调整）。
2. `maximumProbeDimension` 改为可选的“性能保护”（默认关闭），而不是强制放大间距。
3. 把档位加入 `configuration` 哈希；验证报告第一行打印档位。
4. 分别在 960×540 和 1920×1080 下测各档位的开销与 RunMotion 指标，汇总成表。

#### A4. 物体运动矢量（可后置）

1. 开启 URP 运动矢量（`ScriptableRenderPassInput.Motion`），或为 GI 增加一个仅输出动态物体运动矢量的 Pass。
2. Resolve / FullTemporal 的重投影优先使用逐像素运动矢量，静态部分仍用相机矩阵。
3. 在 RunMotion 中加入一个沿路径移动的物体（例如一把椅子，0.5 m/s），测其后方的拖影误差。

#### 工作包 A 的验收标准

| 指标（RunMotion，1920×1080） | 目标 |
|---|---|
| 运动中块状度 `B`（GI-only） | < 1.2 |
| 运动误差 `E` | ≤ 2 × `E0` |
| 停止后恢复到 `E0` 的 1.2 倍以内 | < 10 帧 |
| 第 4 节静态指标 | 不超出退化阈值 |

**停止条件**：若 A1 或 A2 任一步使静态精度（偏差 / RMSE）退化超过阈值且两次调参无法恢复，停止并汇报，不要继续叠加改动。

---

### 7.2 工作包 B：体积增量更新

#### B1. 重建时保留辐射（最小改动，先做）

**目标**：滚动或几何变化时不再清零辐射，消除亮度跳变。

**步骤**：

1. `GiVolume.Rebuild` 不再清空 `front/back[previous]`。保存旧的 `levels[]`（世界原点与体素大小）为 `previousLevels[]`。
2. `Inject` 的“上一帧辐射”读取，改为**按世界坐标**映射：体素中心世界坐标 → 用 `previousLevels` 换算旧 clipmap 坐标 → 若在旧范围内，则读取旧纹理作为 previous，否则视为无历史（使用混合系数 1.0）。
3. 用一个独立的 uniform（例如 `_GiPreviousLevels[4]`）传入旧放置，**不要复用** `_GiVolumeLevels`。
4. 重建后的第一帧，对有历史的体素使用正常混合系数 0.15。

**验收**：RunMotion 中重建发生的那一帧，相对前一帧的 GI 平均亮度变化 < 2%（当前会掉到只有直接光的一次反弹亮度）。

#### B2. 环形寻址滚动（真正的增量）

1. 每级维护整数原点 `originCell` 与环形偏移；体素存储坐标 = `((cell % R) + R) % R`。
2. 滚动时只对新进入的板块（滚动方向上 `R/8` 厚的一层）执行清除、体素化（体素化 Kernel 只处理与板块包围盒相交的三角形；可先用 CPU 端按实例包围盒筛选）、局部 JFA（板块外扩 `R/8` 范围内传播）、`BuildSurfaces`。
3. 表面列表（Append 缓冲）需要支持局部增删：最简单的方案是按级、按板块分段存储，滚动时只重建对应段。
4. 所有读取体积的着色器改用环形寻址。

#### B3. 几何变化的局部重建

1. `GiScene` 记录本帧变换变化的实例及其新旧世界包围盒。
2. 只对这些包围盒（外扩 2 个体素）覆盖的 brick 做 B2 的局部流程。
3. 小于阈值（例如包围盒对角线 < 0.3 m）的物体不进入距离场，只参与近场 BVH（与 Lumen 的小物体策略一致）。

**工作包 B 验收**：相机路径帧时间 P99 / P50 < 1.5；移动物体首帧 < 1.5 × 稳态帧时间。

---

### 7.3 工作包 C：性能

#### C0. 分 Pass 计时（必须先做）

批处理下 `Recorder` 读不到 GPU 时间，因此采用**消融计时**：

1. 新增调试全局变量 `_DynamicGIDebugSkip`（位掩码）。GiPass 按位跳过：体积注入、Gather 的漫反射光线、Gather 的反射光线、Resolve 空间滤波、à-trous、FullTemporal。跳过时输出上一帧结果或常数，保证画面仍可渲染。
2. 在验证中对每一位分别计时（同一次运行内，每项 3 轮 × 24 帧取中位数），报告“去掉该项后节省的毫秒数”。
3. 另外提供交互式 Editor 下的 Profiler GPU 模块使用说明（`ProfilingScope` 名称已存在：`Dynamic diffuse GI`），供用户核对。

#### C1. Gather 迁移到 Compute

1. 将 Pass 0 改为 compute kernel（8×8 线程组对应 8×8 个低分辨率像素），读取 Pass 3 已有的几何拷贝或直接绑定深度 / 法线纹理。
2. 光线按方向象限分桶（波内一致性），比较前后开销。
3. 输出保持与 Pass 0 完全相同的格式，Resolve 及之后不变。

#### C2. ReSTIR GI（时空重采样）

1. 每个低分辨率像素 1 条初始光线，保存样本（命中位置、法线、出射辐射、pdf）。
2. 时域复用：重投影后与上一帧的 reservoir 合并（M 上限 20）；空域复用：随机选取 3–5 个几何相似的邻居合并，并做可见性校验（短 BVH 阴影光线）。
3. 以无偏版本为基准，与路径追踪参考比较偏差，再评估有偏加速。

#### C3. 硬件光追路径（可选，需 D3D12）

1. 检查 `SystemInfo.supportsRayTracing`；用 `RayTracingAccelerationStructure` 构建场景，近场精确段用 inline ray query 替代软件 BVH。
2. 保留软件路径作为后备，两条路径用同一套验证对比。

**工作包 C 验收**：1080p 下 GI 总开销 High ≤ 6 ms、Medium ≤ 3 ms（以 C0 的消融计时为准），且第 4 节静态指标不退化。

---

### 7.4 工作包 D：精度

| 子任务 | 做法 | 验收 |
|---|---|---|
| D1 偏暗来源拆解 | 用 `_DynamicGIDebugCache` 与 near 距离扫描（已有），再加“关闭颜色裁剪”的调试开关，分别对比参考 | 给出 −5.7% 的分项构成表 |
| D2 时域裁剪偏差 | 在 tonemapped 空间（`c / (1 + L)`）做裁剪，再逆变换回来 | 偏差绝对值减小且闪烁不增加 |
| D3 反射能量 | 反射单独建参考对比；单独的反射去噪（按粗糙度与命中距离自适应核） | 反射能量在参考的 ±20% 内 |
| D4 发光体 | 发光表面登记为独立的面光源 / 发光卡片，不再由体素表示 | 灯具附近最差格偏差下降 |

---

### 7.5 工作包 E：Lumen 式屏幕探针（保持默认关闭，直到达标）

1. **先查清远场偏亮**：在探针 Trace Kernel 中加调试输出，对同一表面点同时计算“探针光线辐射”和“逐像素路径光线辐射”，按方向分组（上 / 水平 / 下、是否指向窗户）统计差值。
2. 根据定位结果修正，再重新评估世界探针（`worldProbes`）。
3. **只有当屏幕探针路径在同等开销下 RMSE 优于逐像素路径时**，才把 `screenProbes` 设为默认开启（这是用户的明确要求）。

---

## 8. 汇报格式（每个工作包 / 子步骤完成时）

```markdown
### <工作包编号与名称>
**改动**：<文件与要点，附 file:line 链接>
**测量**（同一次运行内）：
| 指标 | 改前 | 改后 |
|---|---|---|
**结论**：达标 / 未达标（原因）
**副作用检查**：静态指标、状态检查行、git status（ProjectSettings、Assets/Settings）
**未解决 / 风险**：
**下一步建议**：
```

要求：

- 数字必须来自本次运行的 `report.txt`，写明日志文件名。
- 失败也要如实汇报（附关键日志行），不要用“应该可以”代替测量。
- 若修改了场景，写明备份路径。

---

## 9. 完成定义（Definition of Done）

一个工作包只有在以下条件全部满足时才算完成：

1. 代码编译通过，验证日志含成功标记，无新增 shader 警告或错误。
2. 本工作包的验收标准全部达标，并有改前 / 改后数据。
3. 第 4 节的静态指标没有超出退化阈值。
4. 状态检查行一致；`ProjectSettings` 与 `Assets/Settings` 没有意外修改。
5. 参考模式未受影响（参考的 `residual noise` 行与基线同量级，约 0.7%）。
6. 新增的设置已加入 `configuration` 哈希，并在 `report.txt` 的 `GI settings` 行中打印。
7. 已按第 8 节格式汇报。
