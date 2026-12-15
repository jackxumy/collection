using UnityEngine;

// The room and the adjoining hallway share a fixed, world-aligned volume.
// Only geometry, reflectance and visibility are precomputed. No light is baked into the links.
public static class RoomTransportLayout
{
    public const uint Magic = 0x54474952;
    public const int Version = 1;
    public const string Resource = "ClassroomTransport";
    public const int Width = 384, Height = 128, Depth = 352;
    public const float Cell = .025f;
    public static readonly Vector3 Min = new Vector3(-3.85f, -.1f, -3.8f);
    public const int X = 24, Y = 8, Z = 21;
    public const int ProbeCount = X * Y * Z;
    public static readonly Vector3 Origin = new Vector3(-3.36f, .16f, -3.2f);
    public static readonly Vector3 Spacing = new Vector3(.372f, .37f, .385f);
    public const int Rays = 256;
    public const int Links = 32;
    public const int OccupancyWords = Width * Height * Depth / 32;
    public const int HeaderWords = 12;
#if UNITY_EDITOR
    public static int Revision { get; private set; }
    public static void Invalidate() => Revision++;
#endif
    public static Vector3 ProbePosition(int i) => Origin + Vector3.Scale(Spacing,
        new Vector3(i % X, (i / X) % Y, i / (X * Y)));
    public static Vector3 ProbeDirection(int ray)
    {
        float y = 1 - 2 * (ray + .5f) / Rays;
        float r = Mathf.Sqrt(1 - y * y);
        return new Vector3(Mathf.Cos(ray * 2.39996323f) * r, y, Mathf.Sin(ray * 2.39996323f) * r);
    }
}
