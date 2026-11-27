#ifndef ISLAND_TERRAIN_HEIGHT_INCLUDED
#define ISLAND_TERRAIN_HEIGHT_INCLUDED
float TerrainTriangleHeight(float2 uv)
{
    int last = (int)_IslandTerrainLevels.z;
    float2 grid = uv * last;
    int2 cell = min(int2(grid), last - 1);
    float2 f = grid - cell;
    float a = _IslandTerrainField.Load(int3(cell,0)).r;
    float b = _IslandTerrainField.Load(int3(cell + int2(1, 0),0)).r;
    float c = _IslandTerrainField.Load(int3(cell + int2(0, 1),0)).r;
    float d = _IslandTerrainField.Load(int3(cell + int2(1, 1),0)).r;
    float plane = a + f.x * (b - a) + f.y * (c - a);
    float twist = d - b - c + a;
    // The conservative envelope covers either terrain triangle diagonal.
    float height = plane + max(min(f.x, f.y) * twist, max(0.0, f.x + f.y - 1.0) * twist);
    return height * _IslandTerrainLevels.y + _IslandTerrainLevels.x;
}
#endif
