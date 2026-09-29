#ifndef SAMPLING_SLANG
#define SAMPLING_SLANG

// 32-битный целочисленный хэш (Thomas Wang / Bob Jenkins)
uint hash(uint x) {
    x = ((x >> 16) ^ x) * 0x45d9f3bu;
    x = ((x >> 16) ^ x) * 0x45d9f3bu;
    x = (x >> 16) ^ x;
    return x;
}

// Быстрый псевдослучайный генератор (PCG/Xorshift)
float rnd(inout uint seed) {
    seed = seed * 747796405u + 2891336453u;
    uint word = ((seed >> ((seed >> 28u) + 4u)) ^ seed) * 277803737u;
    return float((word >> 22u) ^ word) / 4294967296.0;
}

// Равномерная выборка единичного 2D диска
float2 SampleUnitDisk(float2 u) {
    float r = sqrt(u.x);
    float theta = u.y * 6.28318530718;
    return float2(r * cos(theta), r * sin(theta));
}

// Равномерная выборка поверхности единичной 3D сферы
float3 SampleUnitSphere(float2 u) {
    float z = u.x * 2.0 - 1.0;
    float phi = u.y * 6.28318530718;
    float r = sqrt(max(0.0, 1.0 - z * z));
    return float3(r * cos(phi), r * sin(phi), z);
}

// Построение безветвевого ортонормированного базиса (Duff et al. 2017)
void BuildOrthonormalBasis(float3 n, out float3 b1, out float3 b2) {
    float sign = (n.z >= 0.0f) ? 1.0f : -1.0f;
    float a = -1.0f / (sign + n.z);
    float b = n.x * n.y * a;
    b1 = float3(1.0f + sign * n.x * n.x * a, sign * b, -sign * n.x);
    b2 = float3(b, sign + n.y * n.y * a, -n.y);
}

// Точный UV-ортонормированный базис (T = +U, B = +V) из рёбер треугольника и UV.
// Сохраняет направление +V (вниз для DX-нормалей) и откатывается на BuildOrthonormalBasis при вырожденных UV.
void BuildTriangleTBN(
    float3 p0, float3 p1, float3 p2,
    float2 uv0, float2 uv1, float2 uv2,
    float3 geomNormal,
    out float3 outT,
    out float3 outB)
{
    float3 e1 = p1 - p0;
    float3 e2 = p2 - p0;
    float2 duv1 = uv1 - uv0;
    float2 duv2 = uv2 - uv0;
    float det = duv1.x * duv2.y - duv1.y * duv2.x;
    if (abs(det) > 1e-8)
    {
        float invDet = 1.0 / det;
        float3 T = (e1 * duv2.y - e2 * duv1.y) * invDet;
        float3 B = (e2 * duv1.x - e1 * duv2.x) * invDet;
        T -= geomNormal * dot(geomNormal, T);
        B -= geomNormal * dot(geomNormal, B);
        float lenT = length(T);
        float lenB = length(B);
        if (lenT > 1e-6 && lenB > 1e-6)
        {
            outT = T / lenT;
            outB = B / lenB;
            return;
        }
    }
    BuildOrthonormalBasis(geomNormal, outT, outB);
}

// Точная равномерная выборка сферического конуса солнца (без потери точности FP32 около cos = 1).
// PDF строго равен 1 / (2 * PI * (1 - cos(sunRadius))).
float3 SampleSunDirection(float3 sunDir, float2 u, float sunRadius) {
    float3 b1, b2;
    BuildOrthonormalBasis(sunDir, b1, b2);
    float sinHalf = sin(sunRadius * 0.5);
    float oneMinusCosMax = 2.0 * sinHalf * sinHalf;
    float oneMinusCos = u.x * oneMinusCosMax;
    float cosTheta = 1.0 - oneMinusCos;
    float sinTheta = sqrt(max(0.0, oneMinusCos * (2.0 - oneMinusCos)));
    float phi = u.y * 6.28318530718;
    return normalize(b1 * (sinTheta * cos(phi)) + b2 * (sinTheta * sin(phi)) + sunDir * cosTheta);
}

