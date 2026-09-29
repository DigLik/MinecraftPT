#ifndef TONEMAP_SLANG
#define TONEMAP_SLANG

// Входы привязаны как STORAGE_IMAGE (см. VulkanPostProcessPipeline), поэтому объявляются как RWTexture2D, а не Texture2D (sampled image)
[[vk::image_format("rgba16f")]] RWTexture2D<float4> InHDRImage : register(u0, space0);
[[vk::image_format("r32f")]] RWTexture2D<float> InExposure : register(u1, space0);
// Выход — swapchain-изображение (RGBA8/BGRA8/RGBA16F в зависимости от режима), формат неизвестен на этапе компиляции
[[vk::image_format("unknown")]] RWTexture2D<float4> OutLDRImage : register(u2, space0);

struct TonemapConstants
{
    uint IsHDR;
    float MaxLuminance;
    float PaperWhiteLuminance;
    float Pad;
};

[[vk::push_constant]]
ConstantBuffer<TonemapConstants> pushConst;

// 1. Входная матрица сжатия цветового охвата (Rec.709 -> AgX Wide Gamut Inset)
static const float3x3 AGX_INSET_MATRIX = float3x3(
    0.842479062253094,  0.0784335999999992, 0.0792237451477643,
    0.0423282422610123, 0.878468036492047,  0.0791616664984342,
    0.0423756549057051, 0.0784336,          0.879142973418866
);

// 2. Выходная матрица восстановления (AgX Log -> Rec.709 Outset, row-major inverse of AGX_INSET_MATRIX)
static const float3x3 AGX_OUTSET_MATRIX = float3x3(
     1.196879031395797, -0.098020906009122, -0.099030241629600,
    -0.052897160513291,  1.151903422201112, -0.098955330376843,
    -0.052971609257553, -0.098043475037705,  1.151073175515246
);

// Аналитическая сигмоида AgX (полином 6-й степени, аппроксимирующий B-spline Трои Соботки)
float3 AgXCurve(float3 val)
{
    float3 x2 = val * val;
    float3 x4 = x2 * x2;
    return 15.5 * x4 * x2
         - 40.14 * x4 * val
         + 31.96 * x4
         - 6.868 * x2 * val
         + 0.4298 * x2
         + 0.1191 * val
         - 0.00232;
}

// Pure Natural AgX Tone-Mapping (натуральные цвета для SDR дисплеев)
float3 TonemapAgX(float3 color)
{
    color = max(color, float3(0.0, 0.0, 0.0));

    // Шаг 1: Перевод в пространство сжатого цветового охвата AgX (предотвращает Hue Shift)
    color = mul(AGX_INSET_MATRIX, color);

    // Шаг 2: Логарифмическое кодирование (16.5 стопов: от -12.47 до +4.02 EV)
    const float min_ev = -12.47393;
    const float max_ev = 4.026069;
    color = clamp(log2(max(color, 1e-6)), min_ev, max_ev);
    color = (color - min_ev) / (max_ev - min_ev);

    // Шаг 3: Наложение сигмоиды сжатия динамического диапазона
    color = clamp(AgXCurve(color), 0.0, 1.0);

    // Естественный контраст (Natural Contrast): устраняет белесый "log-look" базового профиля
    // Делает средние тона сочными и натуральными, сохраняя физические свойства AgX
    color = pow(color, float3(1.14, 1.14, 1.14));

    // Шаг 4: Возврат в цветовое пространство Rec.709
    color = mul(AGX_OUTSET_MATRIX, color);

    // Vulkan Swapchain настроен на прямой прием sRGB через R8G8B8A8_UNORM / B8G8R8A8_UNORM (SpaceSrgbNonlinearKhr),
    // поэтому аппаратно принимает готовый нелинейный sRGB 1:1 без повторной гамма-конверсии
    return saturate(color);
}

// Физически корректный scRGB HDR вывод с масштабированием под целевую яркость бумаги (Paper White)
// и плавным сведением экстремальных светов (Highlights Roll-off) к пиковой яркости монитора
float3 ResolveHDRscRGB(float3 color, float maxLuma, float paperWhite)
{
    color = max(color, float3(0.0, 0.0, 0.0));

    // В стандарте Windows scRGB значение 1.0 = 80 нит
    // Масштабируем диффузный белый сцены к комфортной дневной яркости Paper White (например 240 нит -> scale = 3.0)
    float paperScale = max(paperWhite, 80.0) / 80.0;
    color *= paperScale;

    // Пиковая яркость дисплея в единицах scRGB (например 1037.5 нит / 80 = 12.97 scRGB)
    float maxScRGB = max(maxLuma / 80.0, paperScale);

    // Точка колена (Knee): до ~500 нит изображение на 100% линейно (честные физические цвета)
    float knee = min(paperScale * 2.2, maxScRGB * 0.55);

    // Расчет фотометрической яркости пикселя (Rec.709)
    float luma = dot(color, float3(0.2126, 0.7152, 0.0722));

    // Мягкое плавное сведение светов (солнце, зеркальные блики) к физическому пику матрицы без клиппинга
    if (luma > knee)
    {
        float excess = luma - knee;
        float room = maxScRGB - knee;
        float compressedLuma = knee + room * (excess / (excess + room));
        color *= (compressedLuma / max(luma, 1e-5));
    }

    return color;
}

[shader("compute")]
[numthreads(8, 8, 1)]
void main(uint3 id : SV_DispatchThreadID)
{
    uint2 pixelCoord = id.xy;
    uint2 dims;
    InHDRImage.GetDimensions(dims.x, dims.y);
    if (pixelCoord.x >= dims.x || pixelCoord.y >= dims.y) return;

    // Чтение динамической экспозиции глаза
    float exposure = InExposure[uint2(0, 0)];
    if (exposure <= 0.0 || isnan(exposure) || isinf(exposure))
    {
        exposure = 1.0;
    }

    float3 hdrColor = InHDRImage[pixelCoord].rgb * exposure;

    float3 outColor;
    if (pushConst.IsHDR != 0)
    {
        outColor = ResolveHDRscRGB(hdrColor, pushConst.MaxLuminance, pushConst.PaperWhiteLuminance);
    }
    else
    {
        outColor = TonemapAgX(hdrColor);
    }

    OutLDRImage[pixelCoord] = float4(outColor, 1.0);
}

#endif // TONEMAP_SLANG
