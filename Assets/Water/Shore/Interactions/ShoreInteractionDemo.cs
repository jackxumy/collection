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
        private const float WalkSpeed = 1.12f;
        private const float LegTravel = 4.25f;
        private Camera view;
        private OceanFlyCamera flyCamera;
        private Terrain terrain;
        private IslandShore islandShore;
        private Water ocean;
        private Material originalTerrainMaterial;
        private Material beachMaterial;
        private Material mannequinMaterial;
        private GameObject actor;
        private Transform detailFocus;
        private Bounds[] reefs;
        private Matrix4x4 reefTransform;
        private float reefSeaLevel;
        private Transform[] feet;
        private readonly float[] contactPhase = new float[2];
        private PlayableGraph animationGraph;
        private AnimationClipPlayable walk;
        private AnimationClipPlayable idle;
        private AnimationMixerPlayable mixer;
        private float walkLength;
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
        private bool flyWasEnabled;
        private Vector3 savedCameraPosition;
        private Quaternion savedCameraRotation;

        internal bool IsFollowingCharacter => field != null;
        internal bool HasAutomaticRoute => hasRoute;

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
            if (hasRoute && Input.GetKeyDown(KeyCode.F3)) autoWalk = !autoWalk;
            if (Input.GetMouseButton(1) && !EnvironmentDebugPanel.CapturesPointer)
                cameraOrbit += Input.GetAxisRaw("Mouse X") * 3f;

            Vector2 position = new Vector2(actor.transform.position.x, actor.transform.position.z);
            Vector2 desired = autoWalk ? AutomaticMotion(position) : ManualMotion();
            bool moving = MoveCharacter(desired, Time.deltaTime);
            if (!moving && autoWalk && desired.sqrMagnitude > .001f) autoWalk = false;
            UpdateDetailFocus();

            movingWeight = Mathf.MoveTowards(movingWeight, moving ? 1f : 0f, Time.deltaTime * 7f);
            float previousCycle = cycle;
            cycle += Time.deltaTime * movingWeight / walkLength;
            walk.SetTime(Mathf.Repeat(cycle, 1f) * walkLength);
            idle.SetTime(Time.timeSinceLevelLoad % idle.GetAnimationClip().length);
            mixer.SetInputWeight(0, 1f - movingWeight);
            mixer.SetInputWeight(1, movingWeight);
            animationGraph.Evaluate();
            if (moving && movingWeight > .45f)
            {
                for (int i = 0; i < feet.Length; i++)
                {
                    if (Mathf.FloorToInt(cycle - contactPhase[i]) == Mathf.FloorToInt(previousCycle - contactPhase[i]))
                        continue;
                    Vector3 sole = feet[i].position + actor.transform.forward * .055f;
                    sole.y = GroundHeight(new Vector2(sole.x, sole.z));
                    field.Stamp(sole, actor.transform.forward);
                }
            }
        }

        private bool MoveCharacter(Vector2 desired, float delta)
        {
            if (desired.sqrMagnitude <= .001f) return false;
            Vector3 position = actor.transform.position;
            Vector2 next = new Vector2(position.x, position.z) + desired * (delta * WalkSpeed);
            float ground = GroundHeight(next);
            if (!CanWalk(next, ground, ocean.transform.position.y) || Mathf.Abs(ground - position.y) >= .22f)
                return false;
            actor.transform.SetPositionAndRotation(new Vector3(next.x, ground + .015f, next.y),
                Quaternion.RotateTowards(actor.transform.rotation,
                    Quaternion.LookRotation(new Vector3(desired.x, 0f, desired.y)), delta * 460f));
            return true;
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
            field.Follow(new Vector2(detailFocus.position.x, detailFocus.position.z));
            field.Advance(Time.timeSinceLevelLoad, Time.deltaTime);
            Vector3 side = new Vector3(-offshore.y, 0f, offshore.x);
            Vector3 seaward = new Vector3(offshore.x, 0f, offshore.y);
            Vector3 focus = actor.transform.position + Vector3.up * .72f + seaward * .60f;
            Vector3 offset = Quaternion.Euler(0f, cameraOrbit, 0f) * (side * 4.15f + seaward * 1.55f);
            Vector3 eye = focus + offset + Vector3.up * 2.45f;
            eye.y = Mathf.Max(eye.y, GroundHeight(new Vector2(eye.x, eye.z)) + .45f);
            view.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(focus - eye));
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
            var bones = visual.GetComponentsInChildren<Transform>(true);
            feet = new[] { FindFoot(bones, "foot.l"), FindFoot(bones, "foot.r") };
            if (walkClip == null || idleClip == null || feet[0] == null || feet[1] == null)
            {
                Debug.LogWarning("The mannequin's walk, idle or foot bones are missing.", this);
                EndDemo();
                return false;
            }

            SetupModel(visual, walkClip, idleClip);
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
            cameraOrbit = 0f;
            destination = LegTravel;
            cycle = 0f;
            movingWeight = 0f;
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

        private void SetupModel(GameObject visual, AnimationClip walkClip, AnimationClip idleClip)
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

            // Detect each heel strike from the supplied walk by finding the
            // foremost sample in the low, planted part of the foot arc.
            const int sampleCount = 48;
            var samples = new Vector3[sampleCount, 2];
            var minimum = new[] { float.MaxValue, float.MaxValue };
            for (int i = 0; i < sampleCount; i++)
            {
                walkClip.SampleAnimation(visual, walkClip.length * i / sampleCount);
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
                    contactPhase[foot] = i / (float)sampleCount;
                }
            }
            var animator = visual.GetComponent<Animator>();
            if (animator == null) animator = visual.AddComponent<Animator>();
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            walkLength = Mathf.Max(.2f, walkClip.length);
            animationGraph = PlayableGraph.Create("Shore mannequin locomotion");
            animationGraph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            mixer = AnimationMixerPlayable.Create(animationGraph, 2);
            idle = AnimationClipPlayable.Create(animationGraph, idleClip);
            walk = AnimationClipPlayable.Create(animationGraph, walkClip);
            idle.SetSpeed(0);
            walk.SetSpeed(0);
            animationGraph.Connect(idle, 0, mixer, 0);
            animationGraph.Connect(walk, 0, mixer, 1);
            var output = AnimationPlayableOutput.Create(animationGraph, "Mannequin", animator);
            output.SetSourcePlayable(mixer);
            animationGraph.Play();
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
            Vector3 position = actor.transform.position;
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
            if (actor != null) Destroy(actor);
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
