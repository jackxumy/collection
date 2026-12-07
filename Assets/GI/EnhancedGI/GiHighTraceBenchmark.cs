#if UNITY_EDITOR
using System;
using System.Diagnostics;
using Collection.Lighting;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace Collection.EnhancedGI
{
    public static class GiHighTraceBenchmark
    {
        const int RayCount = 1000000;
        const int Dispatches = 12;

        public static void Run()
        {
            if (!Application.isBatchMode || !SystemInfo.supportsComputeShaders)
                throw new InvalidOperationException("The Enhanced GI BVH benchmark requires batch mode and a graphics device.");

            EditorSceneManager.OpenScene("Assets/Scenes/GIScene.unity");
            var camera = Camera.main;
            var shader = AssetDatabase.LoadAssetAtPath<ComputeShader>(
                "Assets/GI/EnhancedGI/Editor/GiHighTraceBenchmark.compute");
            if (!shader || !camera) throw new InvalidOperationException("Missing BVH benchmark fixture.");

            using (var scene = new GiScene())
            using (var results = new GraphicsBuffer(GraphicsBuffer.Target.Structured, RayCount, sizeof(float)))
            using (var bind = new CommandBuffer { name = "Enhanced GI BVH benchmark setup" })
            {
                scene.CacheMembership = true;
                if (!scene.Bind(bind, camera, true))
                    throw new InvalidOperationException("No classroom geometry for the BVH benchmark.");
                Graphics.ExecuteCommandBuffer(bind);

                var stopwatch = new Stopwatch();
                var sample = new float[1];
                double[] Measure(string name)
                {
                    int kernel = shader.FindKernel(name);
                    using (var commands = new CommandBuffer { name = "Enhanced GI BVH " + name })
                    {
                        commands.SetComputeVectorParam(shader, "_GiBenchmarkOrigin", camera.transform.position);
                        commands.SetComputeVectorParam(shader, "_GiBenchmarkForward", camera.transform.forward);
                        commands.SetComputeBufferParam(shader, kernel, "_GiBenchmarkOutput", results);
                        for (int i = 0; i < Dispatches; i++)
                            commands.DispatchCompute(shader, kernel, RayCount / 64, 1, 1);

                        var timings = new double[5];
                        for (int i = -1; i < timings.Length; i++)
                        {
                            stopwatch.Restart();
                            Graphics.ExecuteCommandBuffer(commands);
                            results.GetData(sample, 0, 0, sample.Length);
                            stopwatch.Stop();
                            if (i >= 0) timings[i] = stopwatch.Elapsed.TotalMilliseconds / Dispatches;
                        }
                        Array.Sort(timings);
                        return timings;
                    }
                }

                double[] control = Measure("Control");
                double[] trace = Measure("TraceShort");
                var hitDistances = new float[RayCount];
                results.GetData(hitDistances);
                int hits = Array.FindAll(hitDistances, value => value < 2 && value > 0).Length;
                if (hits < RayCount / 100)
                    throw new InvalidOperationException("Traversal workload produced too few classroom hits.");
                UnityEngine.Debug.Log(FormattableString.Invariant(
                    $"Enhanced GI High 1M short BVH rays: hits={hits}, synchronized median={trace[2]:F3} ms, control={control[2]:F3} ms, difference={trace[2] - control[2]:F3} ms."));
            }
        }
    }
}
#endif
