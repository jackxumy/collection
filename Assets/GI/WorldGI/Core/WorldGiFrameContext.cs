using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace Collection.WorldGI
{
    /// <summary>
    /// Per-camera persistent RTHandle and matrix state for WorldGI.
    /// Zero per-frame managed allocations once allocated.
    /// </summary>
    internal sealed class WorldGiCameraState : IDisposable
    {
        public const int HiZMipCount = 4;
        public const int FarTraceStride = 3;

        public Camera Camera;
        public int LastUsedFrame = -100;
        public int FrameIndex;
        public int LightingRevision;

        public int Width;
        public int Height;
        public Vector4 NearGrid { get; private set; }

        // Hi-Z depth pyramid (mip 0 = full-res raw depth, mips 1..3 downsampled).
        public RTHandle HiZDepth;

        // Raw current-frame SSILVB outputs:
        // NearBounceRaw: RGB = irradiance / PI, A = visibility V
        // BentNormalRaw: RGB = world-space bent normal, A = raw depth
        public RTHandle NearBounceRaw;
        public RTHandle BentNormalRaw;

        // Temporally stabilized ping-pong buffers:
        // TemporalBounce[i]: RGB = stabilized irradiance / PI, A = stabilized visibility V
        // TemporalGeo[i]: RG = oct-encoded world normal, B = raw depth, A = history confidence/length
        // VisibilityTex: R = stabilized visibility V (bound directly to URP _ScreenSpaceOcclusionTexture)
        public readonly RTHandle[] TemporalBounce = new RTHandle[2];
        public readonly RTHandle[] TemporalGeo = new RTHandle[2];
        public RTHandle VisibilityTex;

        // Previous-frame full lit opaque radiance capture (post-specular, soft-clamped)
        // shared by next-frame near-field SSILVB and screen-space reflections (so metals reflect lit).
        public RTHandle PreviousRadiance;

        // Far diffuse irradiance and validity mask on a lower-frequency grid (raw + filtered).
        public RTHandle FarIrradianceRaw;
        public RTHandle FarIrradiance;

        // Half-resolution Specular GI (Hi-Z SSR + Voxel Fallback) ping-pong textures.
        public RTHandle SpecularRaw;
        public readonly RTHandle[] SpecularHistory = new RTHandle[2];
        public bool SpecularHistoryValid;
        public int SpecularGeometryRevision;

        // Optional ForwardOnly albedo capture for non-GBuffer materials (e.g. LtcAreaLit)
        public RTHandle ForwardAlbedo;
        public RTHandle ForwardCaptureDepth;

        public int WriteIndex;
        public bool HistoryValid;
        public bool RadianceValid;

        public Matrix4x4 PrevViewProj = Matrix4x4.identity;
        public Matrix4x4 PrevInvViewProj = Matrix4x4.identity;
        public Vector3 PrevCameraPosition;

        public int ReadIndex => 1 - WriteIndex;

        public bool EnsureResources(in RenderTextureDescriptor cameraDescriptor, bool needForwardAlbedo)
        {
            int width = Mathf.Max(1, cameraDescriptor.width);
            int height = Mathf.Max(1, cameraDescriptor.height);
            bool resized = (width != Width || height != Height);
            Width = width;
            Height = height;

            var colorDesc = cameraDescriptor;
            colorDesc.msaaSamples = 1;
            colorDesc.bindMS = false;
            colorDesc.depthBufferBits = 0;
            colorDesc.useMipMap = false;
            colorDesc.autoGenerateMips = false;
            colorDesc.enableRandomWrite = true;
            colorDesc.graphicsFormat = GraphicsFormat.R16G16B16A16_SFloat;

            for (int i = 0; i < 2; i++)
            {
                resized |= RenderingUtils.ReAllocateIfNeeded(ref TemporalBounce[i], colorDesc,
                    FilterMode.Bilinear, TextureWrapMode.Clamp, name: i == 0 ? "_WorldGiTemporalBounce0" : "_WorldGiTemporalBounce1");
                resized |= RenderingUtils.ReAllocateIfNeeded(ref TemporalGeo[i], colorDesc,
                    FilterMode.Point, TextureWrapMode.Clamp, name: i == 0 ? "_WorldGiTemporalGeo0" : "_WorldGiTemporalGeo1");
            }

            var visDesc = colorDesc;
            visDesc.graphicsFormat = GraphicsFormat.R16_SFloat;
            resized |= RenderingUtils.ReAllocateIfNeeded(ref VisibilityTex, visDesc,
                FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_WorldGiVisibility");

            var radianceDesc = colorDesc;
            radianceDesc.enableRandomWrite = false;
            resized |= RenderingUtils.ReAllocateIfNeeded(ref PreviousRadiance, radianceDesc,
                FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_WorldGiPrevRadiance");

            var hizDesc = cameraDescriptor;
            hizDesc.msaaSamples = 1;
            hizDesc.bindMS = false;
            hizDesc.depthBufferBits = 0;
            hizDesc.useMipMap = true;
            hizDesc.autoGenerateMips = false;
            hizDesc.mipCount = HiZMipCount;
            hizDesc.enableRandomWrite = true;
            hizDesc.graphicsFormat = GraphicsFormat.R32_SFloat;
            resized |= RenderingUtils.ReAllocateIfNeeded(ref HiZDepth, hizDesc,
                FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiHiZDepth");

            var halfDesc = colorDesc;
            halfDesc.width = Mathf.Max(1, (width + 1) / 2);
            halfDesc.height = Mathf.Max(1, (height + 1) / 2);
            // Keep contact and bounce gather at half resolution (never 1/3 or 1/4)
            // to prevent coarse 3-4px edge wobble and blur during camera motion.
            const int nearStride = 2;
            var nearDesc = colorDesc;
            nearDesc.width = (width + nearStride - 1) / nearStride;
            nearDesc.height = (height + nearStride - 1) / nearStride;
            NearGrid = new Vector4(nearDesc.width, nearDesc.height, nearStride, nearStride / 2);
            resized |= RenderingUtils.ReAllocateIfNeeded(ref NearBounceRaw, nearDesc,
                FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiNearBounceRaw");
            resized |= RenderingUtils.ReAllocateIfNeeded(ref BentNormalRaw, nearDesc,
                FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiBentNormalRaw");

            var farDesc = colorDesc;
            farDesc.width = (width + FarTraceStride - 1) / FarTraceStride;
            farDesc.height = (height + FarTraceStride - 1) / FarTraceStride;
            resized |= RenderingUtils.ReAllocateIfNeeded(ref FarIrradianceRaw, farDesc,
                FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiFarIrradianceRaw");
            resized |= RenderingUtils.ReAllocateIfNeeded(ref FarIrradiance, farDesc,
                FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiFarIrradiance");
            resized |= RenderingUtils.ReAllocateIfNeeded(ref SpecularRaw, halfDesc,
                FilterMode.Bilinear, TextureWrapMode.Clamp, name: "_WorldGiSpecularRaw");
            for (int i = 0; i < SpecularHistory.Length; i++)
            {
                resized |= RenderingUtils.ReAllocateIfNeeded(ref SpecularHistory[i], halfDesc,
                    FilterMode.Point, TextureWrapMode.Clamp, name: i == 0 ? "_WorldGiSpecular0" : "_WorldGiSpecular1");
            }

            if (needForwardAlbedo)
            {
                var albedoDesc = colorDesc;
                albedoDesc.enableRandomWrite = false;
                RenderingUtils.ReAllocateIfNeeded(ref ForwardAlbedo, albedoDesc,
                    FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiForwardAlbedo");

                var depthDesc = cameraDescriptor;
                depthDesc.msaaSamples = 1;
                depthDesc.bindMS = false;
                depthDesc.graphicsFormat = GraphicsFormat.None;
                depthDesc.depthStencilFormat = SystemInfo.GetGraphicsFormat(DefaultFormat.DepthStencil);
                RenderingUtils.ReAllocateIfNeeded(ref ForwardCaptureDepth, depthDesc,
                    FilterMode.Point, TextureWrapMode.Clamp, name: "_WorldGiForwardCaptureDepth");
            }

            if (resized)
            {
                HistoryValid = false;
                RadianceValid = false;
                SpecularHistoryValid = false;
            }

            return resized;
        }

        public void AdvanceFrame(in Matrix4x4 viewProj, in Vector3 cameraPosition)
        {
            PrevViewProj = viewProj;
            PrevInvViewProj = viewProj.inverse;
            PrevCameraPosition = cameraPosition;
            WriteIndex = 1 - WriteIndex;
            FrameIndex++;
            LastUsedFrame = Time.frameCount;
            HistoryValid = true;
        }

        public void Dispose()
        {
            HiZDepth?.Release();
            NearBounceRaw?.Release();
            BentNormalRaw?.Release();
            VisibilityTex?.Release();
            FarIrradianceRaw?.Release();
            FarIrradiance?.Release();
            SpecularRaw?.Release();
            for (int i = 0; i < SpecularHistory.Length; i++)
            {
                SpecularHistory[i]?.Release();
                SpecularHistory[i] = null;
            }
            PreviousRadiance?.Release();
            ForwardAlbedo?.Release();
            ForwardCaptureDepth?.Release();
            for (int i = 0; i < 2; i++)
            {
                TemporalBounce[i]?.Release();
                TemporalGeo[i]?.Release();
                TemporalBounce[i] = null;
                TemporalGeo[i] = null;
            }
            HiZDepth = null;
            NearBounceRaw = null;
            BentNormalRaw = null;
            VisibilityTex = null;
            FarIrradianceRaw = null;
            FarIrradiance = null;
            SpecularRaw = null;
            SpecularHistoryValid = false;
            PreviousRadiance = null;
            ForwardAlbedo = null;
            ForwardCaptureDepth = null;
            HistoryValid = false;
            RadianceValid = false;
        }
    }

    /// <summary>
    /// Manages per-camera WorldGiCameraState lifetimes without per-frame GC allocations.
    /// </summary>
    internal sealed class WorldGiStatePool : IDisposable
    {
        private readonly Dictionary<int, WorldGiCameraState> states = new Dictionary<int, WorldGiCameraState>(4);
        private readonly List<int> staleKeys = new List<int>(4);

        public WorldGiCameraState GetOrCreate(Camera camera)
        {
            int now = Time.frameCount;
            staleKeys.Clear();
            foreach (var kv in states)
            {
                if (!kv.Value.Camera || now - kv.Value.LastUsedFrame > 180)
                    staleKeys.Add(kv.Key);
            }
            for (int i = 0; i < staleKeys.Count; i++)
            {
                int key = staleKeys[i];
                states[key].Dispose();
                states.Remove(key);
            }

            int id = camera.GetInstanceID();
            if (!states.TryGetValue(id, out var state))
            {
                state = new WorldGiCameraState { Camera = camera };
                states.Add(id, state);
            }
            return state;
        }

        public void Dispose()
        {
            foreach (var state in states.Values)
                state.Dispose();
            states.Clear();
            staleKeys.Clear();
        }
    }
}
