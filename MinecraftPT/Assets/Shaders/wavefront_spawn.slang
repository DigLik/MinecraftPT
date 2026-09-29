#include "common.slang"
#include "wavefront_structs.slang"

// Порождение непрямого луча первого отскока для текущего прохода SPP.
// Каждый проход берёт свои случайные числа и вес 1/SPP, поэтому сумма проходов — среднее по SPP путям.

ConstantBuffer<Camera> cam : register(b2, space0);
[[vk::combinedImageSampler]]
[[vk::binding(22, 0)]]
Texture2DArray StbnTexArray;
[[vk::image_format("rgba16f")]] RWTexture2D<float4> NoisyColorTarget : register(u6, space0);

[[vk::binding(0, 1)]] RWStructuredBuffer<WavefrontCounters> counters;
[[vk::binding(1, 1)]] RWStructuredBuffer<CompactRay> rayQueuePing;
[[vk::binding(7, 1)]] RWStructuredBuffer<PrimaryPathState> primaryPathStates;

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint2 launchIndex = id.xy;
    uint2 launchDim;
    NoisyColorTarget.GetDimensions(launchDim.x, launchDim.y);
    if (launchIndex.x >= launchDim.x || launchIndex.y >= launchDim.y) return;

    PrimaryPathState state = primaryPathStates[launchIndex.y * launchDim.x + launchIndex.x];
    // Небо, стекло без непрозрачного попадания и т.п.: primary в этом кадре состояние не записывал
    if (state.Frame != cam.FrameCount) return;

    uint spp = max(cam.SamplesPerPixel, 1u);
    uint seed = WavefrontSampleSeed(cam.FrameCount, spp, counters[0].SampleIndex);
    float sampleWeight = 1.0 / float(spp);

    float3 normal = float3(state.Normal);
    float3 V = float3(state.ViewDir);
    float3 f0 = float3(state.F0);
    float3 glassThroughput = float3(state.GlassThroughput);
    float specProbability = clamp(float(state.SpecProbability), 0.0, 1.0);
    float effectiveRoughness = max(float(state.Roughness), 0.02);
    float NdotV = max(dot(normal, V), 0.001);
    half2 ab = EnvBRDFApproxLazarov(effectiveRoughness, NdotV);
    float3 msScale = EvalGGXMultiScatterScale(f0, ab);

    float2 matRand = SampleSTBN2D(StbnTexArray, launchIndex, seed, 3, 0);
    bool isSpecularPath = (specProbability > 0.0) && (matRand.y < specProbability);

    float3 nextDir;
    float3 rayThroughput;
    uint rayFlags = 1; // bounce = 1
    rayFlags |= ((uint(state.InsideMedium) & 0xFF) << 9);

    if (isSpecularPath)
    {
        float2 reflectRand = SampleSTBN2D(StbnTexArray, launchIndex, seed, 1, 1);
        float3 H = SampleGGXVNDF(V, normal, effectiveRoughness, reflectRand);
        float3 L = reflect(-V, H);
        if (dot(L, normal) <= 0.0001) return;

        nextDir = L;
        float3 weight = EvalGGXVNDFWeight(V, L, H, normal, effectiveRoughness, f0) * msScale;
        rayThroughput = min((weight * glassThroughput) / specProbability, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)) * sampleWeight;
        rayFlags |= 0x100; // RAY_FLAG_SPECULAR
    }
    else
    {
        float2 randD = SampleSTBN2D(StbnTexArray, launchIndex, seed, 0, 1);
        nextDir = SampleCosineHemisphere(normal, randD);
        if (dot(nextDir, normal) <= 0.0001) return;

        rayThroughput = min((float3(state.DiffuseAlbedo) * glassThroughput) / max(1.0 - specProbability, 1e-4), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance)) * sampleWeight;
    }

    float NdotL = max(dot(normal, nextDir), 0.0);
    float pdfSpec = (specProbability > 0.0) ? EvalGGXVNDFPdf(V, nextDir, normal, effectiveRoughness) : 0.0;
    float pdfDiff = NdotL / kPi;
    float mixturePdf = specProbability * pdfSpec + (1.0 - specProbability) * pdfDiff;
    float misWeight = MisPowerHeuristic(mixturePdf, kSunPdf);

    uint raySlot;
    InterlockedAdd(counters[0].ActiveRayCount, 1, raySlot);

    CompactRay outRay;
    outRay.Origin = state.Origin;
    outRay.PixelCoord = launchIndex.x | (launchIndex.y << 16);
    outRay.Direction = (half3)nextDir;
    outRay.PrevMisWeight = (half)misWeight;
    outRay.Throughput = (half3)rayThroughput;
    outRay.PackedFlags = (uint16_t)rayFlags;

    rayQueuePing[raySlot] = outRay;
}
