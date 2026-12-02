using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.Lighting
{
    [ExecuteAlways, DisallowMultipleComponent]
    public sealed class ClassroomFixtureLighting : MonoBehaviour
    {
        [SerializeField] private Transform model;
        private const float DiffuserGlowPerLightIntensity = 2.6f;
        private static readonly int Emission = Shader.PropertyToID("_EmissionColor");

        private struct Diffuser
        {
            internal Renderer renderer;
            internal int slot;
            internal Light point;
            internal LtcAreaLight strip;
        }

        private readonly List<Diffuser> diffusers = new List<Diffuser>();
        private MaterialPropertyBlock properties;

        internal const string CeilingDiffuserMaterial = "018_ceillingLamp_light";

        internal static bool IsCeilingLight(Light light) => light.type == LightType.Point &&
            light.name.StartsWith("Point.", System.StringComparison.Ordinal);

        private void OnEnable()
        {
            if (!model)
                return;
            properties = new MaterialPropertyBlock();
            var lights = model.GetComponentsInChildren<Light>(true);
            var strip = model.GetComponentInChildren<LtcAreaLight>(true);
            foreach (var renderer in model.GetComponentsInChildren<Renderer>(true))
            {
                Material[] materials = renderer.sharedMaterials;
                for (int slot = 0; slot < materials.Length; ++slot)
                {
                    if (!materials[slot])
                        continue;
                    string name = materials[slot].name;
                    if (name == "012_blackBoardLight")
                        diffusers.Add(new Diffuser { renderer = renderer, slot = slot, strip = strip });
                    else if (name == CeilingDiffuserMaterial)
                        diffusers.Add(new Diffuser { renderer = renderer, slot = slot, point = NearestFixture(renderer.bounds.center, lights) });
                }
            }
            RenderPipelineManager.beginCameraRendering += Bind;
        }

        private static Light NearestFixture(Vector3 center, Light[] lights)
        {
            Light closest = null;
            float distance = float.PositiveInfinity;
            foreach (var light in lights)
            {
                if (!IsCeilingLight(light))
                    continue;
                float candidate = (light.transform.position - center).sqrMagnitude;
                if (candidate < distance)
                {
                    closest = light;
                    distance = candidate;
                }
            }
            return closest;
        }

        private void Bind(ScriptableRenderContext context, Camera camera)
        {
            if (camera.cameraType != CameraType.SceneView && camera.gameObject.scene != gameObject.scene)
                return;
            foreach (var diffuser in diffusers)
            {
                // Direct and bounced transport comes from the linked Light or LTC.
                // The property block changes only the visible diffuser, per material slot.
                Color glow = Color.black;
                if (diffuser.point && diffuser.point.isActiveAndEnabled)
                    glow = diffuser.point.color.linear * (diffuser.point.intensity * DiffuserGlowPerLightIntensity);
                else if (diffuser.strip && diffuser.strip.isActiveAndEnabled)
                    glow = diffuser.strip.Tint.linear * (diffuser.strip.PointEquivalentIntensity * DiffuserGlowPerLightIntensity);
                SetEmission(diffuser, glow);
            }
        }

        private void SetEmission(Diffuser diffuser, Color glow)
        {
            if (!diffuser.renderer)
                return;
            diffuser.renderer.GetPropertyBlock(properties, diffuser.slot);
            properties.SetVector(Emission, new Vector4(glow.r, glow.g, glow.b, 1f));
            diffuser.renderer.SetPropertyBlock(properties, diffuser.slot);
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= Bind;
            foreach (var diffuser in diffusers)
                SetEmission(diffuser, Color.black);
            diffusers.Clear();
        }
    }
}

