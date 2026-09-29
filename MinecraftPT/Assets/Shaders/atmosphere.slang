#ifndef ATMOSPHERE_SLANG
#define ATMOSPHERE_SLANG

#include "common.slang"

// =================================================================================================
// Shared Atmosphere / Clouds / Water parameters UBO (std140, 128 bytes)
// Matches C# MinecraftPT.Graphics.Vulkan.Core.AtmosphereParams verbatim.
// =================================================================================================
struct AtmosphereParams
{
    float3 SunDirection;        // 0..11
    float  TimeOfDay;           // 12..15 ([0,1))
    float3 MoonDirection;       // 16..27
    float  DayFactor;           // 28..31 (0..1)
    float3 SunIrradianceScale;  // 32..43 (TOA irradiance calibrated so noon E_TOA * T(zenith) ~= kSunIrradiance)
    float  NightFactor;         // 44..47 (0..1)
    float  CameraAltitudeKm;    // 48..51 (clamped inside [0.001, 99.0])
    float  CloudBaseZ;          // 52..55 (192.0)
    float  CloudThickness;      // 56..59 (4.0)
    float  CloudCellSize;       // 60..63 (12.0)
    float  CloudSpeed;          // 64..67 (1.5)
    float  CloudCoverage;       // 68..71 (0.56)
    float  CloudMaxDist;        // 72..75 (1600.0)
    uint   CloudFlags;          // 76..79 (bit0=Enabled, bit1=CastShadows, bit2=SecondaryRays)
    float  AerialMaxDist;       // 80..83 (2048.0)
    uint   AerialEnabled;       // 84..87 (0/1)
    float  WaterRippleStrength; // 88..91 (0.08)
    float  WaterRippleSpeed;    // 92..95 (1.0)
    float  WaterFadeStart;      // 96..99 (40.0)
    float  WaterFadeEnd;        // 100..103 (180.0)
    uint   WaterRippleEnabled;  // 104..107 (0/1)
    uint   Pad0;                // 108..111
    float4 MoonIrradianceScale; // 112..127 (xyz = cool moonlight irradiance ~0.013*sun, w = blockToKm = AltitudeScale * 0.001, fallback 0.01)
};

// =================================================================================================
// Hillaire (EGSR 2020) physical atmosphere constants (km units, Z-up world)
// Note on Mie coefficients:
//   Hillaire's reference implementation (sebh/UnrealEngineSkyAtmosphere) uses:
//     scattering = 3.996e-3 km^-1, extinction = 4.40e-3 km^-1 (absorption = 0.404e-3 km^-1,
//     single-scattering albedo ~0.908).
//   Using MieExtinction = 4.40e-3 gives clean Earth aerosol scattering and warmer, brighter
//   sunset horizon glow compared to the smoky albedo (~0.48) if 4.40e-3 were added as absorption.
//   Zenith optical depth summary:
//     tau_R = (5.802, 13.558, 33.1) * 1e-3 * 8.0   = (0.046416, 0.108464, 0.264800)
//     tau_M = 4.40e-3 * 1.2                        = (0.005280, 0.005280, 0.005280)
//     tau_O = (0.650, 1.881, 0.085) * 1e-3 * 15.0  = (0.009750, 0.028215, 0.001275)
//     tau_total                                    = (0.061446, 0.141959, 0.271355)
//     T(zenith)                                    = (0.940405, 0.867657, 0.762346)
//   To match common.slang kSunIrradiance = (5.000, 4.467, 3.060) at noon:
//     E_TOA = kSunIrradiance / T(zenith)          ~= (5.317, 5.148, 4.014)
// =================================================================================================
static const float  kAtmoBottomRadius       = 6360.0;
static const float  kAtmoTopRadius          = 6460.0;
static const float3 kAtmoGroundAlbedo       = float3(0.3, 0.3, 0.3);

