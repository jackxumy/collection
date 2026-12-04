using Collection.Lighting;
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

internal sealed class ClassRoomModelLighting : AssetPostprocessor
{
    private const string ModelPath = "Assets/GI/ClassRoom/ClassRoom.fbx";

    public override uint GetVersion() => 14;

    private void OnPostprocessModel(GameObject root)
    {
        if (!string.Equals(assetPath, ModelPath, StringComparison.OrdinalIgnoreCase))
            return;

        var lights = root.GetComponentsInChildren<Light>(true);
        var strip = lights.FirstOrDefault(light => light.name.StartsWith("blackBoard_light", StringComparison.OrdinalIgnoreCase));
        if (strip != null)
        {
            // FBX does not carry both dimensions through Unity's light importer.
            // Keep the Blender light horizontal and seat it below the exported diffuser.
            float radiance = strip.intensity * 12f;
            Color tint = strip.color;
            var diffuser = root.GetComponentsInChildren<Renderer>(true).FirstOrDefault(renderer =>
                renderer.sharedMaterials.Any(material => material != null &&
                    material.name.EndsWith("blackBoardLight", StringComparison.OrdinalIgnoreCase)));
            Vector3 position = strip.transform.position;
            position.y = diffuser == null ? position.y - 0.012f : diffuser.bounds.min.y - 0.003f;
            Vector3 across = Vector3.ProjectOnPlane(strip.transform.right, Vector3.down).normalized;
            strip.transform.SetPositionAndRotation(position,
                Quaternion.LookRotation(Vector3.down, Vector3.Cross(Vector3.down, across)));
            var emitter = strip.gameObject.AddComponent<LtcAreaLight>();
            emitter.Configure(new Vector2(2.434f, 0.108f), tint, radiance, 6f);
            UnityEngine.Object.DestroyImmediate(strip);
        }

        var corridor = lights.FirstOrDefault(light =>
            light != null && light.name.StartsWith("coridor_ceilingLight", StringComparison.OrdinalIgnoreCase));
        if (corridor != null)
            ConfigureCorridorLight(corridor);

        var exterior = lights.FirstOrDefault(light => light != null && light.name.StartsWith("exterior_fillLight", StringComparison.OrdinalIgnoreCase));
        if (exterior != null)
            UnityEngine.Object.DestroyImmediate(exterior);
    }

    private static void ConfigureCorridorLight(Light light)
    {
        // Calibrate the Blender point source for URP and move it clear of the ceiling.
        light.transform.position += Vector3.down * 0.34f;
        light.type = LightType.Point;
        light.lightmapBakeType = LightmapBakeType.Realtime;
        light.intensity = 0.22f;
        // Increase the vestibule wall and floor bounce independently of the direct light.
        light.bounceIntensity = 3f;
        light.range = 3.2f;
        light.shadows = LightShadows.Soft;
    }
}
