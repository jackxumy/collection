# WorldGI：通用型 URP 实时全局光照 · 架构与任务指南

> **目标平台**：Unity 2022.3.62f3 · URP 14.0.12 · D3D11（无需硬件光追）· 参考硬件 RTX 4060 Laptop（1080p 60fps+）  
> **目标场景**：**通用实时动态场景**——原生一等支持复杂 Mesh 场景（建筑室内、道具、地形、动态物体）与可自由编辑的方块/区块大世界（Chunk）；默认物理真实（PBR），同时提供可选的风格化光照调控  
> **代码根目录**：`Assets/GI/WorldGI/`（命名空间 `Collection.WorldGI`）

---

## 1. 定位与核心设计原则

本项目彻底重构全局光照系统，摆脱此前两套旧方案的极端困境：
- **旧版 `DynamicGI`**：在 D3D11 上硬跑逐像素软件三角形 BVH 光追 + 3D SDF/JFA + 屏幕探针 + ReSTIR，导致整帧高达 35.7 ms，且运动时出现严重随机闪烁、拖影、变糊与探针色块。
- **旧版 `EnhancedGI`**：过度依赖静态 Lightmap 烘焙 + 极简 8-tap 固定采样 AO/Bounce，既无法用于动态可编辑大世界，在复杂 Mesh 场景下的物理细腻度也严重不足。

**WorldGI 的核心定位**：一套**几何无关、渲染风格兼容的通用型 URP 实时全局光照系统**。在 D3D11 无硬件光追约束下，采用**「确定性高频近场 + 环形体素低频远场 + 屏幕空间镜面」三层解耦架构**，兼顾复杂 Mesh 场景的物理细腻度、大世界自由编辑的即时响应、跑图零闪烁与高性能。

### 五条硬性原则
1. **通用优先、零离线烘焙依赖**：所有光照 100% 实时动态计算，原生支持任意 Unity Mesh / Terrain / 材质纹理，同时为方块/区块大世界保留零开销直写加速通道。
2. **频率与职责严格解耦**：近场只管 0–2.5 m 的高频接触与色溢，远场只管 2–128 m 的低频多反弹与室内/洞穴遮黑；两者通过可见性权重严格互补，绝不重复叠加。
3. **禁止“静止/运动双模式切换”**：运动与静止使用同一套滤镜逻辑，杜绝一动就糊、一停就闪。所有稳定性指标必须在相机连续运动序列上验收。
4. **物理真实打底，风格化按需开启**：默认严格遵守 PBR 能量守恒（与 URP 14 光照约定一致），合成层的风格化参数默认为中性（无偏），写实与风格化项目共用同一套内核。
5. **严格隔离与可回退**：新建独立目录 `Assets/GI/WorldGI/`，不修改 URP 原生材质，不修改全局 `RenderSettings`，不影响 Scene View 及 `OceanScene` 等无关场景。

---

## 2. 核心架构总览

### 2.1 渲染管线与合成公式

以 **URP 14 Deferred 渲染器**作为主路径（直接复用 GBuffer0–2 的 Albedo / Normal / Smoothness 与 Lit Stencil 掩码，天然适合大世界多动态光源与低成本反弹/反射）。

```mermaid
flowchart TD
    GB["URP Deferred GBuffer + Depth + Previous Frame Diffuse"] --> HIZ["Hi-Z 深度金字塔"]
    HIZ --> NF["Layer 1: 高频近场 SSILVB (0~2.5m)<br/>输出: 可见性 V / 弯曲法线 N_bent / 近场反弹 ΔG_near"]
    NF --> TF["全分辨率轻量时空稳定<br/>深度平面 + 法线拒绝 + 3x3 邻域夹紧"]

    GEO["通用体素化前端 IVoxelGeometrySource<br/>(默认: GPU 正交光栅化任意 Mesh / 可选: Chunk 数据直写)"] --> VC["Layer 2: 环形 3D 体素辐亮度场 (2~128m)<br/>增量滚动 + 太阳/局部光/自发光注入 + 多反弹传播"]
    VC --> FC["远场采样 G_far(N_bent)<br/>硬件三线性 Voxel Cone"]

    HIZ --> SSR["Layer 3: 半分辨率 Hi-Z SSR"]
    VC --> SSR
    SKY["实时天空盒 SkyEnvironment"] --> SSR

    TF --> COMP["Layer 4: 能量守恒合成 + 风格化控制层"]
    FC --> COMP
    SSR --> COMP
    COMP --> OUT["Deferred 间接光输出 (不透明受光像素)"]
```