static const float3 kRayleighScatteringBase = float3(5.802, 13.558, 33.1) * 1e-3;
static const float  kRayleighScaleHeight    = 8.0;

static const float  kMieScatteringBase      = 3.996e-3;
static const float  kMieExtinctionBase      = 4.40e-3;
static const float  kMieAbsorptionBase      = kMieExtinctionBase - kMieScatteringBase;
static const float  kMieScaleHeight         = 1.2;
static const float  kMiePhaseG              = 0.8;

static const float3 kOzoneAbsorptionBase    = float3(0.650, 1.881, 0.085) * 1e-3;
static const float  kOzoneCenterKm          = 25.0;
static const float  kOzoneHalfWidthKm       = 15.0;

// LUT dimensions
static const float2 kTransmittanceLutSize   = float2(256.0, 64.0);
static const float2 kMultiScatterLutSize    = float2(32.0, 32.0);
static const float2 kSkyViewLutSize         = float2(192.0, 108.0);
static const float  kAerialLutSliceCount    = 32.0;

// Block-to-km scale for aerial perspective matching default AltitudeScale = 10.0 (1000 blocks = 10 km).
static const float  kAerialBlockToKm        = 0.01;

// Active direct-light handover threshold (smooth C0 crossfade across horizon).
static const float  kSunActiveMinZ          = -0.02;

// Moon angular constants (~0.80 deg diameter so the moon reads crisply in voxel scenes).
static const float  kMoonAngularRadius      = 0.007;
static const float  kMoonSolidAngle         = 1.539374e-4; // 2 * pi * (1 - cos(0.007))
static const float  kMoonPdf                = 1.0 / kMoonSolidAngle;

// =================================================================================================
// Sub-UV helpers for exact LUT texel centers
// =================================================================================================
float2 AtmoFromUnitToSubUvs(float2 uv, float2 res)
{
    return (uv * (res - 1.0) + 0.5) / res;
}

float2 AtmoFromSubUvsToUnit(float2 uv, float2 res)
{
    return (uv - 0.5 / res) * (res / (res - 1.0));
}

// =================================================================================================
// Medium density & extinction helpers
// =================================================================================================
struct AtmosphereMediumSample
{
    float3 scatteringRay;
    float3 scatteringMie;
    float3 scattering;
    float3 extinction;
};

AtmosphereMediumSample SampleAtmosphereMedium(float altitudeKm)
{
    float h = max(altitudeKm, 0.0);
    float densityRay = exp(-h / kRayleighScaleHeight);
    float densityMie = exp(-h / kMieScaleHeight);
    float densityOzone = max(0.0, 1.0 - abs(h - kOzoneCenterKm) / kOzoneHalfWidthKm);

    AtmosphereMediumSample s;
    s.scatteringRay = kRayleighScatteringBase * densityRay;
    s.scatteringMie = float3(kMieScatteringBase, kMieScatteringBase, kMieScatteringBase) * densityMie;
    s.scattering = s.scatteringRay + s.scatteringMie;

    float3 extRay = s.scatteringRay;
    float3 extMie = float3(kMieExtinctionBase, kMieExtinctionBase, kMieExtinctionBase) * densityMie;
    float3 extOzone = kOzoneAbsorptionBase * densityOzone;
    s.extinction = extRay + extMie + extOzone;
    return s;
}

float RayleighPhase(float cosTheta)
{
    return (3.0 / (16.0 * kPi)) * (1.0 + cosTheta * cosTheta);
}

float MiePhase(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = 1.0 + g2 - 2.0 * g * cosTheta;
    float denomSafe = max(denom, 1e-4);
    return (1.0 - g2) / (4.0 * kPi * max(denomSafe * sqrt(denomSafe), 1e-6));
}

