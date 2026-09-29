#include "common.slang"
#include "water.slang"
#include "wavefront_structs.slang"

// Set 0: Scene, Constants & Textures
[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereParams> atmo : register(b1, space0);
ConstantBuffer<Camera> cam : register(b2, space0);

[[vk::binding(3, 0)]]
Texture2DArray TexArray;

[[vk::binding(3, 0)]]
SamplerState TexArray_sampler;

[[vk::combinedImageSampler]]
[[vk::binding(22, 0)]]
Texture2DArray StbnTexArray;

StructuredBuffer<InstanceData> instances : register(t4, space0);
StructuredBuffer<MaterialData> materials : register(t5, space0);

// Set 1: Wavefront Queues
[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(1, 1)]] StructuredBuffer<CompactRay> inRayQueue;
[[vk::binding(2, 1)]] RWStructuredBuffer<CompactRay> outNextRayQueue;
[[vk::binding(3, 1)]] StructuredBuffer<HitRecord> hitRecords;
[[vk::binding(5, 1)]] StructuredBuffer<uint> glassQueue;

// Удерживает возмущённую нормаль воды в полусфере геометрической грани,
// чтобы отражение/преломление на пологих углах не уходило под поверхность.
float3 ClampNormalForGrazingRay(float3 shadingNormal, float3 gN, float3 rayDir)
{
    float3 N = (dot(shadingNormal, gN) < 0.0) ? -shadingNormal : shadingNormal;
    for (int iter = 0; iter < 3; ++iter)
    {
        float3 r = reflect(rayDir, N);
        if (dot(-rayDir, N) > 0.01 && dot(r, gN) > 0.001)
        {
            return N;
        }
        N = normalize(lerp(N, gN, 0.5));
    }
    float3 rFinal = reflect(rayDir, N);
    return (dot(-rayDir, N) > 0.01 && dot(rFinal, gN) > 0.001) ? N : gN;
}

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint idx = WavefrontLinearIndex(id);
    if (idx >= counters[0].GlassCount) return;

    uint rayIdx = glassQueue[idx];
    HitRecord hit = hitRecords[rayIdx];
    CompactRay rayData = inRayQueue[rayIdx];
    uint2 pixelCoord = uint2(rayData.PixelCoord & 0xFFFF, rayData.PixelCoord >> 16);

    uint instId = hit.InstanceAndGeomId & 0x00FFFFFF;
    uint geomIdx = hit.InstanceAndGeomId >> 24;
    InstanceData inst = instances[instId];
    uint baseIndex = inst.IndexOffset + ((geomIdx > 0) ? inst.OpaqueIndexCount : 0) + (hit.PrimitiveId * 3);

    vk::BufferPointer<Indices> inds = vk::BufferPointer<Indices>(inst.IndexAddress);
    vk::BufferPointer<Vertices> verts = vk::BufferPointer<Vertices>(inst.VertexAddress);

    uint i0 = uint(inds.Get().i[baseIndex + 0]);
    uint i1 = uint(inds.Get().i[baseIndex + 1]);
    uint i2 = uint(inds.Get().i[baseIndex + 2]);

    ChunkVertex v0 = verts.Get().v[inst.VertexOffset + i0];
    ChunkVertex v1 = verts.Get().v[inst.VertexOffset + i1];
    ChunkVertex v2 = verts.Get().v[inst.VertexOffset + i2];

    float3 p0 = float3(v0.x, v0.y, v0.z);
    float3 p1 = float3(v1.x, v1.y, v1.z);
    float3 p2 = float3(v2.x, v2.y, v2.z);

    float3 geomNormal = normalize(cross(p1 - p0, p2 - p0));
    float3 rayDir = normalize(float3(rayData.Direction));
    float3 hitPos = rayData.Origin + rayDir * hit.HitDistance;

    float u = float(hit.PackedBary & 0xFFFF) / 65535.0;
    float v = float(hit.PackedBary >> 16) / 65535.0;
    float3 bary = float3(1.0 - u - v, u, v);

    float2 uvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
    float2 uv0 = uvs[(uint(v0.packedData) >> 8) & 0x3];
    float2 uv1 = uvs[(uint(v1.packedData) >> 8) & 0x3];
    float2 uv2 = uvs[(uint(v2.packedData) >> 8) & 0x3];
    float2 uv = uv0 * bary.x + uv1 * bary.y + uv2 * bary.z;

    int texIndex = int(v0.packedData & 0xFF);
    MaterialData mat = materials[texIndex];
    bool isWater = (mat.Type == 2.0) && ((mat.Pad & 1u) != 0u);

    float3 throughput = float3(rayData.Throughput);
    uint curMedium = (rayData.PackedFlags >> 9) & 0xFF;

    // Применение закона Бера-Ламбера на пройденном отрезке внутри текущей среды
    if (curMedium > 0)
    {
        float3 absorption = float3(materials[curMedium].AbsorptionRGB);
        throughput *= exp(-absorption * hit.HitDistance);
    }

    uint bounce = rayData.PackedFlags & 0xFF;
    if (bounce >= 8) return;

    bool geomEntering = (dot(rayDir, geomNormal) < 0.0);
    float3 gN = geomEntering ? geomNormal : -geomNormal;
    bool isInsideCurMedium = (curMedium == (uint)texIndex);
    bool entering = !isInsideCurMedium && geomEntering;
    bool exiting = isInsideCurMedium && !geomEntering;

    float3 nextDir;
    float3 nextOrigin;
    uint nextMedium = curMedium;

    // Уже внутри этой же среды встретили входную грань — пропускаем без искажения среды
    if (isInsideCurMedium && geomEntering)
    {
        nextDir = rayDir;
        nextOrigin = hitPos - gN * 0.0012 + nextDir * 0.0004;
    }
    else
    {
        float3 shadingNormal = geomNormal;
        if (isWater)
        {
            float camDist = length(hitPos - cam.LocalPosition);
            shadingNormal = PerturbWaterNormal(hitPos, geomNormal, cam.ChunkPosition, cam.Time, camDist, -rayDir, atmo);
        }
        float3 N = isWater ? ClampNormalForGrazingRay(shadingNormal, gN, rayDir) : gN;

        float matIor = (float(mat.Ior) > 1.0) ? float(mat.Ior) : (isWater ? 1.333 : 1.5);
        float n1 = (curMedium > 0) ? float(materials[curMedium].Ior) : (geomEntering ? 1.0 : matIor);
        if (n1 <= 0.0) n1 = 1.0;
        float n2 = entering ? matIor : (exiting ? 1.0 : (geomEntering ? matIor : 1.0));

        float eta = n1 / n2;
        float cosTheta = saturate(dot(-rayDir, N));
        float F = EvalDielectricFresnel(cosTheta, n1, n2);

        float3 refrDir = refract(rayDir, N, eta);
        bool totalInternalReflection = (dot(refrDir, refrDir) < 0.01);

        uint sampleSeed = WavefrontSampleSeed(cam.FrameCount, cam.SamplesPerPixel, counters[0].SampleIndex);
        float fresnelRand = SampleSTBN1D(StbnTexArray, pixelCoord, sampleSeed, 3, (int)bounce + 1, 2u);
        bool doReflect = totalInternalReflection || (fresnelRand < F);

        if (!doReflect)
        {
            nextDir = normalize(refrDir);
            if (dot(nextDir, gN) > -0.001)
            {
                doReflect = true;
            }
        }

        if (doReflect)
        {
            nextDir = reflect(rayDir, N);
            nextOrigin = hitPos + gN * 0.0012 + nextDir * 0.0004;
            nextMedium = curMedium;
        }
        else
        {
            // Тонирование непоглощающего стекла (вода поглощает по закону Бера-Ламбера)
            float3 absRgb = float3(mat.AbsorptionRGB);
            if (entering && (absRgb.r + absRgb.g + absRgb.b) <= 0.05)
            {
                float4 texColor = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(texIndex)), 0.0);
                float3 linearTint = pow(texColor.rgb, 2.2);
                throughput *= lerp(float3(1.0, 1.0, 1.0), linearTint, max(texColor.a, 0.25));
            }
            nextOrigin = hitPos - gN * 0.0012 + nextDir * 0.0004;
            nextMedium = entering ? (uint)texIndex : (exiting ? 0u : curMedium);
        }
    }

    throughput = min(throughput, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
    if (max(throughput.r, max(throughput.g, throughput.b)) <= 1e-5) return;

    uint nextSlot;
    InterlockedAdd(counters[0].NextRayCount, 1, nextSlot);

    CompactRay nextRay;
    nextRay.Origin = nextOrigin;
    nextRay.PixelCoord = rayData.PixelCoord;
    nextRay.Direction = (half3)nextDir;
    // Сохраняем PrevMisWeight от предыдущего отскока: нет двойного счёта солнца и fireflies на диффузных лучах
    nextRay.PrevMisWeight = rayData.PrevMisWeight;
    nextRay.Throughput = (half3)throughput;
    nextRay.PackedFlags = (uint16_t)((bounce + 1) | (rayData.PackedFlags & 0x100) | ((nextMedium & 0xFF) << 9));
    outNextRayQueue[nextSlot] = nextRay;
}
