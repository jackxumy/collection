![渲染向技术美术作品集，海洋、程序化天空与教室全局光照](Portfolio/Scenes/title.jpg)

<p align="center"><strong>Unity URP　　HLSL　　Compute Shader</strong></p>
<p align="center"><a href="#ocean">海洋与交互</a>　　 <a href="#sky">天空与体积光</a>　　 <a href="#room">室内全局光照</a></p>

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

<details>
<summary>在 Unity 中查看场景</summary>

使用 Unity 2022.3.62f3 和 URP 14.0.12。打开 [海岛场景](Assets/Scenes/OceanScene.unity) 查看海洋、天空与交互，打开 [教室场景](Assets/Scenes/GIScene.unity) 查看室内光照。运行环境需要支持 Compute Shader。

</details>