// Cancellation-free ray-sphere intersection from radial distance r0 and cos-zenith mu.
// Returns nearest non-negative hit distance, or -1.0 if no forward intersection exists.
float RaySphereIntersectNearestFromRadius(float r0, float mu, float radius)
{
    float disc = r0 * r0 * (mu * mu) - (r0 - radius) * (r0 + radius);
    if (disc < 0.0) return -1.0;

    float sqrtDisc = sqrt(disc);
    float b = -r0 * mu;
    float diff = (r0 - radius) * (r0 + radius);

    if (diff > 0.0)
    {
        // Outside sphere: near root is diff / (b + sqrtDisc) when b >= 0 (no cancellation).
        if (mu >= 0.0) return -1.0;
        return max(0.0, diff / max(b + sqrtDisc, 1e-6));
    }
    else
    {
        // Inside or on sphere: far root is b + sqrtDisc (positive).
        return max(0.0, b + sqrtDisc);
    }
}

// Distance to nearest planet boundary (ground if hit, otherwise top of atmosphere).
float RayToAtmosphereBoundary(float r0, float mu, out bool hitGround)
{
    float tGround = RaySphereIntersectNearestFromRadius(r0, mu, kAtmoBottomRadius);
    if (tGround >= 0.0)
    {
        hitGround = true;
        return tGround;
    }
    hitGround = false;
    float tTop = RaySphereIntersectNearestFromRadius(r0, mu, kAtmoTopRadius);
    return max(tTop, 0.0);
}

// =================================================================================================
// Transmittance LUT parameterization (Hillaire EGSR 2020)
// =================================================================================================
float2 TransmittanceParamsToUv(float r, float mu)
{
    float rc = clamp(r, kAtmoBottomRadius, kAtmoTopRadius);
    float muc = clamp(mu, -1.0, 1.0);
    float H = sqrt(max(0.0, kAtmoTopRadius * kAtmoTopRadius - kAtmoBottomRadius * kAtmoBottomRadius));
    float rho = sqrt(max(0.0, rc * rc - kAtmoBottomRadius * kAtmoBottomRadius));
    float disc = max(0.0, rc * rc * (muc * muc) - (rc - kAtmoTopRadius) * (rc + kAtmoTopRadius));
    float d = max(0.0, -rc * muc + sqrt(disc));
    float dMin = kAtmoTopRadius - rc;
    float dMax = rho + H;
    float xMu = (d - dMin) / max(dMax - dMin, 1e-6);
    float xR = rho / max(H, 1e-6);
    return float2(saturate(xMu), saturate(xR));
}

void UvToTransmittanceParams(float2 uv, out float r, out float mu)
{
    float H = sqrt(max(0.0, kAtmoTopRadius * kAtmoTopRadius - kAtmoBottomRadius * kAtmoBottomRadius));
    float rho = H * saturate(uv.y);
    r = sqrt(rho * rho + kAtmoBottomRadius * kAtmoBottomRadius);
    float dMin = kAtmoTopRadius - r;
    float dMax = rho + H;
    float d = dMin + saturate(uv.x) * (dMax - dMin);
    mu = (d <= 1e-6) ? 1.0 : (H * H - rho * rho - d * d) / max(2.0 * r * d, 1e-6);
    mu = clamp(mu, -1.0, 1.0);
}

// =================================================================================================
// MultiScatter LUT parameterization
// =================================================================================================
float2 MultiScatterParamsToUv(float r, float cosSunZenith)
{
    float u = saturate(0.5 + 0.5 * clamp(cosSunZenith, -1.0, 1.0));
    float v = saturate((r - kAtmoBottomRadius) / (kAtmoTopRadius - kAtmoBottomRadius));
    return float2(u, v);
}

float3 SampleMultiScatter(Texture2D<float4> msLut, SamplerState msSamp, float r, float cosSunZenith)
{
    float2 uv = AtmoFromUnitToSubUvs(MultiScatterParamsToUv(r, cosSunZenith), kMultiScatterLutSize);
    // Clamp strictly inside texel centers to avoid wrap artifacts.
    uv = clamp(uv, 0.5 / kMultiScatterLutSize, 1.0 - 0.5 / kMultiScatterLutSize);
    return max(msLut.SampleLevel(msSamp, uv, 0.0).rgb, float3(0.0, 0.0, 0.0));
}

