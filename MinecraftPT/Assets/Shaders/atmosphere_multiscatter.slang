#include "atmosphere.slang"

[[vk::binding(0, 0)]] Texture2D<float4> TransmittanceLUT;
[[vk::binding(0, 0)]] SamplerState TransmittanceLUT_sampler;

[[vk::binding(1, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutMultiScatter : register(u1, space0);

groupshared float3 s_L2[64];
groupshared float3 s_Fms[64];

// Bake Hillaire (EGSR 2020) MultiScatter LUT (32x32).
// Dispatched as (32, 32, 1) groups of [numthreads(8, 8, 1)] = 64 uniform sphere directions per texel.
// Implements Eq. 5-8: Psi_ms = L_2ndOrder / (1 - F_ms).
[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 groupId : SV_GroupID, uint3 groupThreadId : SV_GroupThreadID, uint localIndex : SV_GroupIndex)
{
    uint width, height;
    OutMultiScatter.GetDimensions(width, height);
    if (groupId.x >= width || groupId.y >= height) return;

    float2 uv = (float2(groupId.xy) + 0.5) / float2(width, height);
    uv = AtmoFromSubUvsToUnit(uv, float2(width, height));

    float cosSunZenith = clamp(uv.x * 2.0 - 1.0, -1.0, 1.0);
    float sinSunZenith = sqrt(max(0.0, 1.0 - cosSunZenith * cosSunZenith));
    float r = clamp(kAtmoBottomRadius + saturate(uv.y) * (kAtmoTopRadius - kAtmoBottomRadius),
                    kAtmoBottomRadius + 0.001, kAtmoTopRadius - 0.001);

    float3 origin = float3(0.0, 0.0, r);
    float3 sunDir = float3(0.0, sinSunZenith, cosSunZenith);

    // Stratified 8x8 uniform spherical quadrature (each sample covers 4*pi / 64 sr).
    float azimuth = ((float(groupThreadId.x) + 0.5) / 8.0) * (2.0 * kPi);
    float cosPolar = 1.0 - 2.0 * ((float(groupThreadId.y) + 0.5) / 8.0);
    float sinPolar = sqrt(max(0.0, 1.0 - cosPolar * cosPolar));
    float3 rayDir = float3(sinPolar * cos(azimuth), sinPolar * sin(azimuth), cosPolar);

    bool hitGround = false;
    float tMax = RayToAtmosphereBoundary(r, rayDir.z, hitGround);

    const int kSteps = 20;
    const float kInvFourPi = 1.0 / (4.0 * kPi);
    float dt = tMax / float(kSteps);

    float3 l2 = float3(0.0, 0.0, 0.0);
    float3 fMs = float3(0.0, 0.0, 0.0);
    float3 throughput = float3(1.0, 1.0, 1.0);

    for (int i = 0; i < kSteps; ++i)
    {
        float t = (float(i) + 0.5) * dt;
        float3 p = origin + rayDir * t;
        float rSample = max(length(p), kAtmoBottomRadius);
        float hSample = max(rSample - kAtmoBottomRadius, 0.0);
        float3 up = p / rSample;
        float muSun = dot(up, sunDir);

        AtmosphereMediumSample m = SampleAtmosphereMedium(hSample);
        float3 sampleTrans = exp(-m.extinction * dt);

        float3 transToSun = SampleTransmittanceToSun(TransmittanceLUT, TransmittanceLUT_sampler, hSample, muSun);
        float tGroundSun = RaySphereIntersectNearestFromRadius(rSample, muSun, kAtmoBottomRadius);
        float sunVis = (tGroundSun < 0.0) ? 1.0 : 0.0;

        float3 scatterIn = m.scattering * (transToSun * (sunVis * kInvFourPi));
        float3 safeExt = max(m.extinction, float3(1e-7, 1e-7, 1e-7));
        float3 sInt = select(m.extinction > 1e-7, scatterIn * (1.0 - sampleTrans) / safeExt, scatterIn * dt);
        float3 fInt = select(m.extinction > 1e-7, m.scattering * (1.0 - sampleTrans) / safeExt, m.scattering * dt);

        l2 += throughput * sInt;
        fMs += throughput * fInt;
        throughput *= sampleTrans;
    }

    if (hitGround)
    {
        float3 pGround = origin + rayDir * tMax;
        float3 gNormal = normalize(pGround);
        float gNdotL = saturate(dot(gNormal, sunDir));
        if (gNdotL > 0.0)
        {
            float3 transGroundSun = SampleTransmittanceToSun(TransmittanceLUT, TransmittanceLUT_sampler, 0.0, gNdotL);
            l2 += throughput * transGroundSun * gNdotL * (kAtmoGroundAlbedo / kPi);
        }
    }

    s_L2[localIndex] = l2;
    s_Fms[localIndex] = fMs;
    GroupMemoryBarrierWithGroupSync();

    [unroll]
    for (uint s = 32; s > 0; s >>= 1)
    {
        if (localIndex < s)
        {
            s_L2[localIndex] += s_L2[localIndex + s];
            s_Fms[localIndex] += s_Fms[localIndex + s];
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (localIndex == 0)
    {
        // (1 / (4*pi)) * (4*pi / 64) = 1 / 64
        float3 l2Avg = s_L2[0] * (1.0 / 64.0);
        float3 fMsAvg = clamp(s_Fms[0] * (1.0 / 64.0), float3(0.0, 0.0, 0.0), float3(0.99, 0.99, 0.99));
        float3 psiMs = l2Avg / (float3(1.0, 1.0, 1.0) - fMsAvg);
        psiMs = clamp(psiMs, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
        OutMultiScatter[groupId.xy] = float4(psiMs, 1.0);
    }
}
