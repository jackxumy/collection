# WorldGI 光照系统深度审计报告与强制落地改进指南

> **适用对象**：接手本项目的代码执行 Agent / 工程模型  
> **基准版本**：Unity `2022.3.62f3` · URP `14.0.12` · D3D11 · 截至 `2026-12-09`（已完成 6 面各向异性体素场与密闭室防漏光修复）  
> **实测基线**：`WORLDGI_M4_SANDBOX_GPU_OK`，T3 密闭室 `meanLuma = 0.0037`，1080p 沙盒全层增量 **`+10.650 ms`**（距离目标 `3.0–4.5 ms` 仍有大幅优化空间）

---

## 0. 执行铁律（必须严格遵守，违反即视为任务失败）

本指南面向容易**偷懒、半途而废、过度防御、动辄以“尚未完成/风险较高/建议后续处理”推诿**的执行模型。执行以下任何任务时，必须遵守这六条硬性纪律：

1. **禁止只提建议不改代码**：凡是列入本文档 `P0` 与 `P1` 的任务，均已通过源码逐行核实，不存在“方向未定”。**必须直接修改源文件并完成编译与实机 GPU 验证**，禁止只输出“修改建议”或“留待后续优化”。
2. **禁止中途停手与虚假汇报**：不得做完 1–2 项就汇报“其余任务尚未完成，请指示是否继续”。必须按顺序连续推进，直到当前批次（全部 `P0` 或用户指定的全部任务）**代码落盘 + 同步 `.Verification` + Unity 实机回归退出码 0 + 截图核查通过**。
3. **禁止过度防御性回退或逃避**：
   - 不允许以“改动涉及多个着色器/可能引入回归”为由拒绝重构。本项目拥有 `.Verification` 独立验证副本与自动化 GPU 回归套件，任何改动均可 30 秒内实机检验。
   - 遇到编译报错或画面异常时，**必须读日志、看截图、修到底**，禁止第一次报错就放弃并宣称“无法完成”。
4. **禁止用“静态代码检查”冒充“GPU 验收”**：涉及 Shader / Compute / 渲染管线的修改，必须按根目录 `unitycheck.skill` 流程在 `.Verification` 中启动真实 Unity Editor（不带 `-nographics`），输出日志关键字与实测数值，并实际打开生成的 `.png` 截图核对画面。
5. **严守 D3D11 与 URP 14 红线**：
   - 单个 Compute Kernel 绑定的 `RWTexture*`（UAV）总数 **严格 ≤ 8**（D3D11 硬上限）。
   - HLSL 中 `&&` 不短路，含 `out` 参数的函数必须用嵌套 `if` 保护。
   - 不得修改全局 `RenderSettings`，不得污染 `OceanScene` 与 Scene View，不得在 `Execute` 中每帧 `new` 托管对象（零 GC）。
6. **唯一允许提前停止的情况**：遭遇本机无法解决的外部硬阻塞（例如 Unity 授权彻底失效、GPU 驱动崩溃），此时必须贴出精确错误日志行号与已验证步骤，禁止笼统说“环境不支持”。

---

## 1. 全系统问题审计总览

以下 12 项问题全部通过逐行阅读 `Assets/GI/WorldGI/` 与 `Assets/VoxelSandbox/` 源码确认，按优先级分为 **P0（必须立即修复的功能缺陷与重大性能浪费）**、**P1（画质、物理守恒与架构隐患）** 与 **P2（自动化测试覆盖补齐）**。

| 编号 | 级别 | 模块 / 文件 | 问题摘要 | 预期收益 |
|---|---|---|---|---|
| **T-01** | **P0** | `MeshVoxelSource.cs:182` | 正交光栅化视口写死 `64×64`，而网格是 `128×64×128`，导致 Mesh 场景体素化丢失 50% 像素（半数空洞） | 修复 `GIScene` 及复杂 Mesh 道具体素镂空与漏光 |
| **T-02** | **P0** | `WorldGiSsr.compute:98,222` | `smoothness ∈ [0.05, 0.45)` 的粗糙像素全量执行 16 步 3D 镜面追踪 + 3×3 滤波，但 `WorldGiComposite.shader:157` 直接丢弃 | **立省 1.5–2.5 ms GPU**，画面逐像素零差异 |
| **T-03** | **P0** | `WorldGiComposite.shader` + `WorldGiConeTrace.hlsl` | 全分辨率 1080p 执行 6×22 步 3D 纹理圆锥追踪，叠加 6 面纹理导致全层增量高达 `+10.65 ms` | 改为**半分辨率远场圆锥 + 双边上采样**，立省 **4–5 ms** |
| **T-04** | **P0** | `VoxelWorld.cs:396-403` | 自发光方块动态创建的点光源未关闭 `UniversalAdditionalLightData.usePipelineSettings`，阴影偏移仍为 `1.0/1.0` | 彻底消除隔墙放置灯块时的点光源穿墙漏光 |
| **T-05** | **P0** | `VoxelGlass.shader:73-78` & `VoxelWater.shader:85-95` | 透明玻璃与水体直接采样无阴影 `GetMainLight()` 并叠加硬编码蓝天菲涅尔/环境光，在全黑密闭房间中自行高亮发光 | 密闭洞穴/暗室中的玻璃与水体物理变暗，不再发光 |
| **T-06** | **P0** | `WorldGiVoxelClipmap.cs` & `WorldGiPropagate.compute` | 已停用的 `Mip1` 6 张 3D 纹理 + `opacityMip1Tex` 仍在分配、绑定，且 `DownsampleRadiance3D` 死代码未清理；传播每帧全量跑 104 万体素 | 节省 ~14 MB VRAM + 传播分摊/稀疏化再降 **1–2 ms** |
| **T-07** | **P1** | `ChunkVoxelSource.cs:209-238` & `VoxelWorld.cs:460-501` | 开关门/天窗/天花板灯全量调用 `InvalidateClipmap()`，主线程同步做 `104 万 × 7` 次字典查询造成明显掉帧卡顿 | 改局部脏包围盒 + 按区块缓存，消除编辑卡顿 |
| **T-08** | **P1** | `WorldGiComposite.shader:253` | `DebugView.FarField (7)` 仍使用 `bentNormalWS` 而非主渲染的 `geoNormalWS`，调试视图与实画面不符 | 调试视图与主 Pass 100% 一致 |
| **T-09** | **P1** | `WorldGiRendererFeature.cs:353` & `WorldGiComposite.shader:141` | (1) `PreviousRadiance` 在 SSR 镜面合成之后捕获，高光尖峰污染下一帧漫反射反弹；(2) `farVis = lerp(0.55, 1.0, visibility)` 硬编码压不黑缝隙 | 漫反射/镜面反馈解耦；缝隙 AO 深度可配且更扎实 |
| **T-10** | **P1** | `WorldGiInjectLight.compute:252` & `WorldGiPropagate.compute:246` | 硬编码 `direct * 2.20` 与 `pow(albedo, 0.65)` 非物理提亮，白色房间偏过曝且冲淡红绿溢色 | 校准能量守恒并把风格化增益收口到 `WorldGiSettings` |
| **T-11** | **P1** | `WorldGiFrameContext.cs:16,109` | `HiZDepth` 分配了 6 级 Mip（`HiZMipCount = 6`），但 `WorldGiHiZ.compute` 只写入 Mip 0–3，Mip 4–5 为未初始化内存 | 改为 `HiZMipCount = 4` 对齐实际写入层级 |
| **T-12** | **P2** | `WorldGiSandboxBuilder.cs` & `WorldGiValidation.cs` | 回归测试未覆盖：面朝前墙 `Z=-6` 密闭视角、跨 4m 滚动边界运动跳变测试、单块手放 `NotifyWorldEdited` 增量封堵测试 | 补齐硬性自动化回归，防止后续改动复发漏光/跳变 |