// =================================================================================================
// SkyView LUT parameterization (Hillaire EGSR 2020)
// U: full [0, 2*pi) azimuth relative to sun horizontal direction (seamless with Repeat U sampler).
// V: non-linear horizon-concentrated latitude mapping (horizon sits at V = 0.5).
// =================================================================================================
float2 GetSunHorizontalBasisX(float3 sunDir)
{
    float2 h = sunDir.xy;
    float len = length(h);
    return (len > 1e-5) ? (h / len) : float2(1.0, 0.0);
}

float2 SkyViewDirToUv(float3 dir, float3 sunDir, float r)
{
    float3 d = normalize(dir);
    float rc = clamp(r, kAtmoBottomRadius + 0.001, kAtmoTopRadius - 0.001);

    float vHorizon = sqrt(max(0.0, rc * rc - kAtmoBottomRadius * kAtmoBottomRadius));
    float cosBeta = clamp(vHorizon / rc, -1.0, 1.0);
    float zenithHorizonAngle = kPi - acos(cosBeta);
    float viewZenithAngle = acos(clamp(d.z, -1.0, 1.0));

    float v;
    if (viewZenithAngle >= zenithHorizonAngle)
    {
        float coord = (viewZenithAngle - zenithHorizonAngle) / max(kPi - zenithHorizonAngle, 1e-5);
        v = 0.5 - 0.5 * sqrt(saturate(coord));
    }
    else
    {
        float coord = (zenithHorizonAngle - viewZenithAngle) / max(zenithHorizonAngle, 1e-5);
        v = 0.5 + 0.5 * sqrt(saturate(coord));
    }

    float2 basisX = GetSunHorizontalBasisX(sunDir);
    float2 basisY = float2(-basisX.y, basisX.x);
    float azimuth = atan2(dot(d.xy, basisY), dot(d.xy, basisX));
    float u = frac(azimuth / (2.0 * kPi));

    // Clamp V to texel centers; leave U unwrapped for Repeat-U seamless filtering.
    float halfV = 0.5 / kSkyViewLutSize.y;
    v = clamp(v, halfV, 1.0 - halfV);
    return float2(u, v);
}

float3 SkyViewUvToDir(float2 uv, float r, out float viewZenithAngle, out bool intersectsGround)
{
    float rc = clamp(r, kAtmoBottomRadius + 0.001, kAtmoTopRadius - 0.001);

    float vHorizon = sqrt(max(0.0, rc * rc - kAtmoBottomRadius * kAtmoBottomRadius));
    float cosBeta = clamp(vHorizon / rc, -1.0, 1.0);
    float zenithHorizonAngle = kPi - acos(cosBeta);

    float v = clamp(uv.y, 0.0, 1.0);
    if (v < 0.5)
    {
        float coord = 1.0 - 2.0 * v;
        viewZenithAngle = zenithHorizonAngle + (kPi - zenithHorizonAngle) * (coord * coord);
        intersectsGround = true;
    }
    else
    {
        float coord = 2.0 * v - 1.0;
        viewZenithAngle = zenithHorizonAngle - zenithHorizonAngle * (coord * coord);
        intersectsGround = false;
    }

    float azimuth = uv.x * (2.0 * kPi);
    float sinZ = sin(viewZenithAngle);
    float cosZ = cos(viewZenithAngle);
    return float3(sinZ * cos(azimuth), sinZ * sin(azimuth), cosZ);
}

// =================================================================================================
// Public helper API
// =================================================================================================

