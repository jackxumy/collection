# WorldGI 2.0 通用三角网格 GI 重构与执行手册

**执行入口**　先读第 11–13 节，再按第 14 节任务卡逐项执行。第 1–10 节给出设计和数值依据。所有任务初始状态均为待实施。

**最高优先级约束**　输入统一为三角网格、实例变换、材质、灯光与介质。使用 Unity 普通模型即可接入。程序生成的方块区块也是 Mesh，重建后通知网格和范围变化即可。GI 核心不得读取方块 ID、区块存档或地形生成逻辑。文中体素、页、探针均为内部缓存选择，世界空间桶由 GI 自行划分。

2026-12-13 · 设计提案 · Unity 2022.3.62f3 / URP 14.0.12 / 桌面 Deferred

## 1. 技术决策

**重构世界光照的数据层与更新调度，保留已验证的渲染入口和测试资产。** 先让同一盏灯在镜头内外、同一面墙在编辑前后、同一种材质在方块和 Mesh 上得到一致的结果。再用可切换的后端验证稀疏几何、辐照度探针和方向性光传输。现有代码足以支撑这次迁移，暂时没有整库推倒的依据。

核心约束是把**世界大小、局部几何精度、光照更新成本**分开控制。区块可以持续流入，GPU 只保留固定容量的活跃工作集。室内可用同一套接口锁定高精度区域。相机负责选择画质和重投影，世界负责判断灯、墙、材质和介质是否存在。

首发目标沿用桌面 Compute、URP Deferred、单主视点，不强制 DXR 或升级 Unity。按 1 Unity 单位为 1 米设计。文中的预算、分辨率和门槛均为拟定值，须通过实测修订。移动端、XR、任意层嵌套玻璃、无限次镜面互反和无偏焦散暂不承诺。体积渲染首期覆盖局部雾、高度雾、光束和有色吸收，预留云、水下与自定义密度场接口。

## 2. 当前版本值得保留什么

| 已核对的项目事实 | 影响与改造位置 |
|---|---|
| [渲染入口](../Assets/GI/WorldGI/Integration/WorldGiRendererFeature.cs) 在预通道后计算近场，不透明物体后更新远场、合成漫反射和镜面，再捕获辐射度 | 保留 Pass 生命周期。把世界更新与每相机渲染拆开，区别可供反馈的光和显示用颜色 |
| [场景](../Assets/Scenes/WorldGiSandbox.unity) 使用半径 1.5 m 的近场、0.25 m 基础体素、金属增强 3、天空强度 2 | 保留现有外观为 Legacy 预设，另设物理校准预设。历史截图用于防退化，不作为能量真值 |
| [合成](../Assets/GI/WorldGI/Integration/WorldGiComposite.shader) 将近场反弹与可见性调制的远场相加。[SSILVB](../Assets/GI/WorldGI/NearField/Shaders/WorldGiSsilvb.compute) 重投影历史颜色 | 同一路径可能同时出现在近场、远场和上一帧镜面里。先用分量测试定量，随后改为按覆盖范围替换 |
| [Clipmap](../Assets/GI/WorldGI/FarField/WorldGiVoxelClipmap.cs) 四级各 64×32×64，跨度从 16×8×16 m 到 128×64×128 m，滚动步长 4 格，编辑帧可传播 4 次 | 现有滚动与脏区可复用。连续编辑、快速飞行要单独测峰值。最外级跨度 128 m 不等于相机前方有 128 m 的高质量 GI |
| [MeshVoxelSource](../Assets/GI/WorldGI/FarField/MeshVoxelSource.cs) 跟踪 MeshRenderer，刷新时存在场景扫描路径，筛选队列小于 2600 的材质 | 改为注册式空间索引，保留通用 Mesh 光栅入口。补齐材质变化、蒙皮代理和透明边界 |
| [VoxelWorld](../Assets/VoxelSandbox/Scripts/VoxelWorld.cs) 最多创建 24 个发光方块灯，远场从 visibleLights 取最多 32 个局部灯 | 改为持久光源索引。镜头外仍能照进房间的灯必须参与 GI，直接光的 URP 限额单独管理 |
| [方块材质](../Assets/VoxelSandbox/Shaders/VoxelDeferred.shader) 解码 LabPBR，[体素写入](../Assets/GI/WorldGI/FarField/Shaders/WorldGiVoxelRaster.hlsl) 已有漫反射率、金属反射和法线累积 | 保留解码，核对非金属 F0、法线、粗糙度在所有路径的一致性。平均金属法线难以表达同格多个反射方向 |
| [玻璃](../Assets/VoxelSandbox/Shaders/VoxelGlass.shader) 和 [水](../Assets/VoxelSandbox/Shaders/VoxelWater.shader) 分离绘制，使用 Alpha 混合 | 需要额外记录界面、介质和厚度，才能让光穿过物体后影响其他表面 |

### 资源成本

按当前分配表达式计算，524,288 格 × 每格 253 字节 ≈ **126.5 MiB**。其中 3 组 × 6 朝向 × RGBA16F 为 72 MiB，15 个 uint 的体素化临时缓冲为 30 MiB，其他三维纹理合计 24.5 MiB。未计对齐、屏幕纹理、历史帧及驱动开销。三个轴分辨率都翻倍会使这部分达到约 1,012 MiB。优先验证分批复用临时缓冲、空区跳过和局部细化。

### 现有回归基线

[最近的 M4 报告](../Artifacts/WorldGI-Lamp/After/M4-Report.md) 与 [独立副本日志](../.Verification/gi13-canopy-105922718.log) 记录了 RTX 4060 Laptop GPU 的 1080p 同步对照。原生 5.793 ms，WorldGI 8.645 ms，增量 2.852 ms。封闭洞穴亮度 0.0005，天窗打开后 0.5000，编辑第 4 帧收敛 95.0%，第 8 帧 99.9%。这些数据来自旧测试，不能推断连续编辑的 P95 或新增体积效果的成本。旧报告中的画面亮度不直接与新线性 HDR 指标混用。

## 3. 公开项目对照与取舍

