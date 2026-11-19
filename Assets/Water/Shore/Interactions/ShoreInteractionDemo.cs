using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using UnityEngine.SceneManagement;

namespace Water
{
    [DefaultExecutionOrder(120)]
    public sealed class ShoreInteractionDemo : MonoBehaviour
    {
        private const float WalkSpeed = 2.65f;
        private const float RunSpeed = 6.25f;
        private const float BallSpeed = 7.5f;
        private const float JumpBuffer = .14f;
        private const float LegTravel = 4.25f;
        private const float BallRadius = .43f;
        private Camera view;
        private OceanFlyCamera flyCamera;
        private Terrain terrain;
        private IslandShore islandShore;
        private Water ocean;
        private Material originalTerrainMaterial;
        private Material beachMaterial;
        private Material mannequinMaterial;
        private GameObject actor;
        private CharacterController character;
        private ShoreCollision collision;
        private TerrainCollider groundCollider;
        private Rigidbody ball;
        private Material ballMaterial;
        private Texture2D ballTexture;
        private PhysicMaterial ballTraction;
        private bool controlsBall;
        private Vector3 ballTravelStart;
        private float ballTravel;
        private float ballJumpUntil = -1f;
        private float ballNextJump;
        private float verticalSpeed;
        private Vector3 characterVelocity;
        private float characterTravelSpeed;
        private float characterJumpUntil = -1f;
        private Transform detailFocus;
        private Bounds[] reefs;
        private Matrix4x4 reefTransform;
        private float reefSeaLevel;
        private Transform[] feet;
        private readonly float[] walkContacts = new float[2];
        private readonly float[] runContacts = new float[2];
        private PlayableGraph animationGraph;
        private AnimationClipPlayable walk;
        private AnimationClipPlayable idle;
        private AnimationClipPlayable run;
        private AnimationMixerPlayable mixer;
        private float walkLength;
        private float runLength;
        private float runWeight;
        private float cycle;
        private float movingWeight;
        private Vector2 routeCenter;
        private Vector2 offshore;
        private float destination;
        private ShoreInteractionField field;
        private ShoreInteractionField reefPreview;
        private Transform previewFocus;
        private bool autoWalk;
        private bool hasRoute;
        private float cameraOrbit;
        private float targetCameraOrbit;
        private Vector3 cameraFocus;
        private float cameraDistance;
        private bool flyWasEnabled;
        private Vector3 savedCameraPosition;
        private Quaternion savedCameraRotation;

        internal bool IsFollowingCharacter => field != null;
        internal bool HasAutomaticRoute => hasRoute && !controlsBall;
        internal bool IsControllingBall => controlsBall;
        private Transform ControlledBody => controlsBall ? ball.transform : actor.transform;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Install()
        {
            if (SceneManager.GetActiveScene().name == "SampleScene" && FindFirstObjectByType<IslandShore>() != null)
                new GameObject("Shore Interaction Demo").AddComponent<ShoreInteractionDemo>();
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.F2)) ToggleCameraMode();
            if (field == null)
            {
                UpdateReefPreview();
                return;
            }
            if (Input.GetKeyDown(KeyCode.F4)) ToggleBody();
            if (HasAutomaticRoute && Input.GetKeyDown(KeyCode.F3)) autoWalk = !autoWalk;
            if (Input.GetMouseButton(1) && !EnvironmentDebugPanel.CapturesPointer)
                targetCameraOrbit += Input.GetAxisRaw("Mouse X") * 3f;
            bool wantsJump = Input.GetKeyDown(KeyCode.Space);
            if (controlsBall)
            {
                if (wantsJump) ballJumpUntil = Time.time + JumpBuffer;
                return;
            }

            Vector2 position = new Vector2(actor.transform.position.x, actor.transform.position.z);
            Vector2 desired = autoWalk ? AutomaticMotion(position) : ManualMotion();
            bool wantsRun = !autoWalk && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
            bool wasRunning = runWeight >= .5f;
            runWeight = Mathf.MoveTowards(runWeight, wantsRun ? 1f : 0f, Time.deltaTime * 8f);
            bool moving = MoveCharacter(desired, Time.deltaTime, wantsJump);
            if (character.isGrounded && autoWalk && characterVelocity.sqrMagnitude > .8f && characterTravelSpeed < .09f)
                autoWalk = false;

