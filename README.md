![渲染向技术美术作品集，海洋、程序化天空与教室全局光照](Portfolio/Scenes/title.jpg)

<p align="center"><strong>Unity URP　　HLSL　　Compute Shader</strong></p>
<p align="center"><a href="#ocean">海洋与交互</a>　　 <a href="#sky">天空与体积光</a>　　 <a href="#room">室内全局光照</a>　　 <a href="#controls">参数与效果</a>　　 <a href="#credits">模型来源</a></p>

一列浪遇到礁石，水流从两侧绕开。太阳升起，云的影子落进海雾。镜头移进教室，阳光照不到的桌底也带上了木地板的暖色。

这组作品里，我把重点放在**运动中的光与材质**。我会固定镜头，改变光源或物体的位置，再逐层拆开渲染结果，确认每一处明暗变化从哪里来。

<a id="ocean"></a>

### 01　海浪到了岸边

![从深海到浅滩，海面逐渐显露出水下的沙地与礁石](Portfolio/coast.jpg)

远处要看得见长浪的轮廓，近处要看得清水流从哪里分开。我用涌浪建立海面的起伏，再把 JONSWAP 风浪谱分段做逆 FFT。不同尺度的波浪分别改变浪峰和高光，计算时复用中间缓冲区。

<p><img src="Portfolio/Scenes/water.jpg" width="49%" alt="浪花沿礁石两侧分流"> <img src="Portfolio/Scenes/grass.jpg" width="49%" alt="水下焦散与随流弯曲的水草"></p>

**同一股水流，水上看浪花，水下看叶尖。** 近岸用海床和礁石约束浅水方程，求出水位与水平流速。泡沫随流移动，水草则在根部采样流速，越靠近叶尖，弯曲越明显。沙底的亮纹来自折射光线的汇聚。

<p><img src="Portfolio/Scenes/wade.jpg" width="49%" alt="人物走过沙滩进入浅水"> <img src="Portfolio/Scenes/ball.jpg" width="49%" alt="小球滚入浅水后留下尾流"></p>

脚掌踩在沙上留下压痕，小球滚过浅水时拖出一道尾流。人物和球体共用局部交互网格。镜头固定后，可以对照同一位置的湿度、压痕和水位扰动，看到海水漫过脚印后，痕迹如何消退。

[波浪合成](Assets/Ocean/Water/OceanFFT.cs)　 [浅水求解](Assets/Ocean/Water/Resources/SampleOceanAtShore.compute)　 [接触与波纹](Assets/Ocean/Water/Shore/Interactions/Resources/ShoreInteraction.compute)

<a id="sky"></a>

### 02　从日出到云隙光

![海平面日出，云缘和海面反射一起被照亮](Portfolio/Scenes/dawn.jpg)

我把镜头留在海边，固定太阳方位与光强，只让太阳逐渐升高。先看云边的一圈暖光，再看海面反射的变化，最后看远处的雾怎样显出云层的阴影。

<p><img src="Portfolio/Scenes/cloud.jpg" width="49%" alt="阳光穿过体积云照向海面"> <img src="Portfolio/Scenes/palm.jpg" width="49%" alt="穿过树冠的光束落在草坡上"></p>

**云隙很宽，叶缝很窄。** 天气图控制云团的分布，体积噪声塑造轮廓。沿视线逐段累加散射光时，前方介质的透射率决定了远处还有多少光能到达镜头。到了林间，我在近处缩短雾的采样步长，保留叶片之间的细光束，远处再逐渐放宽步长。

[云体塑形与光照](Assets/Ocean/Sky/Clouds/CloudVolume.hlsl)　 [体积雾积分](Assets/Ocean/Sky/Fog/FogVolume.hlsl)

<a id="room"></a>

### 03　窗边的光，怎样照到桌底

![午后教室，阳光穿过百叶窗落在桌面和地板上](Portfolio/day.jpg)

比较下面两张图时，可以先看背光的门板和第一排桌椅。左图关闭全局光照，右图恢复烘焙间接光和环境反射。窗边的光斑依然醒目，暗处的木纹和墙角却有了更清楚的层次。

<p><img src="Portfolio/Scenes/unlit.jpg" width="49%" alt="同一机位关闭全局光照"> <img src="Portfolio/Scenes/lit.jpg" width="49%" alt="同一机位开启全局光照"></p>

**当黑板灯移出画面，课桌还应该受它影响。** 我用屏幕空间采集相邻表面间的短程反弹，再用世界空间探针传递屏幕外的光照。合成时扣除重叠的近场贡献，避免桌椅边缘被重复照亮。

<p><img src="Portfolio/Scenes/occlusion.jpg" width="49%" alt="近场可见性，桌椅交接处更暗"> <img src="Portfolio/Scenes/probe.jpg" width="49%" alt="放大显示的世界空间探针间接光"></p>

左图显示附近几何体的遮挡，右图单独显示探针传来的间接光。入夜后，照明换成吊灯与黑板灯。黑板灯以矩形光源建模，用 LTC 沿发光面边界积分，灯具宽度会改变黑板上亮区的形状。

![晚自习，黑板灯和吊灯接替自然光](Portfolio/night.jpg)

[间接光求解](Assets/GI/ClassRoom/RoomBounce.compute)　 [URP 渲染通道](Assets/GI/ClassRoom/ClassroomBounce.cs)　 [矩形光源](Assets/GI/LtcAreaLighting/LtcAreaLighting.hlsl)

<a id="controls"></a>

## 参数与效果

使用 Unity 2022.3.62f3 和 URP 14.0.12，运行环境需支持 Compute Shader。打开 [海岛场景](Assets/Scenes/OceanScene.unity) 或 [教室场景](Assets/Scenes/GIScene.unity)，进入运行模式后按 **F1** 展开[调试面板](Assets/Ocean/Controls/EnvironmentDebugPanel.cs)。

