#ifndef COLLECTION_LTC_AREA_LIGHTING_INCLUDED
#define COLLECTION_LTC_AREA_LIGHTING_INCLUDED

// GGX fit parameterization from Heitz, Dupuy, Hill and Neubelt, SIGGRAPH 2016.
// https://eheitzresearch.wordpress.com/415-2/
#define LTC_MAX_LIGHTS 8
TEXTURE2D(_LtcMatrix);
TEXTURE2D(_LtcAmplitude);
SAMPLER(sampler_LtcMatrix);
float4 _LtcCenters[LTC_MAX_LIGHTS];
float4 _LtcRight[LTC_MAX_LIGHTS];
float4 _LtcUp[LTC_MAX_LIGHTS];
float4 _LtcRadiance[LTC_MAX_LIGHTS];
int _LtcAreaCount;

float LtcCosinePolygon(float3 vertices[4], float3x3 inverseLobe)
{
    float3 polygon[5];
    int count = 0;
    float3 previous = mul(inverseLobe, vertices[3]);
    UNITY_UNROLL
    for (int i = 0; i < 4; i++)
    {
        float3 current = mul(inverseLobe, vertices[i]);
        bool inFront = current.z > 0.0;
        if (inFront != (previous.z > 0.0))
            polygon[count++] = lerp(previous, current, previous.z / (previous.z - current.z));
        if (inFront)
            polygon[count++] = current;
        previous = current;
    }
    if (count < 3)
        return 0.0;

    float sum = 0.0;
    float3 last = polygon[count - 1];
    last *= rsqrt(max(dot(last, last), 1e-12));
    UNITY_LOOP
    for (int vertex = 0; vertex < count; vertex++)
    {
        float3 vertexDirection = polygon[vertex];
        vertexDirection *= rsqrt(max(dot(vertexDirection, vertexDirection), 1e-12));
        float3 edge = cross(last, vertexDirection);
        float sine = length(edge);
        sum += edge.z * atan2(sine, clamp(dot(last, vertexDirection), -1.0, 1.0)) / max(sine, 1e-6);
        last = vertexDirection;
    }
    return saturate(abs(sum) * (0.5 * INV_PI));
}

float3 LtcDirectLight(InputData inputData, SurfaceData surface)
{
    float3 normal = SafeNormalize((float3)inputData.normalWS);
    float3 view = SafeNormalize((float3)inputData.viewDirectionWS);
    float nDotV = saturate(dot(normal, view));
    float3 tangent = view - normal * dot(normal, view);
    if (dot(tangent, tangent) < 1e-7)
        tangent = cross(abs(normal.y) < 0.99 ? float3(0, 1, 0) : float3(1, 0, 0), normal);
    tangent = normalize(tangent);
    float3x3 toSurface = float3x3(tangent, cross(normal, tangent), normal);

    BRDFData brdf;
    InitializeBRDFData(surface, brdf);
    // Filter the GGX lobe before the LUT lookup. Thin bevels can span many
    // reflection directions in one pixel, especially at grazing angles.
    float3 dx = ddx(normal);
    float3 dy = ddy(normal);
    float variance = dot(dx, dx) + dot(dy, dy);
    float grazing = 1.0 - nDotV;
    float alpha2 = brdf.roughness2 + min(0.22, 0.45 * variance);
    float filteredRoughness = sqrt(sqrt(saturate(alpha2)));
    filteredRoughness = max(filteredRoughness, 0.38 * grazing * grazing);
    float2 uv = (float2(filteredRoughness, sqrt(1.0 - nDotV)) * 63.0 + 0.5) / 64.0;
    float4 fit = SAMPLE_TEXTURE2D_LOD(_LtcMatrix, sampler_LtcMatrix, uv, 0);
    float2 amplitude = SAMPLE_TEXTURE2D_LOD(_LtcAmplitude, sampler_LtcMatrix, uv, 0).rg;
    float d = exp(fit.y);
    float a = exp(fit.x) + fit.z * fit.w / d;
    float3x3 inverseLobe = float3x3(a, 0, fit.z, 0, 1, 0, fit.w, 0, d);
    float3 fresnel = brdf.specular * amplitude.x + (1.0 - brdf.specular) * amplitude.y;
    const float3x3 identity = float3x3(1, 0, 0, 0, 1, 0, 0, 0, 1);

    float3 result = 0.0;
    UNITY_LOOP
    for (int i = 0; i < _LtcAreaCount; i++)
    {
        float3 offset = _LtcCenters[i].xyz - inputData.positionWS;
        float range = _LtcCenters[i].w;
        float distanceSquared = dot(offset, offset);
        if (range > 0.0 && distanceSquared >= range * range)
            continue;
        float3 right = _LtcRight[i].xyz;
        float3 up = _LtcUp[i].xyz;
        if (dot(cross(right, up), offset) >= 0.0)
            continue;

        // An emitter entirely below the receiver cannot contribute even
        // if the transformed specular lobe crosses its own horizon.
        float top = dot(normal, offset) + abs(dot(normal, right)) + abs(dot(normal, up));
        if (top <= 0.0)
            continue;

        float3 vertices[4];
        vertices[0] = mul(toSurface, offset - right - up);
        vertices[1] = mul(toSurface, offset + right - up);
        vertices[2] = mul(toSurface, offset + right + up);
        vertices[3] = mul(toSurface, offset - right + up);
        float3 response = brdf.diffuse * LtcCosinePolygon(vertices, identity);
        #if !defined(_SPECULARHIGHLIGHTS_OFF)
        response += fresnel * LtcCosinePolygon(vertices, inverseLobe);
        #endif
        // The solid angle already falls with distance. Only finite lights need an edge fade.
        if (range > 0.0)
        {
            float rangeFactor = distanceSquared / (range * range);
            float attenuation = saturate(1.0 - rangeFactor * rangeFactor);
            response *= attenuation * attenuation;
        }
        result += response * _LtcRadiance[i].rgb;
    }
    return result;
}

