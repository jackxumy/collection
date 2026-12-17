#ifndef SKY_CLOUD_SHADOW_SAMPLING_INCLUDED
#define SKY_CLOUD_SHADOW_SAMPLING_INCLUDED
#include "../SkyShaders/SkyRadiance.hlsl"
float4 _CollectionCloudLayer;
float _CollectionCloudsEnabled;
float4 _CollectionCloudShadowRegion;
float _CollectionCloudShadowValid;
TEXTURE2D(_CollectionCloudShadowTexture); SAMPLER(sampler_CollectionCloudShadowTexture);

// Shared by surface sunlight and volumetric scattering. The texture stores
// transmission from cloud base toward the sun, in world-aligned XZ texels.
float CloudSunVisibility(float3 p)
{
    if(_CollectionCloudsEnabled<.5 || _CollectionCloudShadowValid<.5 || _CollectionSunDirection.y<=0 || p.y>=_CollectionCloudLayer.x) return 1;
    float travel=(_CollectionCloudLayer.x-p.y)/max(_CollectionSunDirection.y,1e-4);
    float2 uv=(p.xz+_CollectionSunDirection.xz*travel-_CollectionCloudShadowRegion.xy)*_CollectionCloudShadowRegion.z;
    if(any(uv<0) || any(uv>1)) return 1;
    float edge=min(min(uv.x,uv.y),min(1-uv.x,1-uv.y));
    return lerp(1,SAMPLE_TEXTURE2D_LOD(_CollectionCloudShadowTexture,sampler_CollectionCloudShadowTexture,uv,0).r,smoothstep(0,.02,edge));
}
#endif
