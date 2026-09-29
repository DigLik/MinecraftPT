#include "structs.slang"
#include "atmosphere.slang"

[[vk::binding(0, 0)]] ConstantBuffer<Camera> cam : register(b0, space0);
[[vk::binding(1, 0)]] ConstantBuffer<AtmosphereParams> atmo : register(b1, space0);

[[vk::binding(2, 0)]] Texture2D<float4> TransmittanceLUT;
[[vk::binding(2, 0)]] SamplerState TransmittanceLUT_sampler;

[[vk::binding(3, 0)]] Texture2D<float4> MultiScatterLUT;
[[vk::binding(3, 0)]] SamplerState MultiScatterLUT_sampler;

[[vk::binding(4, 0)]] [[vk::image_format("rgba16f")]] RWTexture3D<float4> OutAerialPerspective : register(u4, space0);

// Bake 32x32x32 froxel Aerial Perspective LUT.
// Dispatched as (4, 4, 1) groups of [numthreads(8, 8, 1)] -> 32x32 threads, each marching 32 Z slices.
// Stores float4(inscatter.rgb, avgTransmittance).
[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint width, height, depth;
    OutAerialPerspective.GetDimensions(width, height, depth);
    if (id.x >= width || id.y >= height) return;

    if (atmo.AerialEnabled == 0u)
    {
        for (uint s = 0; s < depth; ++s)
        {
            OutAerialPerspective[uint3(id.xy, s)] = float4(0.0, 0.0, 0.0, 1.0);
        }
        return;
    }

    // Unjittered frustum ray matching wavefront_primary.slang InverseViewProj convention.
    float2 inUV = (float2(id.xy) + 0.5) / float2(width, height);
    float2 crd = inUV * 2.0 - 1.0;
    float4 target = mul(cam.InverseViewProj, float4(crd.x, crd.y, 1.0, 1.0));
    float safeW = (abs(target.w) > 1e-6) ? target.w : 1e-6;
    float3 worldDir = target.xyz / safeW - cam.LocalPosition;
    float dirLen = length(worldDir);
    float3 rayDir = (dirLen > 1e-6) ? (worldDir / dirLen) : normalize(cam.CameraFwd);

    float r0 = clamp(kAtmoBottomRadius + clamp(atmo.CameraAltitudeKm, 0.001, 99.0),
                     kAtmoBottomRadius + 0.001, kAtmoTopRadius - 0.001);
    float3 origin = float3(0.0, 0.0, r0);

    float3 sunDir = normalize(atmo.SunDirection);
    float3 moonDir = normalize(atmo.MoonDirection);
    float cosThetaSun = dot(rayDir, sunDir);
    float phaseRaySun = RayleighPhase(cosThetaSun);
    float phaseMieSun = MiePhase(cosThetaSun, kMiePhaseG);

    float3 moonIrrad = atmo.MoonIrradianceScale.xyz * saturate(atmo.NightFactor);
    bool evalMoon = (dot(moonIrrad, float3(1.0, 1.0, 1.0)) > 1e-5);
    float cosThetaMoon = dot(rayDir, moonDir);
    float phaseRayMoon = RayleighPhase(cosThetaMoon);
    float phaseMieMoon = MiePhase(cosThetaMoon, kMiePhaseG);

    float tToTop = RaySphereIntersectNearestFromRadius(r0, rayDir.z, kAtmoTopRadius);
    float maxKm = (tToTop > 0.0) ? tToTop : 100.0;
    float maxDistBlocks = max(atmo.AerialMaxDist, 1.0);

    float3 inscatter = float3(0.0, 0.0, 0.0);
    float3 throughput = float3(1.0, 1.0, 1.0);
    float prevKm = 0.0;

    float blockToKm = (atmo.MoonIrradianceScale.w > 0.0) ? atmo.MoonIrradianceScale.w : kAerialBlockToKm;
    blockToKm = clamp(blockToKm, 1e-4, 0.2);

    for (uint slice = 0; slice < depth; ++slice)
    {
        float normSlice = (float(slice) + 0.5) / float(depth);
        float tSliceBlocks = normSlice * normSlice * maxDistBlocks;
        float tSliceKm = min(tSliceBlocks * blockToKm, maxKm);

        float dt = max(tSliceKm - prevKm, 0.0);
        float tMid = 0.5 * (prevKm + tSliceKm);
        prevKm = tSliceKm;

        if (dt > 0.0)
        {
            float3 p = origin + rayDir * tMid;
            // Clamp altitude slightly above planet surface so downward terrain rays remain valid.
            float rSample = max(length(p), kAtmoBottomRadius + 0.0005);
            float hSample = max(rSample - kAtmoBottomRadius, 0.0);
            float3 up = p / max(length(p), 1e-6);

            AtmosphereMediumSample m = SampleAtmosphereMedium(hSample);
            float3 sampleTrans = exp(-m.extinction * dt);

            float3 totalScatter = float3(0.0, 0.0, 0.0);

            float muSun = dot(up, sunDir);
            float3 transSun = SampleTransmittanceToSun(TransmittanceLUT, TransmittanceLUT_sampler, hSample, muSun);
            float tGroundSun = RaySphereIntersectNearestFromRadius(rSample, muSun, kAtmoBottomRadius);
            float sunVis = (tGroundSun < 0.0) ? 1.0 : 0.0;
            float3 msSun = SampleMultiScatter(MultiScatterLUT, MultiScatterLUT_sampler, rSample, muSun);

            float3 phaseScatSun = m.scatteringRay * phaseRaySun + m.scatteringMie * phaseMieSun;
            totalScatter += atmo.SunIrradianceScale * (sunVis * transSun * phaseScatSun + msSun * m.scattering);

            if (evalMoon)
            {
                float muMoon = dot(up, moonDir);
                float3 transMoon = ComputeMoonTransmittance(SampleTransmittanceToSun(TransmittanceLUT, TransmittanceLUT_sampler, hSample, muMoon));
                float tGroundMoon = RaySphereIntersectNearestFromRadius(rSample, muMoon, kAtmoBottomRadius);
                float moonVis = (tGroundMoon < 0.0) ? 1.0 : 0.0;
                float3 msMoon = SampleMultiScatter(MultiScatterLUT, MultiScatterLUT_sampler, rSample, muMoon);

                float3 phaseScatMoon = m.scatteringRay * phaseRayMoon + m.scatteringMie * phaseMieMoon;
                totalScatter += moonIrrad * (moonVis * transMoon * phaseScatMoon + msMoon * m.scattering);
            }

            float3 safeExt = max(m.extinction, float3(1e-7, 1e-7, 1e-7));
            float3 sInt = select(m.extinction > 1e-7, totalScatter * (1.0 - sampleTrans) / safeExt, totalScatter * dt);
            inscatter += throughput * sInt;
            throughput *= sampleTrans;
        }

        float avgTrans = clamp((throughput.r + throughput.g + throughput.b) * (1.0 / 3.0), 0.0, 1.0);
        float3 clampedInscatter = clamp(inscatter, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
        OutAerialPerspective[uint3(id.xy, slice)] = float4(clampedInscatter, avgTrans);
    }
}
