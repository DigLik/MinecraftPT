#pragma once

// Indirect-диспатчи раскладываются в 2D: maxComputeWorkGroupCount[0] гарантирован лишь 65535,
// а в нативном 4K лучей больше, чем 65535 * 64
static const uint WAVEFRONT_GROUP_SIZE = 64;
static const uint WAVEFRONT_GROUPS_PER_ROW = 1024;

uint3 WavefrontDispatchArgs(uint itemCount)
{
    uint groups = (itemCount + WAVEFRONT_GROUP_SIZE - 1) / WAVEFRONT_GROUP_SIZE;
    if (groups == 0) return uint3(0, 0, 0);
    return uint3(min(groups, WAVEFRONT_GROUPS_PER_ROW), (groups + WAVEFRONT_GROUPS_PER_ROW - 1) / WAVEFRONT_GROUPS_PER_ROW, 1);
}

// Индекс сэмпла для генераторов случайных чисел: у каждого прохода SPP свои последовательности.
// При SPP = 1 совпадает с номером кадра
uint WavefrontSampleSeed(uint frameCount, uint samplesPerPixel, uint sampleIndex)
{
    return frameCount * max(samplesPerPixel, 1u) + sampleIndex;
}

uint WavefrontLinearIndex(uint3 dispatchThreadId)
{
    return dispatchThreadId.y * (WAVEFRONT_GROUPS_PER_ROW * WAVEFRONT_GROUP_SIZE) + dispatchThreadId.x;
}

// Выровненная структура активного луча в очереди (ровно 32 байта)
struct CompactRay
{
    float3 Origin;        // 0..11B (12B, FP32)
    uint PixelCoord;      // 12..15B (4B)
    half3 Direction;      // 16..21B (6B, FP16)
    half PrevMisWeight;   // 22..23B (2B, FP16): предвычисленный в FP32 вес MIS (0..1) для диска солнца
    half3 Throughput;     // 24..29B (6B, FP16)
    uint16_t PackedFlags; // 30..31B (2B)
};

// Состояние первичного попадания пикселя, из которого каждый проход SPP порождает свой непрямой путь (ровно 64 байта:
// из-за float3 шаг массива в storage buffer должен быть кратен 16)
struct PrimaryPathState
{
    float3 Origin;          // 0..11B  точка порождения луча (уже смещённая по геометрической нормали)
    uint Frame;             // 12..15B кадр, в котором записано состояние (устаревшие пиксели пропускаются)
    half3 Normal;           // 16..21B
    half Roughness;         // 22..23B
    half3 F0;               // 24..29B
    half Metallic;          // 30..31B
    half3 DiffuseAlbedo;    // 32..37B
    half SpecProbability;   // 38..39B
    half3 GlassThroughput;  // 40..45B
    uint16_t InsideMedium;  // 46..47B
    half3 ViewDir;          // 48..53B
    uint16_t Flags;         // 54..55B: bit 0 = isTransparentPixel (glass/water)
    half3 NoGlassScale;     // 56..61B: коэффициент восстановления ColorBeforeTransparency (1,1,1 для opaque; 0 при TIR)
    uint16_t Pad;           // 62..63B
};

// Выровненная структура результата пересечения луча (ровно 16 байт)
struct HitRecord
{
    float HitDistance;    // 0..3B (4B)
    uint InstanceAndGeomId; // 4..7B (4B)
    uint PrimitiveId;     // 8..11B (4B)
    uint PackedBary;      // 12..15B (4B)
};

// Выровненная структура теневого луча Next Event Estimation (ровно 32 байта)
struct ShadowRay
{
    float3 Origin;        // 0..11B (12B, FP32)
    uint PixelCoord;      // 12..15B (4B)
    half3 Direction;      // 16..21B (6B, FP16)
    half TMax;            // 22..23B (2B, FP16)
    half3 Radiance;       // 24..29B (6B, FP16)
    uint16_t Pad;         // 30..31B (2B): bit 0 = isSpecular, bits 1..8 = curMedium (0..255)
};

// Структура аргументов косвенной диспетчеризации и атомарных счетчиков (1 КБ)
struct WavefrontCounters
{
    // Аргументы для vkCmdDispatchIndirect
    uint IntersectGroupX;
    uint IntersectGroupY; // = 1
    uint IntersectGroupZ; // = 1
    uint SampleIndex;     // Номер текущего прохода SPP (пишется хостом перед каждым проходом)

    uint OpaqueGroupX;
    uint OpaqueGroupY;    // = 1
    uint OpaqueGroupZ;    // = 1
    uint Pad1;

    uint GlassGroupX;
    uint GlassGroupY;     // = 1
    uint GlassGroupZ;     // = 1
    uint Pad2;

    uint ShadowGroupX;
    uint ShadowGroupY;    // = 1
    uint ShadowGroupZ;    // = 1
    uint Pad3;

    // Атомарные счетчики элементов в очередях
    uint ActiveRayCount;
    uint NextRayCount;
    uint OpaqueCount;
    uint GlassCount;
    uint ShadowCount;
    uint MissCount;
};
