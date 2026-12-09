using UnityEngine;

namespace Collection.VoxelSandbox
{
    /// <summary>
    /// Minecraft-style creative sandbox player controller with walking, sprinting, sneaking edge-guard,
    /// double-Space creative flying, swimming, exact DDA block targeting/break/place/pick,
    /// 9-slot hotbar, and 84-block creative inventory.
    /// Fixes WorldEngine's hardcoded layer 8 checks and coordinates cleanly with F2 WorldGiDebugPanel.
    /// </summary>
    [RequireComponent(typeof(CharacterController))]
    public sealed class VoxelPlayer : MonoBehaviour
    {
        public VoxelWorld world;
        public Camera eyes;
        public int selectedSlot;
        public bool flying;
        public bool paused;
        public bool inventoryOpen;
        public bool hideHud;
        public bool debugHud;
        public bool cursorUnlockedByTool;

        public float Pitch { get; private set; }
        public bool HasTarget { get; private set; }
        public Block TargetBlock { get; private set; }
        public Vector3Int TargetCell { get; private set; }

        public Block[] hotbar = (Block[])VoxelBlockCatalog.DefaultHotbar.Clone();
        public Block SelectedBlock => hotbar[selectedSlot];
        public bool Sneaking => Input.GetKey(KeyCode.LeftShift) && !flying;

        public bool Swimming
        {
            get
            {
                if (world == null) return false;
                Block b = world.GetBlock(Vector3Int.FloorToInt(transform.position + Vector3.up));
                return b == Block.Water || (VoxelBlockCatalog.Aquatic(b) && !VoxelBlockCatalog.Solid(b));
            }
        }

        private CharacterController controller;
        private Vector3 velocity;
        private float nextActionTime;
        private float lastJumpTap = -10f;
        private float lastForwardTap = -10f;
        private bool sprinting;
        private int perspective; // 0 = 1st person, 1 = 3rd back, 2 = 3rd front
        private Vector3 spawnPosition;

        public void Initialize(VoxelWorld owner, Camera cam, Vector3 initialPosition, float initialYaw, float initialPitch)
        {
            world = owner;
            eyes = cam;
            spawnPosition = initialPosition;
            controller = GetComponent<CharacterController>();
            controller.height = 1.8f;
            controller.radius = 0.3f;
            controller.center = new Vector3(0f, 0.9f, 0f);
            controller.stepOffset = 0.5f;
            controller.skinWidth = 0.03f;

            controller.enabled = false;
            transform.position = initialPosition;
            transform.rotation = Quaternion.Euler(0f, initialYaw, 0f);
            controller.enabled = true;

            Pitch = Mathf.Clamp(initialPitch, -89f, 89f);
            eyes.transform.SetParent(transform, false);
            eyes.transform.localPosition = new Vector3(0f, 1.62f, 0f);
            eyes.transform.localRotation = Quaternion.Euler(Pitch, 0f, 0f);

            if (Application.isPlaying)
                LockCursor(true);
        }

        public void ChooseBlock(Block b)
        {
            hotbar[selectedSlot] = b;
        }

        public void LockCursor(bool locked)
        {
            Cursor.lockState = locked ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !locked;
        }

        public void Resume()
        {
            paused = false;
            inventoryOpen = false;
            cursorUnlockedByTool = false;
            LockCursor(true);
        }

        public void Respawn()
        {
            if (controller == null) return;
            controller.enabled = false;
            transform.position = spawnPosition;
            controller.enabled = true;
            velocity = Vector3.zero;
            flying = false;
        }

        public bool VisitBiome(Biome biome)
        {
            if (world == null) return false;
            for (int r = 0; r <= 480; r += 16)
            {
                for (int x = -r; x <= r; x += 16)
                {
                    for (int z = -r; z <= r; z += 16)
                    {
                        if (Mathf.Max(Mathf.Abs(x), Mathf.Abs(z)) != r) continue;
                        if (world.BiomeAt(x, z) != biome) continue;
                        int h = Mathf.Max(world.SurfaceHeight(x, z), VoxelChunkData.SeaLevel);
                        controller.enabled = false;
                        transform.position = new Vector3(x + 0.5f, h + 6f, z + 0.5f);
                        controller.enabled = true;
                        velocity = Vector3.zero;
                        flying = true;
                        return true;
                    }
                }
            }
            return false;
        }

