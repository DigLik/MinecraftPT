namespace MinecraftPT.Streamline;

/// <summary>
/// Идентификаторы типов буферов и ресурсов рендеринга для тегирования во фреймворке NVIDIA Streamline SDK.
/// Соответствует константам <c>sl::BufferType</c> (<c>kBufferType*</c>) из заголовочного файла <c>sl_core_types.h</c>.
/// </summary>
public enum BufferType : uint
{
    /// <summary>
    /// Буфер глубины сцены (Depth buffer).
    /// <para><b>Важно:</b> Должен быть согласован с матрицей преобразования <c>clipToPrevClip</c> (см. <see cref="Constants"/>).</para>
    /// </summary>
    kBufferTypeDepth = 0,

    /// <summary>
    /// Векторы движения объектов сцены и опционально камеры (Motion Vectors).
    /// </summary>
    kBufferTypeMotionVectors = 1,

    /// <summary>
    /// Буфер цвета со всеми примененными эффектами постобработки, но без элементов пользовательского интерфейса (HUD-less Color).
    /// </summary>
    kBufferTypeHUDLessColor = 2,

    /// <summary>
    /// Входной цветной буфер с примененным субпиксельным сдвигом (jitter) для прохода масштабирования (DLSS SR / DLSS-RR input).
    /// </summary>
    kBufferTypeScalingInputColor = 3,

    /// <summary>
    /// Выходной цветной буфер с результатом масштабирования/реконструкции (DLSS SR / DLSS-RR output).
    /// </summary>
    kBufferTypeScalingOutputColor = 4,

    /// <summary>
    /// Буфер нормалей геометрии в пространстве вида/мира (Normals).
    /// </summary>
    kBufferTypeNormals = 5,

    /// <summary>
    /// Буфер шероховатости поверхностей (Roughness).
    /// </summary>
    kBufferTypeRoughness = 6,

    /// <summary>
    /// Буфер базового диффузного цвета/альбедо поверхностей (Albedo).
    /// </summary>
    kBufferTypeAlbedo = 7,

    /// <summary>
    /// Буфер зеркального альбедо поверхностей (Specular Albedo / F0).
    /// </summary>
    kBufferTypeSpecularAlbedo = 8,

    /// <summary>
    /// Векторы движения зеркальных отражений (Specular Motion Vectors).
    /// </summary>
    kBufferTypeSpecularMotionVectors = 10,

    /// <summary>
    /// Текстура 1x1 или значение экспозиции сцены (Exposure).
    /// </summary>
    kBufferTypeExposure = 13,

    /// <summary>
    /// Упакованный буфер с нормалями в каналах RGB и шероховатостью в альфа-канале A (Normal + Roughness).
    /// Используется для эффективного DLSS Ray Reconstruction при <see cref="DLSSDNormalRoughnessMode.ePacked"/>.
    /// </summary>
    kBufferTypeNormalRoughness = 14,

    /// <summary>
    /// Зашумленный сигнал диффузного освещения и длина луча первичного пересечения (Diffuse Hit Noisy).
    /// </summary>
    kBufferTypeDiffuseHitNoisy = 15,

    /// <summary>
    /// Зашумленный сигнал зеркального освещения и длина отраженного луча (Specular Hit Noisy).
    /// </summary>
    kBufferTypeSpecularHitNoisy = 17,

    /// <summary>
    /// Опциональный коэффициент смещения цвета текущего кадра относительно истории: lerp(history, current, bias) (1 для полного сброса истории).
    /// </summary>
    kBufferTypeBiasCurrentColorHint = 29,

    /// <summary>
    /// Опциональный цветной буфер сцены до отрисовки прозрачных объектов (Color Before Transparency).
    /// </summary>
    kBufferTypeColorBeforeTransparency = 40,

    /// <summary>
    /// Опциональный буфер дистанции пересечения зеркальных лучей (Specular Hit Distance).
    /// </summary>
    kBufferTypeSpecularHitDistance = 42,

    /// <summary>
    /// Линейная глубина сцены (Linear Depth). Необходима при отсутствии <see cref="kBufferTypeDepth"/>.
    /// </summary>
    kBufferTypeLinearDepth = 49
}