// Full-resolution demodulated lighting produced by the dynamic GI before the opaque pass.
// _DynamicGIEnabled is a uniform branch, not a keyword: a keyword toggled inside the frame changed the shader
// variant (and its resource layout) between the submission of indirect draws and their execution.
// Diffuse holds irradiance / PI (multiply by diffuse albedo); specular holds the GGX-prefiltered incident radiance.
TEXTURE2D(_DynamicGIDiffuseFull);
TEXTURE2D(_DynamicGISpecularFull);
float _DynamicGIRoughReflections;
float _DynamicGIIntensity;
float _DynamicGIOnly;
float _DynamicGIEnabled;
float _GiReflectionOnly;
int _GiApplyBakedSky;
float3 _GiBakedSkyColor;
float _GiBakedSkyIntensity;
float _GiBakedSkyBlend;

half3 DynamicGIIndirect(InputData inputData, SurfaceData surfaceData)
{
    BRDFData brdf;
    InitializeBRDFData(surfaceData, brdf);
    float2 uv = inputData.normalizedScreenSpaceUV;
    half3 diffuse = SAMPLE_TEXTURE2D_LOD(_DynamicGIDiffuseFull, sampler_PointClamp, uv, 0).rgb;
    if (_GiApplyBakedSky != 0)
    {
        #if defined(LIGHTMAP_ON)
            diffuse += inputData.bakedGI * (_GiBakedSkyColor * _GiBakedSkyBlend);
        #else
            // Moving receivers keep the current environment probe.
            diffuse += inputData.bakedGI * (_GiBakedSkyIntensity * _GiBakedSkyBlend);
        #endif
    }
    half3 specular = 0;
    #if !defined(_ENVIRONMENTREFLECTIONS_OFF)
    if (_DynamicGIRoughReflections <= 0)
    {
        half3 r = reflect(-normalize(inputData.viewDirectionWS), normalize(inputData.normalWS));
        specular = GlossyEnvironmentReflection(r, inputData.positionWS, brdf.perceptualRoughness, 1.0h, uv);
    }
    else
        specular = SAMPLE_TEXTURE2D_LOD(_DynamicGISpecularFull, sampler_PointClamp, uv, 0).rgb;
    #endif
    if (_GiReflectionOnly > 0.5)
        diffuse = 0;
    half nv = saturate(dot(normalize(inputData.normalWS), normalize(inputData.viewDirectionWS)));
    #if defined(_ENVIRONMENTREFLECTIONS_OFF)
    specular = 0;
    #endif
    AmbientOcclusionFactor ao = CreateAmbientOcclusionFactor(uv, surfaceData.occlusion);
    return EnvironmentBRDF(brdf, diffuse, specular, Pow4(1.0 - nv)) * (ao.indirectAmbientOcclusion * _DynamicGIIntensity);
}

