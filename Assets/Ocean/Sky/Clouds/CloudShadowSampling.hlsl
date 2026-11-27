#ifndef SKY_CLOUD_SHADOW_SAMPLING_INCLUDED
#define SKY_CLOUD_SHADOW_SAMPLING_INCLUDED
#include "../SkyShaders/SkyRadiance.hlsl"
float4 _VoxelCloudLayer;
float _VoxelCloudsEnabled;
float4 _VoxelCloudShadowRegion;
float _VoxelCloudShadowValid;float _PlanetCloudShadowRange;
TEXTURE2D(_VoxelCloudShadowTexture); SAMPLER(sampler_VoxelCloudShadowTexture);

// Shared by surface sunlight and volumetric scattering. The texture stores
// transmission from cloud base toward the sun, in world-aligned XZ texels.
float CloudSunVisibility(float3 p)
{
    if(_VoxelCloudsEnabled<.5 || _VoxelCloudShadowValid<.5 || _VoxelSunDirection.y<=0 || p.y>=_VoxelCloudLayer.x) return 1;
    if(_PlanetCloudShadowRange>0 && distance(p,_WorldSpaceCameraPos)>_PlanetCloudShadowRange)return 1;
    float travel=(_VoxelCloudLayer.x-p.y)/max(_VoxelSunDirection.y,1e-4);
    float2 uv=(p.xz+_VoxelSunDirection.xz*travel-_VoxelCloudShadowRegion.xy)*_VoxelCloudShadowRegion.z;
    if(any(uv<0) || any(uv>1)) return 1;
    float edge=min(min(uv.x,uv.y),min(1-uv.x,1-uv.y));
    return lerp(1,SAMPLE_TEXTURE2D_LOD(_VoxelCloudShadowTexture,sampler_VoxelCloudShadowTexture,uv,0).r,smoothstep(0,.02,edge));
}
#endif
