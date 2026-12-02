#ifndef COLLECTION_CLUSTER_COMMON
#define COLLECTION_CLUSTER_COMMON

// GPU-driven cluster geometry (Nanite-style meshlets). Draws are issued with RenderPrimitivesIndirect:
// SV_InstanceID indexes this material's slice of the visible list, SV_VertexID / 3 the cluster triangle.
struct ClusterData
{
    uint triangleStart;  // into _ClusterTriangles
    uint triangleCount;  // <= CLUSTER_TRIANGLES
    uint vertexBase;     // added to the local indices
    uint pad;
    float4 sphere;       // mesh-space bounding sphere
    float4 cone;         // mesh-space normal cone axis (xyz) and cos(cutoff) (w); w > 1 disables cone culling
};

struct ClusterItem
{
    uint cluster;
    uint instance;
    uint bucket;
    uint pad;
};

struct ClusterInstance
{
    float4x4 localToWorld;
    float4x4 normalToWorld; // inverse transpose in the upper 3x3; [3][3] holds the determinant sign
};

#define CLUSTER_TRIANGLES 128

StructuredBuffer<ClusterData> _Clusters;
StructuredBuffer<ClusterItem> _ClusterItems;
StructuredBuffer<ClusterInstance> _ClusterInstances;
StructuredBuffer<uint3> _ClusterTriangles;
StructuredBuffer<float3> _ClusterPositions;
StructuredBuffer<float3> _ClusterNormals;
StructuredBuffer<float4> _ClusterTangents;
StructuredBuffer<float2> _ClusterUVs;
StructuredBuffer<uint> _ClusterVisible;
float _ClusterVisibleBase; // set with SetFloat: Unity stores material/property-block ints as floats

struct ClusterVertex
{
    bool valid;
    float3 positionWS;
    float3 normalWS;
    float4 tangentWS;
    float2 uv;
};

ClusterVertex FetchClusterVertex(uint vertexID, uint instanceID)
{
    ClusterVertex v = (ClusterVertex)0;
    ClusterItem item = _ClusterItems[_ClusterVisible[(uint)_ClusterVisibleBase + instanceID]];
    ClusterData cluster = _Clusters[item.cluster];
    uint triangleIndex = vertexID / 3;
    if (triangleIndex >= cluster.triangleCount)
        return v; // padding triangle: collapses to a degenerate point
    uint3 corners = _ClusterTriangles[cluster.triangleStart + triangleIndex];
    uint corner = vertexID - triangleIndex * 3;
    ClusterInstance instance = _ClusterInstances[item.instance];
    // Mirrored instances: restore the winding (Unity flips culling for negative scale on regular renderers).
    if (instance.normalToWorld[3][3] < 0.0)
        corners = corners.xzy;
    uint index = cluster.vertexBase + (corner == 0 ? corners.x : corner == 1 ? corners.y : corners.z);
    v.valid = true;
    v.positionWS = mul(instance.localToWorld, float4(_ClusterPositions[index], 1.0)).xyz;
    v.normalWS = normalize(mul((float3x3)instance.normalToWorld, _ClusterNormals[index]));
    float4 tangent = _ClusterTangents[index];
    v.tangentWS = float4(normalize(mul((float3x3)instance.localToWorld, tangent.xyz)), tangent.w * instance.normalToWorld[3][3]);
    v.uv = _ClusterUVs[index];
    return v;
}
#endif