// Косинусоидально-взвешенная выборка полусферы
float3 SampleCosineHemisphere(float3 n, float2 u) {
    float phi = u.x * 6.28318530718;
    float r = sqrt(u.y);
    float x = r * cos(phi);
    float y = r * sin(phi);
    float z = sqrt(max(0.0, 1.0 - u.y));
    
    float3 u_vec, v_vec;
    BuildOrthonormalBasis(n, u_vec, v_vec);
    return x * u_vec + y * v_vec + z * n;
}

// Spatio-Temporal Blue Noise (собственный Void-and-Cluster STBN 128x128x128 RGBA8) с тороидальной ротацией Кранли–Паттерсона.
// Каналы: RG — 2D-векторный STBN (BRDF, солнце), B — 1D STBN #1 (выбор лоба), A — 1D STBN #2 (Russian Roulette).
// В пределах 128-кадрового окна сдвиг постоянен (сохраняются пространственный и временной синие спектры);
// при смене цикла (sampleSeed >> 7) сдвиг обновляется, устраняя повтор в DLSS-RR.
// dimension: 0 = Diffuse BRDF, 1 = Specular BRDF, 2 = Sun Light, 3 = Material lobe, 4 = Russian Roulette.
float2 SampleSTBN2D(Texture2DArray stbnTex, uint2 pixel, uint sampleSeed, uint dimension, int bounce)
{
    uint cycle = sampleSeed >> 7u;
    uint slice = sampleSeed & 127u;
    uint dimHash = hash(dimension * 7919u + uint(bounce) * 104729u + 12345u);
    uint cycHash = hash(cycle * 2654435761u ^ dimHash);
    int2 spatialShift = int2(int(dimHash & 127u), int((dimHash >> 7u) & 127u));
    int2 coord = (int2(pixel) + spatialShift) & 127;
    float2 bn = stbnTex.Load(int4(coord.x, coord.y, int(slice), 0)).rg;
    float2 cpShift = float2(rnd(cycHash), rnd(cycHash));
    return frac(bn + cpShift);
}

// Выделенный скалярный канал STBN (channel = 2 -> B, channel = 3 -> A) для 1D-решений без пересечения с RG.
float SampleSTBN1D(Texture2DArray stbnTex, uint2 pixel, uint sampleSeed, uint dimension, int bounce, uint channel)
{
    uint cycle = sampleSeed >> 7u;
    uint slice = sampleSeed & 127u;
    uint dimHash = hash(dimension * 7919u + uint(bounce) * 104729u + channel * 31337u + 12345u);
    uint cycHash = hash(cycle * 2654435761u ^ dimHash);
    int2 spatialShift = int2(int(dimHash & 127u), int((dimHash >> 7u) & 127u));
    int2 coord = (int2(pixel) + spatialShift) & 127;
    float4 texel = stbnTex.Load(int4(coord.x, coord.y, int(slice), 0));
    float bn = (channel == 3u) ? texel.a : texel.b;
    return frac(bn + rnd(cycHash));
}

// =================================================================================================
// Аналитическая аппроксимация Split-Sum для зеркального EnvBRDF (GGX Smith)
// Референс: Brian Karis (2013), "Real Shading in Unreal Engine 4" / Dimitar Lazarov (2013)
// Гарантирует строгое сохранение энергии, отсутствие делений на ноль и exact 1.0 при NoV=1, rough=0.
// =================================================================================================
half2 EnvBRDFApproxLazarov(half Roughness, half NoV)
{
    const half4 c0 = half4(-1.0h, -0.0275h, -0.572h, 0.022h);
    const half4 c1 = half4( 1.0h,  0.0425h,  1.040h, -0.040h);
    half4 r = Roughness * c0 + c1;
    half a004 = min(r.x * r.x, exp2(-9.28h * NoV)) * r.x + r.y;
    half2 AB = half2(-1.04h, 1.04h) * a004 + r.zw;
    return saturate(AB);
}

half3 EnvBRDFApprox(half3 SpecularColor, half Roughness, half NoV)
{
    half2 AB = EnvBRDFApproxLazarov(Roughness, NoV);
    return SpecularColor * AB.x + AB.y;
}

float2 EnvBRDFApproxLazarov(float Roughness, float NoV)
{
    return (float2)EnvBRDFApproxLazarov((half)Roughness, (half)NoV);
}

