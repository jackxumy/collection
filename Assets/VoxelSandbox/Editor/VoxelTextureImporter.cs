using UnityEditor;
using UnityEngine;

namespace Collection.VoxelSandbox.Editor
{
    /// <summary>
    /// Ensures all LabPBR voxel textures under Assets/VoxelSandbox/Resources/VoxelTextures/
    /// are imported readable, uncompressed, and with correct color space:
    /// - Albedo: sRGB, alpha preserved
    /// - _n (LabPBR Normal/AO/Height) & _s (LabPBR Specular/Metallic/Emission): Linear raw data (NOT Unity NormalMap)
    /// </summary>
    internal sealed class VoxelTextureImporter : AssetPostprocessor
    {
        private const string TextureRoot = "Assets/VoxelSandbox/Resources/VoxelTextures/";

        private void OnPreprocessTexture()
        {
            if (!assetPath.StartsWith(TextureRoot))
                return;

            var importer = (TextureImporter)assetImporter;
            bool isDataMap = assetPath.EndsWith("_n.png", System.StringComparison.OrdinalIgnoreCase) ||
                             assetPath.EndsWith("_s.png", System.StringComparison.OrdinalIgnoreCase);

            importer.textureType = TextureImporterType.Default;
            importer.sRGBTexture = !isDataMap;
            importer.isReadable = true;
            importer.mipmapEnabled = false;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.filterMode = FilterMode.Point;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.alphaIsTransparency = !isDataMap;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.maxTextureSize = 512;
        }
    }
}
