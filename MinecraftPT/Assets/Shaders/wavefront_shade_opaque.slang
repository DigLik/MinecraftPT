#include "common.slang"
#include "atmosphere.slang"
#include "clouds.slang"
#include "wavefront_structs.slang"

// Set 0: Scene & Constants
[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereParams> atmo : register(b1, space0);
ConstantBuffer<Camera> cam : register(b2, space0);

[[vk::binding(3, 0)]]
Texture2DArray TexArray;

[[vk::binding(3, 0)]]
SamplerState TexArray_sampler;

[[vk::binding(8, 0)]]
Texture2D<float4> TransmittanceLUT;

[[vk::binding(8, 0)]]
SamplerState TransmittanceLUT_sampler;

[[vk::binding(20, 0)]]
Texture2DArray NormalTexArray;

[[vk::binding(20, 0)]]
SamplerState NormalTexArray_sampler;

[[vk::binding(21, 0)]]
Texture2DArray SpecularTexArray;

[[vk::binding(21, 0)]]
SamplerState SpecularTexArray_sampler;

[[vk::combinedImageSampler]]
[[vk::binding(22, 0)]]
Texture2DArray StbnTexArray;

StructuredBuffer<InstanceData> instances : register(t4, space0);
StructuredBuffer<MaterialData> materials : register(t5, space0);

[[vk::image_format("rgba16f")]] RWTexture2D<float4> NoisyColorTarget : register(u6, space0);
[[vk::image_format("rgba16f")]] RWTexture2D<float4> ColorBeforeTransparencyTarget : register(u16, space0);

// Set 1: Wavefront Queues
[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(1, 1)]] StructuredBuffer<CompactRay> inRayQueue;
[[vk::binding(2, 1)]] RWStructuredBuffer<CompactRay> outNextRayQueue;
[[vk::binding(3, 1)]] StructuredBuffer<HitRecord> hitRecords;
[[vk::binding(4, 1)]] StructuredBuffer<uint> opaqueQueue;
[[vk::binding(6, 1)]] RWStructuredBuffer<ShadowRay> shadowQueue;
[[vk::binding(7, 1)]] StructuredBuffer<PrimaryPathState> primaryPathStates;

