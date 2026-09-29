namespace MinecraftPT.Streamline;

/// <summary>
/// Типы нативных графических ресурсов, передаваемых во фреймворк NVIDIA Streamline SDK.
/// Соответствует перечислению <c>sl::ResourceType</c> (базовый тип <c>char</c>) из заголовочного файла <c>sl_core_types.h</c>.
/// </summary>
public enum ResourceType : sbyte
{
    /// <summary>
    /// Двумерная текстура/изображение (<c>VkImage</c> / <c>ID3D12Resource</c> / <c>ID3D11Texture2D</c>).
    /// </summary>
    eTex2d = 0,

    /// <summary>
    /// Линейный буфер GPU (<c>VkBuffer</c> / <c>ID3D12Resource</c> / <c>ID3D11Buffer</c>).
    /// </summary>
    eBuffer = 1
}
