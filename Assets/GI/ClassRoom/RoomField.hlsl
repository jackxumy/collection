// Static room topology: header, patches (8 words), 1 bit/voxel occluders,
// cosine-weighted neighbour indices and first hits for spherical probe rays.
// Light colours, direction and transport are evaluated at runtime.
StructuredBuffer<uint> _Topology;
StructuredBuffer<float4> _Directions;
RWStructuredBuffer<uint> _FixtureVisibility;
RWStructuredBuffer<float2> _SunVisibility;
RWStructuredBuffer<float4> _Fixtures;
RWStructuredBuffer<float4> _Injected;
StructuredBuffer<float4> _Source;
StructuredBuffer<float4> _SubtractFirst;
StructuredBuffer<float4> _PreviousOrder;
RWStructuredBuffer<float4> _NextOrder;
RWTexture3D<float4> _FieldR;
RWTexture3D<float4> _FieldG;
RWTexture3D<float4> _FieldB;
RWTexture3D<float> _FieldConfidence;
float4 _Layout;             // number of patches, word offsets to occluders, links and probe hits
float4 _CellGrid;           // min.xyz and cells/metre
float4 _CellCount;
SamplerState sampler_LinearClamp;
#include "RoomSample.hlsl"
float4 _LampPos[11];        // 8 points, 3 quadrature points across the LTC emitter
float4 _LampColor[11];
float4 _PendantAxis[6];
TextureCube<float4> _Downlight;
SamplerState sampler_Downlight;
float4 _StripNormal;
float4 _SolarDir;           // to sun, shadow strength
float4 _SolarColor;         // linear, daylight factor in w
int _ProjectionMode;        // 0 = all orders, 1 = higher orders
float _SplitRange;

float3 PatchPosition(uint i)
{
    uint a = 12 + i * 8;
    return asfloat(uint3(_Topology[a], _Topology[a+1], _Topology[a+2]));
}
float3 PatchNormal(uint i)
{
    uint a = 16 + i * 8;
    return asfloat(uint3(_Topology[a], _Topology[a+1], _Topology[a+2]));
}
float3 Reflectance(uint i)
{
    uint packed = _Topology[15 + i * 8];
    return float3(packed & 255, (packed >> 8) & 255, (packed >> 16) & 255) / 255.0;
}

// March the fixed 25 mm occupancy lattice in dominant-axis increments.
// Limit finite shadow segments at the emitter, outside the bulb housing.
float Visible(float3 p, float3 n, float3 l, float distance)
{
    if (dot(n,l) <= 0) return 0;
    float3 f = (p - _CellGrid.xyz) * _CellGrid.w + n * 1.35;
    float stride = .83 / max(max(abs(l.x),abs(l.y)),abs(l.z));
    float3 stepDir = stride * l;
    uint steps = (uint)clamp(distance * _CellGrid.w / stride, 0, 464);
    [loop] for (uint s = 0; s < steps; s++, f += stepDir)
    {
        if (any(f < 0) || any(f >= _CellCount.xyz)) break;
        uint3 q = uint3(f);
        uint cell = q.x + (uint)_CellCount.x * (q.y + (uint)_CellCount.y * q.z);
        if ((_Topology[(uint)_Layout.y + (cell>>5)] & (1u << (cell&31u))) != 0) return 0;
    }
    return 1;
}

// Static occluders let us cache the expensive visibility terms independently of intensity/colour.
[numthreads(64,1,1)]
void TraceFixtures(uint id : SV_DispatchThreadID)
{
    if (id >= (uint)_Layout.x) return;
    float3 p = PatchPosition(id), n = PatchNormal(id);
    uint mask = 0;
    [loop] for (uint i = 0; i < 11; ++i)
    {
        float3 delta = _LampPos[i].xyz - p;
        float d = length(delta);
        if (d > .001 && d < _LampPos[i].w &&
            Visible(p,n,delta/d,d-(i<6 ? .21 : .065)) > 0)
            mask |= 1u << i;
    }
    _FixtureVisibility[id] = mask;
}

[numthreads(64,1,1)]
void TraceSun(uint id : SV_DispatchThreadID)
{
    if (id >= (uint)_Layout.x) return;
    float3 p = PatchPosition(id), n = PatchNormal(id);
    float3 reference = asfloat(uint3(_Topology[4],_Topology[5],_Topology[6]));
    _SunVisibility[id] = float2(Visible(p,n,_SolarDir.xyz,16),Visible(p,n,reference,16));
}

