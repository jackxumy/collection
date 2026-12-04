using System;
using System.IO;
using System.Linq;
using Collection.Lighting;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

internal static partial class GiGapValidation
{
    public static void RunBakedSky()
    {
        Report.Clear();
        const string folder = "Artifacts/GiBakedSky";
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        if (!gi.useBakedDiffuseSky || LightmapSettings.lightmaps.Length == 0)
            throw new InvalidOperationException("Bake the neutral classroom skylight before running the validation.");

        var features = GetMotionRendererFeatures();
        var feature = features.OfType<DynamicGIRendererFeature>().Single();
        var atmosphere = features.OfType<Water.WorldCloudRendererFeature>().Single();
        var originalActive = atmosphere.isActive;
        var savedTarget = camera.targetTexture;
        target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(Width, Height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        var sun = RenderSettings.sun;
        var lamp = Object.FindObjectsByType<Light>(FindObjectsSortMode.None)
            .First(light => light.name == "Point.001" && light.gameObject.scene == camera.gameObject.scene);
        var savedRotation = sun.transform.rotation;
        float savedAmbient = RenderSettings.ambientIntensity, savedLamp = lamp.intensity, savedSun = sun.intensity;
        Color savedLampColor = lamp.color;
        bool savedOnly = gi.indirectOnly, savedBake = gi.useBakedDiffuseSky;
        var savedClear = camera.clearFlags;
        var savedBackground = camera.backgroundColor;
        try
        {
            atmosphere.SetActive(false);
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(1f, 0f, 1f, 0f);
            geometry = Render(camera).Select(pixel => pixel.a >= .01f && !(pixel.r > .99f && pixel.g < .01f && pixel.b > .99f)).ToArray();
            geometryCount = geometry.Count(pixel => pixel);
            camera.backgroundColor = Color.black;
            if (geometryCount < 1000)
                throw new InvalidOperationException("The saved view does not contain enough receivers.");
            gi.indirectOnly = true;
            Line($"GIScene {Width}x{Height}, {LightmapSettings.lightmaps.Length} neutral skylight textures, {geometryCount} receiver pixels, baked sky blend {gi.bakedSkyBlend:P0}.");

            float scale = 0f;
            Color[] Capture(string label)
            {
                feature.Create();
                var pixels = Converge(camera, 64);
                Line($"{label} mean indirect luminance {Mean(pixels):F6}, frame variation {TemporalNoise(camera, 8):P3}");
                if (scale == 0f)
                    scale = 0.8f / Mathf.Max(0.001f, Percentile(pixels, .95f));
                Write(label, pixels.Select(pixel => pixel * scale).ToArray(), true, folder);
                return pixels;
            }

            gi.useBakedDiffuseSky = false;
            var realtime = Capture("01-realtime");
            gi.useBakedDiffuseSky = true;
            var hybrid = Capture("02-baked-sky-and-realtime-lights");
            float skyEnergyRatio = Mean(hybrid) / Mathf.Max(0.0001f, Mean(realtime));
            Line($"Baked versus realtime relative RMSE {RelativeRmse(hybrid, realtime):P3}, mean energy ratio {skyEnergyRatio:P2}.");
            if (skyEnergyRatio < .85f || skyEnergyRatio > 1.15f)
                throw new InvalidOperationException("Calibrate the baked contribution so the saved view preserves mean lighting.");

            RenderSettings.ambientIntensity = 0f;
            var noSky = Capture("03-ambient-off");
            lamp.intensity = 0f;
            var lampOff = Capture("04-lamp-off");
            lamp.intensity = savedLamp;
            lamp.color = Color.red;
            var lampRed = Capture("05-lamp-red");
            lamp.color = savedLampColor;
            sun.intensity = 0f;
            var sunOff = Capture("06-sun-off");
            sun.intensity = savedSun;
            sun.transform.rotation = Quaternion.AngleAxis(110f, Vector3.up) * savedRotation;
            var sunRotated = Capture("07-sun-rotated");

            float skyDelta = Mean(hybrid) - Mean(noSky);
            float lampDelta = Mean(noSky) - Mean(lampOff);
            float lampTintDelta = RelativeRmse(lampRed, noSky);
            float sunDelta = Mean(noSky) - Mean(sunOff);
            float sunDirectionDelta = RelativeRmse(sunRotated, noSky);
            Line($"Sky contribution {skyDelta:F6}; lamp contribution {lampDelta:F6}; lamp tint RMSE {lampTintDelta:P3}; " +
                 $"sun contribution {sunDelta:F6}; sun direction RMSE {sunDirectionDelta:P3}.");
            if (skyDelta < 0.0001f || lampDelta < 0.00002f || lampTintDelta < .005f || sunDelta < 0.00002f || sunDirectionDelta < .005f)
                throw new InvalidOperationException("The bake must show sky contribution and independent runtime response to the lamp and the sun.");
        }
        finally
        {
            RenderSettings.ambientIntensity = savedAmbient;
            lamp.intensity = savedLamp;
            lamp.color = savedLampColor;
            sun.intensity = savedSun;
            sun.transform.rotation = savedRotation;
            gi.indirectOnly = savedOnly;
            gi.useBakedDiffuseSky = savedBake;
            atmosphere.SetActive(originalActive);
            camera.clearFlags = savedClear;
            camera.backgroundColor = savedBackground;
            camera.targetTexture = savedTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }

        Debug.Log("GI_BAKED_SKY_OK " + Report);
    }
}
