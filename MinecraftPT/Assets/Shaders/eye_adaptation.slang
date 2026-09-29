#ifndef EYE_ADAPTATION_SLANG
#define EYE_ADAPTATION_SLANG

[[vk::image_format("rgba16f")]] RWTexture2D<float4> InHDRColor : register(u0, space0);
[[vk::image_format("r32f")]] RWTexture2D<float> OutExposure : register(u1, space0);

struct EyeAdaptationConstants
{
    float DeltaTime;
    float MinExposure;
    float MaxExposure;
    float TargetLuminance;
    float AdaptSpeedUp;
    float AdaptSpeedDown;
};

[[vk::push_constant]]
ConstantBuffer<EyeAdaptationConstants> pushConst;

groupshared float s_LumaSum[256];

[shader("compute")]
[numthreads(16, 16, 1)]
void main(uint3 id : SV_DispatchThreadID, uint localIndex : SV_GroupIndex)
{
    uint2 dims;
    InHDRColor.GetDimensions(dims.x, dims.y);

    // Сэмплирование сетки пикселей по экрану
    // 16x16 группа потоков (256 потоков), каждый поток сэмплирует 8x8 точек = 16384 сэмпла
    float threadLogLumaSum = 0.0;
    const int SAMPLES_PER_AXIS = 8;
    
    float2 stepUV = float2(dims) / float2(16 * SAMPLES_PER_AXIS, 16 * SAMPLES_PER_AXIS);

    [unroll]
    for (int sy = 0; sy < SAMPLES_PER_AXIS; sy++)
    {
        [unroll]
        for (int sx = 0; sx < SAMPLES_PER_AXIS; sx++)
        {
            uint2 sampleCoord = uint2(
                (id.x * SAMPLES_PER_AXIS + sx) * stepUV.x,
                (id.y * SAMPLES_PER_AXIS + sy) * stepUV.y
            );
            sampleCoord = min(sampleCoord, dims - 1);

            float3 rgb = InHDRColor[sampleCoord].rgb;
            // Стандартный фотометрический расчет яркости Rec.709
            float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
            // Отсекаем точечные сверхъяркие выбросы (диск солнца, зеркальные блики),
            // чтобы они не ослепляли алгоритм экспозиции и не гасили весь остальной мир
            float clampedLuma = clamp(luma, 0.01, 3.5);
            threadLogLumaSum += log2(clampedLuma);
        }
    }

    s_LumaSum[localIndex] = threadLogLumaSum;
    GroupMemoryBarrierWithGroupSync();

    // Параллельная бинарная редукция суммы в группе
    [unroll]
    for (uint s = 128; s > 0; s >>= 1)
    {
        if (localIndex < s)
        {
            s_LumaSum[localIndex] += s_LumaSum[localIndex + s];
        }
        GroupMemoryBarrierWithGroupSync();
    }

    if (localIndex == 0)
    {
        const float totalSamples = float(256 * SAMPLES_PER_AXIS * SAMPLES_PER_AXIS);
        float avgLogLuma = s_LumaSum[0] / totalSamples;
        float avgLuma = exp2(avgLogLuma);

        float currentExposure = OutExposure[uint2(0, 0)];
        if (currentExposure <= 0.0 || isnan(currentExposure) || isinf(currentExposure))
        {
            currentExposure = 1.0;
        }

        // Целевая экспозиция для достижения TargetLuminance (например, 0.18 middle gray)
        float targetExposure = clamp(pushConst.TargetLuminance / max(avgLuma, 0.0001), pushConst.MinExposure, pushConst.MaxExposure);

        // Физиологическая модель адаптации глаза:
        // Адаптация к яркости (зрачок сужается быстро) vs адаптация к темноте (родопсин восстанавливается медленно)
        float speed = (targetExposure < currentExposure) ? pushConst.AdaptSpeedUp : pushConst.AdaptSpeedDown;
        float dt = clamp(pushConst.DeltaTime, 0.0001, 0.1);
        float factor = 1.0 - exp(-dt * speed);
        float newExposure = lerp(currentExposure, targetExposure, factor);

        OutExposure[uint2(0, 0)] = newExposure;
    }
}

#endif // EYE_ADAPTATION_SLANG
