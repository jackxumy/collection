using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Water.Editor
{
    [InitializeOnLoad]
    internal static class EnvironmentGizmoSettings
    {
        private const string HiddenKey = "Water.Environment.HidePreviewGizmos";
        private static readonly HashSet<int> ConfiguredViews = new HashSet<int>();
        private static double nextCheck;

        static EnvironmentGizmoSettings()
        {
            EditorApplication.delayCall += ConfigureNewViews;
            EditorApplication.update += WatchViews;
        }

        [MenuItem("Tools/Environment/Hide Preview Gizmos")]
        public static void HidePreviewGizmos()
        {
            SessionState.SetBool(HiddenKey, true);
            ConfiguredViews.Clear();
            ConfigureNewViews();
        }

        [MenuItem("Tools/Environment/Show Preview Gizmos")]
        private static void ShowPreviewGizmos()
        {
            SessionState.SetBool(HiddenKey, false);
            foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
                SetPreviewGizmos(window, true);
            ConfiguredViews.Clear();
        }

        private static void WatchViews()
        {
            if (EditorApplication.timeSinceStartup < nextCheck) return;
            nextCheck = EditorApplication.timeSinceStartup + 0.5;
            ConfigureNewViews();
        }

        private static void ConfigureNewViews()
        {
            if (!SessionState.GetBool(HiddenKey, true)) return;
            foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
                if (!ConfiguredViews.Contains(window.GetInstanceID()) && SetPreviewGizmos(window, false))
                    ConfiguredViews.Add(window.GetInstanceID());
        }

        internal static bool SetPreviewGizmos(EditorWindow window, bool visible)
        {
            if (window is SceneView scene)
            {
                scene.drawGizmos = visible;
                scene.Repaint();
                return true;
            }
            if (window.GetType().FullName != "UnityEditor.GameView") return false;

            // Unity 2022.3 has no public GameView API. Set the window's own
            // serialized toolbar flag instead of looking up component annotations.
            var serialized = new SerializedObject(window);
            var gizmos = serialized.FindProperty("m_Gizmos");
            if (gizmos != null && gizmos.propertyType == SerializedPropertyType.Boolean)
            {
                gizmos.boolValue = visible;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                window.Repaint();
                return true;
            }
            // Support versions that expose a property instead of a serialized flag.
            var property = window.GetType().GetProperty("drawGizmos",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (property == null || property.PropertyType != typeof(bool) || !property.CanWrite)
                return false;
            property.SetValue(window, visible);
            window.Repaint();
            return true;
        }
    }
}