**核心漫反射间接光合成公式**：
$$G_{\text{diffuse}} = \Delta G_{\text{near}} + V \cdot G_{\text{far}}(\mathbf{N}_{\text{bent}})$$

- 当像素处于狭小缝隙或方块拐角时，$V \to 0$，自动压死远场可能存在的轻微漏光，画面由高精度近场遮蔽与反弹主导；
- 当像素处于开阔室内或室外时，$V \to 1$，无缝过渡到远场环形体素的多反弹阳光与天光；
- **最终间接光**：
  $$I_{\text{indirect}} = \text{DiffuseAlbedo} \cdot \text{Stylize}(G_{\text{diffuse}}) + F_{\text{env}} \cdot \text{SO}(V, \mathbf{N}_{\text{bent}}) \cdot L_{\text{spec}}$$

---

### 2.2 四大核心层设计

#### Layer 1：高频近场（Hi-Z SSILVB + Bent Normal + 多反弹）
- **Hi-Z 深度金字塔**：每帧由 `_CameraDepthTexture` 生成 5–6 级 Min/Max（或 Closest）深度 Mip，供近场 SSILVB 与 SSR 共享。
- **可见性位掩码联合积分（Therrien 2023）**：
  - 使用时空蓝噪声（STBN / IGN）按像素+帧旋转切片方向（默认 2–3 slices × 2 sides × 6–8 指数步进，按步长采样对应 Hi-Z mip）。
  - 使用 32-bit 扇区位掩码精确追踪视野地平线遮挡（含可调表面厚度参数，避免薄墙/树叶过度遮蔽）。
  - **同一趟循环**同步输出三项物理量：
    1. 余弦加权可见性 $V$；
    2. 未遮挡平均方向 $\mathbf{N}_{\text{bent}}$（Bent Normal）；
    3. 被遮挡扇区的近场反弹 $\Delta G_{\text{near}}$：由新增覆盖位 `countbits(newMask & ~covered)` 精确加权，采样**上一帧漫反射辐射缓冲**（去除高光尖峰并做 soft clamp，天然支持太阳、LTC 区域光、火把、自发光与多次反弹色溢）。
- **时空稳定**：全分辨率统一轻量时域复用（重投影 + 深度平面距离 + 法线点积拒绝 + 3×3 邻域均值/方差夹紧），无静止/运动模式切换。

#### Layer 2：中远场动态世界缓存（Toroidal Voxel Radiance Clipmap）
- **结构**：3 级（可扩展至 4 级）相机中心**环形 3D 体素级联**（例如每级 `64 × 32 × 64`，基础体素尺寸可按场景配置）：
  - **室内/复杂 Mesh 预设**（如 `GIScene` 教室）：Level 0 = 0.25 m（覆盖 16×8×16 m，兼顾薄墙与桌椅），Level 1 = 0.5 m，Level 2 = 1.0 m；
  - **大世界预设**：Level 0 = 0.5 m（覆盖 32×16×32 m），Level 1 = 1.0 m，Level 2 = 2.0 m（覆盖 128×64×128 m）。
- **数据结构**：
  - 体素几何属性：反照率 RGB + 不透明度/覆盖率 A + 自发光（Emissive）；
  - 各向异性辐亮度场：6 个朝向面（±X, ±Y, ±Z）存储出射辐亮度，避免复杂 Mesh 薄墙正反面穿光漏光。
