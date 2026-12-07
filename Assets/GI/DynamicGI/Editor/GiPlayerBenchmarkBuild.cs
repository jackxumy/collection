using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;

internal static class GiPlayerBenchmarkBuild
{
    public static void Run() => Build(false);

    public static void RunDevelopment() => Build(true);

    private static void Build(bool development)
    {
        var folder = Path.GetFullPath("Artifacts/GiPlayerBuild");
        Directory.CreateDirectory(folder);
        var previous = PlayerSettings.enableFrameTimingStats;
        try
        {
            PlayerSettings.enableFrameTimingStats = true;
            AssetDatabase.SaveAssets();
            var buildFlags = development ? BuildOptions.Development : BuildOptions.None;
            if (Array.Exists(Environment.GetCommandLineArgs(), arg => arg == "-giCleanBuild"))
                buildFlags |= BuildOptions.CleanBuildCache;
            var options = new BuildPlayerOptions
            {
                scenes = new[] { "Assets/Scenes/GIScene.unity" },
                locationPathName = Path.Combine(folder, "GiBenchmark.exe"),
                target = BuildTarget.StandaloneWindows64,
                options = buildFlags,
                extraScriptingDefines = new[] { "GI_BENCHMARK_PLAYER" }
            };
            var report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result != BuildResult.Succeeded)
                throw new InvalidOperationException($"GI benchmark build failed: {report.summary.result}");
            UnityEngine.Debug.Log("GI_PLAYER_BUILD_OK");
        }
        finally
        {
            PlayerSettings.enableFrameTimingStats = previous;
            AssetDatabase.SaveAssets();
        }
    }
}
