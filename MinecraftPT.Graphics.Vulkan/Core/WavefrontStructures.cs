using System.Numerics;
using System.Runtime.InteropServices;

namespace MinecraftPT.Graphics.Vulkan.Core;

/// <summary>
/// Выровненная структура активного луча в очереди (ровно 32 байта).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct CompactRay
{
    public Vector3 Origin;        // 0..11B (12B)
    public uint PixelCoord;       // 12..15B (4B)
    public Half DirX;             // 16..17B (2B)
    public Half DirY;             // 18..19B (2B)
    public Half DirZ;             // 20..21B (2B)
    public Half PrevMisWeight;    // 22..23B (2B): предвычисленный в FP32 вес MIS (0..1) для диска солнца
    public Half ThroughputR;      // 24..25B (2B)
    public Half ThroughputG;      // 26..27B (2B)
    public Half ThroughputB;      // 28..29B (2B)
    public ushort PackedFlags;    // 30..31B (2B)
}

/// <summary>
/// Состояние первичного попадания пикселя для порождения непрямых путей на каждом проходе SPP (ровно 64 байта:
/// шаг массива со float3 в storage buffer должен быть кратен 16).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 64)]
public struct PrimaryPathState
{
    public Vector3 Origin;        // 0..11B
    public uint Frame;            // 12..15B
    public Half NormalX, NormalY, NormalZ, Roughness;                  // 16..23B
    public Half F0R, F0G, F0B, Metallic;                               // 24..31B
    public Half DiffuseR, DiffuseG, DiffuseB, SpecProbability;         // 32..39B
    public Half GlassR, GlassG, GlassB;                                // 40..45B
    public ushort InsideMedium;   // 46..47B
    public Half ViewX, ViewY, ViewZ;                                   // 48..53B
    public ushort Pad;            // 54..55B
    public ulong Pad2;            // 56..63B
}

/// <summary>
/// Выровненная структура результата пересечения луча (ровно 16 байт).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct HitRecord
{
    public float HitDistance;     // 0..3B (4B)
    public uint InstanceAndGeomId;// 4..7B (4B)
    public uint PrimitiveId;      // 8..11B (4B)
    public uint PackedBary;       // 12..15B (4B)
}

/// <summary>
/// Выровненная структура теневого луча Next Event Estimation (ровно 32 байта).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct ShadowRay
{
    public Vector3 Origin;        // 0..11B (12B)
    public uint PixelCoord;       // 12..15B (4B)
    public Half DirX;             // 16..17B (2B)
    public Half DirY;             // 18..19B (2B)
    public Half DirZ;             // 20..21B (2B)
    public Half TMax;             // 22..23B (2B)
    public Half RadianceR;        // 24..25B (2B)
    public Half RadianceG;        // 26..27B (2B)
    public Half RadianceB;        // 28..29B (2B)
    public ushort Pad;            // 30..31B (2B)
}

/// <summary>
/// Структура аргументов косвенной диспетчеризации и атомарных счетчиков (1 КБ).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 1024)]
public struct WavefrontCounters
{
    public uint IntersectGroupX;
    public uint IntersectGroupY;
    public uint IntersectGroupZ;
    public uint SampleIndex;

    public uint OpaqueGroupX;
    public uint OpaqueGroupY;
    public uint OpaqueGroupZ;
    public uint Pad1;

    public uint GlassGroupX;
    public uint GlassGroupY;
    public uint GlassGroupZ;
    public uint Pad2;

    public uint ShadowGroupX;
    public uint ShadowGroupY;
    public uint ShadowGroupZ;
    public uint Pad3;

    public uint ActiveRayCount;
    public uint NextRayCount;
    public uint OpaqueCount;
    public uint GlassCount;
    public uint ShadowCount;
    public uint MissCount;
}
