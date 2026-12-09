using UnityEngine;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Runtime HUD for WorldGiSandbox: crosshair, targeted block indicator, 9-slot textured hotbar,
    /// 84-block creative inventory (E), pause menu (Esc) with time/biome/GI-style controls, and F3 telemetry.
    /// </summary>
    public sealed class VoxelSandboxHUD : MonoBehaviour
    {
        public VoxelPlayer player;
        public VoxelSandboxBootstrap bootstrap;

        private Texture2D pixel;
        private Font uiFont;
        private GUISkin uiSkin;
        private GUIStyle smallStyle;
        private GUIStyle titleStyle;
        private GUIStyle centerStyle;
        private GUIStyle itemLabelStyle;
        private Vector2 inventoryScroll;
        private int selectedBiomeIdx;
        private float smoothedDt = 0.016f;

        private readonly Color panelBg = new Color(0.055f, 0.075f, 0.095f, 0.88f);
        private readonly Color accentCol = new Color(0.62f, 0.86f, 0.38f, 1f);

        private void Update()
        {
            smoothedDt = Mathf.Lerp(smoothedDt, Time.unscaledDeltaTime, 0.08f);
        }

        private void Box(Rect r, Color c)
        {
            GUI.color = c;
            GUI.DrawTexture(r, pixel);
            GUI.color = Color.white;
        }

        private void Label(Rect r, string text, GUIStyle style, Color c)
        {
            GUI.color = c;
            GUI.Label(r, text, style);
            GUI.color = Color.white;
        }

        private void EnsureStyles()
        {
            if (pixel == null)
            {
                pixel = new Texture2D(1, 1);
                pixel.SetPixel(0, 0, Color.white);
                pixel.Apply();
            }

            if (uiSkin == null)
            {
                uiFont = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "SimHei", "Noto Sans CJK SC", "Arial" }, 15);
                uiSkin = Instantiate(GUI.skin);
                if (uiFont != null)
                {
                    uiSkin.font = uiFont;
                    uiSkin.label.font = uiFont;
                    uiSkin.button.font = uiFont;
                    uiSkin.toggle.font = uiFont;
                }
            }

            if (smallStyle == null)
            {
                smallStyle = new GUIStyle(uiSkin.label) { fontSize = 14 };
                smallStyle.normal.textColor = Color.white;
                titleStyle = new GUIStyle(smallStyle) { fontSize = 24, fontStyle = FontStyle.Bold };
                centerStyle = new GUIStyle(smallStyle) { alignment = TextAnchor.MiddleCenter };
                itemLabelStyle = new GUIStyle(centerStyle) { fontSize = 11, wordWrap = true };
            }
        }

        private void OnGUI()
        {
            if (player == null || player.world == null || player.world.Materials == null)
                return;
            if (player.hideHud && !player.paused && !player.inventoryOpen)
                return;

            EnsureStyles();
            var prevSkin = GUI.skin;
            GUI.skin = uiSkin;

            float scale = Mathf.Max(0.7f, Screen.height / 900f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            float w = Screen.width / scale;
            float h = Screen.height / scale;

            // Top-left branding & GI preset status (positioned below WorldGI F2 button so nothing overlaps)
            Box(new Rect(20, 48, 260, 82), panelBg);
            Box(new Rect(20, 48, 3, 82), accentCol);
            Label(new Rect(34, 54, 240, 28), "WorldGI 沙盒世界", titleStyle, Color.white);
            string presetName = bootstrap != null ? bootstrap.CurrentPresetName : "PBR 写实";
            Label(new Rect(35, 86, 240, 20), $"实时全局光照 · {presetName}", smallStyle, accentCol);
            Label(new Rect(35, 106, 240, 20), $"种子 {player.world.seed} · 区块 {player.world.LoadedChunkCount}", smallStyle, new Color(0.68f, 0.74f, 0.78f));

            // Top-right coordinates & state
            Vector3 p = player.transform.position;
            Box(new Rect(w - 256, 20, 236, 72), panelBg);
            Label(new Rect(w - 244, 26, 220, 22), $"坐标 {p.x:0} / {p.y:0} / {p.z:0}", smallStyle, Color.white);
            Label(new Rect(w - 244, 48, 220, 20), player.flying ? "飞行中（双击空格切换）" : "行走（双击空格飞行）", smallStyle, accentCol);
            Label(new Rect(w - 244, 68, 220, 20), $"FPS {1f / Mathf.Max(0.001f, smoothedDt):0} · [F2] GI 调试", smallStyle, new Color(0.75f, 0.80f, 0.84f));

            // F3 Telemetry
            if (player.debugHud)
            {
                Biome biome = player.world.BiomeAt(Mathf.FloorToInt(p.x), Mathf.FloorToInt(p.z));
                Box(new Rect(20, 140, 420, 84), panelBg);
                Label(new Rect(30, 146, 400, 20), $"当前群系：{VoxelBlockCatalog.BiomeName(biome)}  |  已加载区块：{player.world.LoadedChunkCount}", smallStyle, Color.white);
                Label(new Rect(30, 168, 400, 20), $"LabPBR 贴图：{player.world.Materials.NormalMapCount} 法线 / {player.world.Materials.SpecularMapCount} 高光", smallStyle, Color.white);
                Label(new Rect(30, 190, 400, 20), $"屋顶[K]：{(player.world.SkylightOpen ? "已全部打开" : "已封闭")}  |  洞门[O]：{(player.world.DoorwayOpen ? "开启" : "封闭")}", smallStyle, accentCol);
            }

            // Crosshair & targeted block
            if (!player.paused && !player.inventoryOpen)
            {
                Box(new Rect(w * 0.5f - 7, h * 0.5f - 1, 14, 2), new Color(1f, 1f, 1f, 0.85f));
                Box(new Rect(w * 0.5f - 1, h * 0.5f - 7, 2, 14), new Color(1f, 1f, 1f, 0.85f));
                if (player.HasTarget)
                {
                    Box(new Rect(w * 0.5f - 80, h * 0.5f + 22, 160, 26), panelBg);
                    Label(new Rect(w * 0.5f - 80, h * 0.5f + 22, 160, 26), VoxelBlockCatalog.DisplayName(player.TargetBlock), centerStyle, Color.white);
                }
            }

            // Bottom 9-slot hotbar
            float barX = w * 0.5f - 279f;
            Box(new Rect(barX - 7, h - 102, 572, 72), panelBg);
            for (int i = 0; i < 9; i++)
                DrawHotbarSlot(new Rect(barX + i * 62, h - 96, 58, 58), i);

            Label(new Rect(w * 0.5f - 180, h - 134, 360, 26), VoxelBlockCatalog.DisplayName(player.SelectedBlock), centerStyle, Color.white);
            Label(new Rect(20, h - 26, w - 40, 22),
                "WASD 移动 | 双击空格 飞行 | 左/右键 破坏/放置 | E 物品栏 | K 开关整个屋顶 | O 开关洞门 | T 昼夜 | F2 GI面板 | Esc 菜单",
                centerStyle, new Color(0.84f, 0.89f, 0.92f));

            if (player.Swimming)
                Box(new Rect(0, 0, w, h), new Color(0.10f, 0.42f, 0.72f, 0.14f));

            // Pause or Creative Inventory Modal
            if (player.paused || player.inventoryOpen)
                DrawModalWindow(w, h);

            GUI.matrix = Matrix4x4.identity;
            GUI.skin = prevSkin;
        }

        private void DrawHotbarSlot(Rect r, int index)
        {
            bool active = index == player.selectedSlot;
            Box(r, active ? accentCol : new Color(0.18f, 0.22f, 0.26f, 0.9f));
            Rect inner = new Rect(r.x + 3, r.y + 3, r.width - 6, r.height - 6);
            Box(inner, new Color(0.08f, 0.10f, 0.12f, 0.95f));
            DrawBlockIcon(new Rect(inner.x + 4, inner.y + 4, inner.width - 8, inner.height - 8), player.hotbar[index]);
            Label(new Rect(r.x + 4, r.y + 2, 18, 18), (index + 1).ToString(), smallStyle, new Color(0.85f, 0.90f, 0.92f));
        }

        private void DrawBlockIcon(Rect r, Block b)
        {
            if (b == Block.Air || player.world.Materials.AtlasAlbedo == null)
                return;
            int tile = VoxelBlockCatalog.FaceTile[(int)b, 2];
            Rect uv = VoxelMaterials.HudTileUvRect(tile);
            Color tint = VoxelBlockCatalog.Tint(b, 2, Biome.Forest);
            GUI.color = tint;
            GUI.DrawTextureWithTexCoords(r, player.world.Materials.AtlasAlbedo, uv, true);
            GUI.color = Color.white;
        }

        private void DrawModalWindow(float w, float h)
        {
            Box(new Rect(0, 0, w, h), new Color(0.02f, 0.04f, 0.06f, 0.65f));
            Rect win = new Rect(w * 0.5f - 360, h * 0.5f - 260, 720, 520);
            Box(win, panelBg);
            Box(new Rect(win.x, win.y, win.width, 3), accentCol);

            Label(new Rect(win.x + 28, win.y + 22, 460, 36), player.inventoryOpen ? "创造物品栏（84 种方块）" : "沙盒暂停与 GI 场景控制", titleStyle, Color.white);

            if (player.inventoryOpen)
            {
                int count = VoxelBlockCatalog.Available.Length;
                float contentH = Mathf.Ceil(count / 9f) * 92f;
                inventoryScroll = GUI.BeginScrollView(
                    new Rect(win.x + 24, win.y + 74, 672, 392),
                    inventoryScroll,
                    new Rect(0, 0, 648, contentH));

                for (int i = 0; i < count; i++)
                {
                    Block block = VoxelBlockCatalog.Available[i];
                    Rect r = new Rect((i % 9) * 72, (i / 9) * 92, 64, 60);
                    Box(r, new Color(0.14f, 0.18f, 0.22f, 0.9f));
                    DrawBlockIcon(new Rect(r.x + 6, r.y + 4, 52, 52), block);
                    if (GUI.Button(r, GUIContent.none, GUIStyle.none))
                        player.ChooseBlock(block);
                    Label(new Rect(r.x - 4, r.y + 60, 72, 30), VoxelBlockCatalog.DisplayName(block), itemLabelStyle, Color.white);
                }
                GUI.EndScrollView();
                Label(new Rect(win.x + 24, win.y + 478, 672, 24), "点击任意方块放入当前快捷栏槽位 · 按 E 或 Esc 关闭", centerStyle, new Color(0.75f, 0.80f, 0.84f));
            }
            else
            {
                // Left column: navigation & world actions
                if (GUI.Button(new Rect(win.x + 28, win.y + 84, 320, 42), "返回沙盒世界"))
                    player.Resume();
                if (GUI.Button(new Rect(win.x + 28, win.y + 136, 320, 42), "回到 GI 地标洞穴出生点"))
                {
                    player.Respawn();
                    player.Resume();
                }

                var biomes = (Biome[])System.Enum.GetValues(typeof(Biome));
                if (GUI.Button(new Rect(win.x + 28, win.y + 196, 170, 38), "群系：" + VoxelBlockCatalog.BiomeName(biomes[selectedBiomeIdx]) + " >"))
                    selectedBiomeIdx = (selectedBiomeIdx + 1) % biomes.Length;
                if (GUI.Button(new Rect(win.x + 206, win.y + 196, 142, 38), "传送探索"))
                {
                    player.VisitBiome(biomes[selectedBiomeIdx]);
                    player.Resume();
                }

                // Right column: M4 GI Sandbox Controls
                if (bootstrap != null)
                {
                    Label(new Rect(win.x + 378, win.y + 78, 310, 24), "M4 实时 GI 与风格化控制", smallStyle, accentCol);
                    if (GUI.Button(new Rect(win.x + 378, win.y + 110, 310, 38), player.world.SkylightOpen ? "[K] 封上整个屋顶（T3 防漏光）" : "[K] 全部打开屋顶（T4 阳光多反弹）"))
                        bootstrap.ApplySkylight(!player.world.SkylightOpen);
                    if (GUI.Button(new Rect(win.x + 378, win.y + 156, 310, 38), player.world.DoorwayOpen ? "[O] 封闭洞穴前门" : "[O] 打开洞穴前门（通往户外群山）"))
                        bootstrap.ApplyDoorway(!player.world.DoorwayOpen);
                    if (GUI.Button(new Rect(win.x + 378, win.y + 202, 310, 38), bootstrap.animateSun ? "[T] 暂停太阳昼夜循环" : "[T] 开启太阳昼夜循环"))
                        bootstrap.animateSun = !bootstrap.animateSun;

                    Label(new Rect(win.x + 378, win.y + 298, 310, 22), "时间快捷预设", smallStyle, Color.white);
                    if (GUI.Button(new Rect(win.x + 378, win.y + 324, 98, 34), "正午")) bootstrap.SetSunPitch(56f);
                    if (GUI.Button(new Rect(win.x + 484, win.y + 324, 98, 34), "黄昏")) bootstrap.SetSunPitch(16f);
                    if (GUI.Button(new Rect(win.x + 590, win.y + 324, 98, 34), "深夜")) bootstrap.SetSunPitch(-20f);

                    Label(new Rect(win.x + 378, win.y + 370, 310, 22), "WorldGI 风格化预设", smallStyle, Color.white);
                    if (GUI.Button(new Rect(win.x + 378, win.y + 396, 98, 36), "PBR 写实")) bootstrap.ApplyStylePreset(0);
                    if (GUI.Button(new Rect(win.x + 484, win.y + 396, 98, 36), "活力风格化")) bootstrap.ApplyStylePreset(1);
                    if (GUI.Button(new Rect(win.x + 590, win.y + 396, 98, 36), "冷调洞穴")) bootstrap.ApplyStylePreset(2);
                }

                Label(new Rect(win.x + 28, win.y + 478, 664, 24), "按 Esc 继续游戏 · 按 F2 打开 WorldGI 完整调试面板", centerStyle, new Color(0.70f, 0.76f, 0.80f));
            }
        }

        private void OnDestroy()
        {
            if (pixel != null) Destroy(pixel);
            if (uiSkin != null) Destroy(uiSkin);
        }
    }
}
