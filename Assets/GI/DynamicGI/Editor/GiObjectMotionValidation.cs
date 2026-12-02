using System;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine.Rendering;
using Collection.Lighting;
using UnityEngine;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

internal static partial class GiGapValidation
{
    public static void RunObjectMotion()
    {
        Report.Clear();
        const string folder = "Artifacts/GiObjectMotion";
        Directory.CreateDirectory(folder);
        var camera = PrepareStaticValidationCamera();
        var feature = GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var mover = camera.gameObject.scene.GetRootGameObjects()
            .SelectMany(root => root.GetComponentsInChildren<MeshRenderer>())
            .Where(renderer => renderer.bounds.size.magnitude >= 0.3f && renderer.bounds.size.magnitude <= 1.5f &&
                renderer.TryGetComponent<MeshFilter>(out var mesh) && mesh.sharedMesh && mesh.sharedMesh.isReadable)
            .OrderBy(renderer => renderer.name.IndexOf("chair", StringComparison.OrdinalIgnoreCase) < 0)
            .ThenBy(renderer => (renderer.bounds.center - new Vector3(0.5f, 0.5f, -0.6f)).sqrMagnitude)
            .First();
        var startPosition = mover.transform.position;
        var start = InteriorMotionStart;
        var cameraPose = new Pose(camera.transform.position, camera.transform.rotation);
        var originalTarget = camera.targetTexture;
        bool originalIndirect = gi.indirectOnly;
        int originalDebug = Shader.GetGlobalInt("_GiIgnoreObjectMotion");
        const int width = 1920, height = 1080;
        target = new RenderTexture(width, height, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(width, height, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        gi.indirectOnly = true;
        Line($"GIScene {width}x{height}, moving '{mover.name}' at 0.5 m/s. {DescribeQuality(gi)}");
        try
        {
            var motion = new Color[2][][];
            var masks = new bool[MotionCheckpoints.Length][];
            for (int mode = 0; mode < motion.Length; mode++)
            {
                feature.Create();
                Shader.SetGlobalInt("_GiIgnoreObjectMotion", mode == 0 ? 1 : 0);
                mover.transform.position = startPosition;
                SetMotionPose(camera, start, -1);
                for (int i = 0; i < 64; i++)
                    ReadMotionFrame(camera, width, height, false);
                var frames = new Color[MotionCheckpoints.Length][];
                int coveredPixels = 0;
                for (int frame = 0, checkpoint = 0; frame < 180; frame++)
                {
                    SetMotionPose(camera, start, frame);
                    float distance = (frame + 1) * (0.5f / 60f);
                    mover.transform.position = startPosition + Vector3.right * distance;
                    bool capture = checkpoint < MotionCheckpoints.Length && MotionCheckpoints[checkpoint] == frame;
                    var pixels = ReadMotionFrame(camera, width, height, capture);
                    if (!capture)
                        continue;
                    frames[checkpoint] = pixels;
                    if (mode == 0)
                        masks[checkpoint] = ObjectTrailMask(camera, mover.bounds, Vector3.right * 0.05f, width, height);
                    else
                    {
                        int visible = ReadObjectMotionCoverage(feature, width, height);
                        coveredPixels += visible;
                        Line($"  frame={frame}, pixels with motion vectors={visible}");
                    }
                    checkpoint++;
                }
                int draws = MotionPassStat(feature, "MotionDraws");
                Line($"  path with vectors {(mode == 0 ? "off" : "on")}: {draws} motion draws");
                if ((mode == 0 && draws != 0) || (mode == 1 && (draws == 0 || coveredPixels == 0)))
                    throw new InvalidOperationException("Unexpected motion vector pass draw count.");
                motion[mode] = frames;
            }

            Shader.SetGlobalInt("_GiIgnoreObjectMotion", 0);
            for (int i = 0; i < MotionCheckpoints.Length; i++)
            {
                int frame = MotionCheckpoints[i];
                feature.Create();
                SetMotionPose(camera, start, frame);
                mover.transform.position = startPosition + Vector3.right * ((frame + 1) * (0.5f / 60f));
                for (int warm = 0; warm < 63; warm++)
                    ReadMotionFrame(camera, width, height, false);
                var reference = ReadMotionFrame(camera, width, height, true);
                geometry = masks[i];
                geometryCount = geometry.Count(value => value);
                if (geometryCount > 0)
                    Line($"  frame={frame}, exposed trail pixels={geometryCount}, E vectors off={RelativeRmse(motion[0][i], reference):P3} " +
                        $"on={RelativeRmse(motion[1][i], reference):P3}");
            }
            if (masks.All(mask => !mask.Any(value => value)))
                throw new InvalidOperationException("The moving object did not leave a visible trail region.");
            File.WriteAllText(Path.Combine(folder, "report.txt"), Report.ToString());
        }
        finally
        {
            mover.transform.position = startPosition;
            Shader.SetGlobalInt("_GiIgnoreObjectMotion", originalDebug);
            gi.indirectOnly = originalIndirect;
            camera.transform.SetPositionAndRotation(cameraPose.position, cameraPose.rotation);
            camera.targetTexture = originalTarget;
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(readback);
            target = null;
            readback = null;
        }
        Debug.Log("GI_OBJECT_MOTION_OK " + Report);
    }

    private static int ReadObjectMotionCoverage(DynamicGIRendererFeature feature, int width, int height)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var pass = typeof(DynamicGIRendererFeature).GetField("pass", flags).GetValue(feature);
        var handle = (RTHandle)pass.GetType().GetField("objectMotion", flags).GetValue(pass);
        var source = handle?.rt;
        if (!source)
            return 0;
        var previous = RenderTexture.active;
        try
        {
            RenderTexture.active = source;
            readback.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
            return readback.GetPixels().Count(pixel => pixel.a > 0.5f);
        }
        finally
        {
            RenderTexture.active = previous;
        }
    }

    private static bool[] ObjectTrailMask(Camera camera, Bounds current, Vector3 displacement, int width, int height)
    {
        Rect now = ProjectBounds(camera, current);
        current.center -= displacement;
        Rect before = ProjectBounds(camera, current);
        var pixels = new bool[width * height];
        int xMin = Mathf.Clamp(Mathf.FloorToInt(before.xMin * width), 0, width);
        int xMax = Mathf.Clamp(Mathf.CeilToInt(before.xMax * width), 0, width);
        int yMin = Mathf.Clamp(Mathf.FloorToInt(before.yMin * height), 0, height);
        int yMax = Mathf.Clamp(Mathf.CeilToInt(before.yMax * height), 0, height);
        for (int y = yMin; y < yMax; y++)
        for (int x = xMin; x < xMax; x++)
        {
            var uv = new Vector2((x + 0.5f) / width, (y + 0.5f) / height);
            pixels[y * width + x] = before.Contains(uv) && !now.Contains(uv);
        }
        return pixels;
    }

    private static Rect ProjectBounds(Camera camera, Bounds bounds)
    {
        var min = Vector2.one * float.PositiveInfinity;
        var max = -min;
        for (int corner = 0; corner < 8; corner++)
        {
            var box = new Vector3((corner & 1) == 0 ? bounds.min.x : bounds.max.x,
                (corner & 2) == 0 ? bounds.min.y : bounds.max.y, (corner & 4) == 0 ? bounds.min.z : bounds.max.z);
            Vector3 viewport = camera.WorldToViewportPoint(box);
            if (viewport.z <= camera.nearClipPlane)
                continue;
            min = Vector2.Min(min, viewport);
            max = Vector2.Max(max, viewport);
        }
        return float.IsInfinity(min.x) ? default : Rect.MinMaxRect(min.x, min.y, max.x, max.y);
    }
}