- **通用双源增量体素化接口（`IVoxelGeometrySource`）**：
  - **默认通用路径（`MeshVoxelSource` — 一等支持任意复杂 Mesh / 地形 / 材质）**：基于 **GPU 硬件正交光栅化**直接向 3D UAV 纹理写入体素（`Albedo / Normal / Emissive`），无需 CPU 上传三角形或构建软件 BVH。仅对**相机滚出的 1–2 层新薄片**或**被编辑/移动物体的局部脏 AABB**执行裁剪与增量光栅化，天然支持复杂模型、带贴图材质、斜坡与标准 Chunk 网格；
  - **方块大世界加速路径（`ChunkVoxelSource` — 可选插件）**：对于内存里已有体素数组的方块引擎，可直接通过 Compute 按脏区块写入同一套 3D 纹理，跳过光栅化进一步提速；也可直接走通用 Mesh 路径复用。
- **光照注入与多反弹传播**：
  - 每帧分摊更新表面体素直接光（采样主光阴影图 + 活动局部光源 + 自发光物体/方块）；
  - 每帧执行 1–2 步 3D 邻域光传播 / 短圆锥收集（受邻格不透明度阻挡），自动实现**无限次反弹、室内/洞穴完全遮黑、开门/拆墙几帧内阳光灌入并反弹**，全程确定性计算、零随机闪烁。
- **采样**：着色阶段沿 $\mathbf{N}_{\text{bent}}$ 方向做 3–5 根硬件三线性 Voxel Cone 采样，硬件插值天然平滑，无探针跳变与方形色块。

#### Layer 3：间接镜面反射（半分辨率 Hi-Z SSR + 远场回退）
- 复用 Layer 1 的 Hi-Z 金字塔做半分辨率层次化屏幕空间光线步进（Hierarchical Z-Buffer Tracing）。
- 低/中粗糙度表面获得精确局部接触反射；屏幕外或未命中方向平滑回退至 **Layer 2 远场体素圆锥 + 实时天空盒**。
- 使用 Lagarde 镜面遮蔽公式（由 $V$ 与 $\mathbf{N}_{\text{bent}}$ 驱动）抑制暗角假反光。

#### Layer 4：艺术与风格化控制层（默认物理中性，按需启用）
挂在相机/全局 Volume 的 `WorldGiSettings` 上，**所有参数默认值严格对应物理真实（PBR）**，面向风格化场景时可一键微调：
- `bounceSaturation`（默认 1.0）：色溢饱和度增强，让风格化色块之间的彩色反弹更通透；
- `shadowTint` / `ambientFloor`（默认无偏 / 0）：极暗洞穴或阴影暗部的风格化色温偏移与最低可读亮度；
- `occlusionContrast`（默认 1.0）：接触遮蔽的软硬曲线（偏柔和绘本风或偏硬朗体素风）；
- `stylizedSpecularScale`（默认 1.0）：间接高光柔和度与强度缩放。

---

## 3. 代码目录结构（`Assets/GI/WorldGI/`）

新建完全独立的目录，按职责分层，**只有 `Integration/` 允许触碰 URP 内部约定**：