| 参考实现 | 采用的设计 | 在本项目的限制 |
|---|---|---|
| [Godot SDFGI](https://docs.godotengine.org/en/stable/tutorials/3d/global_illumination/using_sdfgi.html) | 分级覆盖随相机滚动，在级间过渡，按尺度控制精度 | 其静态几何更新约束与任意挖掘冲突。只借鉴空间管理，保留可编辑占用数据 |
| [NVIDIA RTXGI DDGI](https://github.com/NVIDIAGameWorks/RTXGI-DDGI/blob/main/docs/DDGIVolume.md) 与 [探针混合源码](https://github.com/NVIDIAGameWorks/RTXGI-DDGI/blob/main/rtxgi-sdk/shaders/ddgi/ProbeBlendingCS.hlsl) | 分开存方向辐照度和距离统计，滚动时清理新区域，按变化调节历史权重 | 射线求交由应用提供。用自有体素 DDA 验证，距离矩不能保证薄墙绝不漏光 |
| [AMD FidelityFX SSSR](https://gpuopen.com/manuals/fidelityfx_sdk/techniques/stochastic-screen-space-reflections/) | 按粗糙度和方差分配射线，生成有效像素列表，利用深度层次加速 | 保留现有 URP 深度和反射回退，不引入对其原生 SDK 后端的硬依赖 |
| [Filament PBR](https://google.github.io/filament/Filament.html) 与 [Khronos 体积材质](https://github.com/KhronosGroup/glTF/blob/main/extensions/2.0/Khronos/KHR_materials_volume/README.md) | 统一感知粗糙度、Fresnel、折射率、厚度和衰减距离 | 先做 LabPBR 与 Unity Lit 的映射和数值对照，不能把不同贴图通道直接互换 |
| [Unity VolumetricLighting](https://github.com/Unity-Technologies/VolumetricLighting) | 视锥体素、局部密度、各向异性、阴影与散射分离 | 借鉴积分方法，在 URP 14 重写调度，限制远距采样开销 |
| [URP 14 Deferred](https://docs.unity3d.com/ja/Packages/com.unity.render-pipelines.universal%4014.0/manual/rendering/deferred-rendering-path.html) | 复用 GBuffer 解码和管线直接光 | 额外信息由自定义 Pass 提供，避免私改 URP 保留位。透明和 ForwardOnly 独立接入 |

以上用于设计对照，未集成第三方源码。若引入外部代码，先固定提交、记录许可证和目标平台支持。

**候选方案的淘汰条件。** 先用当前稠密 Clipmap 加分区调度建立对照。若在相同显存与耗时下已通过室内、大世界和编辑门槛，可继续使用稠密方案。仅当稀疏页池能显著减少空区成本，或现有精度无法满足局部需求时启用它。探针也要独立 A/B，若薄墙漏光或滞后无法达标，室内保留高密度六向缓存。硬件光追可作为后续求交后端和对照工具。

## 4. 目标架构

```text
Triangle Mesh + Instances / Material / Light / Medium
                    ↓  带版本的变化记录
WorldGiWorld → 空间索引 → 脏区队列 → 固定预算调度
                    ↓
        几何页、表面材质、光源列表、介质边界
                    ↓
        直接光注入 → 漫反射场 / 方向性辐射场
                    ↓
        统一查询接口，返回值、有效性、尺度与版本
          ├─ 近场细节与远场漫反射
          ├─ SSR、离屏反射、透明折射
          └─ 体积散射、透射与合成
```

建议在 `Assets/GI/WorldGI` 内新增以下职责，保留现有程序集。下表是拟实现的接口。

| 模块 | 数据所有权与方法 |
|---|---|
| World/WorldGiWorld | 每世界一份。持有世界原点、版本、灯光和几何索引。一次消费事件，发布只读帧快照 |
| World/ChangeSet | 记录 stableId、oldBounds、newBounds、变化类型、版本、时间。卸载时保留旧范围，材质变化无需移动物体 |
| Geometry/IGeometryProvider | 复用 [IVoxelGeometrySource](../Assets/GI/WorldGI/FarField/IVoxelGeometrySource.cs) 适配旧后端。统一接收三角网格实例。蒙皮、程序化与实例化仅在取得三角形和变换的步骤有区别 |
| Lighting/ILightTransport | 实现 Legacy、分区稠密、实验探针后端。按预算更新，返回有效页和需要重算的范围 |
| Shaders/WorldGiQuery.hlsl | SampleIrradiance(P,N)、TraceRadiance(P,D,roughness)、TraceTransmittance(A,B)。分别返回辐照度、方向辐射度、RGB 透射率及有效性 |
| Core/WorldGiFrameContext.cs 中的 WorldGiCameraState | 复用已有每相机状态，维护历史纹理、矩阵、抖动、曝光、分辨率和切镜标志。相机销毁及时释放 |
| Media/WorldGiMedia | 注册局部体积、解析密度和介质属性，维护视锥散射与积分结果 |

世界每帧只更新一次。第二相机读取同一快照，禁止重复消耗脏区。远离主相机的独立视点需要单独工作集或降级到粗场。初期继续跳过 Overlay、立体相机，Scene View 只读调试。支持编辑模式时订阅对象变化和 Undo/Redo，脚本修改材质提供显式通知，避免依赖 Transform.hasChanged。

## 5. 大世界和小场景共用空间系统

### 5.1 坐标与驻留

- CPU 使用 64 位整数空间桶坐标和桶内浮点偏移，GPU 使用相对当前原点的坐标。负坐标采用向下整除。浮动原点变化时重算相机历史矩阵，无法精确重映射的历史直接失效。
- 首轮保持原四级，增加可配置的局部精度体积。室内试验 0.0625–0.125 m，固定在房间或编辑区；远景试验 4 m、8 m 粗级，仅存遮挡与低频光。最外 64 格 × 8 m 覆盖 512 m，外部退到天空和地形遮蔽。按显存选择级数。
- 以 8³ 为首轮工作块。先在稠密纹理上按块维护脏位和活跃列表，再试页表映射到固定物理池。索引包含世界块坐标、级别和 generation，防止回收后旧光借用新地址。跨页采样走邻页查表或同步一格边界，严禁跨物理页直接三线性插值。
- 已知空气、已知实体、尚未加载分开编码。未加载时优先使用父级有效值，室内缺失遮挡按保守策略处理。高精度区与父级在重叠区按有效性归一混合。预算不足先撤远处精度，保留玩家附近和活跃编辑区。

### 5.2 几何输入

导入模型、运行时生成网格和方块区块共用 MeshVoxelSource。每个实例按三角形子网格和材质提交，使用相同变换、UV 与覆盖规则。网格内容变化即使包围盒未变也要递增版本。每个面只允许一个写入者，避免区块 Mesh 又注入一次。几何法线负责可见性和偏移，经过滤波的着色法线负责 BRDF。小于格宽的墙保留双面阻挡或局部细化，避免将一层墙平均成半透明。

普通 Mesh 按 Renderer 注册，空间索引仅查询相交块。移动时清理旧位置并重绘受影响范围内所有重叠对象。蒙皮初期用骨骼代理遮挡，近景高档按预算更新变形网格。透明体独立写界面，Alpha Clip 保留覆盖率。仅当体素化完成、光照版本匹配后发布有效页。

### 5.3 变化传播

| 事件 | 当帧动作 | 允许延迟的工作 |
|---|---|---|
| 封门、拆墙、移动物体 | 获取新旧范围的并集，扩一格，更新遮挡，拒绝受影响历史 | 沿相邻块传播光照残差，必要时追踪穿过该区域的阴影路径 |
| 换颜色、粗糙度、IOR | 更新材质版本与对应表面，清空旧方向瓣和透射路径 | 更新附近受光面与反射缓存 |
| 删灯、改强度、改发光面 | 按新旧影响范围失效直接注入和关联历史，先清旧能量 | 重算多次反弹。关闭强灯优先于远处预热 |
| 太阳旋转、天空变化 | 更新全局光版本，近级先响应 | 远级交错刷新，记录最大年龄 |
| 区块卸载、传送 | 取消过期任务，重置页版本，先保证粗场有效 | 按距离和视野预取细节，禁止旧地点历史混入 |

每帧按编辑紧急性、距离、像素覆盖、光照残差和等待年龄排序。CPU 合并重复事件，GPU 按工作列表间接派发，使用前几帧异步计时估算下一帧配额。为后台任务保留最低配额。传播范围应跨越编辑包围盒，按出射光变化把邻块重新入队。关灯时旧光仍会影响邻区，必须同时处理负变化。队列饱和时合并到父级并记录降级次数，避免无限积压。

## 6. PBR 光传输与动态反射

### 6.1 统一材质与单位

光照计算使用线性 HDR，曝光与色调映射只用于显示。距离以米计，光源适配器显式标注输入已经乘过强度和颜色空间转换的情况。用白板、灰卡和固定距离点灯标定 URP 直接光与 GI 的相对尺度。标定完成前只宣称相对线性单位。

| 参数 | 使用约定 |
|---|---|
| baseColor、metallic、F0 | sRGB 颜色只解码一次，数据贴图按线性采样。金属反射色来自导体参数或基色，金属漫反射趋零。非金属保留显式 F0 或由 IOR 推导 |
| perceptualRoughness、normal | 感知粗糙度 r = 1 − smoothness，GGX α = max(r², ε)。着色法线方差进入过滤后的粗糙度。保留几何法线防止错误半球采样 |
| emission、coverage、AO | 发光记录线性出射辐射度。遮罩覆盖、材质 AO 与体积消光分开。微遮蔽只作用一次，避免对已有可见性重复变暗 |
| transmission、IOR、thickness、σa | 透明度与透射率分离，薄片和闭合实体声明不同模式。吸收系数按 RGB、每米给出 |
| σs、g、mediumId | 散射系数与相函数参数属于介质。表面只记录内外介质 ID 和必要边界信息 |

实现共享的 WorldGiMaterial.hlsl 和 CPU 材质表。方块 LabPBR、URP Lit、定制 Shader 各提供适配器。供 GBuffer、体素化和透射 Pass 共用基础解码，屏幕导数滤波仅在支持导数的路径应用。LabPBR 的金属枚举按资源包约定映射，未知值记录回退。若 GBuffer 的 Metallic 工作流无法表达指定 F0，使用 Specular 工作流或独立扩展数据，确保直接与间接光读到同一值。

### 6.2 给每条光路指定唯一来源

1. URP 负责相机可见表面的直接光和自身发光。校准场景关闭重叠的环境漫反射、反射探针或烘焙路径，其他项目提供明确的替换或混合模式。记录 URP 已含的分量，尤其要检查自定义 GBuffer Pass。
2. 世界场记录表面出射光。初值为发光加一次直接光反射。后续每轮从上次结果计算间接入射，按材质反射后再加固定初值。读写分离，避免每轮把上轮总能量再次累加。点灯代理与同一发光面共享 emitterId，在同一路径二选一。
3. 漫反射查询统一返回未乘接收材质的辐照度 E。若旧缓存存的是 E/π，在适配层转换。接收端计算 Ld = ρd × E/π，其中 ρd 已扣除金属、透射与 Fresnel 分配。用恒定白色环境检查 π 和材质颜色是否重复应用。
4. 将远场积分分成近距离命中 EnearWorld 和其余 Efar，二者沿同一方向按首个命中距离及透射分配。最终 E = Efar + lerp(EnearWorld, EnearScreen, confidence)。屏幕无效时恢复世界值。若探针无法拆距离，先只用屏幕接触可见性修正，再实现同方向配对的近场差值。禁止从整份探针值中随意减去经验常量。
5. 单独捕获可供下一次漫反射采样的出射光，排除视角相关镜面、调色、UI 与相机雾。SSR 可读取单独的已着色不透明颜色。颜色重投影检查深度、法线、运动、材质版本与世界脏区，切镜或分辨率变化时重置。

### 6.3 漫反射场的两阶段方案

**稳定后端**沿用六向缓存和现有 [圆锥采样](../Assets/GI/WorldGI/FarField/Shaders/WorldGiConeTrace.hlsl)，把全域传播改为活动块列表。首轮只更新变化块和边界，检查跨块读写依赖。未更新块的双缓冲必须保持一致，否则交换后会交替显示旧光。

**实验后端**在同一几何上以 DDA 跳过空块，试验每探针 6×6 方向辐照度、8×8 距离矩、每次 32–64 条旋转射线。初始化每帧最多更新 512 个探针，即 16,384–32,768 条射线，实际按计时调整。室内试 0.5–1 m 间距，室外 2–4 m。记录均值距离与均方距离，插值时结合可见性、法线、有效性、空间权重，归一化后输出。墙内探针先重定位，无法恢复则禁用。薄墙附近增加短程遮挡验证，全部无效时回退父级或局部六向场。

探针只承载低频漫反射。尖锐反射、定向金光、玻璃透射与雾的方向变化需要独立方向查询。用相同的摄像机轨迹和 GPU 时间比较两个后端，避免同时长期开启两套完整传播。

### 6.4 镜面成像与照到其他物体的反射光

**相机看见的反射。** 保留 [现有 SSR](../Assets/GI/WorldGI/Specular/Shaders/WorldGiSsr.compute)，按 tile 统计有效反射像素和粗糙度，镜面优先全分辨率，粗糙面降低采样率。Hi-Z 命中后细化交点，按边缘、厚度、历史一致性计算置信度。屏幕和世界方向查询估计同一入射量，按置信度混合后只做一次 BRDF 积分。世界射线未命中才读天空。平面镜或静水可选受预算限制的平面反射，替换对应方向结果。

**反射光照亮白墙。** 在亮且光滑的表面保留最重要的 1–2 个入射方向及能量，按 GGX 分配反射方向、宽度和颜色。以表面有效面积和入射余弦计算截获通量，采样方向时除以概率密度。沿世界几何追踪到首个接收面，按接收覆盖面积归一化后写入独立的单次反射照明缓冲，再参与漫反射。镜面所分出的能量必须从同一入射路径剩余预算中扣除。多灯方向超过容量时把剩余能量降频，记录丢失量。

首先在固定方向光、旋转金属板、白墙场景验证反射位置和总能量，再测金球曲面。校准模式关闭现有额外金属投影增强，Legacy 可保留。焦散需要独立的高密度采样、通量重建和降噪，不能用墙面投影光斑代替验收。

### 6.5 玻璃、水和光线偏折

- **界面**使用 Snell 定律 n₁ sinθ₁ = n₂ sinθ₂。法线指向入射侧，进入与离开交换介质。F0 = ((n₁−n₂)/(n₁+n₂))²，按角度求 Fresnel。全内反射时透射归零。粗糙界面按微表面分布采样，考虑折射方向的概率密度和辐射度尺度变化。
- **厚度**对水和玻璃按三角界面追踪到介质 ID 改变处，忽略没有介质变化的内部接缝。闭合 Mesh 用前后深度估计起点，斜入射和离屏区域用世界求交补足。薄片使用声明厚度。无有效出口时限制路径长度并标记低置信度。
- **吸收**由参考透射色 C 和参考距离 d 推出 σa = −ln(clamp(C, ε, 1))/d。纯吸收路径 T = exp(−σa × 长度)。有散射时消光改用 σa + σs。不要再用 Alpha 乘一次相同吸收。
- **观察路径**先从未加相机雾的不透明背景做折射查询，离屏查方向场。初期支持一个闭合物体的进入与离开，外加一次反射。嵌套介质后续用小栈拓展。
- **照明路径**首期先让直线阴影累积彩色透射，明确这是忽略偏折的近似。随后复用方向性通量追踪，在入射和出射界面各折射一次，把能量沉积到真实受光面。此时关闭对应直线近似，避免双重亮斑。只改变屏幕 UV 无法让玻璃背后的墙正确受光。

## 7. 体积渲染与 URP 合成

世界介质定义密度、σa、σs、各向异性 g 和自发光。首版用解析高度雾和局部盒/球，之后提供三维密度纹理采样。初始 1080p 以 16×16 像素为一格、64 个对数深度切片，共 522,240 个视锥单元。单张 RGBA16F 约 3.98 MiB。限制积分远距，远处过渡到解析雾，避免牺牲近景精度。

1. 注入介质和光源列表，太阳与主要局部灯采样阴影及介质透射。直接光使用归一化 Henyey–Greenstein 相函数，低频间接光通过方向场积分。若仅有各向同性近似，可在均匀入射假设下使用 E/π，禁止把单一表面法线的辐照度直接当方向光。
2. 每段长度 Δs，σt = σa + σs，Tstep = exp(−σt Δs)。设 j 为单位长度入散射与自发光，则累积 L += T × j × (1−Tstep)/σt，再更新 T *= Tstep。σt 接近零时该积分因子取 Δs。保存沿视线的前缀 L、T，RGB 消光需要 RGB 透射。
3. 对局部散射源重投影，拒绝变化灯光、移动介质、遮挡变化和旧版本。表面到光源路径也应用介质消光，第一版仅对接入的自定义材质启用。若要覆盖标准 URP Lit 的逐灯消光，需要另行扩展直接光求值，后期全屏雾无法恢复逐灯信息。
4. 首期只做单次体积散射，世界光场向雾供光。后续把低频体积出射光独立注入下一轮世界场，避免把屏幕雾颜色反馈进表面 GI。

| URP 14 时序建议 | 读写与约束 |
|---|---|
| 帧开始 / 主相机准备 | 固定世界快照，调度几何与灯光。依赖阴影纹理的注入延后至阴影可读 |
| AfterRenderingPrePasses + 1 | 保留深度、法线和近场计算，确认实际预通道已生成所需纹理 |
| AfterRenderingOpaques | 完成世界光更新、漫反射、SSR，分别保存反馈源与无雾背景。显式分配读写目标，避免同时采样当前颜色附件 |
| BeforeRenderingTransparents | 完成介质积分，按不透明深度输出 L + T × C。显式复制所需背景，核对天空盒、URP OpaqueTexture 复制和自定义 Pass 的先后 |
| 透明绘制 | 自定义玻璃、水读取无雾背景，积分折射段后只加相机到界面的前缀雾。普通粒子按自身深度采样前缀。关闭重复的材质内置雾 |
| BeforeRenderingPostProcessing | 输出调试视图，曝光、Bloom 和色调映射留在 GI 历史之外 |

同一视线区间 [a,b] 的透射可由 T(b)/T(a) 取得，散射由 (L(b)−L(a))/T(a) 取得，低透射处提前终止。折射方向变化后重新采样介质，不能直接相减两条不同视线的前缀。先用 Frame Debugger 核对实际事件顺序，再决定偏移值。

## 8. 性能预算与降级

参考设备为已有回归中的 RTX 4060 Laptop GPU，1920×1080，目标 60 fps。整帧 16.67 ms 需要给逻辑、场景绘制和后处理留出余量。以下为标准档初始预算，按相同场景的增量计时，不是预估跑分。

| GPU 部分 | 稳态目标 ms | 超预算时依次调整 |
|---|---:|---|
| 几何、光源索引与注入 | 0.65 | 减少远区任务，合并重复脏区 |
| 世界传播、查询和方向性传输 | 1.20 | 降低次要方向样本、远级频率和后台探针配额 |
| 近场和历史处理 | 0.65 | 调整切片、步数和低变化区域更新率 |
| SSR、透射和回退 | 0.85 | 降低粗糙面采样与次级折射次数，镜面保留 |
| 体积散射与积分 | 0.80 | 依次减少局部灯阴影、远距切片和体积分辨率 |
| 合成、拷贝与余量 | 0.35 | 合并读写，复用生命周期互斥的暂存资源 |
| **合计** | **4.50** | 连续编辑时增量 P95 目标 ≤ 6 ms，超限先检查队列和全量刷新 |

标准档另设 GI CPU 主线程 P95 ≤ 1 ms、稳定运行每帧托管分配 0 B、GI 常驻与瞬时资源峰值合计 ≤ 320 MiB。用分配清单与 GPU 抓帧交叉验证。不要让两个后端的资源同时常驻参与正式计时。Lite 档保留遮挡、漫反射和粗反射，关闭定向通量及体积历史。室内高档缩小覆盖换取高精度和更高反射采样率。采用带滞回的动态预算，优先保障当帧几何遮挡与历史失效。

## 9. 验证方法与验收条件

### 9.1 可复现的对照

沿用 [WorldGiSandboxBuilder](../Assets/GI/WorldGI/Editor/WorldGiSandboxBuilder.cs) 的 BatchValidateM4SandboxGpu。该入口会重建并保存场景，按 [unitycheck.skill](../unitycheck.skill) 在独立验证副本运行。先保存原有 M4 报告、日志与分层截图。新增测试输出到独立目录，记录源码版本、显卡、图形 API、分辨率、质量档、随机种子、相机轨迹和每帧事件。

每组先预热 300 帧，再记录 1,200 帧，重复三轮，报告中位数、P95、P99、最大值与峰值发生帧。关闭垂直同步和动态分辨率，固定曝光、天气及相机路径。性能以独立 Player 的 GPU 时间戳和 CPU Profiler 为主，批处理同步截图用于正确性。完全关闭、Legacy、V2 各跑一次；分别切换近场、世界场、镜面、折射、体积，记录交互开销。

增加调试视图显示页龄、有效性、层级、队列等待、体素材质、直接注入、反弹阶数、探针权重、SSR 命中来源、反射通量、介质 ID、光学厚度、散射和历史拒绝原因。保存线性 EXR 与可读 PNG。离线参考使用相同几何、灯光、相机与材质参数的小型路径追踪场景，先用灰卡标定单位，再比较固定世界面片。

### 9.2 首轮门槛

| 测试 | 操作与判定 |
|---|---|
| 旧场景兼容 | Legacy 保留 M4 全部断言与成功标记。V2 在同曝光下封闭洞穴亮度 ≤ 0.001，开窗、堵门、树荫、独立灯、瓷砖与金球逐项对照 |
| 编辑响应 | 同一墙面从编辑前到第 30 帧的亮度变化为基准。非微小变化第 4 帧完成 ≥ 90%，第 8 帧 ≥ 98%，无整帧黑闪。若第 30 帧仍未稳定，延长到稳定并报告 |
| 离屏灯与相机移动 | 保持灯和受光面不动，旋转镜头让灯出屏。重投影到同一可见面片，低频漫反射相对变化 ≤ 5%，暗区使用绝对误差。单测 URP 直接光和世界 GI |
| 小场景 | 建造 5 cm、10 cm、25 cm 厚隔墙和窄门缝，逐档记录最薄可阻光厚度。在声明支持的厚度下，暗侧漏光相对同照明无遮墙增量 ≤ 1%。测试高精度区边界 |
| PBR | 白炉测试各粗糙度与金属度下无额外能量，关闭艺术增强。白色漫反射板与解析值偏差 ≤ 5%。同材质方块与 Mesh 在相同平面法线下对比 |
| 镜面与反射光 | 旋转金属板，测墙面光斑质心与解析反射交点，误差 ≤ 一个接收格。改变粗糙度验证光斑扩散，移走金属后不得残留。遮挡板应阻断光斑 |
| 折射 | 空气进入 IOR 1.5 的平板，入射角 45° 时内部约 28.1°，离开平行板后方向恢复。反向超过临界角约 41.8° 测全内反射。纯吸收介质双倍厚度满足 T(2d)≈T(d)²，逐通道绝对误差 ≤ 0.02 |
| 体积 | 零密度与关闭体积一致。均匀雾对照指数透射，绝对误差 ≤ 0.02。开关遮挡板、穿越水面、观察玻璃前后雾，确保无双重衰减 |
| 大世界压力 | 固定路线穿越 10 km，含负坐标、原点迁移、传送和回程。每秒 100 次三角网格编辑（含原地顶点改写）、64 盏注册灯、移动 Mesh 分开及组合测试。工作集饱和后显存不持续增加，旧地点无残影，停止编辑后队列可排空 |

相对误差仅用于参考亮度 ≥ 0.02 的线性样本，暗区先用绝对误差 ≤ 0.001。对小尺寸墙、极暗值和焦散峰值同时保留热图与失败截图，避免均值掩盖局部缺陷。阈值先跑基线再冻结，不能通过调曝光或删样本使失败消失。

## 10. 实施顺序与回退

| 阶段 | 首要改动 | 合并门槛与回退 |
|---|---|---|
| P0 基线 | 在 RendererFeature、Clipmap、NearField、SSR 增加独立计时和资源清单。扩展固定轨迹、连续编辑、离屏灯测试 | 画面与原 M4 一致，得到首次 P95。所有统计可关闭 |
| P1 世界生命周期 | 给 EditNotifier 增加带版本的变化队列，适配旧调用。拆出 WorldGiWorld、LightRegistry 与每相机 View。先保留旧体素传播 | 离屏灯、材质原地修改、双相机、卸载通过。可切回旧 visibleLights 路径 |
| P2 光照校准 | 统一材质解码、反馈源、能量归属和 Legacy/Physical 预设。增加白炉和分量测试 | 无重复计光，方块与 Mesh 可对照。旧场景默认继续使用 Legacy |
| P3 空间与预算 | 稠密分块、局部高精度、通用三角网格空间索引、滚动和原点迁移。分别验证稀疏页池及探针 | 同预算比较误差、漏光、延迟与显存。只合入有实测收益的后端 |
| P4 方向与透射 | SSR 分类、离屏查询、金属定向通量、玻璃和水的界面追踪，最后加入折射受光 | 镜板、玻璃板、全内反射、关灯测试通过。每项可独立回退 |
| P5 介质 | P2 后可开始解析雾原型；待方向和透射接口稳定后接入阴影、间接光与透明合成 | 零密度、解析雾、混合透明和性能测试通过。禁用时释放资源 |
| P6 发布 | 固化质量档、接入指南、迁移工具和压力回归。主场景先复制迁移 | 两轮完整回归通过再切默认，保留旧资产和后端直至可验证回滚 |

**第一批提交建议**限定为三项。先给旧版建立可重复的性能与画面对照，再增加一盏离屏灯照进房间的失败用例，最后仅替换世界灯光注册与脏区通知。保持传播算法、材质和曝光不变，就能判断新架构是否真正消除了视角依赖。只有在这些接口稳定后，才值得承担新光传输算法的调试成本。

## 11. 给执行模型的操作规则

### 11.1 接到任务后先做什么

1. 阅读本文开头的输入约束、当前卡、前置卡的验证记录和卡内引用的小节。第 14 节按依赖排好顺序。没有进度记录时从 P0-01 开始。P3-04、P3-05 是独立实验，不阻塞 P4。
2. 先查看项目已有变更和相关目录下的 AGENTS.md。不要覆盖用户的未提交工作。表中的路径以 Assets/GI/WorldGI 为根，Docs 和 Assets 路径从仓库根算起。加号表示拟新增文件，未标加号的名字也可能由前置卡生成。文件移动后先按类型名和方法名查找。
3. 一次只处理一张卡。先写复现或断言，再改实现，再验证。卡内每个编号是独立小步。每次添加数据结构先编译，再绑定到 GPU，最后调算法。跨卡连续执行时先保存上一卡结果。用户要求只做文档时不得执行卡中命令。
4. 所有 V2 行为显式启用。首次接入渲染时在 Core/WorldGiSettings.cs 增加序列化枚举，Legacy=0、V2=1，旧资产保持 0。新增字段只追加，不改旧枚举数值，不批量重存场景。禁用路径必须释放新增缓存。代码路径可共用，保留可复测旧行为。
5. Runtime 使用 Collection.WorldGI，Editor 使用 Collection.WorldGI.Editor。编辑器脚本不能在运行时程序集引用。新增 Unity 资产由匹配版本 Editor 生成并保留 .meta。移动资产保留原 GUID。不要编辑 Library、生成的 csproj 或用改包缓存的方式修复编译。
6. 新增 compute 时同步完成资源引用、FindKernel、输入输出绑定、尺寸与格式、首次清零、重分配和 Dispose。用线程组大小向上取整，每个 kernel 先检查越界。URP Renderer Feature 新字段必须由 Editor/WorldGiSetupUtility.cs 正确赋值，旧资源缺字段时给明确诊断。不要依赖 Editor 路径在 Player 中加载 Shader。
7. 每卡记录实际命令、改动路径、预期、实测、失败原因、余项。无法运行 GPU 则写 BLOCKED，保留可验证的静态结果。没有运行的测试标 NOT_RUN。禁止把预期值抄进实测列。禁止调整相机、曝光或阈值掩盖失败。
8. P0-04 是预期失败的复现卡，可凭有效失败证据记 REPRODUCED，P1-05 必须重跑并变为 PASS。实验不达标记 REJECTED。其余前置卡必须 PASS。失败先定位最早失败步骤，修复并重跑。需要撤回时只撤本卡引入的改动，不清空工作区。

### 11.2 最小对外约定

| 调用方 | 提交内容 | GI 内部负责 |
|---|---|---|
| 普通 MeshRenderer + MeshFilter | 按场景扫描或增量注册取得 Renderer、sharedMesh、矩阵和子材质 | 解析三角子网格、空间索引、材质适配、失效与更新 |
| 程序化网格，包括方块世界 | 重建后重算正确 bounds，提交原范围、新范围和 meshRevision。相同对象引用、相同包围盒也要通知 | 与普通 Mesh 共用同一个提交函数，不查询方块数据 |
| 直接实例绘制、无 Renderer 的批次 | 调用方提供持久实例 ID、Mesh、submesh、矩阵、材质、属性覆盖和版本 | 按实例计算世界范围。仅靠场景扫描无法发现任意 DrawMeshInstanced 或 GPU 间接绘制 |
| 动态蒙皮、顶点位移 | 提供变形后的网格、匹配变形的材质 Pass 或声明近似代理 | 三者择一，更新覆盖范围，记录精度。通用替代 Shader 无法自动还原任意顶点动画 |
| 外部地形系统 | 提交其已生成的三角网格。原生 Terrain 若要接入需另做网格提取适配 | 复用同一输入结构，不承诺自动识别原生 Terrain、隐式曲面或未暴露几何的自定义绘制 |

建议在 M-03 落地以下逻辑接口。它们是待实现签名，不能直接当成仓库现成 API。类型名可与既有等价实现合并。

```csharp
// WorldGiWorld 按世界持有。调用端在主线程提交，销毁前先 Remove。
void UpsertMesh(in WorldGiMeshInstance instance);
void MarkMeshChanged(ulong id, Bounds oldWorld, Bounds newWorld, uint meshRevision);
void MarkMaterialChanged(ulong id, int submesh, uint materialRevision);
void RemoveMesh(ulong id);
void AdvanceTick(ulong tickId);
```

WorldGiMeshInstance 持有 id、Mesh、localToWorld、worldBounds、meshRevision 与各子网格的材质绑定。一个实例可以有多个子网格。唯一提交键为世界、实例、子网格、几何版本、目标级别、目标区域、投影轴。对非 MeshTopology.Triangles 的 submesh 跳过并统计。世界 AABB 中心用矩阵变换，半长取线性矩阵逐元素绝对值乘局部半长。不要只变换 min、max 两角。跨桶查重后每个相交实例只执行一次指定提交。逻辑光照输入与内部光栅投影次数分开统计。

### 11.3 每卡交接模板

复制以下内容到实施期的 Docs/WorldGI_V2_Progress.md，按卡追加。当前文档只描述任务，未声称已实现任何 V2 类。

```text
卡号 / 状态 / 日期 / 基线版本或源码哈希
前置证据路径
改动文件与新增资源 GUID
独立验证目录 / Editor 路径 / 图形 API
实际执行命令或手工取证步骤
用例名 | 单位 | 预期 | 实测 | 结论 | 日志或截图
Legacy 回归结果 / MeshOnly 回归结果
已知限制 / 回退开关 / 下一张可执行卡
```

## 12. 可重复的验证流程

### 12.1 先分清现成入口和待建入口

| 用途 | 入口 | 通过条件 |
|---|---|---|
| 原版 M4，已存在 | Collection.WorldGI.Editor.WorldGiSandboxBuilder.BatchValidateM4SandboxGpu | 退出码 0、本次日志 WORLDGI_M4_SANDBOX_GPU_OK、新的 Artifacts/WorldGI-M4/M4-Report.md、无失败断言 |
| 通用测试，P0-02 创建 | Collection.WorldGI.Editor.WorldGiV2Validation.BatchRun | 退出码 0、本次日志 WORLDGI_V2_OK 用例名、新 result.json 且 caseName 匹配、passed=true、checks 非空 |
| 压力性能 | P6-01 准备开发构建和可重复轨迹 | GPU 时间戳、CPU 数据、显存和逐帧 CSV 齐全，按 §9 统计。仅批处理截图不足以通过 |

原 M4 在写报告后才抛出部分异常，包括增量超过 3.5 ms 的断言。该阈值保留给 Legacy，不用新版 4.5 ms 覆盖。M4 的 960×540 颜色读回与 1080p 计时分开。V2 数值测试使用线性浮点目标、固定曝光、禁用后处理和自动曝光。保存 PNG 供观察，计算使用浮点读回。报告包含 caseName、passed、checks、backend、tickCount、场景参数、设备与时间戳。失败也写诊断并抛出异常，不输出成功标记。

### 12.2 PowerShell 启动示例

在工程根目录执行。先按 unitycheck.skill 确认版本、授权和副本状态。以下示例只创建全新的普通副本，不复用现有 .Verification。第一次执行先检查磁盘空间。新卡变更源码后重新复制或按技能核对增删和哈希。验证副本内生成的场景和材质不回写。若没有匹配的 Editor，先定位真实路径。

```powershell
$ErrorActionPreference = 'Stop'
$root = (Get-Location).Path
Get-Content ProjectSettings/ProjectVersion.txt
$editor = 'D:\unity\unity\2022.3.62f3\Editor\Unity.exe'
if (!(Test-Path -LiteralPath $editor -PathType Leaf)) { throw '请定位同版本 Editor' }
$run = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$copy = Join-Path $root ".Verification/V2-$run"
if (Test-Path -LiteralPath $copy) { throw '验证目录已存在' }
New-Item -ItemType Directory -Path $copy | Out-Null
foreach ($name in 'Assets','Packages','ProjectSettings') {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $copy -Recurse
}
```

下面一段在同一 PowerShell 会话执行。每次只选一个用例，先跑 LegacyM4。将 $caseName 改成 Smoke 或任务卡内名称以前，确认对应方法与分派已实现。运行前确认上一进程已退出。受限环境授权失败时遵循项目技能，不反复并发启动。

```powershell
$caseName = 'LegacyM4'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
$outDir = Join-Path $root "Artifacts/WorldGI-V2/$stamp-$caseName"
New-Item -ItemType Directory -Path $outDir | Out-Null
$log = Join-Path $outDir 'unity.log'
$method = 'Collection.WorldGI.Editor.WorldGiSandboxBuilder.BatchValidateM4SandboxGpu'
$extra = @()
$marker = 'WORLDGI_M4_SANDBOX_GPU_OK'
$report = Join-Path $copy 'Artifacts/WorldGI-M4/M4-Report.md'
if ($caseName -ne 'LegacyM4') {
    $method = 'Collection.WorldGI.Editor.WorldGiV2Validation.BatchRun'
    $extra = @('-worldGiCase',$caseName,'-worldGiOut',('"' + $outDir + '"'))
    $marker = "WORLDGI_V2_OK $caseName"
    $report = Join-Path $outDir 'result.json'
}
$arguments = @('-batchmode','-quit','-projectPath',('"' + $copy + '"'),
    '-executeMethod',$method,'-logFile',('"' + $log + '"')) + $extra
$started = Get-Date
$process = Start-Process -FilePath $editor -ArgumentList $arguments -PassThru -WindowStyle Hidden
while (!$process.WaitForExit(30000)) {
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 4 }
}
$process.Refresh()
if ($process.ExitCode -ne 0) { throw "Unity 退出码 $($process.ExitCode)，检查 $log" }
if (!(Select-String -LiteralPath $log -SimpleMatch $marker -Quiet)) { throw '缺成功标记' }
if ((Get-Item -LiteralPath $report).LastWriteTime -lt $started) { throw '报告过期' }
if ($caseName -eq 'LegacyM4') {
    Copy-Item -LiteralPath (Split-Path $report -Parent) -Destination $outDir -Recurse
} else {
    $result = Get-Content -Raw -LiteralPath $report | ConvertFrom-Json
    if ($result.caseName -cne $caseName -or $result.passed -ne $true -or !$result.checks) {
        throw '检查用例名及断言明细'
    }
}
Select-String -LiteralPath $log -Pattern 'error CS|Shader error|Exception|WORLDGI_'
```

上例适用于同步入口。长时间无日志进展时单独检查进程和授权状态。若图形设备为空或出现 Shader 编译错误，即使找到标记也不得通过。负例 MissingCase 或原版复现失败时要确认失败原因匹配预期，编译错误不能算成功复现。

## 13. 固定测试夹具与容易出错的约定

### 13.1 MeshRoom 与离屏测试

- 以米为单位，Y 向上，空场景创建 URP Base 相机。使用 8×4×8 m 室内空间，地面 y=0，顶 y=4，四墙内面 x、z=±4。墙厚 0.2 m，用普通立方体三角网格组成。关闭环境、太阳、反射探针和烘焙。墙为中性线性反照率 0.7，金属度 0，光滑度 0.2。只使用一盏白色 Point，位置 (0,2,0)，range=6，初始 intensity=6。以房间内侧 (0,1.5,3.99) 为墙面采样点，法线朝 −Z。
- 相机 A 在 (0,1.5,−3)，看向采样点，垂直视野 60°。预热 30 个显式 tick。每次采样保存 5×5 区域中位数，排除无效深度和其他表面。远场单独取线性值。独立记录全关灯值。若场景没有可测的间接光差，先检查光源是否有可见反弹面。
- 离屏测试用相机 B 置于同一位置并转向 −Z。此时目标墙也离屏，**通过诊断 Compute 在相同世界点和法线上调用同一远场查询**，不可继续读相机中心。A、B 均在同一固定世界原点、同一网格级别和收敛条件下测量。若范围 6 的光球仍相交，离屏用例单独设置位置 (0,2,2)、range=3，两视角保持完全相同灯参数。核实 A 在可见列表、B 不在，条件不成立判 INVALID。
- 记录 A、B 各自的开关灯差 ΔA、ΔB。ΔA >0.01 且 abs(ΔA−ΔB)/ΔA ≤5% 才通过。若更换视角仍复用旧缓存，每组从冷启动独立预热，并记录上传表与注入次数。另做一次两视角都能看见墙的相机连续性测试，不能用灯中心出屏代替 URP 剔除证据。
- V2 的首个世界探测读回可在 P0-04 新增 Editor 专用诊断 kernel，绑定现有 Clipmap 的采样资源并复用生产 HLSL 查询。不要从屏幕颜色反推离屏值。检查与 A 画面相同位置的世界采样方向。临时资源在 finally 释放。

### 13.2 MeshStream 与混合场景

按 32 m 划分逻辑空间桶，先生成沿 X 轴连续的 10 个单元。每单元放 16 个重复实例、1 面对角墙、1 个两子材质模型、1 个移动物体。添加跨 3 桶的长墙。相机前后各保留 2 个加载单元。用同一固定种子重复正向、反向、负坐标和传送。记录已登记实例、候选、去重后提交、活动页、待处理数、最老任务年龄和显存。大对象跨桶过多时加入单独大对象表并参与同一次去重。发布测试将路线延长至 §9 的 10 km，纯 Mesh 路线必须独立通过。

### 13.3 保持旧 GPU 二进制布局

WorldGiVoxelClipmap.GpuLocalLight 为连续三个 Vector4，即 48 字节。PositionAndRange.xyz 是位置，w 是 1/max(range,0.1)。ColorAndType.rgb 是已乘强度的线性颜色，w 为 Point=0、Spot=1。DirectionAndSpot 对聚光灯保存 forward 与 cos(外角/2)，普通点灯的 w 为 −2，带 WorldGiEmissionProxy 的点灯保存代理中心与正半径参数 halfExtent。修改任一侧必须同步校验 HLSL、C#、GraphicsBuffer stride 和实际上传计数。不能对 finalColor 再乘 intensity。

### 13.4 排错顺序

| 症状 | 先检查 | 再检查 |
|---|---|---|
| 普通 Mesh 全黑 | Base 相机、Renderer 索引、Feature、WorldGiSettings、材质队列 | submesh、变换、占用、直接注入、传播、合成，逐层找首个零值 |
| 仅程序化网格出错 | bounds、索引格式、submesh、版本通知 | 是否误用可读顶点、生成前旧矩阵或专用材质 |
| 离屏后变暗 | visibleLights 与持久登记的差集 | 上传稳定性、灯影响范围、旧历史、世界坐标 |
| 更新偶尔失效 | 当前 tick、变化记录、消费次数 | 命令执行顺序、双缓冲索引和历史拒绝 |
| 编辑帧尖峰 | 全场扫描次数、实际派发块数 | 全纹理清零、GPU 同步读回、资源重分配和每帧 GC |
| 同步测试时间超标 | 基线是否同一设备、分辨率和后端 | 逐段标记和 Player 时间戳。保留失败报告，不改断言 |

## 14. 按依赖排序的执行卡

编号是稳定标识，不代表字母排序。每卡的验收名称也是建议的 -worldGiCase 参数，原版 M4、Profiler 取证、程序集隔离和发布构建按卡内规定单独执行。除明确列出的文件外，允许同步修改通用测试入口、直接依赖的绑定和释放代码。新增公共依赖要在交接记录说明。

### P0-01　冻结原版基线

**前置**　无　　**顺序**　1/34

**定位**　Editor/WorldGiSandboxBuilder.cs → BatchValidateM4SandboxGpu，根目录 unitycheck.skill

1. 只读主工程。记录 Editor、URP、显卡、当前源码哈希，按 §12 在独立副本跑 M4。
2. 归档整个 WorldGI-M4 与同次日志，摘录封闭、开窗、编辑、耗时四项原值。
3. **验收**　原版成功标记、退出码、报告时间和断言全部满足。

**失败排查**　先分清导入错误、授权问题和原版本身失败。禁止修改阈值获得基线。

### P0-02　建立独立测试入口

**前置**　P0-01　　**顺序**　2/34

**定位**　+Editor/WorldGiV2Validation.cs，参考 Editor/WorldGiSandboxBuilder.cs 的 ReportCheck 和 finally

1. 新增 public static void BatchRun()，从命令行读取 -worldGiCase 和 -worldGiOut，按精确名称分派。先仅实现 Smoke，验证 1+1=2 及有限数检查。
2. 输出 §12 约定结果。未知名称和空用例抛异常。finally 恢复相机目标、RenderTexture.active、临时对象与全局状态。
3. **验收**　Smoke 成功。故意传 MissingCase 必须无成功标记且非零退出。

**失败排查**　若失败也显示成功，检查捕获异常后是否继续写成功日志。

### M-01　搭建无方块依赖的验证工程入口

**前置**　P0-02　　**顺序**　3/34

**定位**　Editor/WorldGI.Editor.asmdef，Editor/WorldGiSandboxBuilder.cs，+Editor/Sandbox/Collection.WorldGI.Sandbox.Editor.asmdef

1. 先查找所有对 WorldGiSandboxBuilder 的引用。将该类连同 .meta 移至 Editor/Sandbox，保留完整类名和原菜单。子程序集引用原 Editor、Runtime、VoxelSandbox 和所需 URP 程序集。
2. 先拆开现有调用链 WorldGiSetupUtility.BatchCleanAndFinalAudit → WorldGiValidation.RunFinalAudit → WorldGiSandboxBuilder.BatchValidateM4SandboxGpu。在通用 Editor 增加可注册的 System.Action 沙盒测试入口，由子程序集通过 InitializeOnLoadMethod 注册原 M4 方法。RunFinalAudit 调用委托并保留原异常传播。未安装样例时在执行 CleanLegacyReferences 之前明确终止该专用审计，通用 Smoke 与 MeshRoom 独立可用。最后移除通用 Editor 的 Collection.VoxelSandbox 引用。不得让通用 Editor 反向引用子程序集。
3. **验收**　在第二个隔离副本仅导入通用 WorldGI 和管线配置，不含方块集成子目录、沙盒场景及 VoxelSandbox。Smoke 可运行，完整副本原 M4 仍能调用。

**失败排查**　若编译失败，检查 asmdef、命名空间、脚本 GUID 与跨程序集 internal。不要在通用程序集加回方块依赖。

### M-02　生成普通 Mesh 室内基准

**前置**　M-01　　**顺序**　4/34

**定位**　+Editor/WorldGiMeshFixture.cs，Editor/WorldGiV2Validation.cs，Editor/WorldGiSetupUtility.cs

1. 按 §13 建立空场景、Deferred Base 相机、URP Lit 几何和点灯。定位实际 Renderer 索引，校验 GI Feature 和资源引用。禁止调用 BuildSandboxScene。
2. 捕获无遮挡、关灯、封墙及开启远场的分层图。输出几何提供者计数和采样点深度。
3. **验收**　MeshRoom 无方块组件，开灯远场增量 >0.01，封闭无光时线性亮度 ≤0.001。

**失败排查**　检查相机类型、渲染索引、剔除层、是否误用 Scene View、材质 Pass 与曝光。

### P0-03　加入分段性能标记

**前置**　P0-02　　**顺序**　5/34

**定位**　Integration/WorldGiRendererFeature.cs 的 Execute，FarField/WorldGiVoxelClipmap.cs 的 Update，Specular/WorldGiSsr.cs

1. 对 Near、Voxelize、Inject、Propagate、FarTrace、SSR、Composite 各加一次配对 GPU 采样标记，复用静态 ProfilingSampler。
2. 在实际提交命令的区间内闭合标记。给 CPU 场景扫描和脏区合并单独标记。禁用统计时不得增加同步读回。
3. **验收**　Profiler 中每段可定位，Legacy M4 仍通过。保存一次时间线和标记清单。

**失败排查**　若 GPU 数据缺失，记录设备限制并另做 Player 抓帧。不能把 CPU 提交时间当 GPU 时间。

### P0-04　给离屏问题建立可失败的测试

**前置**　M-02　　**顺序**　6/34

**定位**　Editor/WorldGiV2Validation.cs，FarField/WorldGiVoxelClipmap.cs 的 GatherLocalLights

1. 按 §13 建 OffscreenLight。先输出同一盏灯是否进入 visibleLights、是否上传及固定受光点的远场值。只加只读诊断，不改选灯。
2. 分别记录相机 A、B、关闭灯三组。保留原版失败证据，测试本身仍须在违规时返回失败。
3. **验收**　复现旧路径漏选，或证明旧路径在当前用例中已满足并附三个读数。无有效光照差值属于测试无效。

**失败排查**　灯中心出屏但灯球仍在视锥内时改用辅助采样点，不可谎报已剔除。

### P1-01　定义变更记录和合并规则

**前置**　P0-03,P0-04　　**顺序**　7/34

**定位**　+World/WorldGiChangeSet.cs，FarField/WorldGiEditNotifier.cs 只读

1. 定义 Geometry、Material、Light、Medium、Unload、Reset 标志，记录 worldId、stableId、oldBounds、newBounds、revision、hasOld、hasNew。
2. 同一对象保留最早旧范围和最终新范围，另存所有中间范围并集。只在成功发布快照后确认消费。
3. **验收**　ChangeMerge 测创建、A→B→C、删除、同帧重复、两个世界同 ID、失败重试。并集覆盖 B，纯新增不意外包含原点。

**失败排查**　检查空 Bounds 的默认中心与对象 ID 复用。此卡暂不接渲染。

### P1-02　将静态通知接入世界快照

**前置**　P1-01　　**顺序**　8/34

**定位**　+World/WorldGiWorld.cs，FarField/WorldGiEditNotifier.cs，FarField/MeshVoxelSource.cs，FarField/WorldGiVoxelClipmap.cs

1. 保留四个 Notify/Invalidate 公开方法和旧修订号行为。V2 由 WorldGiWorld 集中取走一次变更，向几何和光传输传同一批只读数据。
2. 给世界分配明确的 tick，旧路径继续使用原 Consume/Drain。切换后端时强制一次全量重建并清空旧历史。
3. **验收**　Snapshot 测两个读者见到同一 revision，下一 tick 无重复，禁用重启后不读旧场景。

**失败排查**　搜索所有 ConsumeFullInvalidation、ConsumeRenderersDirty、DrainPendingEdits，不能留第二个破坏性读者。

### P1-03　隔离相机历史与世界更新

**前置**　P1-02　　**顺序**　9/34

**定位**　Core/WorldGiFrameContext.cs 的 WorldGiCameraState，Integration/WorldGiRendererFeature.cs 的 CompositeAndCapturePass

1. 复用已有相机状态。主相机推进世界，副相机只读最近完成快照，首帧无快照时明确回退。手动渲染测试在每轮显式 AdvanceTick。
2. 切镜、尺寸变化或世界变更时重置对应历史。释放销毁相机资源，保留其他相机历史。
3. **验收**　TwoViews 交替 A/B 和 B/A 渲染 12 轮，世界更新 12 次，两套历史独立，关闭 B 后资源回落。

**失败排查**　若编辑器连续 Render 只更新一次，检查 Time.frameCount。禁止仅用它判断手动帧。

### P1-04　实现世界光源登记

**前置**　P1-02　　**顺序**　10/34

**定位**　+World/WorldGiLightRegistry.cs，+World/WorldGiLightMember.cs，普通 Unity Light

1. 按世界和实例登记 Point、Spot。启用注册、禁用注销，兼容普通 Light 的场景初扫与显式运行时登记。记录位置、方向、范围、颜色、强度、角度、色温、代理范围和版本。
2. 比较快照发现原地改值。更新旧新影响球的并集。普通灯无需沙盒组件。旧沙盒的对象池不改。
3. **验收**　LightLifetime 测重复注册、移动、改色、禁用、销毁、重新加载。每个活灯恰好一条，注销后下一快照不可见。

**失败排查**　排查禁用域重载留下的静态引用和 AddComponent 时字段尚未赋值。

### P1-05　替换 V2 的选灯来源

**前置**　P1-03,P1-04　　**顺序**　11/34

**定位**　FarField/WorldGiVoxelClipmap.cs 的 GatherLocalLights、GpuLocalLight，FarField/Shaders/WorldGiInjectLight.compute

1. 按灯影响球与活跃区域相交筛选，按贡献与稳定 ID 排序。先沿用 32 项上传容量。按 §13 保持 48 字节结构。太阳继续走 GetMainSun。
2. 同灯先用可见时的 finalColor 对照转换，覆盖项目色彩空间、强度与色温。V2 离屏仍用同一转换。开启、关闭或移灯时失效相关注入。
3. **验收**　LightPack 和 OffscreenLight 同时通过。可见灯线性 RGB 相对误差 ≤1%，暗值按 §9。旧 M4 保持原结果范围。

**失败排查**　选中但不亮时依次检查上传计数、范围倒数、方向符号、代理、重注入标志。

### P1-06　解除全世界共享的局部灯容量

**前置**　P1-05　　**顺序**　12/34

**定位**　World/WorldGiLightRegistry.cs，FarField/WorldGiVoxelClipmap.cs，FarField/Shaders/WorldGiInjectLight.compute

1. 按空间块生成 offset、count 和连续 lightIndices，公共灯表用稳定索引。GPU 在注入点所属块查表，容量不足按贡献截断并计数。
2. 使用普通 Point Light 验证。发光三角面通过材质参与，显式关联代理时才抑制同一路径的重复发光。
3. **验收**　ManyLights 放 64 盏分散点灯，再放 40 盏于同块。分散时远端有效，拥挤时确定性降级且无越界。

**失败排查**　检查每块偏移、空块和最后一项。禁止只改 MaxLocalLights 常量。

### P1-07　普通物体和材质动态编辑

**前置**　P1-03　　**顺序**　13/34

**定位**　FarField/MeshVoxelSource.cs 的 TrackRenderer，+World/WorldGiGeometryMember.cs，+Editor/WorldGiEditBridge.cs

1. 将注册、移动、禁用、换共享材质、原地改网格映射到 ChangeSet。编辑模式接 Undo/Redo，运行时提供显式材质通知。
2. 旧范围清除后重绘所有仍相交对象。蒙皮先登记可更新代理，未提供代理的对象列入诊断。
3. **验收**　MovingMesh 测两个重叠盒、移走一个、只改另一个颜色、撤销、删除，依次核对占用与反弹颜色。

**失败排查**　若旧对象留下黑影，检查旧范围与重复注册。禁止每帧遍历全部场景或实例化 renderer.material。

### M-03　Mesh 大世界注册与流入流出

**前置**　M-02,P1-07　　**顺序**　14/34

**定位**　+World/WorldGiSpatialIndex.cs，FarField/MeshVoxelSource.cs 的 ScanScene、VoxelizeRegion

1. 按 §13 建立空间桶和超大对象表。注册时按世界包围盒插入所有相交桶。监听 additive scene 加载卸载，对象池提供显式增删入口。
2. 对相交桶去重后提交 Draw，移除前保存旧范围。关闭 V2 每帧全场扫描，记录候选数、实际绘制数与全扫次数。
3. **验收**　MeshStream 走完首批 10 个单元，跨界长墙只计一次，卸载后无条目残留，稳定帧全扫数为零。

**失败排查**　漏墙查负坐标、桶边界、跨场景对象和卸载时已销毁引用。不可依赖 Renderer.isVisible。

### P2-01　统一表面材质解码

**前置**　P1-06,P1-07　　**顺序**　15/34

**定位**　+Core/Shaders/WorldGiMaterial.hlsl，Integration/WorldGiComposite.shader，FarField/Shaders/WorldGiVoxelize.shader、WorldGiVoxelRaster.hlsl

1. 按 §6.1 定义 Surface 字段。抽离无导数基础解码，保留片元专用法线方差处理。Legacy 先比对等价输出。
2. 增加材质调试输出，测试非金属、纯金属、发光、遮罩和自定义 F0。几何与着色法线分开传入。
3. **验收**　MaterialParity 比对同参数 URP Lit 和自定义 Mesh 的线性输出，8 位输入允许 1/255 量化误差，半精度值另报误差。

**失败排查**　先排查纹理 sRGB 标志、法线 Y 轴与 smoothness 反转。禁止在 Compute 中调用 ddx/ddy。

### M-04　普通材质与复杂网格

**前置**　M-03,P2-01　　**顺序**　16/34

**定位**　FarField/MeshVoxelSource.cs 的 TrackRenderer、VoxelizeRegion，FarField/Shaders/WorldGiVoxelize.shader

1. 分别测试自定义 WorldGiVoxelize Pass 与通用 DrawMesh。按 submesh 取材质、UV 变换、属性块、发光、Alpha Clip 和双面标志。
2. 优先读取每子网格覆盖，缺失再查 Renderer 和共享材质。禁用 CPU Read/Write 的网格走 GPU。未知 Shader 使用显式代理或诊断。
3. **验收**　MeshMaterials 测双材质、镜像缩放、非均匀缩放、镂空叶片、运行时换色。每侧颜色正确，孔洞透光，实体遮挡。

**失败排查**　若所有实例一起变色，检查是否改写共享材质或复用未清空的 PropertyBlock。

### M-05　LOD、批次与动态角色

**前置**　M-04　　**顺序**　17/34

**定位**　FarField/MeshVoxelSource.cs，+World/WorldGiLodBinding.cs，+World/WorldGiDynamicProxy.cs

1. 每 LODGroup 为每世界级别选一个 GI 代表，稳定 ID 加滞回。对静态合批检查顶点坐标与变换，显式实例批次提交实例矩阵和边界。
2. SkinnedMeshRenderer 首先支持跟随骨骼的代理，再单独测近景低频 BakeMesh，复用 Mesh 并限频。两者互斥。
3. **验收**　MeshLod 连续穿越切换区 20 次，注入份数始终为一。角色移开后旧位置清空。比较合批开关和实例变换前后世界占用。

**失败排查**　若发生双倍位移，检查合批后世界坐标被二次变换。代理结果不得标为精确蒙皮。

### P2-02　拆分反馈与显示颜色

**前置**　P2-01　　**顺序**　18/34

**定位**　Integration/WorldGiRendererFeature.cs、WorldGiDiffuseCapture.cs、WorldGiComposite.shader，Core/WorldGiFrameContext.cs

1. 沿 CaptureOpaqueRadiance 找出全部读者。V2 在漫反射后、镜面前记录漫反射反馈，另给 SSR 保存所需光源。检查 URP 原有直接高光是否混入。
2. 新增纹理必须配套分配、绑定、重置、释放。若无法从合成色分离高光，使用独立漫反射求值或输出，禁止当成已分离。
3. **验收**　Feedback 测仅镜面物体开关 SSR，下一帧漫反射反馈变化应在暗区误差内。关闭灯后 30 帧无持续增亮。

**失败排查**　查看捕获位置、历史读写索引和发光代理。禁止用降低全局亮度隐藏反馈。

### P2-03　校准漫反射能量

**前置**　P2-02　　**顺序**　19/34

**定位**　+Core/Shaders/WorldGiQuery.hlsl，Integration/WorldGiComposite.shader，NearField/Shaders/WorldGiSsilvb.compute，FarField/Shaders/WorldGiPropagate.compute

1. 先验证旧远场的 E 或 E/π 单位。V2 固定白环境、无样式增强，按 §6.2 只应用一次接收反射率。
2. 给近场贡献设置同方向配对替换。未能拆分时仅启用近场可见性并在结果标明降级。
3. **验收**　WhiteFurnace 输入环境辐射度 1，理想 Lambert ρ=0.18 期望 0.18。再测 ρ=0、1、纯金属及屏幕边界，满足 §9。

**失败排查**　约差 π 倍查单位，约差反射率倍查重复乘色。先固定常量输入再接真实场景。

### P2-04　历史拒绝与局部恢复

**前置**　P2-03　　**顺序**　20/34

**定位**　NearField/Shaders/WorldGiTemporal.compute，Specular/Shaders/WorldGiSsr.compute，Core/WorldGiFrameContext.cs

1. 将脏页投影到屏幕并保守扩张。重投影验证世界版本、深度、法线与材质，检查反射命中位置变化。
2. 失效像素只用当前帧。保留未受影响区域历史。切镜、重建、严重曝光变化执行全失效。
3. **验收**　HistoryReset 拆强发光块并平移相机，记录第 1、3、4、8、30 帧与拒绝掩码，按 §9 编辑响应验收。

**失败排查**　拖尾查历史来源，黑闪查当前帧是否已初始化，整屏噪声查误用全局版本。

### P3-01　世界坐标与原点迁移

**前置**　P2-04,M-05　　**顺序**　21/34

**定位**　+World/WorldGiCoordinates.cs，World/WorldGiSpatialIndex.cs，FarField/Shaders/WorldGiClipmapGrid.hlsl

1. 实现 long3 等价的三分量整数坐标和局部偏移。统一 CPU 与 GPU 的向下取整、正模、原点版本。
2. 平移原点时重映射灯、实例、页地址与相机历史。历史不可重映射时清除。
3. **验收**　Origin 测 −32.01、−32、−0.01、0、31.99、32 m 在 32 m 桶的索引为 −2、−1、−1、0、0、1。往返 10 km 无重影。

**失败排查**　边界错误先检查截断除法、矩阵平移重复与相对坐标精度。

### P3-02　将稠密更新拆为活动块

**前置**　P3-01　　**顺序**　22/34

**定位**　FarField/WorldGiVoxelClipmap.cs 的 ClearAndVoxelizeRegion、DispatchRegion，FarField/Shaders/WorldGiPropagate.compute

1. 先保留纹理格式，按 8³ 建列表，脏包围盒扩一格并按级裁剪。每块先清理，再光栅所有相交三角形，最后执行 FinalizeVoxelGeometry。
2. 第一轮用全量块列表验证等价，再启用残差传播与限额。双缓冲未写区须保留正确版本。
3. **验收**　DirtyTiles 对同一输入比较全量与增量的第 30 帧，跨边界移动、封门、删灯均测，按 §9 容差。

**失败排查**　隔帧闪烁查 ping-pong，接缝查邻居读取与环绕，漏更新查是否只传播正残差。

### P3-03　固定局部高精度区域

**前置**　P3-02　　**顺序**　23/34

**定位**　FarField/WorldGiVoxelClipmap.cs，Core/Shaders/WorldGiQuery.hlsl，+World/WorldGiDetailVolume.cs

1. 先实现一个轴对齐固定房间，64×32×64 格在 0.125 m 下为 8×4×8 m。对所有相交三角形使用原光栅路径。
2. 在外缘两格混合父级，有效权重归一。0.0625 m 时单区范围减半，禁止宣称覆盖整个原房间。
3. **验收**　DetailRoom 测 §9 隔墙、斜墙、圆柱和相机跨界。逐档记录覆盖、误差与资源。

**失败排查**　查固定区域被相机滚动覆盖、重复注入、格中心偏差和薄面漏采。

### M-06　同一网格不同来源等价

**前置**　M-05,P3-03　　**顺序**　24/34

**定位**　Editor/WorldGiMeshFixture.cs，FarField/MeshVoxelSource.cs，Editor/Sandbox 内的可选场景测试

1. 生成一份带斜面、凹槽和两种材质的三角网格。A 以保存的 Mesh 资产渲染，B 逐顶点复制到运行时 Mesh，C 重用同一 Mesh 原地改顶点再还原。
2. 保持索引、法线、UV、材质、光源、变换相同，每组清空历史后预热 30 次。再测试方块生成的 Mesh 与普通模型互相投影、反弹和遮挡。
3. **验收**　MeshParity 三组覆盖和材质相同，固定面片差 ≤0.001。混合场景每个子网格只提交一次每轴每区域。

**失败排查**　检查三角绕序、版本与重复注册。禁止按生成器、对象名称或方块 ID 选择 GI 算法。

### P3-04　实验稀疏页池

**前置**　P3-03　　**顺序**　25/34

**定位**　+FarField/WorldGiPagePool.cs，FarField/Shaders/WorldGiClipmapGrid.hlsl

1. 仅在实验开关下建立 8³ 页表与固定容量池，先实现页分配、释放、generation 检查和空页回退。
2. 读取跨页邻居时分别解析地址。故意限制到 8 页并访问 9 页，检查旧请求丢弃。
3. **验收**　PageReuse 在强制回收时无旧光泄漏。再按 §3 对比显存与耗时。无收益记录 REJECTED，生产继续稠密。

**失败排查**　优先查失效表项、未初始化边界、回收顺序和空页被当成空气。

### P3-05　实验低频探针

**前置**　P3-03　　**顺序**　26/34

**定位**　+FarField/WorldGiProbeField.cs，+FarField/Shaders/WorldGiProbe.compute，Core/Shaders/WorldGiQuery.hlsl

1. 先实现单探针 6×6 辐照度、8×8 距离矩并可视化。再扩到 2³ 探针测试可见性加权，最后按 §6.3 扩容。
2. 用同一世界几何求交，设置每帧射线限额。测移动墙、薄墙、暗室和无效探针回退。
3. **验收**　ProbeRoom 同预算比较六向场。未满足 §9 时记录 REJECTED，禁止替换默认后端。

**失败排查**　暗部漏光查方差下限与遮挡，转角闪烁查权重分母和重定位。

### P4-01　屏幕反射与离屏衔接

**前置**　P3-03　　**顺序**　27/34

**定位**　Specular/WorldGiSsr.cs，Specular/Shaders/WorldGiSsr.compute 的 TraceSsr、FilterSsr

1. 先输出像素命中来源与置信度。按粗糙度分 8×8 tile，保留全速对照。对无效射线使用世界方向查询。
2. 沿屏幕边缘移动反射目标，检查同一辐射量的混合和单次 BRDF，关闭 SSR 后仍有离屏结果。
3. **验收**　ReflectionEdge 输出三档粗糙度和转场逐帧图，固定面片无黑帧，射线数随低反射区域增加而下降。

**失败排查**　查深度空间、越界 UV、历史错位及回退被重复乘 Fresnel。

### P4-02　单次镜面反射照亮接收面

**前置**　P4-01　　**顺序**　28/34

**定位**　FarField/Shaders/WorldGiInjectLight.compute，+FarField/Shaders/WorldGiFlux.compute

1. 先用一盏灯、一块镜板和白墙。按 §6.4 生成反射方向与通量，追到第一个有效表面。
2. 分离写入和归一化两步。平台无浮点原子加时使用有上界的定点累积并统计溢出。关闭旧增强。
3. **验收**　MirrorFlux 测镜板 0°、10°、20°，几何交点落在墙内，光斑偏差 ≤1 格；遮挡后消失，沉积总量不超过截获量。

**失败排查**　先固定单射线验证方向和面积，再开启 GGX 采样。禁止按目标位置绘制预设光斑。

### P4-03　通用透明三角网格界面

**前置**　P4-01　　**顺序**　29/34

**定位**　+Integration/WorldGiTransmission.cs，+Integration/WorldGiTransmission.shader，Core/Shaders/WorldGiMaterial.hlsl

1. 在普通闭合玻璃 Mesh 记录前后表面深度、法线与 mediumId。先实现薄片，再实现同对象入口和出口匹配。
2. 按 §6.5 进行折射、全内反射和 RGB 吸收。相机在内部时交换介质。未支持嵌套时标记降级。
3. **验收**　GlassSlab 用平行玻璃板与网格背景验证角度、位移、厚度和吸收。无方块着色器也要通过。

**失败排查**　若出射不平行，查背面法线、对象 ID、深度线性化及折射率顺序。

### P4-04　折射后受光

**前置**　P4-02,P4-03　　**顺序**　30/34

**定位**　FarField/Shaders/WorldGiFlux.compute，Core/Shaders/WorldGiQuery.hlsl

1. 先让阴影射线累积直线彩色透射。再用玻璃棱镜的两个三角界面验证真实方向变化，折射路径替换同一路径的直线结果。
2. 在白墙测受光位置，移动相机到看不到棱镜的位置复测。记录传输、吸收、反射和丢弃量。
3. **验收**　PrismLight CPU Snell 参考与 GPU 光斑中心相差 ≤1 接收格。移除棱镜恢复直射，能量无翻倍。

**失败排查**　若只有背景改变，说明未更新接收面。查表面路径和相机路径是否独立。

### P5-01　解析介质积分

**前置**　P4-04　　**顺序**　31/34

**定位**　+Media/WorldGiMedia.cs，+Media/Shaders/WorldGiMedia.compute，Integration/WorldGiRendererFeature.cs

1. 先用常量密度、无散射做 1×1×64 的数值对照，再扩至视锥网格。按 §7 输出 RGB 前缀透射与散射。
2. 增加关闭路径和尺寸变化释放。验证零消光极限以及累积方向。
3. **验收**　HomogeneousFog 以 σt=0.1、距离 10 m 测 T≈0.367879，误差 ≤0.02。零密度且无发光时颜色不变。

**失败排查**　查世界距离与视深差异、切片长度和精度，先禁用历史。

### P5-02　加入局部体积与阴影

**前置**　P5-01　　**顺序**　32/34

**定位**　Media/WorldGiMedia.cs，Media/Shaders/WorldGiMedia.compute，World/WorldGiLightRegistry.cs

1. 先加入一个局部盒、一个定向光和遮挡板，再加入点灯和世界低频间接光。各向异性先 g=0，再测正负值。
2. 移动体积或关灯时仅拒绝失效历史。无阴影资源时记录回退。对仅相机路径消光的材质注明限制。
3. **验收**　FogShadow 关灯后散射衰减、挡板后光束消失、离开盒体恢复正常。输出密度、阴影、间接光和最终图。

**失败排查**　全空间发亮查体积边界与相函数归一，拖尾查灯光和介质版本。

### P5-03　透明与体积顺序

**前置**　P5-02　　**顺序**　33/34

**定位**　Integration/WorldGiTransmission.shader，Integration/WorldGiRendererFeature.cs，Media/WorldGiMedia.cs

1. 按 §7 区分无雾背景、积分前缀与已合成颜色。玻璃使用界面前缀和折射段积分，普通透明按自身深度处理。
2. 用 Frame Debugger 记录实际顺序。依次切换天空、玻璃、水、半透明粒子，验证同段只积分一次。
3. **验收**　FogGlass 折射率 1、无吸收、无表面反射时插入透明板前后差 ≤0.001。

**失败排查**　若背景偏暗，检查背景是否已经带雾及 Alpha 是否重复衰减。

### P6-01　发布压力与回滚

**前置**　P5-03,M-06　　**顺序**　34/34

**定位**　Editor/WorldGiV2Validation.cs，Docs/WorldGI_Runtime.md，Core/WorldGiSettings.cs

1. 按 §8、§9 分开跑 MeshOnly、混合和原 M4。对实验项记录采用、拒绝或未评估。导出版本、配置、原始逐帧数据与失败截图。
2. 在副本测试 Legacy→V2→Legacy 切换、禁用重启和资源释放。两轮均通过后才提出默认变更，交付通用接入说明和兼容表。
3. **验收**　ReleaseMatrix 每档列出功能、误差、P95、P99、峰值显存和未支持项。主工程原资产零自动覆盖。

**失败排查**　任何缺项记 UNCERTIFIED，保留原默认。不能以截图代替性能数据。