        private void Update()
        {
            if (world == null || eyes == null || controller == null)
                return;

            // Coordinate cleanly with F2 WorldGiDebugPanel: pressing F2 toggles cursor freedom for sliders.
            if (Input.GetKeyDown(KeyCode.F2))
            {
                cursorUnlockedByTool = !cursorUnlockedByTool;
                if (!paused && !inventoryOpen)
                    LockCursor(!cursorUnlockedByTool);
            }

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (inventoryOpen) Resume();
                else
                {
                    paused = !paused;
                    LockCursor(!paused && !cursorUnlockedByTool);
                }
            }

            if (Input.GetKeyDown(KeyCode.E) && !paused)
            {
                inventoryOpen = !inventoryOpen;
                LockCursor(!inventoryOpen && !cursorUnlockedByTool);
            }

            if (Input.GetKeyDown(KeyCode.F1)) hideHud = !hideHud;
            if (Input.GetKeyDown(KeyCode.F3)) debugHud = !debugHud;
            if (Input.GetKeyDown(KeyCode.F5)) perspective = (perspective + 1) % 3;

            if (paused || inventoryOpen)
            {
                Shader.SetGlobalVector("_VoxelSelectedBlock", Vector4.zero);
                return;
            }

            if (Cursor.lockState != CursorLockMode.Locked)
            {
                if (!cursorUnlockedByTool && Input.GetMouseButtonDown(0) && GUIUtility.hotControl == 0)
                    LockCursor(true);
                return;
            }

            // Mouse look
            transform.Rotate(0f, Input.GetAxisRaw("Mouse X") * 2.2f, 0f);
            Pitch = Mathf.Clamp(Pitch - Input.GetAxisRaw("Mouse Y") * 2.2f, -89f, 89f);
            eyes.transform.localRotation = Quaternion.Euler(Pitch, 0f, 0f);

            // Double-Space flight toggle
            if (Input.GetKeyDown(KeyCode.Space))
            {
                if (Time.unscaledTime - lastJumpTap < 0.3f)
                {
                    flying = !flying;
                    velocity = Vector3.zero;
                    lastJumpTap = -10f;
                }
                else
                {
                    lastJumpTap = Time.unscaledTime;
                }
            }

            // Sprint
            if (Input.GetKeyDown(KeyCode.W))
            {
                if (Time.unscaledTime - lastForwardTap < 0.3f) sprinting = true;
                lastForwardTap = Time.unscaledTime;
            }
            if (!Input.GetKey(KeyCode.W) || Sneaking) sprinting = false;
            if (Input.GetKey(KeyCode.LeftControl) && Input.GetKey(KeyCode.W)) sprinting = true;

            // Hotbar selection (1-9 & mouse wheel)
            for (int i = 0; i < 9; i++)
            {
                if (Input.GetKeyDown((KeyCode)((int)KeyCode.Alpha1 + i)))
                    selectedSlot = i;
            }
            float scroll = Input.mouseScrollDelta.y;
            if (Mathf.Abs(scroll) > 0.01f)
                selectedSlot = (selectedSlot + (scroll > 0f ? 8 : 1)) % 9;

            HandleMovement();
            HandleInteraction();
        }

        private void HandleMovement()
        {
            if (!flying && !world.IsLoadedWithCollider(transform.position))
                return;

            float bodyHeight = Sneaking ? 1.5f : 1.8f;
            if (!Mathf.Approximately(controller.height, bodyHeight))
            {
                controller.height = bodyHeight;
                controller.center = Vector3.up * (bodyHeight * 0.5f);
            }

            float speed = flying
                ? (sprinting ? 22f : 11f)
                : (Sneaking ? 1.5f : (sprinting ? 6.0f : 4.5f));

            Vector3 move = Vector3.ClampMagnitude(
                transform.right * Input.GetAxisRaw("Horizontal") +
                transform.forward * Input.GetAxisRaw("Vertical"), 1f) * speed;

            if (flying)
            {
                float up = (Input.GetKey(KeyCode.Space) ? 1f : 0f) - (Input.GetKey(KeyCode.LeftShift) ? 1f : 0f);
                move.y = up * speed * 0.65f;
                velocity = Vector3.zero;
            }
            else if (Swimming)
            {
                move *= 0.65f;
                velocity.y = Mathf.MoveTowards(velocity.y, Input.GetKey(KeyCode.Space) ? 3.5f : -0.9f, 12f * Time.deltaTime);
            }
            else
            {
                if (controller.isGrounded && velocity.y < 0f)
                    velocity.y = -2f;
                if (controller.isGrounded && Input.GetKeyDown(KeyCode.Space))
                    velocity.y = 8.4f;
                velocity.y -= 30f * Time.deltaTime;
            }

            // Sneaking edge-guard (works on any solid block without hardcoded layer 8).
            if (Sneaking && controller.isGrounded)
            {
                Vector3 nextPos = transform.position + move * Time.deltaTime;
                Vector3Int below = Vector3Int.FloorToInt(nextPos + Vector3.down * 0.25f);
                if (!VoxelBlockCatalog.Solid(world.GetBlock(below)))
                    move = Vector3.zero;
            }

            float dt = Mathf.Min(Time.deltaTime, 0.08f);
            CollisionFlags flags = controller.Move((move + velocity) * dt);
            if ((flags & CollisionFlags.Above) != 0 && velocity.y > 0f)
                velocity.y = 0f;
            if (flying && (flags & CollisionFlags.Below) != 0)
                flying = false;
            if (transform.position.y < -12f)
                Respawn();
        }

