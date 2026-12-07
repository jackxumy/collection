using System;
using System.Linq;
using UnityEngine.Rendering.Universal;
using Collection.Lighting;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEditor.SceneManagement;

internal static partial class GiGapValidation
{
    public static void RunWorldP1()
    {
        GiWorldValidation.Run();
        var camera = PrepareStaticValidationCamera();
        var gi = camera.GetComponent<DynamicGlobalIllumination>();
        var feature = GetMotionRendererFeatures().OfType<DynamicGIRendererFeature>().Single();
        const int w = 480, h = 270;
        target = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        readback = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
        camera.targetTexture = target;
        var other = new GameObject("P1 control camera").AddComponent<Camera>();
        other.CopyFrom(camera);
        UnityEditor.EditorUtility.CopySerialized(camera.GetUniversalAdditionalCameraData(), other.GetUniversalAdditionalCameraData());
        other.enabled = false;
        other.transform.SetPositionAndRotation(camera.transform.position, camera.transform.rotation);
        Color[] Capture(Camera view)
        {
            feature.Create();
            for (int i = 0; i < 8; i++) view.Render();
            var pixels = ReadMotionFrame(view, w, h, true);
            if (Shader.GetGlobalFloat("_DynamicGIEnabled") != 0 || Shader.GetGlobalInt("_GiApplyBakedSky") != 0)
                throw new InvalidOperationException("Leaked GI state");
            return pixels;
        }
        double Compare(string label, Color[] a, Color[] b)
        {
            double sum = 0, error = 0;
            for (int i = 0; i < a.Length; i++)
            {
                Vector3 x = new Vector3(a[i].r, a[i].g, a[i].b);
                Vector3 y = new Vector3(b[i].r, b[i].g, b[i].b);
                sum += x.sqrMagnitude;
                error += (x-y).sqrMagnitude;
            }
            double rmse = Math.Sqrt(error / sum);
            Debug.Log($"GI_P1 {label} energy={sum:F3} relativeRMSE={rmse:P5}");
            if (!(sum > 0 && rmse <= .01)) throw new InvalidOperationException(label);
            return sum;
        }
        try
        {
            gi.cacheSceneMembership = false;
            var original = Capture(camera);
            gi.cacheSceneMembership = true;
            Compare("cache-only", original, Capture(camera));
            var owner = camera.gameObject.scene;
            var split = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            SceneManager.SetActiveScene(owner);
            SceneManager.MoveGameObjectToScene(camera.transform.root.gameObject, split);
            Compare("split-cache", original, Capture(camera));
            SceneManager.MoveGameObjectToScene(camera.transform.root.gameObject, owner);
            gi.enabled = false;
            var off = Capture(camera);
            var control = Capture(other);
            gi.enabled = true;
            float intensity = gi.intensity;
            gi.intensity = 0;
            Compare("disabled-vs-zero", off, Capture(camera));
            gi.intensity = intensity;
            gi.roughReflections = 0;
            gi.indirectOnly = true;
            Shader.SetGlobalFloat("_GiReflectionOnly", 1);
            var spec = Capture(camera);
            var buffer = Shader.GetGlobalTexture("_DynamicGIDiffuseFull");
            if (!buffer) throw new InvalidOperationException("Missing GI texture");
            Shader.SetGlobalFloat("_GiReflectionOnly", 0);
            other.Render();
            Compare("second-camera", control, ReadMotionFrame(other, w, h, true));
            double energy = spec.Where((c,i) => Math.Abs(c.r-off[i].r)+Math.Abs(c.g-off[i].g)+Math.Abs(c.b-off[i].b) > .01f)
                .Sum(c => (double)c.r*c.r+c.g*c.g+c.b*c.b);
            if (!(energy > 0)) throw new InvalidOperationException("No reflection contribution");
            Debug.Log($"GI_P1_OK reflectionEnergy={energy:F3}");
        }
        finally
        {
            Shader.SetGlobalFloat("_GiReflectionOnly", 0);
            camera.targetTexture = other.targetTexture = null;
            UnityEngine.Object.DestroyImmediate(other.gameObject);
            UnityEngine.Object.DestroyImmediate(target);
            UnityEngine.Object.DestroyImmediate(readback);
        }
    }
}
