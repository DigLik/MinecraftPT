#ifndef WATER_SLANG
#define WATER_SLANG

#include "atmosphere.slang"

// =================================================================================================
// Analytical Periodic Animated Water Normal Perturbation
// Period = 128 blocks (8 chunks * 16 blocks/chunk) -> exact bitwise wrap for +/- coordinates.
// Integer wave vectors k = (2*pi/128) * (kx, ky) guarantee C-infinity seamlessness across chunks.
// =================================================================================================

static const float kWaterPeriodBlocks = 128.0;
static const float kWaterBaseFreq     = (2.0 * kPi) / kWaterPeriodBlocks; // 0.049087385

float3 PerturbWaterNormal(
    float3 hitWorldPosRel,
    float3 geomNormal,
    int3 camChunkPos,
    float time,
    float linearDepth,
    float3 viewDir,
    AtmosphereParams atmo)
{
    if (atmo.WaterRippleEnabled == 0u || atmo.WaterRippleStrength <= 0.0001)
    {
        return geomNormal;
    }

    float fadeEnd = max(atmo.WaterFadeEnd, atmo.WaterFadeStart + 1.0);
    float fade = 1.0 - smoothstep(atmo.WaterFadeStart, fadeEnd, linearDepth);
    if (fade <= 0.0001)
    {
        return geomNormal;
    }

    // Exact bitwise wrap into [0, 128) block period (valid for positive and negative chunk coords).
    int3 chunkMod = int3(camChunkPos.x & 7, camChunkPos.y & 7, camChunkPos.z & 7);
    float3 p = float3(chunkMod) * 16.0 + hitWorldPosRel;
    float t = time * atmo.WaterRippleSpeed;
    float amp = atmo.WaterRippleStrength * fade;

    float vLen = length(viewDir);
    float3 v = (vLen > 1e-5) ? (viewDir / vLen) : float3(0.0, 0.0, 1.0);

    // Progressive octave distance fades eliminate sub-pixel horizon aliasing.
    float fineFade = 1.0 - smoothstep(10.0, 42.0, linearDepth);
    float midFade  = 1.0 - smoothstep(28.0, 96.0, linearDepth);
    float farFade  = 1.0 - smoothstep(14.0, 140.0, linearDepth);

    if (abs(geomNormal.z) > 0.7)
    {
        // Attenuate slope at grazing angles so back-slopes stay below the view ray
        // (eliminates black/silver clamping stripes on distant lakes at 2-5 deg elevation).
        float grazing = smoothstep(0.02, 0.28, abs(v.z));
        amp *= lerp(0.18, 1.0, grazing) * lerp(0.15, 1.0, farFade);

        // Horizontal water surface: analytical partial derivatives (dh/dx, dh/dy) of 6 directional waves.
        // Integer wave vectors (kx, ky), wavelengths ~3.52 down to ~0.51 blocks.
        const float2 k0 = float2(  31.0,   19.0) * kWaterBaseFreq;
        const float2 k1 = float2( -29.0,   47.0) * kWaterBaseFreq;
        const float2 k2 = float2(  67.0,  -43.0) * kWaterBaseFreq;
        const float2 k3 = float2( -97.0,  -71.0) * kWaterBaseFreq;
        const float2 k4 = float2( 139.0,  103.0) * kWaterBaseFreq;
        const float2 k5 = float2(-193.0,  157.0) * kWaterBaseFreq;

        float2 dh = float2(0.0, 0.0);
        dh += (k0 * (0.24 / length(k0))) * cos(dot(k0, p.xy) + 1.55 * t + 0.30);
        dh += (k1 * (0.22 / length(k1))) * cos(dot(k1, p.xy) - 2.05 * t + 1.70);
        dh += (k2 * (0.19 * midFade / length(k2))) * cos(dot(k2, p.xy) + 2.65 * t + 2.90);
        dh += (k3 * (0.16 * midFade / length(k3))) * cos(dot(k3, p.xy) - 3.30 * t + 4.10);
        dh += (k4 * (0.12 * fineFade / length(k4))) * cos(dot(k4, p.xy) + 4.10 * t + 5.20);
        dh += (k5 * (0.07 * fineFade / length(k5))) * cos(dot(k5, p.xy) - 4.95 * t + 0.90);

        dh *= amp;
        float signZ = (geomNormal.z >= 0.0) ? 1.0 : -1.0;
        return normalize(float3(-dh.x, -dh.y, signZ));
    }
    else
    {
        float grazing = smoothstep(0.02, 0.28, abs(dot(v, geomNormal)));
        amp *= lerp(0.18, 1.0, grazing) * lerp(0.15, 1.0, farFade);

        // Vertical water face (waterfalls / sides): periodic fine ripples flowing downward along -Z.
        float3 up = float3(0.0, 0.0, 1.0);
        float3 right = cross(up, geomNormal);
        float rLen = length(right);
        right = (rLen > 1e-5) ? (right / rLen) : float3(1.0, 0.0, 0.0);

        float uCoord = dot(p.xy, right.xy);
        float vCoord = p.z;

        // Wavelengths ~2.71 down to ~0.60 blocks.
        const float2 f0 = float2(  28.0,  38.0) * kWaterBaseFreq;
        const float2 f1 = float2( -44.0,  68.0) * kWaterBaseFreq;
        const float2 f2 = float2(  74.0, 112.0) * kWaterBaseFreq;
        const float2 f3 = float2(-118.0, 176.0) * kWaterBaseFreq;

        float2 uv = float2(uCoord, vCoord);
        float2 dh = float2(0.0, 0.0);
        // Positive +omega * t with positive kz yields downward phase velocity dz/dt = -omega / kz < 0.
        dh += (f0 * (0.32 / length(f0))) * cos(dot(f0, uv) + 3.80 * t + 0.40);
        dh += (f1 * (0.28 * midFade / length(f1))) * cos(dot(f1, uv) + 5.40 * t + 1.90);
        dh += (f2 * (0.24 * fineFade / length(f2))) * cos(dot(f2, uv) + 7.20 * t + 3.10);
        dh += (f3 * (0.16 * fineFade / length(f3))) * cos(dot(f3, uv) + 9.10 * t + 4.70);

        dh *= amp;
        return normalize(geomNormal - right * dh.x - up * dh.y);
    }
}

#endif // WATER_SLANG