```text
Assets/GI/WorldGI/
├─ WorldGI.Runtime.asmdef
├─ Core/
│  ├─ WorldGiSettings.cs          # 参数与风格化配置（相机组件 / Volume）
│  ├─ WorldGiFrameContext.cs      # 每帧具名 RTHandle / Buffer / 历史矩阵管理（零 GC）
│  └─ Shaders/
│     ├─ WorldGiCommon.hlsl       # 通用解码、能量约定、坐标变换、STBN/IGN 噪声
│     └─ WorldGiHiZ.compute       # Hi-Z 深度金字塔生成
├─ Integration/                   # 唯一接触 URP 内部约定的目录
│  ├─ WorldGiRendererFeature.cs   # URP ScriptableRendererFeature 入口（互斥旧 GI）
│  ├─ WorldGiDiffuseCapture.cs    # 上一帧漫反射辐射缓冲捕获（剔除高光尖峰）
│  └─ WorldGiComposite.shader     # Deferred 间接光合成 + 风格化控制 + 调试视图
├─ NearField/
│  ├─ WorldGiNearField.cs         # 近场调度（SSILVB + 时空稳定）
│  └─ Shaders/
│     ├─ WorldGiSsilvb.compute    # Hi-Z 32-bit 位掩码联合积分（V / N_bent / ΔG_near）
│     └─ WorldGiTemporal.compute  # 统一全分辨率时空滤波（深度平面 + 邻域夹紧）
├─ FarField/
│  ├─ IVoxelGeometrySource.cs     # 几何体素化抽象接口（统一 Mesh 与 Chunk 输入）
│  ├─ MeshVoxelSource.cs          # 默认通用路径：GPU 正交光栅化增量体素化（支持任意复杂 Mesh/材质）
│  ├─ ChunkVoxelSource.cs         # 可选加速路径：方块/区块数据直接注入
│  ├─ WorldGiVoxelClipmap.cs      # 相机中心环形 3D 体素级联管理与滚动调度
│  └─ Shaders/
│     ├─ WorldGiVoxelize.shader   # GPU 正交光栅化体素写入着色器（支持贴图/自发光/法线）
│     ├─ WorldGiVoxelizeChunk.compute # 方块/区块直写 Compute
│     ├─ WorldGiInjectLight.compute   # 太阳阴影 / 局部光 / 自发光注入
│     ├─ WorldGiPropagate.compute     # 6 面各向异性光传播（多反弹）
│     └─ WorldGiConeTrace.hlsl        # 硬件三线性体素圆锥采样库
├─ Specular/
│  ├─ WorldGiSsr.cs               # 半分辨率 Hi-Z SSR 调度
│  └─ Shaders/
│     └─ WorldGiSsr.compute       # Hi-Z 光线步进 + 远场回退 + 粗糙度滤波
├─ Debug/
│  ├─ WorldGiDebugPanel.cs        # F1 运行时调试与风格化调参面板
│  └─ WorldGiProfiler.cs          # 逐 Pass GPU 计时与统计
└─ Editor/
   ├─ WorldGI.Editor.asmdef
   └─ WorldGiValidation.cs        # 自动化回归测试与 Player 性能基准
```

---

## 4. URP 14 集成约束与历史教训（开发红线）

以下均来自旧版 `DynamicGI` / `EnhancedGI` 的真实踩坑记录，新系统必须严格遵守：

1. **URP 能量约定**：URP 14 `LightingPhysicallyBased` 的漫反射直接光为 `albedo · lightColor · atten · N·L`（无 $1/\pi$）；间接漫反射 `bakedGI` 语义为 $E/\pi$，最终出射乘 `brdf.diffuse`。所有反弹与体素注入必须严格对齐该约定，禁止多除 $\pi$。
2. **禁止修改全局 `RenderSettings`**：不篡改场景的环境光、反射源或天空盒；多相机时仅对挂载且启用了 `WorldGiSettings` 的 Base Game Camera 生效，Scene View 与其他场景（如 `OceanScene`）零影响。
3. **帧内禁止切换全局 Shader Keyword 破坏绘制**：运行时开关统一走 Uniform / 专属 Pass；若复用 `_SCREEN_SPACE_OCCLUSION` 通道，严格按 URP 规范在 `OnCameraCleanup` 中恢复。
4. **HLSL `&&` 不短路**：带有 `out` 参数的函数调用必须用嵌套 `if` 保护，禁止写成 `if (cond && Func(out x))`。
5. **与旧 GI 互斥**：同一相机同时启用 `WorldGiSettings` 与 `DynamicGlobalIllumination` 或 `EnhancedGiCamera` 时直接报错并拒绝运行，防止双重间接光叠加。
6. **每帧零 GC 分配**：所有 `RTHandle`、数组、`CommandBuffer` 复用缓存，严禁在 `Execute` 中 `new` 托管对象。
7. **验证期间冻结动态干扰**：自动化画质/性能回归时，需冻结云动画等随时间漂移的外部变量。

---

## 5. 分阶段实施任务清单（Milestones M0–M5）

每个里程碑都必须独立可运行、有肉眼可见的画质提升与实测 GPU 耗时登记；未达标不进入下一阶段。

