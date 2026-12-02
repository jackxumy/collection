using System;
using System.IO;
using System.Linq;
using Collection.Lighting;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

internal static partial class GiGapValidation
{
    public static void RunPlacementControl()
    {
        Report.Clear();
        const string folder = "Artifacts/GiPlacementControl";
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var feature = GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        const int width = 1920, height = 1080;
        var savedPose = new Pose(camera.transform.position, camera.transform.rotation);
        var savedTarget = camera.targetTexture;
        bool savedIndirect = gi.indirectOnly;
        int savedFreeze = Shader.GetGlobalInt("_GiDebugFreezePlacement");
        target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        gi.indirectOnly = true;
        Line($"GIScene {width}x{height}, identical indoor camera route, GI only. {DescribeQuality(gi)}");
        try
        {
            var mean = new double[2, 21];
            var rebuilt = new bool[21];
            for (int mode = 0; mode < 2; mode++)
            {
                Shader.SetGlobalInt("_GiDebugFreezePlacement", mode);
                feature.Create();
                SetMotionPose(camera, InteriorMotionStart, -1);
                for (int f = 0; f < 63; f++)
                    ReadMotionFrame(camera, width, height, false);
                mean[mode, 0] = ReadMotionFrame(camera, width, height, true).Average(p => (double)Lum(p));
                int before = MotionRebuildCount(feature);
                for (int frame = 0; frame < 20; frame++)
                {
                    SetMotionPose(camera, InteriorMotionStart, frame);
                    mean[mode, frame + 1] = ReadMotionFrame(camera, width, height, true).Average(p => (double)Lum(p));
                    int after = MotionRebuildCount(feature);
                    if (mode == 0)
                        rebuilt[frame] = after != before;
                    else if (after != before)
                        throw new InvalidOperationException("The fixed placement control unexpectedly rebuilt the volume.");
                    before = after;
                }
            }

            for (int frame = 0; frame < 20; frame++)
            {
                if (!rebuilt[frame])
                    continue;
                double measured = mean[0, frame + 1] / mean[0, frame] - 1.0;
                double control = mean[1, frame + 1] / mean[1, frame] - 1.0;
                Line($"  frame={frame} with scrolling={measured:P3} fixed placement={control:P3} " +
                    $"difference attributable to placement={measured - control:P3}");
            }
            if (!rebuilt.Any(value => value))
                throw new InvalidOperationException("The route did not recenter a clipmap level.");
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        finally
        {
            Shader.SetGlobalInt("_GiDebugFreezePlacement", savedFreeze);
            gi.indirectOnly = savedIndirect;
            camera.transform.SetPositionAndRotation(savedPose.position, savedPose.rotation);
            camera.targetTexture = savedTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            target = null;
            readback = null;
        }
        Debug.Log("GI_PLACEMENT_CONTROL_OK " + Report);
    }
}