            movingWeight = Mathf.MoveTowards(movingWeight, moving ? 1f : 0f, Time.deltaTime * 10f);
            float previousCycle = cycle;
            float cadence = Mathf.Clamp(characterTravelSpeed / Mathf.Lerp(1.85f, 4.5f, runWeight), .25f, 1.5f);
            cycle += Time.deltaTime * movingWeight * cadence * Mathf.Lerp(1f / walkLength, 1f / runLength, runWeight);
            walk.SetTime(Mathf.Repeat(cycle, 1f) * walkLength);
            run.SetTime(Mathf.Repeat(cycle, 1f) * runLength);
            idle.SetTime(Time.timeSinceLevelLoad % idle.GetAnimationClip().length);
            mixer.SetInputWeight(0, 1f - movingWeight);
            mixer.SetInputWeight(1, movingWeight * (1f - runWeight));
            mixer.SetInputWeight(2, movingWeight * runWeight);
            animationGraph.Evaluate();
            bool isRunning = runWeight >= .5f;
            float[] contactPhase = isRunning ? runContacts : walkContacts;
            if (moving && character.isGrounded && movingWeight > .45f && isRunning == wasRunning)
            {
                for (int i = 0; i < feet.Length; i++)
                {
                    if (Mathf.FloorToInt(cycle - contactPhase[i]) == Mathf.FloorToInt(previousCycle - contactPhase[i]))
                        continue;
                    Vector3 sole = feet[i].position + actor.transform.forward * .055f;
                    sole.y = actor.transform.position.y;
                    StampGroundContact(sole, actor.transform.forward, 1f, isRunning ? .13f : .092f);
                }
            }
        }

        private bool MoveCharacter(Vector2 desired, float delta, bool wantsJump)
        {
            Vector3 position = actor.transform.position;
            Vector3 direction = new Vector3(desired.x, 0f, desired.y);
            bool grounded = character.isGrounded;
            if (wantsJump) characterJumpUntil = Time.time + JumpBuffer;
            bool jumping = grounded && Time.time <= characterJumpUntil;
            if (jumping) characterJumpUntil = -1f;
            if (grounded) verticalSpeed = jumping ? 5.4f : -1.6f;
            verticalSpeed += Physics.gravity.y * 1.65f * delta;
            character.stepOffset = grounded && !jumping ? .30f : 0f;
            float sea = ocean.transform.position.y;
            float wading = Mathf.InverseLerp(.10f, 1.15f, sea - position.y);
            float speed = (autoWalk ? 1.85f : Mathf.Lerp(WalkSpeed, RunSpeed, runWeight)) *
                Mathf.Lerp(1f, .78f, wading);
            float acceleration = grounded ? (direction.sqrMagnitude > .001f ? 27f : 36f) : 13f;
            characterVelocity = Vector3.MoveTowards(characterVelocity, direction * speed, acceleration * delta);
            CollisionFlags hit = character.Move((characterVelocity + Vector3.up * verticalSpeed) * delta);
            if ((hit & CollisionFlags.Above) != 0) verticalSpeed = Mathf.Min(0f, verticalSpeed);
            if ((hit & CollisionFlags.Below) != 0)
            {
                if (!grounded && verticalSpeed < -2f)
                    StampGroundContact(actor.transform.position, actor.transform.forward, .9f, .17f);
                verticalSpeed = -1.6f;
            }
            if (direction.sqrMagnitude > .001f)
                actor.transform.rotation = Quaternion.RotateTowards(actor.transform.rotation,
                    Quaternion.LookRotation(direction), delta * 840f);

            Vector3 current = actor.transform.position;
            if (position.y > sea && current.y <= sea && !grounded && verticalSpeed < -2f)
                field.Stamp(current, actor.transform.forward, 0f, .17f);
            Vector3 displacement = current - position;
            displacement.y = 0f;
            characterTravelSpeed = displacement.magnitude / Mathf.Max(.0001f, delta);
            return characterTravelSpeed > .17f;
        }

        private void StampGroundContact(Vector3 contact, Vector3 forward, float sand, float water, float radius = 0f)
        {
            var ray = new Ray(contact + Vector3.up * .18f, Vector3.down);
            if (groundCollider.Raycast(ray, out RaycastHit hit, .34f)) contact.y = hit.point.y;
            else sand = 0f;
            field.Stamp(contact, forward, sand, water, radius);
        }

        internal void ToggleBody()
        {
            if (field == null) return;
            autoWalk = false;
            controlsBall = !controlsBall;
            if (controlsBall && ball == null) CreateBall();
            actor.SetActive(!controlsBall);
            ball.gameObject.SetActive(controlsBall);
            characterVelocity = Vector3.zero;
            characterTravelSpeed = 0f;
            characterJumpUntil = ballJumpUntil = -1f;
            ballTravelStart = ball.position;
            ballTravel = 0f;
            detailFocus.position = ControlledBody.position;
            ResetCameraFollow();
        }

        private void CreateBall()
        {
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "Shore rolling ball";
            sphere.transform.SetPositionAndRotation(actor.transform.position + Vector3.up * (BallRadius + .04f),
                actor.transform.rotation);
            sphere.transform.localScale = Vector3.one * (BallRadius * 2f);
            ballMaterial = new Material(mannequinMaterial);
            ballMaterial.DisableKeyword("_EMISSION");
            ballTexture = new Texture2D(32, 16, TextureFormat.RGBA32, false);
            var colors = new Color32[32 * 16];
            for (int y = 0; y < 16; y++)
            for (int x = 0; x < 32; x++)
                colors[y * 32 + x] = y >= 6 && y <= 9 || x % 16 < 3
                    ? new Color32(236, 184, 74, 255) : new Color32(41, 91, 121, 255);
            ballTexture.SetPixels32(colors);
            ballTexture.Apply(false, true);
            ballMaterial.SetColor("_BaseColor", Color.white);
            ballMaterial.SetTexture("_BaseMap", ballTexture);
            sphere.GetComponent<Renderer>().sharedMaterial = ballMaterial;
            ballTraction = new PhysicMaterial("Rolling ball traction")
            {
                staticFriction = .9f, dynamicFriction = .8f, frictionCombine = PhysicMaterialCombine.Maximum
            };
            sphere.GetComponent<SphereCollider>().sharedMaterial = ballTraction;
            ball = sphere.AddComponent<Rigidbody>();
            ball.interpolation = RigidbodyInterpolation.Interpolate;
            ball.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            ball.maxAngularVelocity = 24f;
        }

        private void FixedUpdate()
        {
            if (field == null || !controlsBall) return;
            RollBall(ManualMotion());
        }

        private void RollBall(Vector2 desired)
        {
            Vector3 direction = new Vector3(desired.x, 0f, desired.y);
            Vector3 position = ball.position;
            Vector3 bottom = position - Vector3.up * BallRadius;
            float sea = ocean.transform.position.y;
            float submerged = Mathf.InverseLerp(0f, BallRadius * 2f, sea - bottom.y);
            bool grounded = Physics.SphereCast(position, BallRadius - .07f, Vector3.down, out RaycastHit support,
                .15f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) &&
                support.rigidbody != ball && support.normal.y > .48f;
            if (grounded && Time.time <= ballJumpUntil && Time.time >= ballNextJump)
            {
                ballJumpUntil = -1f;
                ballNextJump = Time.time + .15f;
                ball.AddForce(Vector3.up * Mathf.Max(1f, Mathf.Lerp(6.7f, 5.6f, submerged) - ball.velocity.y),
                    ForceMode.VelocityChange);
                grounded = false;
            }
            Vector3 planarVelocity = Vector3.ProjectOnPlane(ball.velocity, Vector3.up);
            Vector3 targetVelocity = direction * Mathf.Lerp(BallSpeed, 4.6f, submerged);
            float traction = grounded ? 1f : .2f;
            if (grounded || direction.sqrMagnitude > .001f)
            {
                Vector3 drive = Vector3.ClampMagnitude((targetVelocity - planarVelocity) * 10f, 31f) * traction;
                ball.AddForce(grounded ? Vector3.ProjectOnPlane(drive, support.normal) : drive, ForceMode.Acceleration);
            }
            ball.drag = Mathf.Lerp(.12f, 1.1f, submerged);
            ball.angularDrag = Mathf.Lerp(.18f, .8f, submerged);
            if (submerged > 0f)
                ball.AddForce(-Physics.gravity * (.75f * submerged), ForceMode.Acceleration);

            Vector3 travel = position - ballTravelStart;
            bool entersWater = ballTravelStart.y - BallRadius > sea && bottom.y <= sea;
            ballTravelStart = position;
            travel.y = 0f;
            ballTravel += travel.magnitude;
            if (entersWater || ballTravel >= .13f)
            {
                ballTravel = 0f;
                Vector3 forward = travel.sqrMagnitude > .00001f ? travel.normalized : Vector3.forward;
                float wake = Mathf.Lerp(.04f, .095f, Mathf.InverseLerp(.2f, BallSpeed, ball.velocity.magnitude));
                StampGroundContact(bottom, forward, .56f, entersWater ? .15f : wake, BallRadius);
            }
        }

        internal void ToggleCameraMode()
        {
            if (IsFollowingCharacter) EndDemo();
            else BeginDemo();
        }

        private void LateUpdate()
        {
            if (field == null)
            {
                if (reefPreview != null)
                {
                    reefPreview.Follow(new Vector2(previewFocus.position.x, previewFocus.position.z));
                    reefPreview.Advance(Time.timeSinceLevelLoad, Time.deltaTime);
                }
                return;
            }
            UpdateDetailFocus();
            field.Follow(new Vector2(detailFocus.position.x, detailFocus.position.z));
            Vector3 body = ControlledBody.position;
            field.SetBody(controlsBall ? body - Vector3.up * BallRadius : body, controlsBall ? BallRadius : .32f);
            field.Advance(Time.timeSinceLevelLoad, Time.deltaTime);
            Vector3 side = new Vector3(-offshore.y, 0f, offshore.x);
            Vector3 seaward = new Vector3(offshore.x, 0f, offshore.y);
            Vector3 targetFocus = body + Vector3.up * (controlsBall ? .25f : .88f);
            cameraFocus = Vector3.Lerp(cameraFocus, targetFocus, 1f - Mathf.Exp(-22f * Time.deltaTime));
            cameraOrbit = Mathf.LerpAngle(cameraOrbit, targetCameraOrbit, 1f - Mathf.Exp(-28f * Time.deltaTime));
            Vector3 focus = cameraFocus;
            Vector3 offset = Quaternion.Euler(0f, cameraOrbit, 0f) * (side * 4.15f + seaward * 1.55f);
            Vector3 eye = focus + offset + Vector3.up * 2.45f;
            eye.y = Mathf.Max(eye.y, GroundHeight(new Vector2(eye.x, eye.z)) + .45f);
            Vector3 cameraRay = eye - focus;
            float targetDistance = cameraRay.magnitude;
            Vector3 cameraDirection = cameraRay / targetDistance;
            if (Physics.SphereCast(focus, .15f, cameraDirection, out RaycastHit obstruction,
                targetDistance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) &&
                !obstruction.collider.transform.IsChildOf(ControlledBody))
                targetDistance = Mathf.Max(.20f, obstruction.distance - .15f);
            cameraDistance = targetDistance < cameraDistance ? targetDistance :
                Mathf.Lerp(cameraDistance, targetDistance, 1f - Mathf.Exp(-12f * Time.deltaTime));
            eye = focus + cameraDirection * cameraDistance;
            view.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(focus - eye));
        }

        private void ResetCameraFollow()
        {
            cameraFocus = ControlledBody.position + Vector3.up * (controlsBall ? .25f : .88f);
            cameraDistance = float.PositiveInfinity;
        }

        public bool BeginDemo()
        {
            if (field != null) return true;
            var island = FindFirstObjectByType<IslandShore>();
            islandShore = island;
            terrain = island != null ? island.GetComponentInChildren<Terrain>() : null;
            ocean = FindFirstObjectByType<Water>();
            view = Camera.main;
            var simulation = Resources.Load<ComputeShader>("ShoreInteraction");
            var beach = Resources.Load<Shader>("InteractiveBeach");
            var model = Resources.Load<GameObject>("ShoreMannequin");
            if (terrain == null || ocean == null || view == null || simulation == null || beach == null || model == null ||
                !SystemInfo.supportsComputeShaders || !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBHalf))
            {
                Debug.LogWarning("Shore demo requires the island, imported mannequin, and ARGBHalf compute support.", this);
                return false;
            }
            hasRoute = FindRoute();
            Vector2 start = hasRoute ? routeCenter - offshore * LegTravel : FindWalkableSpawn();
            RefreshReefs();

            actor = new GameObject("Shore test mannequin");
            var visual = Instantiate(model, actor.transform);
            var clips = Resources.LoadAll<AnimationClip>("ShoreMannequin");
            var walkClip = Array.Find(clips, clip => ClipMatches(clip, "walk"));
            var idleClip = Array.Find(clips, clip => ClipMatches(clip, "idle"));
            var runClip = Array.Find(clips, clip => ClipMatches(clip, "run"));
            var bones = visual.GetComponentsInChildren<Transform>(true);
            feet = new[] { FindFoot(bones, "foot.l"), FindFoot(bones, "foot.r") };
            if (walkClip == null || idleClip == null || runClip == null || feet[0] == null || feet[1] == null)
            {
                Debug.LogWarning("The mannequin's idle, walk, run or foot bones are missing.", this);
                EndDemo();
                return false;
            }

            SetupModel(visual, walkClip, idleClip, runClip);
            EndReefPreview();
            originalTerrainMaterial = terrain.materialTemplate;
            beachMaterial = originalTerrainMaterial != null ? new Material(originalTerrainMaterial) : new Material(beach);
            beachMaterial.shader = beach;
            int layer = Array.FindIndex(terrain.terrainData.terrainLayers,
                item => item != null && item.name.IndexOf("sand", StringComparison.OrdinalIgnoreCase) >= 0);
            var sandLayer = Vector4.zero;
            sandLayer[layer >= 0 && layer < 4 ? layer : 0] = 1f;
            beachMaterial.SetVector("_BeachSandLayer", sandLayer);
            terrain.materialTemplate = beachMaterial;
            field = new ShoreInteractionField(simulation, hasRoute ? routeCenter : start);
            actor.transform.SetPositionAndRotation(new Vector3(start.x, GroundHeight(start) + .015f, start.y),
                Quaternion.LookRotation(new Vector3(offshore.x, 0f, offshore.y)));
            collision = new ShoreCollision(island, terrain, ocean.transform.position.y);
            groundCollider = terrain.GetComponent<TerrainCollider>();
            character = actor.AddComponent<CharacterController>();
            character.height = 1.78f;
            character.center = Vector3.up * .89f;
            character.radius = .29f;
            character.skinWidth = .035f;
            character.stepOffset = .30f;
            character.slopeLimit = 53f;
            character.minMoveDistance = 0f;
            verticalSpeed = 0f;
            characterVelocity = Vector3.zero;
            characterTravelSpeed = 0f;
            characterJumpUntil = ballJumpUntil = -1f;
            ballNextJump = 0f;
            detailFocus = new GameObject("Shore mesh detail focus").transform;
            detailFocus.SetParent(transform);
            detailFocus.position = actor.transform.position;
            UpdateDetailFocus();
            ocean.SetDetailTarget(detailFocus);
            savedCameraPosition = view.transform.position;
            savedCameraRotation = view.transform.rotation;
            flyCamera = view.GetComponent<OceanFlyCamera>();
            flyWasEnabled = flyCamera != null && flyCamera.enabled;
            if (flyWasEnabled) flyCamera.enabled = false;
            autoWalk = false;
            cameraOrbit = targetCameraOrbit = 0f;
            ResetCameraFollow();
            destination = LegTravel;
            cycle = 0f;
            movingWeight = 0f;
            runWeight = 0f;
            return true;
        }

        private static bool ClipMatches(AnimationClip clip, string name)
        {
            string[] parts = clip.name.Split('|');
            string last = parts[parts.Length - 1].Trim();
            return string.Equals(last, name, StringComparison.OrdinalIgnoreCase) ||
                last.EndsWith(" " + name, StringComparison.OrdinalIgnoreCase);
        }

        private static Transform FindFoot(Transform[] bones, string name) =>
            Array.Find(bones, bone => bone.name.EndsWith(name, StringComparison.OrdinalIgnoreCase));

        private void SetupModel(GameObject visual, AnimationClip walkClip, AnimationClip idleClip, AnimationClip runClip)
        {
            var renderers = visual.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            mannequinMaterial = new Material(Shader.Find("Universal Render Pipeline/Lit"));
            mannequinMaterial.SetColor("_BaseColor", new Color(.82f, .81f, .77f));
            mannequinMaterial.SetFloat("_Smoothness", .36f);
            mannequinMaterial.EnableKeyword("_EMISSION");
            mannequinMaterial.SetColor("_EmissionColor", new Color(.20f, .20f, .20f));
            var bounds = renderers[0].bounds;
            foreach (var renderer in renderers)
            {
                bounds.Encapsulate(renderer.bounds);
                var materials = renderer.sharedMaterials;
                for (int i = 0; i < materials.Length; i++) materials[i] = mannequinMaterial;
                renderer.sharedMaterials = materials;
            }
            float scale = 1.78f / bounds.size.y;
            visual.transform.localScale *= scale;
            visual.transform.localPosition -= Vector3.up * (bounds.min.y * scale);

            FindContacts(visual, walkClip, walkContacts);
            FindContacts(visual, runClip, runContacts);
            var animator = visual.GetComponent<Animator>();
            if (animator == null) animator = visual.AddComponent<Animator>();
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            walkLength = Mathf.Max(.2f, walkClip.length);
            runLength = Mathf.Max(.2f, runClip.length);
            animationGraph = PlayableGraph.Create("Shore mannequin locomotion");
            animationGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            mixer = AnimationMixerPlayable.Create(animationGraph, 3);
            idle = AnimationClipPlayable.Create(animationGraph, idleClip);
            walk = AnimationClipPlayable.Create(animationGraph, walkClip);
            run = AnimationClipPlayable.Create(animationGraph, runClip);
            idle.SetSpeed(0);
            walk.SetSpeed(0);
            run.SetSpeed(0);
            animationGraph.Connect(idle, 0, mixer, 0);
            animationGraph.Connect(walk, 0, mixer, 1);
            animationGraph.Connect(run, 0, mixer, 2);
            var output = AnimationPlayableOutput.Create(animationGraph, "Mannequin", animator);
            output.SetSourcePlayable(mixer);
            animationGraph.Play();
        }

        private void FindContacts(GameObject visual, AnimationClip clip, float[] contacts)
        {
            // Detect each heel strike from the supplied walk by finding the
            // foremost sample in the low, planted part of the foot arc.
            const int sampleCount = 48;
            var samples = new Vector3[sampleCount, 2];
            var minimum = new[] { float.MaxValue, float.MaxValue };
            for (int i = 0; i < sampleCount; i++)
            {
                clip.SampleAnimation(visual, clip.length * i / sampleCount);
                for (int foot = 0; foot < 2; foot++)
                {
                    samples[i, foot] = feet[foot].position;
                    minimum[foot] = Mathf.Min(minimum[foot], feet[foot].position.y);
                }
            }
            for (int foot = 0; foot < 2; foot++)
            {
                float foremost = float.MinValue;
                for (int i = 0; i < sampleCount; i++)
                {
                    Vector3 sample = samples[i, foot];
                    if (sample.y > minimum[foot] + .035f || sample.z <= foremost) continue;
                    foremost = sample.z;
                    contacts[foot] = i / (float)sampleCount;
                }
            }
        }

        private Vector2 AutomaticMotion(Vector2 position)
        {
            Vector2 target = routeCenter + offshore * destination;
            if ((target - position).sqrMagnitude < .05f)
            {
                destination = -destination;
                target = routeCenter + offshore * destination;
            }
            return (target - position).normalized;
        }

        private Vector2 ManualMotion()
        {
            var input = new Vector2((Input.GetKey(KeyCode.D) ? 1 : 0) - (Input.GetKey(KeyCode.A) ? 1 : 0),
                (Input.GetKey(KeyCode.W) ? 1 : 0) - (Input.GetKey(KeyCode.S) ? 1 : 0));
            Vector3 forward = view.transform.forward;
            Vector2 north = new Vector2(forward.x, forward.z).normalized;
            return Vector2.ClampMagnitude(north * input.y + new Vector2(north.y, -north.x) * input.x, 1f);
        }

        private float GroundHeight(Vector2 point) =>
            terrain.SampleHeight(new Vector3(point.x, 0f, point.y)) + terrain.transform.position.y;

        private bool CanWalk(Vector2 point, float height, float sea)
        {
            Vector3 origin = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;
            return point.x >= origin.x && point.x <= origin.x + size.x &&
                point.y >= origin.z && point.y <= origin.z + size.z && height > sea - 1.05f &&
                !islandShore.HasReefAt(point, height + .24f);
        }

        private Vector2 FindWalkableSpawn()
        {
            Vector3 origin = terrain.transform.position;
            Vector3 size = terrain.terrainData.size;
            var result = new Vector2(origin.x + size.x * .5f, origin.z + size.z * .5f);
            float sea = ocean.transform.position.y;
            float best = float.MaxValue;
            for (int z = 1; z < 64; z++)
            for (int x = 1; x < 64; x++)
            {
                var point = new Vector2(origin.x + x * size.x / 64f, origin.z + z * size.z / 64f);
                float height = GroundHeight(point);
                if (height < sea - .35f || !CanWalk(point, height, sea)) continue;
                var gradient = new Vector2(GroundHeight(point + Vector2.right) - GroundHeight(point - Vector2.right),
                    GroundHeight(point + Vector2.up) - GroundHeight(point - Vector2.up));
                float score = Mathf.Abs(height - sea - .35f) + gradient.magnitude * 2.5f;
                if (score >= best) continue;
                best = score;
                result = point;
                offshore = gradient.sqrMagnitude > .01f ? -gradient.normalized : Vector2.up;
            }
            if (offshore.sqrMagnitude < .1f) offshore = Vector2.up;
            return result;
        }

        private static Bounds[] FindReefs(Transform island, float sea)
        {
            var result = new System.Collections.Generic.List<Bounds>();
            foreach (var filter in island.GetComponentsInChildren<MeshFilter>())
            {
                var mesh = filter.sharedMesh;
                if (mesh == null || !(mesh.name.StartsWith("SM_Rock", StringComparison.Ordinal) ||
                    mesh.name.StartsWith("SM_Boulder", StringComparison.Ordinal))) continue;
                var renderer = filter.GetComponent<MeshRenderer>();
                if (renderer == null) continue;
                Bounds bounds = renderer.bounds;
                if (bounds.min.y < sea + .3f && bounds.max.y > sea - 1.4f) result.Add(bounds);
            }
            return result.ToArray();
        }

        private void RefreshReefs()
        {
            Matrix4x4 matrix = islandShore.transform.localToWorldMatrix;
            float sea = ocean.transform.position.y;
            if (reefs != null && matrix == reefTransform && Mathf.Approximately(sea, reefSeaLevel)) return;
            reefs = FindReefs(islandShore.transform, sea);
            reefTransform = matrix;
            reefSeaLevel = sea;
        }

        private void UpdateDetailFocus()
        {
            Vector3 position = ControlledBody.position;
            Vector3 reef = ClosestReef(position, out float nearest);
            float weight = .54f * (1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(5f, 7f, nearest)));
            Vector3 target = Vector3.Lerp(position, reef, weight);
            detailFocus.position = Vector3.Lerp(detailFocus.position, target, 1f - Mathf.Exp(-Time.deltaTime * 10f));
        }

        private Vector3 ClosestReef(Vector3 position, out float distance)
        {
            Vector3 reef = position;
            float nearest = float.PositiveInfinity;
            foreach (Bounds bounds in reefs)
            {
                Vector3 center = bounds.center;
                center.y = position.y;
                float candidate = (center - position).sqrMagnitude;
                if (candidate >= nearest) continue;
                nearest = candidate;
                reef = center;
            }
            distance = Mathf.Sqrt(nearest);
            return reef;
        }

        private void UpdateReefPreview()
        {
            if (islandShore == null || ocean == null || view == null)
            {
                islandShore = FindFirstObjectByType<IslandShore>();
                ocean = FindFirstObjectByType<Water>();
                view = Camera.main;
                if (islandShore == null || ocean == null || view == null) return;
            }
            RefreshReefs();
            Vector3 eye = view.transform.position;
            bool active = reefPreview != null;
            Vector3 target = ClosestReef(eye, out float distance);
            if (distance > (active ? 15f : 11f) || Mathf.Abs(eye.y - ocean.transform.position.y) > 14f)
            {
                EndReefPreview();
                return;
            }
            if (!active)
            {
                var simulation = Resources.Load<ComputeShader>("ShoreInteraction");
                if (simulation == null || !SystemInfo.supportsComputeShaders ||
                    !SystemInfo.SupportsRandomWriteOnRenderTextureFormat(RenderTextureFormat.ARGBHalf))
                {
                    reefs = Array.Empty<Bounds>();
                    return;
                }
                previewFocus = new GameObject("Reef mesh detail focus").transform;
                previewFocus.SetParent(transform);
                previewFocus.position = target;
                reefPreview = new ShoreInteractionField(simulation, new Vector2(target.x, target.z));
                ocean.SetDetailTarget(previewFocus);
            }
            previewFocus.position = Vector3.Lerp(previewFocus.position, target, 1f - Mathf.Exp(-Time.deltaTime * 7f));
        }

        private void EndReefPreview()
        {
            if (reefPreview == null) return;
            reefPreview.Dispose();
            reefPreview = null;
            if (ocean != null) ocean.SetDetailTarget(null);
            if (previewFocus != null) Destroy(previewFocus.gameObject);
        }

        private bool FindRoute()
        {
            Vector2 site = new Vector2(219f, -174f);
            float sea = Shader.GetGlobalVector("_IslandShoreLevels").z;
            float bestScore = float.MinValue;
            for (int z = -11; z <= 11; z++)
            for (int x = -11; x <= 11; x++)
            {
                Vector2 center = site + new Vector2(x, z);
                float middle = GroundHeight(center) - sea;
                if (Mathf.Abs(middle) > .35f) continue;
                var gradient = new Vector2(GroundHeight(center + Vector2.right) - GroundHeight(center - Vector2.right),
                    GroundHeight(center + Vector2.up) - GroundHeight(center - Vector2.up));
                if (gradient.sqrMagnitude < .001f) continue;
                Vector2 direction = -gradient.normalized;
                float land = GroundHeight(center - direction * LegTravel) - sea;
                float water = GroundHeight(center + direction * LegTravel) - sea;
                if (land < .35f || land > 1.8f || water > -.22f || water < -.85f) continue;
                float maxStep = 0f;
                float height = land;
                for (int i = 1; i <= 12; i++)
                {
                    Vector2 point = center + direction * Mathf.Lerp(-LegTravel, LegTravel, i / 12f);
                    float next = GroundHeight(point) - sea;
                    if (!CanWalk(point, next + sea, sea))
                    {
                        maxStep = float.PositiveInfinity;
                        break;
                    }
                    maxStep = Mathf.Max(maxStep, Mathf.Abs(next - height));
                    height = next;
                }
                if (maxStep > .42f) continue;
                float score = -8f * maxStep - .09f * (center - site).magnitude - Mathf.Abs(water + .58f);
                if (score <= bestScore) continue;
                bestScore = score;
                routeCenter = center;
                offshore = direction;
            }
            return bestScore > float.MinValue;
        }

        private void EndDemo()
        {
            if (field != null)
            {
                if (ocean != null) ocean.SetDetailTarget(null);
                field.Dispose();
                field = null;
                if (terrain != null) terrain.materialTemplate = originalTerrainMaterial;
                if (view != null) view.transform.SetPositionAndRotation(savedCameraPosition, savedCameraRotation);
                if (flyCamera != null && flyWasEnabled) flyCamera.enabled = true;
            }
            if (animationGraph.IsValid()) animationGraph.Destroy();
            if (actor != null)
            {
                actor.SetActive(false);
                Destroy(actor);
            }
            if (ball != null)
            {
                ball.gameObject.SetActive(false);
                Destroy(ball.gameObject);
                ball = null;
            }
            controlsBall = false;
            if (ballMaterial != null) Destroy(ballMaterial);
            if (ballTexture != null) Destroy(ballTexture);
            if (ballTraction != null) Destroy(ballTraction);
            collision?.Dispose();
            collision = null;
            if (detailFocus != null) Destroy(detailFocus.gameObject);
            if (beachMaterial != null) Destroy(beachMaterial);
            if (mannequinMaterial != null) Destroy(mannequinMaterial);
        }

        private void OnDestroy()
        {
            EndDemo();
            EndReefPreview();
        }
    }
}