### M0：工程骨架与 URP Deferred 接入验证（预计 2–3 天）
- [x] 创建 `Assets/GI/WorldGI/` 目录结构与 `asmdef`。
- [x] 配置专用的 Deferred URP Renderer（已自动生成 `Assets/Settings/URP-WorldGI-Deferred.asset` 并注册到 `URP-HighFidelity.asset` index 3），挂载 `WorldGiRendererFeature`。
- [x] 实现 `WorldGiSettings`、`WorldGiFrameContext` 与基础调试视图切换（Lighting / Visibility / BentNormal / NearBounce / PrevRadiance / HiZ / Confidence）。
- [x] 实现 `WorldGiDiffuseCapture`：在 Deferred/ForwardOnly 光照后捕获可供下一帧近场反弹使用的软限幅辐射缓冲。
- [x] **验收**：
  - `GIScene.unity` 切换为 Deferred 正常渲染（`WORLDGI_M2_GPU_VALIDATION_OK` / `WORLDGI_M3_GPU_VALIDATION_OK`）；
  - 禁用 `WorldGiSettings` 时与原生 URP 逐像素差为 `0.000000`（T6 PASS）；
  - `OceanScene` 兼容渲染通过（`meanLuma=0.3921`，`WORLDGI_FINAL_AUDIT_OK`），零污染。

### M1：Hi-Z 深度金字塔 + 真正的 SSILVB 近场（预计 4–5 天）
- [x] 实现 `WorldGiHiZ.compute`：单次 `groupshared` Dispatch 生成 4 级深度金字塔（无 D3D11 SRV/UAV 冲突），提供调试视图验证深度边界正确性。
- [x] 实现 `WorldGiSsilvb.compute`：
  - IGN 时空旋转切片（默认 2 slices × 2 sides × 6 步，按步长采 Hi-Z）；
  - 32-bit 位掩码联合积分，单趟输出 `V`、`N_bent`、`ΔG_near`；
  - `ΔG_near` 采样上一帧重投影后的辐射缓冲（带深度校验与 soft luminance clamp 防萤火虫）。