float _ClassroomNight;
float _ClassroomGiOff;
float _RoomBounce;
float _RoomHasField, _RoomView;
float4 _RoomSize;
TEXTURE2D(_RoomIndirect);
TEXTURE2D(_RoomSurface);
TEXTURE2D(_RoomNormals);
#include "../ClassRoom/RoomSample.hlsl"

// Reconstruct on the receiving plane, not across the silhouette of a chair or desk.
float3 RoomIrradiance(InputData inputData)
{
    float2 grid = inputData.normalizedScreenSpaceUV * _RoomSize.xy - .5;
    float2 t = frac(grid);
    int2 first = int2(floor(grid));
    float3 total = 0;
    float weight = 0;
    [unroll] for (int j=0;j<4;j++)
    {
        int2 corner = int2(j&1,j>>1);
        int2 cell = clamp(first+corner,0,int2(_RoomSize.xy)-1);
        float4 hit = LOAD_TEXTURE2D(_RoomSurface, cell);
        float3 n = LOAD_TEXTURE2D(_RoomNormals, cell).xyz;
        float3 delta = hit.xyz - inputData.positionWS;
        float2 bilinear = lerp(1-t,t,float2(corner));
        float w = bilinear.x*bilinear.y * saturate(3*dot(n,inputData.normalWS)-1.65)
                  * saturate(1-abs(dot(n,delta))*45) * saturate(1-dot(delta,delta)*40);
        total += w*LOAD_TEXTURE2D(_RoomIndirect, cell).rgb;
        weight += w;
    }
    // A thin pipe or desk leg may cover none of the four half-res samples.
    // Recover the world contribution at the actual fragment instead of a black halo.
    float3 value=total/max(.09,weight);
    UNITY_BRANCH
    if (weight<.2 && _RoomHasField>.5 && _RoomView!=2 && _RoomView!=5)
    {
        float3 fallback=ProbeIrradiance(inputData.positionWS,inputData.normalWS);
        value=lerp(fallback,value,smoothstep(.02,.2,weight));
    }
    return value;
}

half4 LtcUniversalFragmentPBR(InputData inputData, SurfaceData surfaceData)
{
    // Only attenuate the static daytime bake and environment reflections.
    // Realtime fixtures and the LTC strip remain independent.
    inputData.bakedGI *= lerp(1.0, half3(0.018, 0.032, 0.076), _ClassroomNight);
    surfaceData.occlusion *= lerp(1.0, 0.16, _ClassroomNight);
    bool giOff = _ClassroomGiOff > 0.5;
    bool overrideGI = !giOff && _DynamicGIEnabled > 0.5;
    half4 diagnostic = 0;
    if (overrideGI)
    {
        half3 indirect = DynamicGIIndirect(inputData, surfaceData);
        if (_DynamicGIOnly > 0.5)
            diagnostic = half4(indirect, 1.0);
        surfaceData.emission += indirect;
    }
    // The legacy full replacement path owns both diffuse and specular GI.
    half keepEnvironment = (giOff || overrideGI) ? 0 : 1;
    inputData.bakedGI *= keepEnvironment;
    surfaceData.occlusion *= keepEnvironment;
    #if defined(LIGHTMAP_ON)
    if (_DynamicGIEnabled <= 0.5 && _GiApplyBakedSky != 0)
        inputData.bakedGI *= _GiBakedSkyColor;
    #endif
    // Keep probe reflections and the baked room. Only inject local diffuse transport.
    if (_RoomBounce > 0 && !giOff && !overrideGI)
    {
        float3 indirect = RoomIrradiance(inputData);
        if (_RoomView > .5)
        {
            float gain=_RoomView==5 ? 1 : _RoomView==2 ? 64 : _RoomView==4 ? 48 : 12;
            diagnostic = half4(max(0,indirect) * gain,1);
        }
        // The solar delta is signed. Never remove the entire sky contribution.
        inputData.bakedGI += max(-.55*inputData.bakedGI, indirect*_RoomBounce);
    }
    if (diagnostic.a > 0)
        return diagnostic;
    if (_LtcAreaCount > 0)
        surfaceData.emission += LtcDirectLight(inputData, surfaceData);
    return UniversalFragmentPBR(inputData, surfaceData);
}

#endif