float3 SampleTransmittanceToSun(Texture2D<float4> transLut, SamplerState transSamp, float altitudeKm, float cosZenith)
{
    float r = clamp(kAtmoBottomRadius + altitudeKm, kAtmoBottomRadius + 0.0001, kAtmoTopRadius - 0.0001);
    float2 uv = TransmittanceParamsToUv(r, cosZenith);
    uv = clamp(uv, 0.5 / kTransmittanceLutSize, 1.0 - 0.5 / kTransmittanceLutSize);
    float3 t = transLut.SampleLevel(transSamp, uv, 0.0).rgb;
    return clamp(t, float3(0.0, 0.0, 0.0), float3(1.0, 1.0, 1.0));
}

// Soften Rayleigh reddening for moonlight so low/horizon moon stays cool silver-blue
// rather than fiery orange-red (solar transmittance stays 100% physical).
float3 ComputeMoonTransmittance(float3 trans)
{
    float lum = dot(trans, float3(0.2126, 0.7152, 0.0722));
    return lerp(float3(lum, lum, lum), trans, 0.20);
}

void GetActiveDirectLight(
    AtmosphereParams atmo,
    Texture2D<float4> transLut,
    SamplerState transSamp,
    out float3 lightDir,
    out float3 lightIrradiance)
{
    float3 sunDir = normalize(atmo.SunDirection);
    float3 moonDir = normalize(atmo.MoonDirection);
    if (sunDir.z >= kSunActiveMinZ)
    {
        lightDir = sunDir;
        float3 trans = SampleTransmittanceToSun(transLut, transSamp, atmo.CameraAltitudeKm, sunDir.z);
        float horizFade = smoothstep(kSunActiveMinZ, 0.03, sunDir.z);
        lightIrradiance = atmo.SunIrradianceScale * trans * horizFade * saturate(atmo.DayFactor);
    }
    else
    {
        lightDir = moonDir;
        float3 trans = ComputeMoonTransmittance(SampleTransmittanceToSun(transLut, transSamp, atmo.CameraAltitudeKm, moonDir.z));
        float horizFade = smoothstep(-kSunActiveMinZ, 0.08, moonDir.z);
        lightIrradiance = atmo.MoonIrradianceScale.xyz * trans * horizFade * saturate(atmo.NightFactor);
    }
    lightIrradiance = clamp(lightIrradiance, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

float3 SampleSkyView(Texture2D<float4> skyViewLut, SamplerState skySamp, float3 dir, float3 sunDir)
{
    float2 uv = SkyViewDirToUv(dir, sunDir, kAtmoBottomRadius + 0.01);
    float3 sky = skyViewLut.SampleLevel(skySamp, uv, 0.0).rgb;
    return clamp(sky, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

float3 SampleSkyViewAtAltitude(Texture2D<float4> skyViewLut, SamplerState skySamp, float3 dir, float3 sunDir, float altitudeKm)
{
    float2 uv = SkyViewDirToUv(dir, sunDir, kAtmoBottomRadius + clamp(altitudeKm, 0.001, 99.0));
    float3 sky = skyViewLut.SampleLevel(skySamp, uv, 0.0).rgb;
    return clamp(sky, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

float3 EvalSunDiscInternal(float3 d, AtmosphereParams atmo, Texture2D<float4> transLut, SamplerState transSamp)
{
    float3 s = normalize(atmo.SunDirection);
    float chord = length(d - s);
    float coneChord = 2.0 * sin(kSunAngularRadius * 0.5);
    if (chord > coneChord) return float3(0.0, 0.0, 0.0);

    float horizonFade = smoothstep(-0.015, 0.01, d.z) * smoothstep(-0.025, 0.015, s.z);
    if (horizonFade <= 0.0) return float3(0.0, 0.0, 0.0);

    float rFrac = saturate(chord / max(coneChord, 1e-6));
    float muLimb = sqrt(max(0.0, 1.0 - rFrac * rFrac));
    float limbDarkening = 0.6 + 0.4 * muLimb;

    float3 trans = SampleTransmittanceToSun(transLut, transSamp, atmo.CameraAltitudeKm, max(d.z, -0.05));
    float3 radiance = atmo.SunIrradianceScale * (kSunPdf * limbDarkening * horizonFade) * trans;
    return clamp(radiance, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

float3 EvalMoonDiscInternal(float3 d, AtmosphereParams atmo, Texture2D<float4> transLut, SamplerState transSamp)
{
    float3 m = normalize(atmo.MoonDirection);
    float chord = length(d - m);
    float coneChord = 2.0 * sin(kMoonAngularRadius * 0.5);
    if (chord > coneChord) return float3(0.0, 0.0, 0.0);

    float horizonFade = smoothstep(-0.015, 0.015, d.z) * smoothstep(-0.025, 0.02, m.z);
    if (horizonFade <= 0.0) return float3(0.0, 0.0, 0.0);

    // Subtle procedural lunar maria shading in moon-tangent coordinates (mean ~= 1.0 so disc integral matches MoonIrradianceScale).
    float3 b1, b2;
    BuildOrthonormalBasis(m, b1, b2);
    float2 diskUv = float2(dot(d - m, b1), dot(d - m, b2)) / max(coneChord, 1e-6);
    float maria = 1.00 + 0.14 * sin(diskUv.x * 7.5 + 0.6) * cos(diskUv.y * 6.3 - 0.4)
                       + 0.08 * sin((diskUv.x + diskUv.y) * 13.0);
    float rFrac = saturate(chord / max(coneChord, 1e-6));
    float edgeSoft = sqrt(max(0.0, 1.0 - rFrac * rFrac * 0.85)) * (1.0 / 0.74);

    float3 trans = ComputeMoonTransmittance(SampleTransmittanceToSun(transLut, transSamp, atmo.CameraAltitudeKm, max(d.z, -0.05)));
    // Physical radiance L = E_moon / Omega_moon (~1040..1950, well inside FP16) so smooth/mirror
    // moon reflections match NEE moonlight irradiance cleanly during twilight and night.
    float3 moonBase = atmo.MoonIrradianceScale.xyz * (kMoonPdf * saturate(atmo.NightFactor));
    float3 radiance = moonBase * (maria * edgeSoft * horizonFade) * trans;
    return clamp(radiance, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

float3 SampleSunAndMoonDisc(float3 dir, AtmosphereParams atmo, Texture2D<float4> transLut, SamplerState transSamp)
{
    float3 d = normalize(dir);
    float3 sun = EvalSunDiscInternal(d, atmo, transLut, transSamp);
    float3 moon = EvalMoonDiscInternal(d, atmo, transLut, transSamp);
    return clamp(sun + moon, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

uint AtmoHash3(uint3 v)
{
    uint h = v.x * 374761393u + v.y * 668265263u + v.z * 2147483647u;
    h = (h ^ (h >> 13u)) * 1274126177u;
    return h ^ (h >> 16u);
}

float3 SampleNightStars(float3 dir, float timeOfDay, float nightFactor, float3 trans)
{
    if (nightFactor <= 0.001) return float3(0.0, 0.0, 0.0);
    float3 d = normalize(dir);
    if (d.z <= 0.01) return float3(0.0, 0.0, 0.0);

    // Slowly rotate the celestial sphere around the inclined polar axis.
    float angle = timeOfDay * (2.0 * kPi);
    float ca = cos(angle);
    float sa = sin(angle);
    float3 rd = float3(d.x * ca - d.z * sa, d.y, d.x * sa + d.z * ca);

    // Grid on normalized 3D direction cube (stretch-free around zenith).
    const float cellScale = 140.0;
    float3 p = rd * cellScale;
    int3 cell = int3(floor(p));
    float3 f = frac(p);

    uint h = AtmoHash3(uint3(cell + int3(4096, 4096, 4096)));
    float prob = float(h & 0xFFFFu) / 65535.0;
    if (prob < 0.992) return float3(0.0, 0.0, 0.0);

    float3 starPos = float3(
        float((h >> 8u) & 255u) / 255.0,
        float((h >> 16u) & 255u) / 255.0,
        float((h >> 24u) & 255u) / 255.0
    );
    starPos = lerp(float3(0.25, 0.25, 0.25), float3(0.75, 0.75, 0.75), starPos);

    float dist = length(f - starPos);
    float core = saturate(1.0 - dist / 0.16);
    float brightness = core * core * core;

    uint h2 = AtmoHash3(uint3(cell ^ int3(9176, 1337, 4242)));
    float magRand = float(h2 & 1023u) / 1023.0;
    float intensity = 0.04 + 0.55 * (magRand * magRand * magRand);

    float temp = float((h2 >> 10u) & 255u) / 255.0;
    float3 starColor = lerp(float3(0.72, 0.84, 1.0), float3(1.0, 0.90, 0.74), temp);

    float horizonFade = smoothstep(0.01, 0.14, d.z);
    float3 outStar = starColor * (brightness * intensity * horizonFade * saturate(nightFactor)) * trans;
    return clamp(outStar, float3(0.0, 0.0, 0.0), float3(10.0, 10.0, 10.0));
}

float3 SampleAtmosphereSky(
    float3 dir,
    AtmosphereParams atmo,
    Texture2D<float4> skyViewLut,
    SamplerState skySamp,
    Texture2D<float4> transLut,
    SamplerState transSamp,
    float includeSunDiscWeight)
{
    float3 d = normalize(dir);
    float3 sky = SampleSkyViewAtAltitude(skyViewLut, skySamp, d, atmo.SunDirection, atmo.CameraAltitudeKm);

    float3 sunDir = normalize(atmo.SunDirection);
    bool sunIsActive = (sunDir.z >= kSunActiveMinZ);
    float sunWeight = sunIsActive ? saturate(includeSunDiscWeight) : 1.0;
    float moonWeight = sunIsActive ? 1.0 : saturate(includeSunDiscWeight);

    float3 sunDisc = (sunWeight > 0.0) ? EvalSunDiscInternal(d, atmo, transLut, transSamp) * sunWeight : float3(0.0, 0.0, 0.0);
    float3 moonDisc = (moonWeight > 0.0) ? EvalMoonDiscInternal(d, atmo, transLut, transSamp) * moonWeight : float3(0.0, 0.0, 0.0);

    float3 stars = float3(0.0, 0.0, 0.0);
    if (atmo.NightFactor > 0.001 && d.z > 0.01)
    {
        float3 trans = SampleTransmittanceToSun(transLut, transSamp, atmo.CameraAltitudeKm, d.z);
        stars = SampleNightStars(d, atmo.TimeOfDay, atmo.NightFactor, trans);
    }

    return clamp(sky + sunDisc + moonDisc + stars, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

float3 ApplyAerialPerspective(
    float3 color,
    float2 screenUV,
    float linearDepth,
    Texture3D<float4> apLut,
    SamplerState apSamp,
    AtmosphereParams atmo)
{
    if (atmo.AerialEnabled == 0u || linearDepth >= 9999.0 || linearDepth <= 0.0)
    {
        return clamp(color, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
    }

    float maxDist = max(atmo.AerialMaxDist, 1.0);
    float w = clamp(sqrt(max(linearDepth, 0.0) / maxDist), 0.0, 1.0);
    float3 uvw = float3(clamp(screenUV, 0.0, 1.0), w);
    float4 ap = apLut.SampleLevel(apSamp, uvw, 0.0);

    float3 inscatter = max(ap.rgb, float3(0.0, 0.0, 0.0));
    float transmittance = clamp(ap.a, 0.0, 1.0);
    float3 result = color * transmittance + inscatter;
    return clamp(result, float3(0.0, 0.0, 0.0), float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
}

#endif // ATMOSPHERE_SLANG