float3 EnvBRDFApprox(float3 SpecularColor, float Roughness, float NoV)
{
    return (float3)EnvBRDFApprox((half3)SpecularColor, (half)Roughness, (half)NoV);
}

// Скорректированная полиномиальная аппроксимация (совместимость с сигнатурой RTG Ch. 32 / NVIDIA NRD)
// Принимает линейную шероховатость roughness = sqrt(alpha) и устраняет потерю 42% энергии при NoV=1
float3 EnvBRDFApprox2(float3 SpecularColor, float alpha, float NoV)
{
    float roughness = sqrt(saturate(alpha));
    return EnvBRDFApprox(SpecularColor, roughness, NoV);
}

// =================================================================================================
// Выборка видимых нормалей микрограней GGX VNDF (Eric Heitz 2018, JCGT)
// Обеспечивает физически корректное распределение зеркальных лучей, сохранение энергии и
// устранение мерцания/кипения отражений.
// =================================================================================================
float3 SampleGGXVNDF(float3 V, float3 N, float roughness, float2 u)
{
    float alpha = max(roughness * roughness, 0.001);

    float3 T, B;
    BuildOrthonormalBasis(N, T, B);

    // Преобразование вектора наблюдения V (-rayDir) в локальное пространство
    float3 V_local = float3(dot(V, T), dot(V, B), dot(V, N));
    if (V_local.z <= 0.0) {
        V_local.z = 0.001;
    }

    // Растягивание полусферы по параметру шероховатости alpha
    float3 Vh = normalize(float3(alpha * V_local.x, alpha * V_local.y, V_local.z));

    // Ортонормированный базис вокруг Vh
    float lensq = Vh.x * Vh.x + Vh.y * Vh.y;
    float3 T1 = (lensq > 1e-7) ? float3(-Vh.y, Vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    float3 T2 = cross(Vh, T1);

    // Параметризация единичного диска
    float r = sqrt(u.x);
    float phi = 6.28318530718 * u.y;
    float t1 = r * cos(phi);
    float t2 = r * sin(phi);
    float s = 0.5 * (1.0 + Vh.z);
    t2 = (1.0 - s) * sqrt(max(0.0, 1.0 - t1 * t1)) + s * t2;

    // Репроекция на верхнюю полусферу
    float3 Nh = t1 * T1 + t2 * T2 + sqrt(max(0.0, 1.0 - t1 * t1 - t2 * t2)) * Vh;

    // Сжатие обратно в пространство эллипсоида (нормаль микрограни H в мировых координатах)
    float3 H = normalize(T * (alpha * Nh.x) + B * (alpha * Nh.y) + N * max(0.0, Nh.z));
    return H;
}

// Оценка веса пути для выборки GGX VNDF: W = F * G2 / G1 (вычисление в FP32 во избежание subnormal half при малом alpha)
float3 EvalGGXVNDFWeight(float3 V, float3 L, float3 H, float3 N, float roughness, float3 f0)
{
    float alpha = max(roughness * roughness, 0.001);
    float alpha2 = alpha * alpha;

    float NdotV = max(dot(N, V), 0.001);
    float NdotL = max(dot(N, L), 0.001);
    float VdotH = saturate(dot(V, H));

    float Av = sqrt(alpha2 + (1.0 - alpha2) * NdotV * NdotV);
    float Al = sqrt(alpha2 + (1.0 - alpha2) * NdotL * NdotL);
    float num = NdotL * (Av + NdotV);
    float den = NdotL * Av + NdotV * Al;
    float G2OverG1 = saturate(num / max(den, 1e-6));

    // Френель Шлика для металлов и диэлектриков
    float3 F = lerp(f0, float3(1.0, 1.0, 1.0), pow(1.0 - VdotH, 5.0));

    return F * G2OverG1;
}

half3 EvalGGXVNDFWeight(half3 V, half3 L, half3 H, half3 N, half roughness, half3 f0)
{
    return (half3)EvalGGXVNDFWeight((float3)V, (float3)L, (float3)H, (float3)N, (float)roughness, (float3)f0);
}

// PDF выборки видимых нормалей микрограней GGX VNDF: D(H) * G1(V) / (4 * NdotV)
float EvalGGXVNDFPdf(float3 V, float3 L, float3 N, float roughness)
{
    float NdotV = dot(N, V);
    float NdotL = dot(N, L);
    if (NdotV <= 0.0 || NdotL <= 0.0) return 0.0;

    float alpha = max(roughness * roughness, 0.001);
    float alpha2 = alpha * alpha;
    float3 H = normalize(V + L);
    float NdotH = saturate(dot(N, H));

    float dDenom = (NdotH * NdotH * (alpha2 - 1.0) + 1.0);
    float D = alpha2 / max(3.14159265359 * dDenom * dDenom, 1e-20);
    float G1V = (2.0 * NdotV) / max(NdotV + sqrt(alpha2 + (1.0 - alpha2) * NdotV * NdotV), 1e-7);
    return (D * G1V) / max(4.0 * NdotV, 1e-7);
}

// Масштабируемая степенная эвристика MIS (beta = 2) без переполнений FP32 и NaN при pdf >> 1
float MisPowerHeuristic(float pdfA, float pdfB)
{
    float a = max(pdfA, 0.0);
    float b = max(pdfB, 0.0);
    float m = max(a, b);
    if (m <= 0.0) return 0.0;
    a /= m;
    b /= m;
    float a2 = a * a;
    float b2 = b * b;
    return a2 / max(a2 + b2, 1e-20);
}

// Компенсация энергии многократного рассеяния GGX (Turquin 2019) на основе EnvBRDFApproxLazarov
float3 EvalGGXMultiScatterScale(float3 f0, half2 ab)
{
    float Ess = saturate(float(ab.x) + float(ab.y));
    float3 Favg = f0 + (1.0 - f0) * (1.0 / 21.0);
    return 1.0 + Favg * (1.0 - Ess) / max(Ess, 0.05);
}

// Сохраняющий энергию диффузный вес с учётом однократного и многократного зеркального отражения (Fdez-Agüera 2019)
float3 EvalMultiScatterDiffuseWeight(float3 f0, half2 ab, float metallic)
{
    float3 FssEss = f0 * float(ab.x) + float(ab.y);
    float Ess = saturate(float(ab.x) + float(ab.y));
    float Ems = 1.0 - Ess;
    float3 Favg = f0 + (1.0 - f0) * (1.0 / 21.0);
    float3 Fms = FssEss * Favg / max(1.0 - Ems * Favg, 1e-4);
    return (1.0 - metallic) * saturate(1.0 - (FssEss + Fms * Ems));
}

// Аналитическая оценка Cook-Torrance GGX зеркальной BRDF для прямого света (Smith Joint Vis)
float3 EvalCookTorranceSpec(float3 N, float3 V, float3 L, float roughness, float3 f0)
{
    float alpha = max(roughness * roughness, 0.001);
    float alpha2 = alpha * alpha;

    float NdotL = saturate(dot(N, L));
    float NdotV = max(dot(N, V), 0.001);

    float3 H = normalize(V + L);
    float NdotH = saturate(dot(N, H));
    float VdotH = saturate(dot(V, H));

    // D (GGX)
    float dDenom = (NdotH * NdotH * (alpha2 - 1.0) + 1.0);
    float D = alpha2 / max(3.14159265359 * dDenom * dDenom, 1e-20);

    // F (Schlick)
    float3 F = lerp(f0, float3(1.0, 1.0, 1.0), pow(1.0 - VdotH, 5.0));

    // Vis = G / (4 * NdotV * NdotL) по модели Smith Joint (Heitz 2014)
    float lambdaV = NdotL * sqrt((-NdotV * alpha2 + NdotV) * NdotV + alpha2);
    float lambdaL = NdotV * sqrt((-NdotL * alpha2 + NdotL) * NdotL + alpha2);
    float Vis = 0.5 / max(lambdaV + lambdaL, 1e-5);

    return F * (D * Vis);
}

half3 EvalCookTorranceSpec(half3 N, half3 V, half3 L, half roughness, half3 f0)
{
    return (half3)EvalCookTorranceSpec((float3)N, (float3)V, (float3)L, (float)roughness, (float3)f0);
}

#endif // SAMPLING_SLANG