---

## 2. 逐项详细排查与改造指令

### P0-1（T-01）：修复 `MeshVoxelSource` 光栅化视口砍半导致 50% 体素空洞

- **问题证据**：
  - [MeshVoxelSource.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/MeshVoxelSource.cs#L55) 创建了 `128×128` 的 `dummyTarget`。
  - [MeshVoxelSource.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/MeshVoxelSource.cs#L182) 却写死了 `cmd.SetViewport(new Rect(0, 0, 64, 64));`！
  - [WorldGiVoxelize.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiVoxelize.shader#L102-L115) 将 `128 × 64 × 128` 映射到 NDC `[-1, 1]`。当 `axis == 0 (Z)`、`axis == 1 (X)` 或 `axis == 2 (Y)` 时，X/Z 方向有 128 格，但视口只有 64 像素宽，**每隔 1 格体素就会被跳过**！
- **具体修改要求**：
  1. 在 `MeshVoxelSource.VoxelizeRegion` 的 `for (int axis = 0; axis < 3; axis++)` 循环内部动态设置视口：
     - `axis == 0`（投影到 XY 平面，分辨率 `128 × 64`）：`cmd.SetViewport(new Rect(0, 0, WorldGiVoxelClipmap.ResXZ, WorldGiVoxelClipmap.ResY));`
     - `axis == 1`（投影到 ZY 平面，分辨率 `128 × 64`）：`cmd.SetViewport(new Rect(0, 0, WorldGiVoxelClipmap.ResXZ, WorldGiVoxelClipmap.ResY));`
     - `axis == 2`（投影到 XZ 平面，分辨率 `128 × 128`）：`cmd.SetViewport(new Rect(0, 0, WorldGiVoxelClipmap.ResXZ, WorldGiVoxelClipmap.ResXZ));`
  2. 同时在 `WorldGiVoxelize.shader` 中核对 `dummyTarget` 尺寸与 `ResXZ` 一致（`128×128`）。
- **硬性验收标准**：
  - 运行 `WorldGiValidation.RunM5Suite`（`GIScene.unity` 纯 Mesh 场景），确认教室墙体/桌椅体素无条纹空洞，且 `T4` 动态太阳响应正常、`WORLDGI_M5_VALIDATION_OK` 通过。

---

### P0-2（T-02）：消除 `WorldGiSsr.compute` 对粗糙表面白跑 16 步 3D 追踪的纯浪费

- **问题证据**：
  - [WorldGiSsr.compute](file:///e:/unityworks/collection/Assets/GI/WorldGI/Specular/Shaders/WorldGiSsr.compute#L98) 提前退出阈值是 `if (smoothness < 0.05)`；[FilterSsr](file:///e:/unityworks/collection/Assets/GI/WorldGI/Specular/Shaders/WorldGiSsr.compute#L222) 也是 `center.a < 0.05`。
  - 但 [WorldGiComposite.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/Integration/WorldGiComposite.shader#L157) 合成高光时写的是 `if (smoothness > 0.45)`，并且乘了 `smoothstep(0.45, 0.78, smoothness)`！
  - 结果：全场景大量 `smoothness ∈ [0.05, 0.45]` 的石头、砖块、木头、泥土、粗糙瓷砖在 `TraceSsr` 里白白执行 **16 步 6 面 3D 体素采样** + `FilterSsr` 的 **9-tap 双边滤波**，最后在合成阶段被 100% 丢弃！
- **具体修改要求**：
  1. 将 `WorldGiSsr.compute` 中 `TraceSsr`（line 98）和 `FilterSsr`（line 222）的早退阈值统一提升为 **`0.45`**（与 `WorldGiComposite.shader` 严格一致，最好通过 uniform 传入避免两端再次漂移）。
  2. 在 `TraceSsr` 中，仅在 `smoothness > 0.45` 时才执行 `WorldGiTraceSpecularCone` 回退。
- **硬性验收标准**：
  - 沙盒与 `GIScene` 渲染画面与修改前肉眼一致，1080p `SpecularSSR` 耗时显著下降（实测下降 ≥ 1.0 ms）。

---

### P0-3（T-03）：半分辨率远场圆锥追踪 + 几何感知双边上采样（将总增量压回 ≤ 4.5 ms）

- **问题证据**：
  - 当前在 [WorldGiComposite.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/Integration/WorldGiComposite.shader#L137) 的全屏 1080p Pixel Shader 中逐像素执行 6 根 × 22 步 6 面 3D 纹理采样，导致 1080p 沙盒全层增量飙升至 **`+10.650 ms`**（超出预算上限 `4.5 ms` 一倍以上！）。
  - 远场体素网格分辨率为 `1.0 m`，其漫反射辐照度本质上是低频信号，在全分辨率逐像素追踪属于严重过度采样。
- **具体修改要求**：
  1. 在 `WorldGiCameraState`（[WorldGiFrameContext.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/Core/WorldGiFrameContext.cs)）中新增一张半分辨率（`halfW × halfH`）`R16G16B16A16_SFloat` RTHandle：`FarIrradianceHalf`（`enableRandomWrite = true`，并在 `Dispose` 中释放）。
  2. 新增轻量 Compute Shader（或扩展现有远场 Compute）`WorldGiFarTrace.compute`：
     - 在半分辨率上读取 `_WorldGiHiZDepth`（Mip 0 点采样对应半像素中心）与 `_CameraNormalsTexture`（纯几何平面法线 `geoNormalWS`，绝不使用 `_GBuffer2` 法线贴图！）。
     - 调用 `WorldGiTraceFarFieldDiffuse(posWS, geoNormalWS, geoNormalWS, sky)` 写入 `FarIrradianceHalf.rgb`（`alpha` 存线性深度或有效标志）。
  3. 在 `WorldGiComposite.shader`（全分辨率 Pass 0）中：
     - 移除全分辨率的 `WorldGiTraceFarFieldDiffuse` 调用。
     - 对 `FarIrradianceHalf` 执行 **2×2 深度平面 + 几何法线双边上采样**（权重 `w = exp(-planeDist * 16.0) * pow(saturate(dot(geoN, sampleGeoN)), 8.0)`，全零时回退最近有效样本），保证墙角、柱子边缘与窗框锐利不渗色。
  4. **绝对禁止**：不得在上采样中跨深度或跨法线模糊（否则会把室内暗墙与室外亮地混在一起造成新漏光！）。
- **硬性验收标准**：
  - `T3` 密闭室 `meanLuma ≤ 0.005`（无任何上采样漏光）。
  - `02b_doorway_scatter.png` 与 `03_torch_stylized.png` 墙角/柱子边缘锐利无光晕、无方块锯齿。
  - 1080p 沙盒全层增量从 `+10.650 ms` 降至 **`≤ 5.5 ms`**（配合 T-02、T-06 目标进入 **`3.5–4.8 ms`**）。

---

### P0-4（T-04）：修复自发光方块动态点光源未关闭 `usePipelineSettings` 导致的隔墙阴影漏光

- **问题证据**：
  - [VoxelWorld.cs](file:///e:/unityworks/collection/Assets/VoxelSandbox/Scripts/VoxelWorld.cs#L396-L403) 创建 `EmissiveBlockLight` 点光源时写了 `light.shadowBias = 0.04f; light.shadowNormalBias = 0.12f;`，但**未挂载/配置 `UniversalAdditionalLightData`**。
  - URP 14 中默认 `usePipelineSettings == true`，导致这两行设置完全无效，实际沿用 `URP-HighFidelity.asset` 的 `1.0 / 1.0` 大偏移，使点光源阴影在 1 格薄墙后出现缝隙漏光。
- **具体修改要求**：
  1. 在 `VoxelWorld.cs` 顶部引入 `using UnityEngine.Rendering.Universal;`。
  2. 在 `SyncEmissiveBlockLight` 创建 `light` 后立即配置：
     ```csharp
     var urpLight = go.AddComponent<UniversalAdditionalLightData>();
     urpLight.usePipelineSettings = false;
     light.shadowBias = 0.03f;
     light.shadowNormalBias = 0.04f;
     ```
- **硬性验收标准**：
  - 在 1 格厚密闭墙壁外侧紧贴放置 `Glowstone` / `WhiteLight`，墙内侧完全漆黑无点光源直光漏入。

---

### P0-5（T-05）：修复玻璃与水体在密闭暗室中无视阴影和 GI 自行发光的 Bug

- **问题证据**：
  - [VoxelGlass.shader](file:///e:/unityworks/collection/Assets/VoxelSandbox/Shaders/VoxelGlass.shader#L73-L77)：使用无阴影的 `GetMainLight()`，且硬编码加了 `+ half3(0.45, 0.62, 0.82) * fresnel * 0.35`。
  - [VoxelWater.shader](file:///e:/unityworks/collection/Assets/VoxelSandbox/Shaders/VoxelWater.shader#L85-L95)：使用无阴影的 `GetMainLight()`，硬编码了 `0.32` 恒定环境底亮、`skyRefl` 以及 `foam` 白色提亮。
  - 结果：将玻璃或水体放进全黑密闭房间或地下洞穴时，它们会像夜光材质一样高亮发蓝/发白！
- **具体修改要求**：
  1. 在 `VoxelGlass.shader` 与 `VoxelWater.shader` 中启用主光阴影关键字：
     `#pragma multi_compile _ _MAIN_LIGHT_SHADOWS _MAIN_LIGHT_SHADOWS_CASCADE _MAIN_LIGHT_SHADOWS_SCREEN`
     `#pragma multi_compile_fragment _ _SHADOWS_SOFT`
  2. 使用 `float4 shadowCoord = TransformWorldToShadowCoord(input.positionWS);` + `Light mainLight = GetMainLight(shadowCoord);`，用 `mainLight.shadowAttenuation` 调制直光漫反射与镜面高光。
  3. 引入 `WorldGiConeTrace.hlsl`（或采样全局 6 面体素场）获取真实环境反射/漫反射，或者至少在无 WorldGI 时使用 `SampleSH(N)` 替代硬编码 `0.32` / `skyRefl` 常量，确保密闭暗室中玻璃与水体同步变暗。
- **硬性验收标准**：
  - 在密闭暗室中放置玻璃块与水块，开启阴影后均呈自然暗态，不再发亮蓝光或白光；在户外阳光下依然通透且带太阳高光。

---

### P0-6（T-06）：清理未使用的 6 面 Mip1 死资源 + 传播步奇偶分帧降耗

- **问题证据**：
  - [WorldGiVoxelClipmap.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/WorldGiVoxelClipmap.cs#L76,146-164) 仍分配并全局绑定 `radianceMip1Faces[6]` 与 `opacityMip1Tex`（约 14 MB VRAM），且 [WorldGiPropagate.compute](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiPropagate.compute#L283-L343) 保留已不再调度的 `DownsampleRadiance3D` 死代码。
  - `PropagateMultiBounce` 每帧全量遍历 `128×64×128 = 1,048,576` 个体素（每个开放面 13 条 × 24 步射线），可做 2 帧棋盘格分摊（checkerboard `(phys.x ^ phys.y ^ phys.z ^ frameIndex) & 1 == 0` 的体素更新，另一半透传 `prev`），收敛速度几乎无感但**传播 GPU 耗时直接减半**！
- **具体修改要求**：
  1. 彻底移除 `radianceMip1Faces`、`opacityMip1Tex`、`DownsampleRadiance3D` 及 `WorldGiConeTrace.hlsl` / `WorldGiSsr.cs` 中对应的无用 Mip1 声明与绑定。
  2. 在 `WorldGiPropagate.compute` 中实现奇偶帧棋盘格分摊（**注意**：当 `forceFullRebuild` 时 `temporalBlend == 1.0`，必须在首帧全量更新所有体素，不能跳过一半！可用 `_WorldGiPropagateParams.w < 0` 或独立标志位控制首帧全量）。
- **硬性验收标准**：
  - 零 Shader/C# 编译警告，显存减少约 14 MB。
  - `T4` 开天窗/拆灯块 12–16 帧内仍完全收敛（`AfterEmissiveBreak meanLuma ≤ 0.005`），1080p `FarField` GPU 耗时显著下降。

---

### P1-1（T-07）：消除编辑方块/开关门时的主线程百万次字典查询卡顿

- **问题证据**：
  - [VoxelWorld.cs](file:///e:/unityworks/collection/Assets/VoxelSandbox/Scripts/VoxelWorld.cs#L470,485,500) 在 `SetLandmarkSkylight`、`SetCornellCeilingLight`、`SetLandmarkDoorway` 中均调用了 `WorldGiEditNotifier.InvalidateClipmap()`（强制重建整个 `128×64×128` 网格）。
  - [ChunkVoxelSource.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/ChunkVoxelSource.cs#L209-L238) 在主线程同步循环 `1,048,576` 次调用 `TrySampleClipmapVoxel`，每次内含 `chunks.TryGetValue` + 6 次 `IsClipmapAir`（每次又查一次 `chunks.TryGetValue`），单次全量重建触发 **730 万次 C# 哈希表查询**，导致明显卡顿！
- **具体修改要求**：
  1. `SetLandmarkSkylight`、`SetCornellCeilingLight`、`SetLandmarkDoorway` 改用精确包围盒调用 `WorldGiEditNotifier.NotifyWorldEdited(bounds)`（向外扩 1 格以更新邻居开放面掩码），不再全局 `InvalidateClipmap()`。
  2. 在 `VoxelWorld.TrySampleClipmapVoxel` 或新增批量区域采样接口中，按 `16×16` 区块列缓存当前 `VoxelChunkData` 及其 4 个水平邻居区块引用，将内层 `dy` 循环改为纯数组下标访问（零字典查找）。
- **硬性验收标准**：
  - 按 `K` / `O` / `L` 开关天窗、门洞、天花板灯时，CPU 帧时间无明显尖峰；T4 / T4a / T4b 全部通过且拆灯后完全衰减归暗（`meanLuma ≤ 0.005`）。

---

### P1-2（T-08）：同步 `WorldGiComposite.shader` 调试视图与主渲染的法线约定

- **问题证据**：
  - [WorldGiComposite.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/Integration/WorldGiComposite.shader#L253)（`DebugView == 7` FarField）仍传入 `bentNormalWS` 给 `WorldGiTraceFarFieldDiffuse`，而主渲染 Pass 0（line 137）已改为传入纯几何法线 `geoNormalWS`。
- **具体修改要求**：
  - 在 Pass 2（DebugView == 7）中直接采样 `FarIrradianceHalf`（若已完成 T-03）或同样从 `_CameraNormalsTexture` 解码 `geoNormalWS` 传入 `WorldGiTraceFarFieldDiffuse`，并在 Pass 2 中补全 `#pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT`（当前 Pass 2 甚至漏了这个编译变体！）。
- **硬性验收标准**：
  - 切换 F1 调试视图到 `FarField` 时，画面完全平滑、无瓷砖法线撕裂与漏光，且与主渲染 FarField 贡献完全一致。

---

### P1-3（T-09）：漫反射/镜面反弹反馈解耦 + 可配置缝隙 AO 压暗下限

- **问题证据**：
  - [WorldGiRendererFeature.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/Integration/WorldGiRendererFeature.cs#L349-L353)：`CaptureOpaqueRadiance` 在 `WorldGiComposite`（已叠加 SSR 镜面高光）**之后**执行，导致光滑金属/镜面的高光尖峰被当作下一帧漫反射反弹源重新注入 `WorldGiSsilvb.compute`。
  - [WorldGiComposite.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/Integration/WorldGiComposite.shader#L141)：`float farVis = lerp(0.55, 1.0, visibility);` 写死了 `0.55` 下限，导致极深缝隙无法压黑。
- **具体修改要求**：
  1. 若需要彻底解耦，可将 `Composite` 拆分为漫反射合成 → `CaptureOpaqueRadiance` → 镜面 SSR 合成（或在 `Capture` 中跳过高金属度像素的高光分量）。
  2. 将 `farVis` 下限暴露为 `WorldGiSettings` 参数 `farOcclusionFloor`（默认 `0.35f`），兼顾“平坦墙面无移动暗带”与“墙角/底座缝隙扎实接触阴影”。
- **硬性验收标准**：
  - 金属球表面高亮区不再向相邻底座/白墙产生异常彩色萤火虫反馈；底座与地面接触缝隙阴影更扎实自然。

---

### P1-4（T-10）：物理能量校准（消除硬编码 `2.20x` 与 `pow(albedo, 0.65)` 非物理提亮）

- **问题证据**：
  - [WorldGiInjectLight.compute](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiInjectLight.compute#L252) 与 [WorldGiPropagate.compute](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiPropagate.compute#L246) 硬编码了 `direct * 2.20` 和 `pow(albedo, 0.65)`，在白色瓷砖室内会导致白墙/白地板偏过曝，削弱红绿墙面色溢层次；且当场景存在非零 `RenderSettings.ambientIntensity` 时，[VoxelDeferred.shader](file:///e:/unityworks/collection/Assets/VoxelSandbox/Shaders/VoxelDeferred.shader#L202) 的 `SampleSH` 会与 `farSkyColor` 双重叠加。
- **具体修改要求**：
  1. 将非物理提亮因子收口到 `WorldGiSettings`（默认保持物理中性 `albedoBoost = 1.0` / 线性反照率，风格化预设再适度提高），并同步微调 `farFieldStrength` 使康奈尔盒白灯室内 `meanLuma` 落在自然区间 `0.32–0.45`、红绿溢色饱和且不发灰。
  2. 当 `overrideFarSkyColor == false` 且 `RenderSettings.ambientIntensity > 0` 时，检查并避免 `farSkyStrength` 与 URP 原生 `SampleSH` 重复叠加。

---

### P1-5（T-11）：对齐 `HiZDepth` Mip 层级（消除未初始化 Mip 4–5）

- **问题证据**：
  - [WorldGiFrameContext.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/Core/WorldGiFrameContext.cs#L16) 定义 `HiZMipCount = 6`，但 [WorldGiHiZ.compute](file:///e:/unityworks/collection/Assets/GI/WorldGI/Core/Shaders/WorldGiHiZ.compute) 只写入 `Mip 0..3`，Mip 4 与 Mip 5 从未写入。
- **具体修改要求**：
  - 将 `WorldGiCameraState.HiZMipCount` 改为 `4`（与 `BuildHiZ4Mips` 严格一致）。

---

### P2-1（T-12）：补齐防漏光与抗跳变自动化 GPU 回归测试

- **问题证据**：
  - 当前 `WorldGiSandboxBuilder.BatchValidateM4SandboxGpu` 只从默认视角（面向后墙 `+Z`）检查密闭室，**未检查面向前墙 `Z = -6` 的视角**（用户此前正是在该视角发现 1 格宽漏光！），也未自动化校验**玩家连续移动跨越 4m 滚动边界时的帧间跳变**与**单块编辑增量封堵**。
- **具体修改要求**：
  1. 在 `WorldGiSandboxBuilder.BatchValidateM4SandboxGpu` 中新增：
     - **T3b（前墙密闭视角）**：将相机旋转 180° 面朝前墙 `Z = -6`（含手动封堵 3×3 门洞），渲染并断言 `meanLuma <= 0.005`，输出 `01b_cave_closed_frontwall.png`。
     - **T3c（单块增量编辑封堵）**：通过 `World.SetBlock(..., notifyGi: true)` 逐块封闭门洞（走增量路径，不调用 `InvalidateClipmap`），渲染 12 帧后断言 `meanLuma <= 0.005`。
     - **T5b（跨 4m 滚动边界暗室/室内稳定性）**：在开灯或开门洞室内让相机沿 Z 轴连续平移 6m（必跨 `scrollVoxels = 4` 边界），记录相邻帧最大平均亮度阶跃，断言无突变（`maxLumaJump < 0.015`）。
- **硬性验收标准**：
  - 新增全部测试项 PASS，且所有截图经肉眼核查无漏光、无斑纹、无跳变。

---

## 3. 通用任意 Mesh 场景扩展改造（M6：解除“方块世界假设”）

当前 WorldGI 在 1m 整数对齐方块世界（`VoxelSandbox`）中已做到零漏光与平滑阴影，但代码里隐含了若干“轴对齐 1m 方块”假设。若要让系统一等支持**任意复杂 Mesh 场景**（如 `GIScene.unity` 教室、15cm 薄墙室内建筑、斜坡屋顶、曲面模型、骨骼动画角色、Unity 地形、Alpha-Cutout 树叶、标准 `URP/Lit` 材质与半透明/Forward 材质），必须按以下 **6 项任务（T-13 至 T-18）** 完整落地，禁止跳过任何子项。

| 编号 | 模块 / 文件 | 改造目标 | 验收基准 |
|---|---|---|---|
| **T-13** | `WorldGiVoxelClipmap.cs` + `WorldGiConeTrace.hlsl` | 恢复 **3 级 6 面环形级联**（L0=`0.25m` / L1=`0.5m` / L2=`1.0m`），薄墙精细与大视野兼得 | 15cm 薄墙正反零穿光，级联边界无亮度台阶 |
| **T-14** | `MeshVoxelSource.cs` + `WorldGiVoxelize.shader` | 保守光栅化 + 反照率原子平均 + 支持 `SkinnedMeshRenderer` / `Terrain` / `LODGroup` / Alpha-Cutout / 双面 `VFACE` | 细长栏杆/斜屋顶无镂空，多材质交界无随机偏色，角色与地形进入 GI |
| **T-15** | `WorldGiInjectLight.compute` + `WorldGiVoxelClipmap.cs` | 太阳直光注入改为 **URP 级联 ShadowMap + 体素混合遮挡** | 百叶窗、细窗格、薄屋檐的太阳间接反弹精准到厘米级 |
| **T-16** | `WorldGiComposite.shader` + `WorldGiConeTrace.hlsl` | 深度导数重建纯几何法线（兼容标准 `URP/Lit` 法线贴图）+ 非整数对齐斜坡/曲面自适应偏移 | 强法线贴图 `URP/Lit` 墙面不碎裂，斜坡/球体无自遮挡或错位 |
| **T-17** | `MeshVoxelSource.cs` | 动态物体脏区更新增加**每帧预算上限**（如每帧最多 6 个脏 AABB）与分帧队列 | 50 个移动刚体/角色同屏无 CPU/GPU 帧率尖峰 |
| **T-18** | `WorldGiConeTrace.hlsl` + `VoxelGlass.shader` / `VoxelWater.shader` | 暴露统一 `WorldGiSampleSurfaceIrradiance()` 公共 HLSL 接口供任意 Forward / 透明 Shader 调用 | 玻璃、水体、布料等透明/Forward 材质自动融入实时 GI，暗室零自发光 |

### T-13：恢复 3 级 6 面环形体素级联（薄墙与大视野兼顾）
- **现状缺陷**：[WorldGiVoxelClipmap.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/WorldGiVoxelClipmap.cs#L19) 当前将 `LevelCount` 收成 `1`（单级 `128×64×128`，`voxelSize = 1.0m`）。任意 Mesh 场景里的 10–15cm 薄墙、门框、桌椅在 `1.0m` 网格下会被合并进同一个体素，导致室内外穿光或道具自遮挡。
- **具体修改要求**：
  1. 在 `WorldGiSettings` 中提供模式或级联配置（例如：`useMultiCascade = true` 时启用 3 级 `64×32×64` 或 `96×48×96` 环形级联：`L0 = voxelBaseSize`（默认 `0.25m`）、`L1 = 2×`、`L2 = 4×`；纯方块大世界也可保留单级 `1.0m` 选项）。
  2. 将 3 级打包为垂直拼接的 3D 纹理（或 Texture3D 分层），保持 6 独立朝向面结构不变（仍严格遵守每 Kernel UAV ≤ 8）。
  3. 在 `WorldGiConeTrace.hlsl` 中按采样点位置与圆锥直径自动选择最精细有效级联，并在级联外缘 `4` 个体素宽度内做平滑线性混合，消除级联跳变台阶。
- **硬性验收标准**：
  - 在 `GIScene.unity` 中 15cm 墙体与薄桌面无穿光；相机连续穿越 L0→L1→L2 级联边界时无肉眼可见亮度跳变。

### T-14：通用水密 Mesh 体素化（保守光栅化 + 原子平均 + 全渲染源支持）
- **现状缺陷**：
  - [WorldGiVoxelize.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiVoxelize.shader#L145) 用 `InterlockedMax` 写 RGBA8 反照率，多材质/复杂贴图落入同一体素时会按高位盲目覆盖导致随机色偏与闪烁；
  - 缺少保守光栅化，细长三角形/斜屋顶边缘易漏体素；
  - [MeshVoxelSource.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/MeshVoxelSource.cs#L75) 仅扫描 `MeshRenderer`，遗漏 `SkinnedMeshRenderer`、`Terrain`、`LODGroup`，且忽略材质 `_ALPHATEST_ON` / `_Cutoff` 与双面 `VFACE`。
- **具体修改要求**：
  1. **保守光栅化**：在 `WorldGiVoxelize.shader` 中增加 Geometry Shader，按三角形法线最大分量自动选择投影主轴（单趟替代 3 趟重绘，性能反而提升），并将三角形三条边沿投影平面外扩半个像素（`0.5 / viewportSize`），保证任意细小/倾斜三角形 100% 水密。
  2. **反照率原子累加平均**：将体素 Albedo 写入改为定点数累加（例如 3 个 `R32_UInt` 通道或低位计数高位累加 CAS 循环），在 `InjectDirectLight` 读取时除以命中次数还原真实平均反照率。
  3. **全渲染源与材质支持**：
     - `MeshVoxelSource` 扩展收集 `SkinnedMeshRenderer`（使用共享复用的 `Mesh` 对象执行 `BakeMesh`，严禁每帧 `new Mesh()` 产生 GC，且可每 2–4 帧更新一次）与 `Terrain`（通过轻量 Compute 采样高度图与地表 SplatMap 写入体素）。
     - 若物体挂载 `LODGroup`，优先选取最低非剔除几何误差的 LOD 网格进行体素化。
     - `MaterialPropertyBlock` 同步材质的 `_Cutoff` 与是否启用 `_ALPHATEST_ON`，在 `WorldGiVoxelize.shader` 片元中执行 `clip(tex.a - _Cutoff)`；对双面材质（`Cull == Off`）根据 `VFACE` 翻转 `normalWS` 写入正反两面 `faceBits`。
- **硬性验收标准**：
  - 细长斜梁/栏杆/斜屋顶体素化无破洞；复杂彩色贴图模型体素化后色溢颜色准确无闪烁；动画角色与 `Terrain` 均能正确遮挡并反弹间接光；每帧托管内存分配 `0 B`。

### T-15：太阳直光注入升级为 URP ShadowMap + 体素混合遮挡
- **现状缺陷**：[WorldGiInjectLight.compute](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiInjectLight.compute#L78) 仅靠粗体素步进判断太阳阴影，无法表达百叶窗、细窗格、斜屋檐等亚体素遮挡。
- **具体修改要求**：
  1. 在 `WorldGiInjectLight.compute` 中引入 URP 主光阴影采样（采样 `_MainLightShadowmapTexture` 与 `_MainLightWorldToShadow` 级联矩阵）。
  2. 在主光阴影有效距离内，取 `min(shadowMapVis, voxelVis)`（或近处 L0 优先 ShadowMap + 超出阴影距离回退 `TraceSunVoxelVisibility`），并对体素中心沿 `faceNormal * 0.35 * voxelSize` 偏移采样，防止体素自阴影。
- **硬性验收标准**：
  - `GIScene.unity` 教室窗格/百叶窗透射进室内的阳光反弹形态与真实直射光斑精准对齐；超出阴影距离的远景建筑依然保持正确遮蔽不漏光。

### T-16：深度导数重建纯几何法线 + 非整数网格斜坡/曲面适配
- **现状缺陷**：
  - 标准 `URP/Lit` 材质的 `DepthNormals` Pass 在启用 `_NORMALMAP` 时输出的是**含法线贴图的法线**，会导致 [WorldGiComposite.shader](file:///e:/unityworks/collection/Assets/GI/WorldGI/Integration/WorldGiComposite.shader#L118) 读取 `_CameraNormalsTexture` 时仍受强法线贴图干扰，在凹凸砖墙/石壁上出现块状光影变形。
  - 当前 `WorldGiConeTrace.hlsl` 的 `-0.5 * faceNormal` 偏移假设墙面严格落在体素整数边界；对于不对齐网格的斜坡、曲面、15cm 薄墙，需要更稳健的偏移策略。
- **具体修改要求**：
  1. 在远场追踪 Pass（`WorldGiFarTrace.compute` / `WorldGiComposite.shader`）中，通过当前像素与上下左右最小深度差邻居的 `posWS` 叉乘重建**真正不受法线贴图影响的屏幕空间几何平面法线 `reconstructedGeoN`**（自动选取深度连续的一侧差分，避免物体轮廓边缘法线炸裂），并用它驱动圆锥起点偏移与半球切空间。
  2. 当启用多级联精细 Mesh 模式（`voxelSize <= 0.35m`）时，将圆锥起点法线偏移调整为 `originWS = posWS + reconstructedGeoN * (voxelSize * 0.65)`，并将 6 面偏移量按 `facePlaneOffset`（方块整数网格 `0.5`，通用任意 Mesh `0.25`）可配置，兼顾斜坡/曲面平滑过渡与薄墙零漏光。
- **硬性验收标准**：
  - 对贴有强法线贴图（`BumpScale = 1.5`）的标准 `URP/Lit` 墙面、45° 斜屋顶、大型曲面球体与圆柱，间接光阴影平滑连续，无凹凸斑纹、无自遮挡黑斑。

### T-17：动态 Mesh 物体分帧更新预算控制
- **现状缺陷**：[MeshVoxelSource.cs](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/MeshVoxelSource.cs#L135-L154) 将所有移动物体的新旧包围盒一次性塞入 `dirtyBounds` 当帧同步重绘，动态物体数量增多时会导致明显帧率抖动。
- **具体修改要求**：
  1. 在 `MeshVoxelSource` 中维护待更新脏区队列，每帧限制最多处理 `maxDynamicDirtyRegionsPerFrame`（默认 `6`）个动态包围盒，优先处理距离相机最近的物体。
  2. 对相邻或重叠的动态脏 AABB 做轻量合并，减少重复 `ClearVoxelRegion` + `DrawMesh` 次数。
- **硬性验收标准**：
  - 场景中同时移动 30 个以上动态 Mesh 道具时，FarField 更新耗时稳定无尖峰，无残留残影（所有队列项在数帧内完全清空）。

### T-18：暴露通用 Forward / 半透明材质 GI 采样接口
- **现状缺陷**：当前只有 URP Deferred 不透明物体经过 `WorldGiComposite`，所有 Forward 材质与半透明材质（玻璃、水体、布料、特效粒子）均无法享受 6 面体素 GI。
- **具体修改要求**：
  1. 在 [WorldGiConeTrace.hlsl](file:///e:/unityworks/collection/Assets/GI/WorldGI/FarField/Shaders/WorldGiConeTrace.hlsl) 中新增公开函数：
     - `float3 WorldGiSampleSurfaceDiffuse(float3 posWS, float3 normalWS, float3 skyColor)`（3 根轻量化圆锥，适合 Forward/透明物体漫反射）；
     - `float3 WorldGiSampleSurfaceSpecular(float3 posWS, float3 normalWS, float3 reflDirWS, float roughness, float3 skyColor)`（单根镜面圆锥，适合玻璃/水面环境反射）。
  2. 将 `VoxelGlass.shader` 与 `VoxelWater.shader` 接入该接口，并在文档中给出自定义 URP Forward Shader 的 3 行接入示例。
- **硬性验收标准**：
  - 密闭暗室内的玻璃、水体与自定义 Forward 物体随室内开灯/关灯/开门实时同步明暗与红绿溢色，彻底消除暗室自发光。

---

## 4. 标准执行与 Unity 实机 GPU 验收流程（不可跳过）

参照根目录 `unitycheck.skill`，**不得干扰用户当前打开的主 Unity Editor**，所有实机验证必须在 `.Verification` 独立副本中完成：

### 第一步：同步最新代码与资源到 `.Verification`
```powershell
robocopy "e:\unityworks\collection\Assets\GI\WorldGI" "e:\unityworks\collection\.Verification\Assets\GI\WorldGI" /MIR /FFT /NP /NFL /NDL
robocopy "e:\unityworks\collection\Assets\VoxelSandbox" "e:\unityworks\collection\.Verification\Assets\VoxelSandbox" /MIR /FFT /NP /NFL /NDL
robocopy "e:\unityworks\collection\Assets\Settings" "e:\unityworks\collection\.Verification\Assets\Settings" /E /FFT /NP /NFL /NDL
```
> 注意：使用 `robocopy` 后在 PowerShell 中检查 `$LASTEXITCODE -lt 8`（robocopy 0–7 均为成功）。

### 第二步：运行三项完整 GPU 回归（禁止加 `-nographics`）
1. **沙盒 M4 全项 + 1080p 基准**：
   ```powershell
   $p = Start-Process -FilePath 'D:\unity\unity\2022.3.62f3\Editor\Unity.exe' -ArgumentList @(
     '-batchmode','-quit',
     '-projectPath','e:\unityworks\collection\.Verification',
     '-executeMethod','Collection.WorldGI.Editor.WorldGiSandboxBuilder.BatchValidateM4SandboxGpu',
     '-logFile','e:\unityworks\collection\Artifacts\unitycheck-m4.log'
   ) -Wait -PassThru
   Write-Output "M4 ExitCode=$($p.ExitCode)"
   ```
2. **复杂 Mesh 场景 M5（`GIScene.unity`）+ 运动稳定性**：
   ```powershell
   $p = Start-Process -FilePath 'D:\unity\unity\2022.3.62f3\Editor\Unity.exe' -ArgumentList @(
     '-batchmode','-quit',
     '-projectPath','e:\unityworks\collection\.Verification',
     '-executeMethod','Collection.WorldGI.Editor.WorldGiValidation.RunM5Suite',
     '-logFile','e:\unityworks\collection\Artifacts\unitycheck-m5.log'
   ) -Wait -PassThru
   Write-Output "M5 ExitCode=$($p.ExitCode)"
   ```
3. **终审全量回归（含 `OceanScene` 零污染）**：
   ```powershell
   $p = Start-Process -FilePath 'D:\unity\unity\2022.3.62f3\Editor\Unity.exe' -ArgumentList @(
     '-batchmode','-quit',
     '-projectPath','e:\unityworks\collection\.Verification',
     '-executeMethod','Collection.WorldGI.Editor.WorldGiValidation.RunFinalAudit',
     '-logFile','e:\unityworks\collection\Artifacts\unitycheck-final.log'
   ) -Wait -PassThru
   Write-Output "Final ExitCode=$($p.ExitCode)"
   ```

### 第三步：强制人工/视觉核查截图（禁止只看 ExitCode）
必须使用 `read_file` 实际查看以下最新截图，确认**零漏光、零斑马纹、零方块锯齿、零过曝**：
- `.Verification\Artifacts\WorldGI-M4\01_cave_closed.png`（全黑无角漏）
- `.Verification\Artifacts\WorldGI-M4\01b_cave_closed_frontwall.png`（前墙全黑无 1 格亮带）
- `.Verification\Artifacts\WorldGI-M4\02b_doorway_scatter.png`（门洞散射平滑、柱子与底座无条纹/锯齿）
- `.Verification\Artifacts\WorldGI-M4\03_torch_stylized.png`（康奈尔盒红绿溢色均匀自然）
- `.Verification\Artifacts\WorldGI-M4\04_outdoor_sandbox_world.png`（户外草地/水体/玻璃/树影正常）

---

## 5. 最终交付硬性自检表（全部打钩前禁止结束任务）

执行模型在向用户输出最终总结前，必须逐项核对以下 10 条；**只要有任意一条为否，就必须继续修复而不得停手**：

- [ ] 所有 `P0` 任务（T-01 至 T-06）代码已直接写入主工作区 `e:\unityworks\collection\Assets\`，无占位符或 TODO。
- [ ] 所有 `P1` 任务（T-07 至 T-11）与 `P2` 回归用例（T-12）均已完成落盘。
- [ ] 若本次任务包含通用 Mesh 扩展（M6），T-13 至 T-18 已全部落盘，且 `GIScene.unity`（标准 `URP/Lit` + 复杂 Mesh + 薄墙 + 强法线贴图）与动态角色/透明材质均已实测通过。
- [ ] 日志中 **0 条 C# 编译错误/警告**，**0 条 Shader/Compute 编译错误**（包括 D3D11 UAV ≤ 8 检查）。
- [ ] `BatchValidateM4SandboxGpu` 输出 `WORLDGI_M4_SANDBOX_GPU_OK`，退出码 `0`。
- [ ] `RunM5Suite` 输出 `WORLDGI_M5_VALIDATION_OK`，退出码 `0`（含 `GIScene.unity` Mesh 体素化修复验证与 `T6 = 0.000000`）。
- [ ] `RunFinalAudit` 输出 `WORLDGI_FINAL_AUDIT_OK`，退出码 `0`（`OceanScene` 零污染）。
- [ ] 1080p 沙盒 WorldGI 全层增量已从 `+10.650 ms` 压降至 **`≤ 5.0 ms`**，且 `T3` / `T3b` / `T3c` 密闭室 `meanLuma ≤ 0.005`。
- [ ] 每帧托管内存分配 `0 B`（无 `new Mesh()` / 无每帧数组分配）。
- [ ] 已实际读取并肉眼核对全部新生成截图，回复中给出修改文件链接、前后实测性能对比表与截图结论，**无推诿、无未完成借口**。
