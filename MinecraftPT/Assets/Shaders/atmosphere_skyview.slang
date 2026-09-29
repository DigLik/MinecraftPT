#include "atmosphere.slang"

[[vk::binding(0, 0)]] ConstantBuffer<AtmosphereParams> atmo : register(b0, space0);

[[vk::binding(1, 0)]] Texture2D<float4> TransmittanceLUT;
[[vk::binding(1, 0)]] SamplerState TransmittanceLUT_sampler;

[[vk::binding(2, 0)]] Texture2D<float4> MultiScatterLUT;
[[vk::binding(2, 0)]] SamplerState MultiScatterLUT_sampler;

[[vk::binding(3, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutSkyView : register(u3, space0);

// Bake Hillaire (EGSR 2020) SkyView LUT (192x108) with sun + moon scattering and night airglow.
[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint width, height;
    OutSkyView.GetDimensions(width, height);
    if (id.x >= width || id.y >= height) return;

    float2 uv = (float2(id.xy) + 0.5) / float2(width, height);
    float r0 = clamp(kAtmoBottomRadius + clamp(atmo.CameraAltitudeKm, 0.001, 99.0),
                     kAtmoBottomRadius + 0.001, kAtmoTopRadius - 0.001);

    float viewZenithAngle;
    bool intersectsGround;
    // Direction in sun-aligned horizontal frame (sun lies at azimuth = 0).
    float3 localRayDir = SkyViewUvToDir(uv, r0, viewZenithAngle, intersectsGround);

    float3 sunDirWorld = normalize(atmo.SunDirection);
    float3 moonDirWorld = normalize(atmo.MoonDirection);
    float2 sunBasisX = GetSunHorizontalBasisX(sunDirWorld);
    float2 sunBasisY = float2(-sunBasisX.y, sunBasisX.x);

    // Rotate sun and moon into the same sun-aligned horizontal frame for exact phase angles.
    float3 sunDirLocal = float3(dot(sunDirWorld.xy, sunBasisX), dot(sunDirWorld.xy, sunBasisY), sunDirWorld.z);
    float3 moonDirLocal = float3(dot(moonDirWorld.xy, sunBasisX), dot(moonDirWorld.xy, sunBasisY), moonDirWorld.z);

    float tMax = RayToAtmosphereBoundary(r0, localRayDir.z, intersectsGround);
    if (tMax <= 0.0)
    {
        OutSkyView[id.xy] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }

    float3 origin = float3(0.0, 0.0, r0);
    float cosThetaSun = dot(localRayDir, sunDirLocal);
    float phaseRaySun = RayleighPhase(cosThetaSun);
    float phaseMieSun = MiePhase(cosThetaSun, kMiePhaseG);

    float3 moonIrrad = atmo.MoonIrradianceScale.xyz * saturate(atmo.NightFactor);
    bool evalMoon = (dot(moonIrrad, float3(1.0, 1.0, 1.0)) > 1e-5);
    float cosThetaMoon = dot(localRayDir, moonDirLocal);
    float phaseRayMoon = RayleighPhase(cosThetaMoon);
    float phaseMieMoon = MiePhase(cosThetaMoon, kMiePhaseG);

    const int kSteps = 30;

    float3 luminance = float3(0.0, 0.0, 0.0);
    float3 throughput = float3(1.0, 1.0, 1.0);

    for (int i = 0; i < kSteps; ++i)
    {
        // Slightly front-load samples near camera/horizon for smoother sunset bands.
        float f0 = float(i) / float(kSteps);
        float f1 = float(i + 1) / float(kSteps);
        float t0 = tMax * (f0 * f0 * 0.5 + f0 * 0.5);
        float t1 = tMax * (f1 * f1 * 0.5 + f1 * 0.5);
        float stepDt = t1 - t0;
        float tMid = 0.5 * (t0 + t1);

        float3 p = origin + localRayDir * tMid;
        float rSample = max(length(p), kAtmoBottomRadius);
        float hSample = max(rSample - kAtmoBottomRadius, 0.0);
        float3 up = p / rSample;

        AtmosphereMediumSample m = SampleAtmosphereMedium(hSample);
        float3 sampleTrans = exp(-m.extinction * stepDt);

        float3 totalScatter = float3(0.0, 0.0, 0.0);

        // Solar single + multiple scattering (automatically creates blue-hour/twilight).
        float muSun = dot(up, sunDirLocal);
        float3 transSun = SampleTransmittanceToSun(TransmittanceLUT, TransmittanceLUT_sampler, hSample, muSun);
        float tGroundSun = RaySphereIntersectNearestFromRadius(rSample, muSun, kAtmoBottomRadius);
        float sunVis = (tGroundSun < 0.0) ? 1.0 : 0.0;
        float3 msSun = SampleMultiScatter(MultiScatterLUT, MultiScatterLUT_sampler, rSample, muSun);

        float3 phaseScatSun = m.scatteringRay * phaseRaySun + m.scatteringMie * phaseMieSun;
        totalScatter += atmo.SunIrradianceScale * (sunVis * transSun * phaseScatSun + msSun * m.scattering);

        // Subtle lunar scattering at night (desaturated transmittance keeps horizon moon cool silver-blue).
        if (evalMoon)
        {
            float muMoon = dot(up, moonDirLocal);
            float3 transMoon = ComputeMoonTransmittance(SampleTransmittanceToSun(TransmittanceLUT, TransmittanceLUT_sampler, hSample, muMoon));
            float tGroundMoon = RaySphereIntersectNearestFromRadius(rSample, muMoon, kAtmoBottomRadius);
            float moonVis = (tGroundMoon < 0.0) ? 1.0 : 0.0;
            float3 msMoon = SampleMultiScatter(MultiScatterLUT, MultiScatterLUT_sampler, rSample, muMoon);

            float3 phaseScatMoon = m.scatteringRay * phaseRayMoon + m.scatteringMie * phaseMieMoon;
            totalScatter += moonIrrad * (moonVis * transMoon * phaseScatMoon + msMoon * m.scattering);
        }

        float3 safeExt = max(m.extinction, float3(1e-7, 1e-7, 1e-7));
        float3 sInt = select(m.extinction > 1e-7, totalScatter * (1.0 - sampleTrans) / safeExt, totalScatter * stepDt);
        luminance += throughput * sInt;
        throughput *= sampleTrans;
    }

    // Subtle deep-midnight airglow floor so night sky never collapses to pure black.
    float zenithFade = lerp(0.55, 1.0, saturate(localRayDir.z * 0.5 + 0.5));
    float3 airglow = float3(0.00018, 0.00028, 0.00065) * (saturate(atmo.NightFactor) * zenithFade);
    luminance += airglow * throughput;

    luminance = clamp(luminance, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
    OutSkyView[id.xy] = float4(luminance, 1.0);
}
