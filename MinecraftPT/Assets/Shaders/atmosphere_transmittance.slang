#include "atmosphere.slang"

[[vk::binding(0, 0)]] [[vk::image_format("rgba16f")]] RWTexture2D<float4> OutTransmittance : register(u0, space0);

// Bake Hillaire (EGSR 2020) Transmittance LUT (256x64).
// Stores optical transmittance exp(-tau) from (altitude, cosZenith) to top of atmosphere.
[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint width, height;
    OutTransmittance.GetDimensions(width, height);
    if (id.x >= width || id.y >= height) return;

    float2 uv = (float2(id.xy) + 0.5) / float2(width, height);
    float r, mu;
    UvToTransmittanceParams(uv, r, mu);

    float tMax = RaySphereIntersectNearestFromRadius(r, mu, kAtmoTopRadius);
    if (tMax <= 0.0)
    {
        OutTransmittance[id.xy] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }

    const int kSteps = 40;
    float dt = tMax / float(kSteps);
    float3 opticalDepth = float3(0.0, 0.0, 0.0);

    for (int i = 0; i < kSteps; ++i)
    {
        float t = (float(i) + 0.5) * dt;
        float rSample = sqrt(max(r * r + t * t + 2.0 * r * t * mu, kAtmoBottomRadius * kAtmoBottomRadius));
        float h = max(rSample - kAtmoBottomRadius, 0.0);
        AtmosphereMediumSample m = SampleAtmosphereMedium(h);
        opticalDepth += m.extinction * dt;
    }

    float3 transmittance = exp(-opticalDepth);
    transmittance = clamp(transmittance, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
    OutTransmittance[id.xy] = float4(transmittance, 1.0);
}
