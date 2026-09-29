#ifndef COMMON_SLANG
#define COMMON_SLANG

#include "structs.slang"
#include "sampling.slang"

// Альфа-тест non-opaque геометрии при обходе RayQuery. Без OMM это единственное, что
// делает листву (Cutout) прозрачной; порог совпадает с бейком OMM (alpha >= 128)
bool IsAlphaTestedMaterial(MaterialData mat)
{
    return mat.Type == 1.0 || mat.Type == 2.0;
}

bool IsAlphaRejected(MaterialData mat, float alpha)
{
    return (mat.Type == 1.0) ? (alpha < 0.5) : (mat.Type == 2.0 && alpha <= 0.85);
}

// Фабричная функция инициализации Payload всеми валидными значениями по умолчанию
Payload InitPayload() {
    Payload p;
    p.hitDistance = -1.0;
    p.normal = float3(0.0, 0.0, 0.0);
    p.roughness = 1.0;
    p.albedo = float3(0.0, 0.0, 0.0);
    p.metallic = 0.0;
    p.emission = float3(0.0, 0.0, 0.0);
    p.opacity = 1.0;
    p.ior = 1.0;
    p.absorption = 0.0;
    return p;
}

// Единые физические константы солнца и политики клампов
static const float kPi = 3.14159265359;
static const float kSunAngularRadius = 0.00466;        // ~0.267° (реальный угловой радиус солнца)
static const float kSunSolidAngle = 6.8221446e-5;       // 2 * PI * (1 - cos(0.00466)) в двойной точности
static const float kSunPdf = 1.0 / kSunSolidAngle;      // ~14658.15 sr^-1
static const float3 kSunColorLinear = pow(float3(1.0, 0.95, 0.8), 2.2);
static const float3 kSunIrradiance = kSunColorLinear * 5.0;
static const float kMaxFp16SafeRadiance = 64000.0;      // Запас до предела half (65504)
static const float kDemodFireflyClamp = 96.0;           // Мягкий порог firefly для демодулированных буферов DLSS-RR

// Предел яркости эмиссии, приходящей через диффузные отскоки (FP16-безопасный; демодуляция ограничивается kDemodFireflyClamp).
static const float kMaxIndirectEmission = kMaxFp16SafeRadiance;

// Небо для непрямых лучей: без диска солнца (прямой свет солнца учитывается через NEE + MIS).
float3 SampleSkyNoSun(float3 dir, float3 sunDir)
{
    float3 baseSkyColor = pow(float3(0.4, 0.6, 0.9), 2.2);
    float zenith = saturate(dir.z * 0.5 + 0.5);
    float3 horizonColor = pow(float3(0.7, 0.8, 0.95), 2.2);
    float3 sky = lerp(horizonColor, baseSkyColor, zenith);

    float cosSun = dot(normalize(dir), normalize(sunDir));
    float broadHalo = pow(max(cosSun, 0.0), 32.0) * 0.3;
    return sky + broadHalo * pow(float3(1.0, 0.96, 0.85), 2.2);
}

// Физическая яркость диска солнца (точный радиус kSunAngularRadius, без потери точности FP32 около cos = 1).
// Истинная L = E_sun / Omega_sun (~73k) ограничивается до kMaxFp16SafeRadiance на выходе в rgba16f.
float3 SampleSunDiscRadiance(float3 dir, float3 sunDir)
{
    float3 d = normalize(dir);
    float3 s = normalize(sunDir);
    float chord = length(d - s);
    float coneChord = 2.0 * sin(kSunAngularRadius * 0.5);
    if (chord <= coneChord)
    {
        return min(kSunIrradiance * kSunPdf, float3(kMaxFp16SafeRadiance, kMaxFp16SafeRadiance, kMaxFp16SafeRadiance));
    }
    return float3(0.0, 0.0, 0.0);
}

// Точный неполяризованный диэлектрический Френель (корректен при n1 > n2 и плавно доходит до TIR = 1.0)
float EvalDielectricFresnel(float cosI, float n1, float n2)
{
    cosI = saturate(cosI);
    if (n1 <= 0.0 || n2 <= 0.0) return 0.0;
    float eta = n1 / n2;
    float sinT2 = eta * eta * (1.0 - cosI * cosI);
    if (sinT2 >= 1.0) return 1.0;
    float cosT = sqrt(max(1.0 - sinT2, 0.0));
    float rs = (n1 * cosI - n2 * cosT) / max(n1 * cosI + n2 * cosT, 1e-6);
    float rp = (n2 * cosI - n1 * cosT) / max(n2 * cosI + n1 * cosT, 1e-6);
    return saturate(0.5 * (rs * rs + rp * rp));
}

// Физический расчет спектра неба с видимым диском солнца и рассеянием
float3 SampleSkyAndSun(float3 dir, float3 sunDir)
{
    return SampleSkyNoSun(dir, sunDir) + SampleSunDiscRadiance(dir, sunDir);
}

#endif // COMMON_SLANG