// Mixed sun already contributes to the authoring bake. Re-light only its estimated
// change. Sky portals stay in the bake. The eight realtime lamps and strip do not.
[numthreads(64,1,1)]
void Inject(uint id : SV_DispatchThreadID)
{
    if (id >= (uint)_Layout.x) return;
    float3 p = PatchPosition(id), n = PatchNormal(id);
    float3 direct = 0;
    uint mask = _FixtureVisibility[id];
    [unroll] for (uint i=0; i<11; ++i)
    {
        float3 v = _LampPos[i].xyz - p;
        float d2 = max(.0001,dot(v,v));
        float3 l = v * rsqrt(d2);
        float falloff = d2 / max(.001, _LampPos[i].w * _LampPos[i].w);
        float att = saturate(1 - falloff*falloff);
        float emitter = (i < 8) ? 1 : saturate(dot(-l,_StripNormal.xyz));
        if(i<6)
        {
            // The six authored cookies share an axially symmetric downlight profile.
            float4 axis=_PendantAxis[min(i,5u)];
            float z=dot(-l,axis.xyz);
            float3 uvw=float3(sqrt(saturate(1-z*z)),0,z);
            emitter=lerp(1,_Downlight.SampleLevel(sampler_Downlight,uvw,0).r,axis.w);
        }
        float shadow = (mask & (1u<<i)) ? 1 : 0;
        direct += _LampColor[i].rgb * (shadow * att*att * saturate(dot(n,l)) * emitter / max(.08,d2));
    }
    float3 refDir = asfloat(uint3(_Topology[4],_Topology[5],_Topology[6]));
    float3 refColor = asfloat(uint3(_Topology[8],_Topology[9],_Topology[10]));
    float2 vis = lerp(1, _SunVisibility[id], float2(_SolarDir.w,asfloat(_Topology[7])));
    float3 solar = _SolarColor.rgb * (vis.x * saturate(dot(n,_SolarDir.xyz))) -
                   refColor * (vis.y * saturate(dot(n,refDir)) * _SolarColor.w);
    // Softly compress outliers near point emitters without shifting hue.
    float3 outgoing = direct * Reflectance(id);
    outgoing /= 1 + max(outgoing.x,max(outgoing.y,outgoing.z)) * .16;
    // Diffuse scale calibrated for the authored lightmap and broad, static area
    // of the probe reconstruction. Keep the signed solar response independent.
    outgoing *= .42;
    _Fixtures[id] = float4(outgoing, 0);
    _Injected[id] = float4(outgoing + Reflectance(id)*solar, 0);
}

uint Link(uint start, uint index)
{
    uint pair = _Topology[start + index / 2];
    return (pair >> ((index & 1) * 16)) & 65535;
}

// Jacobi iteration on fixed cosine-distributed transfer links. Always add the
// direct source, never the last complete solution. Black/missed rays keep their weight.
[numthreads(64,1,1)]
void Propagate(uint id : SV_DispatchThreadID)
{
    if (id >= (uint)_Layout.x) return;
    float3 incoming = 0;
    [unroll] for (uint i=0;i<32;i++)
        incoming += _PreviousOrder[Link((uint)_Layout.z,id*32+i)].rgb;
    _NextOrder[id] = float4(_Source[id].rgb + Reflectance(id)*incoming*(1.0/32.0),0);
}

groupshared float4 reds[64], greens[64], blues[64];
groupshared uint hits[64];

// Four Fibonacci directions per thread, 256 directions per probe. Project to real
// first-order SH and convolve with the clamped cosine: irradiance / PI = L0 + 2 <L d>.n.
[numthreads(64,1,1)]
void ProjectField(uint3 group : SV_GroupID, uint tid : SV_GroupIndex)
{
    uint index = group.x + (uint)_RoomProbeCount.x * (group.y + (uint)_RoomProbeCount.y * group.z);
    float3 origin = _RoomProbeOrigin.xyz + group*_RoomProbeStep.xyz;
    float4 r=0,g=0,b=0;
    uint count=0;
    [unroll] for(uint k=0;k<4;k++)
    {
        uint j=tid+k*64;
        uint hit=Link((uint)_Layout.w,index*256+j);
        if(hit==0) continue;
        count++;
        float3 delta=PatchPosition(hit)-origin;
        float d=length(delta);
        // Only split the fixture contribution. Solar change and higher orders stay global.
        float nearShare = _SplitRange * (1-smoothstep(.2,1.55,d));
        float3 all=_PreviousOrder[hit].rgb;
        float3 primary=_SubtractFirst[hit].rgb;
        float3 c=all - primary * (_ProjectionMode==1 ? 1 : nearShare);
        float4 basis=float4(2*_Directions[j].xyz,1);
        r+=basis*c.r;g+=basis*c.g;b+=basis*c.b;
    }
    reds[tid]=r;greens[tid]=g;blues[tid]=b;hits[tid]=count;
    GroupMemoryBarrierWithGroupSync();
    [unroll] for(uint stride=32;stride>0;stride>>=1)
    {
        if(tid<stride)
        {
            reds[tid]+=reds[tid+stride]; greens[tid]+=greens[tid+stride];
            blues[tid]+=blues[tid+stride]; hits[tid]+=hits[tid+stride];
        }
        GroupMemoryBarrierWithGroupSync();
    }
    if(tid==0)
    {
        float confidence=smoothstep(20,116,float(hits[0]));
        _FieldR[group]=reds[0]*(confidence/256);
        _FieldG[group]=greens[0]*(confidence/256);
        _FieldB[group]=blues[0]*(confidence/256);
        _FieldConfidence[group]=confidence;
    }
}