        private void HandleInteraction()
        {
            Vector3 eyePos = transform.position + Vector3.up * (Sneaking ? 1.27f : 1.62f);
            Vector3 eyeDir = transform.rotation * Quaternion.Euler(Pitch, 0f, 0f) * Vector3.forward;

            HasTarget = world.Raycast(new Ray(eyePos, eyeDir), 6.5f, out Vector3Int hit, out Vector3Int adjacent);
            TargetCell = hit;
            TargetBlock = HasTarget ? world.GetBlock(hit) : Block.Air;
            Shader.SetGlobalVector("_VoxelSelectedBlock", new Vector4(hit.x, hit.y, hit.z, HasTarget ? 1f : 0f));

            if (!HasTarget)
                return;

            // Middle-click pick block
            if (Input.GetMouseButtonDown(2))
            {
                int idx = System.Array.IndexOf(hotbar, TargetBlock);
                if (idx >= 0) selectedSlot = idx;
                else ChooseBlock(TargetBlock);
            }

            if (Time.time < nextActionTime)
                return;

            if (Input.GetMouseButton(0))
            {
                Block replacement = VoxelBlockCatalog.Aquatic(TargetBlock) && hit.y <= VoxelChunkData.SeaLevel
                    ? Block.Water
                    : Block.Air;
                world.SetBlock(hit, replacement);
                nextActionTime = Time.time + 0.18f;
            }
            else if (Input.GetMouseButton(1))
            {
                Block placeBlock = SelectedBlock;
                Vector3Int dst = VoxelBlockCatalog.Plant(TargetBlock) ? hit : adjacent;
                var blockBounds = new Bounds((Vector3)dst + Vector3.one * 0.5f, Vector3.one * 0.96f);
                if (placeBlock != Block.Air && (!VoxelBlockCatalog.Solid(placeBlock) || !blockBounds.Intersects(controller.bounds)))
                {
                    world.SetBlock(dst, placeBlock);
                    nextActionTime = Time.time + 0.18f;
                }
            }
        }

        private void LateUpdate()
        {
            if (eyes == null) return;
            Vector3 head = transform.position + Vector3.up * (Sneaking ? 1.27f : 1.62f);
            Quaternion rot = transform.rotation * Quaternion.Euler(Pitch, 0f, 0f);

            if (perspective == 0)
            {
                eyes.transform.position = head;
                eyes.transform.rotation = rot;
            }
            else
            {
                Vector3 dir = rot * Vector3.forward * (perspective == 1 ? -1f : 1f);
                float dist = 4.0f;
                if (Physics.SphereCast(head, 0.18f, dir, out RaycastHit hit, 4.0f))
                    dist = Mathf.Max(0.2f, hit.distance - 0.12f);
                eyes.transform.position = head + dir * dist;
                eyes.transform.rotation = perspective == 1 ? rot : rot * Quaternion.Euler(0f, 180f, 0f);
            }

            float targetFov = (!paused && !inventoryOpen && Input.GetKey(KeyCode.C))
                ? 16f
                : (sprinting ? 80f : 68f);
            eyes.fieldOfView = Mathf.Lerp(eyes.fieldOfView, targetFov, Time.deltaTime * 8f);
        }

        private void OnDisable() => Shader.SetGlobalVector("_VoxelSelectedBlock", Vector4.zero);
        private void OnDestroy()
        {
            LockCursor(false);
            Shader.SetGlobalVector("_VoxelSelectedBlock", Vector4.zero);
        }
    }
}