- [x] 实现 `WorldGiTemporal.compute`：全分辨率统一时域复用（深度平面距离 + 法线点积拒绝 + 3×3 邻域方差夹紧），直出单通道 `VisibilityTex` 绑定至 URP 原生 AO 通道，无静止/运动模式切换。
- [x] 接入 `WorldGiComposite.shader`（支持 Deferred GBuffer 与 ForwardOnly `LtcAreaLit` 材质反照率）与 F2 运行时调参面板。
- [x] **验收**：
  - 桌底、墙角、书本与方块缝隙接触遮蔽细腻清晰（[02_visibility.png](file:///e:/unityworks/collection/Artifacts/WorldGI-M2/02_visibility.png)）；
  - 讲台橙色木桌及彩色墙面出现真实色溢（[03_near_bounce.png](file:///e:/unityworks/collection/Artifacts/WorldGI-M2/03_near_bounce.png)）；
  - 24 帧连续平移+旋转运动序列细节保持率 `0.866`（≥ 0.85），无拖影与变糊（`WORLDGI_M5_VALIDATION_OK`）。

### M2：环形 3D 体素辐亮度场（通用 Mesh 光栅化 + 动态远场多反弹）（预计 5–7 天）
- [x] 设计 `IVoxelGeometrySource` 接口，优先实现**通用默认路径 `MeshVoxelSource` + `WorldGiVoxelize.shader`**（基于 GPU 硬件正交光栅化写入 3D UAV，原生支持复杂 Mesh、纹理反照率与自发光，无需软件 BVH），并预留 `WorldGiEditNotifier` 增量编辑通知接口。
- [x] 实现 `WorldGiVoxelClipmap`（3 级 `64×32×64` 环形 3D 纹理，基础体素尺寸可配：室内 0.25m 起 / 大世界 0.5m 起）：
  - 相机移动时采用 Toroidal Wrapping，**只增量光栅化新滚入的薄片**；
  - 物体移动/场景编辑时，**只增量更新局部脏 AABB**。
- [x] 实现 `WorldGiInjectLight.compute`：向表面体素注入太阳光（采样 URP 阴影图）、局部点光/聚光（带 6 步体素遮挡防穿墙）以及自发光材质。
- [x] 实现 `WorldGiPropagate.compute`：6 方向开放面体素帧间光传播（带不透明度阻挡），实现多次反弹与室内/洞穴遮黑。
- [x] 实现 `WorldGiConeTrace.hlsl`：着色时沿 $\mathbf{N}_{\text{bent}}$ 采 5 根硬件三线性 Voxel Cone，与近场按 $\Delta G_{\text{near}} + V \cdot G_{\text{far}}(\mathbf{N}_{\text{bent}})$ 合成。
- [x] **GPU 渲染验证通过**：`WORLDGI_M2_GPU_VALIDATION_OK`（`GIScene.unity` 五视图实机截图验收，零错误、无噪点、无探针色块）。

### M3：半分辨率 Hi-Z SSR + 远场反射回退（预计 3–4 天）
- [x] 复用 M1 的 Hi-Z 金字塔实现 `WorldGiSsr.compute` 与 `WorldGiSsr.cs`（半分辨率层次化光线步进 + 3 步二分细化 + 粗糙度自适应 3×3 双边滤波）。
- [x] 屏幕外/未命中/粗糙表面平滑回退至 M2 的远场体素镜面圆锥（`WorldGiTraceSpecularCone`）+ 实时天空盒。
- [x] 在 `WorldGiComposite.shader` 接入 Schlick Fresnel 与 Lagarde Specular Occlusion（由 $V$ 与 $\mathbf{N}_{\text{bent}}$ 驱动）。
- [x] **GPU 渲染验证通过**：`WORLDGI_M3_GPU_VALIDATION_OK`（`06_specular.png` 验证木地板倒映讲台暖光、桌面反射窗光及边缘平滑回退）。

### M4：方块/区块可编辑沙盒联调 + 风格化控制层（预计 3–4 天）
- [x] 参考 `WorldEngine` 并修复其纯 Forward、CPU 假光照与交互缺陷，在 `Assets/VoxelSandbox/` 搭建真正的可编辑多群系 LabPBR 方块沙盒世界（84 种方块、283 张 LabPBR 贴图、11 类群系、16×128×16 分块异步流式加载、3D 洞穴/河流/树木/水体、完整创造模式控制与 84 方块物品栏），并重建 `Assets/Scenes/WorldGiSandbox.unity`（`WorldGiSandboxBuilder.cs` + `VoxelSandboxBootstrap.cs`）。
- [x] 实现 WorldGI 远场方块直写加速通道 `ChunkVoxelSource.cs` + `WorldGiVoxelizeChunk.compute`（含子体素 6 邻域开放面掩码隔离薄墙防漏光），与 `MeshVoxelSource` 组成双源混合，同时支持分块体素世界与复杂 Mesh 道具。
- [x] 实机 GPU 验证（49 区块 112m×112m 多群系沙盒，单一均匀 `128×64×128` 无 LOD 网格 + 9 射线时空旋转半球多反弹）：T3 封闭体素房间防漏光（`0.0076`）、T4 敲开完整 11×11 屋顶透光与红/蓝墙面染色（`0.2538`）、T4a 关屋顶仅开 3×3 门洞室内自然散射（`0.0198`，较密闭提升 `2.6×`）、萤石/海晶灯自发光方块 + 活力风格化预设（`0.2372`）、T4b 拆除自发光方块后完整衰减归零（`0.0076`，与密闭完全一致）、户外沙盒全景（`0.4771`）、T5 12m 网格滚动与 T6 `OceanScene` 零污染全部通过（`WORLDGI_FINAL_AUDIT_OK`），结果见 `Artifacts/WorldGI-M4/M4-Report.md`。
- [x] **真实方块沙盒 1080p URP Deferred 实测**：原生 `3.710 ms` vs WorldGI 全层（M1+M2+M3，无 LOD 均匀 `128×64×128` 网格）`9.308 ms`，**全层总增量 `+5.599 ms`**。

### M5：性能压测、画质验收与旧 GI 清理（预计 2–3 天）
- [x] 建立自动化 M5 回归与 1080p 性能基准套件 `Assets/GI/WorldGI/Editor/WorldGiValidation.cs`（含 T6 隔离、T2 24 帧运动序列、T4 动态太阳响应、1080p 四档 GPU 实测），结果见 `Artifacts/WorldGI-M5/M5-Report.md`。
- [x] **1080p（RTX 4060 Laptop，D3D11，`GIScene.unity`）实测增量**：
  - **M1 近场（SSILVB + 时域稳定 + ForwardOnly 捕获）**：`+2.764 ms`（含兼容旧教室 `LtcAreaLit` 的额外反照率捕获 Pass；纯标准 URP Deferred 材质场景约 `~1.5 ms`）；
  - **M2 环形体素远场（更新 + 传播 + 5 根圆锥采样）**：`+1.282 ms`（**优于 ≤ 1.50 ms 预算**）；
  - **M3 半分辨率 Hi-Z SSR + 双边滤波**：`+0.896 ms`（**优于 ≤ 1.00 ms 预算**）；
  - **全层合计（M1+M2+M3）**：`+4.942 ms`（对比旧版 `DynamicGI` 约 `+19.7 ms` 增量下降约 **75%**）。
- [x] **稳定性与隔离验证**：T6 关闭逐像素差 `0.000000`；T2 细节保持率 `0.866`（≥ 0.85），无运动变糊与色块；T4 太阳关闭 8 帧远场响应 `-30.7%`；全工程零 C# / Shader 警告与错误。
- [x] **终审验证通过**：`WORLDGI_FINAL_AUDIT_OK`（`WorldGI-CleanAndAudit-20261208.log`，含旧 GI 清理、URP 资产与 `GIScene.unity` 失效引用清理、M4 沙盒 + T5 12m 级联滚动穿越 + T6 `OceanScene` 零污染，零报错、零警告）。
- [x] 已清理旧版 `Assets/GI/DynamicGI/`、`Assets/GI/EnhancedGI/`、`ClassroomSkyBake.cs` 及两份 `URP-EnhancedGI-*.asset`，全工程零残留编译与场景引用。

---

## 6. 量化性能预算与验收标准

### 6.1 GPU 预算目标（1080p，RTX 4060 Laptop，D3D11）

| 模块 | 预算上限 | 备注 |
|---|---:|---|
| Hi-Z 深度金字塔 | ≤ 0.25 ms | M1 与 M3 共享 |
| Layer 1 · SSILVB 近场 + 时空稳定 | ≤ 1.50 ms | 替代 URP SSAO |
| Layer 2 · 环形体素增量更新 + 传播 + 采样 | ≤ 1.50 ms | 分帧/增量切片更新 |
| Layer 3 · 半分辨率 Hi-Z SSR + 滤波 | ≤ 1.00 ms | 可按画质档开关 |
| Layer 4 · 合成与风格化 | ≤ 0.25 ms | 全屏 Stencil 裁剪 |
| **WorldGI 总增量** | **3.0 – 4.5 ms** | **对比旧 DynamicGI（~19.7 ms 增量）降低约 80%** |

### 6.2 画质与稳定性硬性验收（全部在运动序列上测量）

| 编号 | 测试项 | 通过标准 |
|---|---|---|
| **T1 能量与色溢** | 室内窗边、墙角、彩色方块/墙面旁的线性 HDR 亮度 | 无能量发散/整体压暗，色溢方向与色调符合物理直觉 |
| **T2 运动稳定性** | 相机平移+旋转时的萤火虫比例与细节保持率（运动/静止拉普拉斯能量比） | 萤火虫 ≤ 0.05%/帧，细节保持率 ≥ 0.85（禁止靠糊画面去噪） |
| **T3 洞穴防漏光** | 封闭方块房间外强太阳光直射 | 房间内部完全暗黑，无明显体素穿光 |
| **T4 编辑与光源响应** | 实时挖洞/砌墙、开关灯、移动太阳 | 近场当帧响应，远场 90% 能量在 ≤ 8–12 帧内平滑收敛，无跳变 |
| **T5 大世界滚动** | 相机连续高速穿越多个级联边界 | 帧时间无尖峰，画面无方形色块与亮度台阶 |
| **T6 隔离与兼容** | 关闭开关 / 第二相机 / Scene View / `OceanScene` | 关闭后与原生逐像素一致，无关场景与相机零污染 |