[shader("compute")]
[numthreads(64, 1, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint idx = WavefrontLinearIndex(id);
    if (idx >= counters[0].OpaqueCount) return;

    uint rayIdx = opaqueQueue[idx];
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

    float u = float(hit.PackedBary & 0xFFFF) / 65535.0;
    float v = float(hit.PackedBary >> 16) / 65535.0;
    float3 bary = float3(1.0 - u - v, u, v);

    float2 uvs[4] = { float2(0,0), float2(0,1), float2(1,1), float2(1,0) };
    float2 uv0 = uvs[(uint(v0.packedData) >> 8) & 0x3];
    float2 uv1 = uvs[(uint(v1.packedData) >> 8) & 0x3];
    float2 uv2 = uvs[(uint(v2.packedData) >> 8) & 0x3];
    float2 uv = uv0 * bary.x + uv1 * bary.y + uv2 * bary.z;

    uint pd = uint(v0.packedData);
    int texIndex = int(pd & 0xFF);
    uint tintType = (pd >> 10) & 0x3;
    uint overlayCode = (pd >> 12) & 0xF;
    int overlayTexIndex = overlayCode > 0 ? (int(overlayCode) - 1) : -1;

    float4 baseTint = float4(1.0, 1.0, 1.0, 1.0);
    float4 overTint = float4(1.0, 1.0, 1.0, 1.0);
    if (tintType == 1) baseTint = float4(145.0/255.0, 189.0/255.0, 89.0/255.0, 1.0);
    else if (tintType == 2) overTint = float4(145.0/255.0, 189.0/255.0, 89.0/255.0, 1.0);
    else if (tintType == 3) baseTint = float4(72.0/255.0, 181.0/255.0, 72.0/255.0, 1.0);

    float4 texColor = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(texIndex)), 0.0) * baseTint;
    if (overlayTexIndex >= 0) {
        float4 overlayTex = TexArray.SampleLevel(TexArray_sampler, float3(uv, float(overlayTexIndex)), 0.0);
        if (overlayTex.a > 0.5) texColor = overlayTex * overTint;
    }
    texColor.rgb = pow(texColor.rgb, 2.2);

    // Чтение LabPBR рельефа (Normal) без ветвлений
    float4 normData = NormalTexArray.SampleLevel(NormalTexArray_sampler, float3(uv, float(texIndex)), 0.0);
    float2 normXY = normData.rg * 2.0 - 1.0;
    float normZ = sqrt(saturate(1.0 - dot(normXY, normXY)));
    float3 t, b;
    BuildTriangleTBN(p0, p1, p2, uv0, uv1, uv2, geomNormal, t, b);
    float3 normal = normalize(t * normXY.x + b * normXY.y + geomNormal * normZ);
    if (dot(normal, geomNormal) < 0.2)
    {
        normal = normalize(normal + geomNormal * 0.5);
    }

    // Чтение LabPBR / oldPBR спекуляра (Specular)
    float4 specData = SpecularTexArray.SampleLevel(SpecularTexArray_sampler, float3(uv, float(texIndex)), 0.0);
    float roughness = clamp(1.0 - specData.r, 0.02, 1.0);
    float metallic = (specData.g >= 0.4) ? 1.0 : 0.0;
    float dielectricSpecF0 = (metallic < 0.5 && specData.g > 0.001) ? clamp(specData.g, 0.0, 0.25) : 0.04;

    // В oldPBR / vanilla-pbr: B = эмиссия. В LabPBR: A (1..254) = эмиссия, а 0 и 255 = отсутствие эмиссии.
    float emission = specData.b * 10.0;
    if (specData.a > 0.001 && specData.a < (254.5 / 255.0))
    {
        emission = max(emission, specData.a * 10.0);
    }

    float3 hitPos = rayData.Origin + float3(rayData.Direction) * hit.HitDistance;

    uint bounce = rayData.PackedFlags & 0xFF;
    bool isSpecular = (rayData.PackedFlags & 0x100) != 0;
    uint curMedium = (rayData.PackedFlags >> 9) & 0xFF;

    // Поглощение по закону Бера-Ламбера внутри среды
    float3 currentThroughput = float3(rayData.Throughput);
    if (curMedium > 0) {
        currentThroughput *= exp(-float3(materials[curMedium].AbsorptionRGB) * hit.HitDistance);
    }

    // Эмиссия поверхности
    if (emission > 0.0) {
        float3 emitColor = min(currentThroughput * texColor.rgb * emission, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
        float4 curr = NoisyColorTarget[pixelCoord];
        NoisyColorTarget[pixelCoord] = float4(min(curr.rgb + emitColor, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)), 1.0);

        uint2 launchDim;
        NoisyColorTarget.GetDimensions(launchDim.x, launchDim.y);
        PrimaryPathState pState = primaryPathStates[pixelCoord.y * launchDim.x + pixelCoord.x];
        float3 cbtEmit = ((pState.Flags & 1u) != 0u)
            ? min(emitColor * float3(pState.NoGlassScale), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance))
            : emitColor;
        float4 currCbt = ColorBeforeTransparencyTarget[pixelCoord];
        ColorBeforeTransparencyTarget[pixelCoord] = float4(min(currCbt.rgb + cbtEmit, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)), 1.0);
    }

    // Полноценный PBR с компенсацией многократного рассеяния GGX (Turquin / Fdez-Agüera)
    float3 V = -float3(rayData.Direction);
    float NdotV = max(dot(normal, V), 0.001);
    MaterialData hitMat = materials[texIndex];
    float r0 = (float(hitMat.Ior) > 1.0) ? pow((1.0 - float(hitMat.Ior)) / (1.0 + float(hitMat.Ior)), 2.0) : 0.04;
    float dielectricBase = max(r0, dielectricSpecF0);
    float3 f0 = lerp(float3(dielectricBase, dielectricBase, dielectricBase), texColor.rgb, metallic);
    half2 ab = EnvBRDFApproxLazarov(roughness, NdotV);
    float3 msScale = EvalGGXMultiScatterScale(f0, ab);
    float3 kD = EvalMultiScatterDiffuseWeight(f0, ab, metallic);
    float3 diffAlbedo = kD * texColor.rgb;
    float3 specAlbedo = saturate(EnvBRDFApprox(f0, roughness, NdotV) * msScale);
    float specLuma = max(specAlbedo.r, max(specAlbedo.g, specAlbedo.b));
    float diffLuma = max(diffAlbedo.r, max(diffAlbedo.g, diffAlbedo.b));
    float specProb = (metallic >= 0.5 || diffLuma < 1e-4) ? 1.0 : ((specLuma < 1e-4) ? 0.0 : clamp(specLuma / max(specLuma + diffLuma, 1e-4), 0.05, 0.95));

    uint sampleSeed = WavefrontSampleSeed(cam.FrameCount, cam.SamplesPerPixel, counters[0].SampleIndex);

    // Теневой луч к солнцу/луне (Next Event Estimation: диффузный + Cook-Torrance MS-GGX + честный MIS)
    float3 baseSunDir;
    float3 activeLightIrrad;
    GetActiveDirectLight(atmo, TransmittanceLUT, TransmittanceLUT_sampler, baseSunDir, activeLightIrrad);
    if (max(activeLightIrrad.r, max(activeLightIrrad.g, activeLightIrrad.b)) > 1e-5) {
        float2 sunRand = SampleSTBN2D(StbnTexArray, pixelCoord, sampleSeed, 2, (int)bounce + 1);
        float3 sunDir = SampleSunDirection(baseSunDir, sunRand, kSunAngularRadius);
        float geomNdotL = dot(geomNormal, sunDir);
        float NdotL = max(dot(normal, sunDir), 0.0);
        if (geomNdotL > 0.0001 && NdotL > 0.0) {
            float cloudShadow = ((atmo.CloudFlags & kCloudFlagShadows) != 0u)
                ? TraceCloudShadow(hitPos, cam.ChunkPosition, cam.Time, sunDir, atmo)
                : 1.0;
            if (cloudShadow > 0.0) {
                float3 diffuseBRDF = diffAlbedo / kPi;
                float3 specBRDF = EvalCookTorranceSpec(normal, V, sunDir, roughness, f0) * msScale;
                float pdfSpec = (specProb > 0.0) ? EvalGGXVNDFPdf(V, sunDir, normal, roughness) : 0.0;
                float pdfDiff = NdotL / kPi;
                float mixturePdf = specProb * pdfSpec + (1.0 - specProb) * pdfDiff;
                float wNee = MisPowerHeuristic(kSunPdf, mixturePdf);

                float3 directRadiance = min(currentThroughput * (diffuseBRDF + specBRDF) * ((activeLightIrrad * cloudShadow) * NdotL * wNee), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
                uint shadowSlot;
                InterlockedAdd(counters[0].ShadowCount, 1, shadowSlot);

                ShadowRay sRay;
                sRay.Origin = hitPos + geomNormal * 0.0012 + sunDir * 0.0004;
                sRay.PixelCoord = rayData.PixelCoord;
                sRay.Direction = (half3)sunDir;
                sRay.TMax = (half)10000.0;
                sRay.Radiance = (half3)directRadiance;
                sRay.Pad = (uint16_t)((isSpecular ? 1u : 0u) | ((curMedium & 0xFFu) << 1u));
                shadowQueue[shadowSlot] = sRay;
            }
        }
    }

    // Генерация следующего отскока: GGX VNDF / косинусоидальная полусфера + вероятностная Russian Roulette
    if (bounce < 8) {
        float matRand = SampleSTBN1D(StbnTexArray, pixelCoord, sampleSeed, 3, (int)bounce + 1, 2u);
        bool chooseSpec = (specProb > 0.0) && (matRand < specProb);

        float3 nextDir;
        float3 brdfWeight;
        if (chooseSpec) {
            float2 specRand = SampleSTBN2D(StbnTexArray, pixelCoord, sampleSeed, 1, (int)bounce + 1);
            float3 H = SampleGGXVNDF(V, normal, roughness, specRand);
            nextDir = reflect(-V, H);
            brdfWeight = (EvalGGXVNDFWeight(V, nextDir, H, normal, roughness, f0) * msScale) / specProb;
        } else {
            float2 diffRand = SampleSTBN2D(StbnTexArray, pixelCoord, sampleSeed, 0, (int)bounce + 1);
            nextDir = SampleCosineHemisphere(normal, diffRand);
            brdfWeight = diffAlbedo / max(1.0 - specProb, 1e-4);
        }

        if (dot(nextDir, normal) <= 0.0001 || dot(nextDir, geomNormal) <= 0.0001) return;

        float3 newThroughput = currentThroughput * brdfWeight;
        float maxComp = max(newThroughput.r, max(newThroughput.g, newThroughput.b));
        if (maxComp <= 0.0) return;

        // Вероятностная Russian Roulette начиная с bounce >= 2 (компенсация на 1/SPP из wavefront_spawn)
        if (bounce >= 2) {
            float pathMax = maxComp * float(max(cam.SamplesPerPixel, 1u));
            float pSurvive = clamp(pathMax, 0.05, 0.95);
            float rrRand = SampleSTBN1D(StbnTexArray, pixelCoord, sampleSeed, 4, (int)bounce + 1, 3u);
            if (rrRand >= pSurvive) return;
            newThroughput /= pSurvive;
        }

        newThroughput = min(newThroughput, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));

        float nextNdotL = max(dot(normal, nextDir), 0.0);
        float nextPdfSpec = (specProb > 0.0) ? EvalGGXVNDFPdf(V, nextDir, normal, roughness) : 0.0;
        float nextPdfDiff = nextNdotL / kPi;
        float nextMixturePdf = specProb * nextPdfSpec + (1.0 - specProb) * nextPdfDiff;
        float misWeight = MisPowerHeuristic(nextMixturePdf, kSunPdf);

        uint nextSlot;
        InterlockedAdd(counters[0].NextRayCount, 1, nextSlot);

        CompactRay nextRay;
        nextRay.Origin = hitPos + geomNormal * 0.0008;
        nextRay.PixelCoord = rayData.PixelCoord;
        nextRay.Direction = (half3)nextDir;
        nextRay.PrevMisWeight = (half)misWeight;
        nextRay.Throughput = (half3)newThroughput;
        // Сохраняем флаг первичного лепестка (0x100) для правильной демодуляции DLSS-RR
        nextRay.PackedFlags = (uint16_t)((bounce + 1) | (rayData.PackedFlags & 0x100) | ((curMedium & 0xFF) << 9));
        outNextRayQueue[nextSlot] = nextRay;
    }
}
