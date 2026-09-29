using Silk.NET.Vulkan;

namespace MinecraftPT.Graphics.Vulkan.Core;

public sealed class VulkanResultException(Result result, string operation)
    : Exception($"{operation} failed: {result}")
{
    public Result Result { get; } = result;
}

internal static class VulkanResultExtensions
{
    /// <summary>Бросает исключение для любого кода ошибки (отрицательного VkResult).</summary>
    public static void Check(this Result result, string operation)
    {
        if (result < Result.Success)
            throw new VulkanResultException(result, operation);
    }
}