下表按场景分组。建议固定机位，每次只调一个参数，沿箭头方向对比画面变化。

### 海洋与浅滩

在「水面」页先看远处的浪峰，再把视线移到浅滩。风速改变海面起伏，反射粗糙度则改变同一片海面上的高光。

| 参数 | 类型与范围 | 画面变化 | 参考值 |
| :--- | :--- | :--- | :--- |
| 涌浪振幅 | Range 0 至 30 m | 振幅增大，长浪起伏更明显，海水能越过更高的礁石 | 4 m |
| 来浪方向 | Range 0° 至 360° | 改变波前先接触礁石的哪一侧 | 230° |
| 风速 | Range 0.5 至 25 m/s | 保持风区长度不变，风速越高，海面起伏越明显 | 3 → 12 m/s |
| 水平挤压 | Range 0 至 1.6 | 增大后浪峰变尖，波谷变宽 | 0 → 1.4 |
| 反射粗糙度 | Range 0.08 至 0.65 | 增大后水面的高光由集中变得分散 | 0.08 → 0.58 |
| 悬沙浓度 | Range 0 至 1 | 浓度升高，水下远处的轮廓逐渐模糊 | 0 → 0.8 |
| 水下光束 | Range 0 至 3 | 增强后更容易看清水面折射形成的明暗光带 | 0 → 3 |

在海岛中按 **F2** 进入交互模式，按 **F4** 切换人物和球体。沿同一条路线从干沙走进浅水，可以对照沙面的压痕和入水后的波纹。

### 天空、体积云与雾

在海岛的「天空」页用「昼夜时刻」观察日出。研究云层时，先把「云」页的移动速度调到零，便于区分云团漂移和轮廓变化。

| 参数 | 类型与范围 | 画面变化 | 参考值 |
| :--- | :--- | :--- | :--- |
| 昼夜时刻 | Range 0 至 24 h | 固定太阳方位和光强，观察日出到正午的天空与海面反射 | 5.8 → 12 h |
| 覆盖率 | Range 0 至 1 | 增大后晴空收窄，分散的云团逐渐连成片 | 0.12 → 0.67 |
| 垂直廓形 | Range −1 至 1 | 从扁平的薄云过渡到向上隆起的积云 | −1 → 1 |
| 边缘侵蚀强度 | Range 0 至 2 | 增大后，云缘出现更细碎的缺口 | 0 → 1.8 |
| 云体密度 | Range 0.1 至 3 | 密度增大，透过云层的直射光减少 | 0.1 → 1.3 |
| 前向散射 | Range 0.2 至 0.9 | 朝太阳观察时，云缘的亮边更加突出 | 0.2 → 0.9 |
| 浓度（雾） | Range 0 至 10 | 浓度增大，远景逐渐隐入雾中 | 0.93 |
| 光束强度 | Range 0 至 12 | 保持雾浓度不变，观察云隙下方光柱的明暗变化 | 0 → 12 |

### 教室全局光照

在「教室」页按 **F6** 切换午后、斜阳和晚自习。要单独判断实时反弹的贡献，保持全局光照开启，按住 **F5** 对照原始烘焙结果。

| 参数 | 类型与范围 | 画面变化 | 参考值 |
| :--- | :--- | :--- | :--- |
| 全局光照 (GI) | Toggle | 对照背光门板、桌底和墙角的亮度及反射 | 关闭 → 开启 |
| 实时反弹强度 | Range 0 至 3 | 设为零时保留烘焙光照，增大后更容易观察灯色向周围表面传递 | 0 → 3 |
| 屏幕空间近场 | Toggle | 在「近场」视图查看桌椅等相邻表面之间的短程反弹 | 关闭 → 开启 |
| 世界空间探针 | Toggle | 将黑板灯移出画面，观察课桌是否仍能响应灯色变化 | 关闭 → 开启 |
| 多次反弹 | Toggle | 开启世界空间探针后，观察第二次和第三次反弹如何照亮桌底与墙角 | 关闭 → 开启 |
| 发光面宽度 | Range 0.02 至 5 m | 展开「黑板矩形灯参数」，保持基准光强不变，观察亮区沿黑板横向展开 | 0.20 → 4.65 m |

<a id="credits"></a>

## 模型资产与署名

海岛、教室和人物使用现有模型搭建。作品集展示的技术工作集中在水体模拟、天空与体积光、交互效果和室内光照。交互用的小球由 [Unity 基础球体](Assets/Ocean/Water/Shore/Interactions/ShoreInteractionDemo.cs) 在运行时生成。

| 场景 | 模型与出处 | 项目中的使用 |
| :--- | :--- | :--- |
| 海岛 | [Stylized Coconut Island](Assets/Ocean/StylizedCoconutIsland/Stylized%20Coconut%20Island.prefab) | 使用岛屿地形、椰树、礁石和贝壳等场景资产，并基于地形烘焙近岸数据。 |
| 教室 | [Blender Classroom](https://www.blender.org/download/demo-files/)，Christophe Seux | 将[教室模型](Assets/GI/ClassRoom/ClassRoom.fbx)用于窗边日照、室内间接光和黑板矩形灯的演示。 |
| 人物 | [Mannequiny](https://github.com/gdquest-demos/godot-3d-mannequin)，GDQuest、Luciano Muñoz 及贡献者 | 转为 FBX，保留待机、行走和跑步动画，运行时使用米白色 URP 材质。遵循 [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/)，详见[署名与修改说明](Assets/Ocean/Water/Shore/Interactions/MannequinAttribution.txt)。 |
