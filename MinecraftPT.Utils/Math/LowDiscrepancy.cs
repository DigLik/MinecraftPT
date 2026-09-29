using System.Numerics;
using System.Runtime.CompilerServices;

namespace MinecraftPT.Utils.Math;

/// <summary>
/// Ааллокационно-чистые генераторы низкодисперсионных последовательностей (Halton, Sobol, R2).
/// </summary>
public static class LowDiscrepancy
{
    public const float PlasticConstant = 1.324717957244746f;
    public const float R2Alpha1 = 0.7548776662466928f;
    public const float R2Alpha2 = 0.5698402909980533f;
    public const double R2Alpha1Double = 0.75487766624669276005;
    public const double R2Alpha2Double = 0.56984029099805326591;

    public const uint R2Const1 = 0xC140A7A0u; // round(Alpha1Double * 2^32)
    public const uint R2Const2 = 0x91E10DA6u; // round(Alpha2Double * 2^32)

    private const float InvTwoPow32 = 1.0f / 4294967296.0f; // 2^-32 (точное float32)

    #region Bit Manipulation

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ReverseBits(uint x)
    {
        x = ((x & 0x55555555u) << 1) | ((x & 0xAAAAAAAAu) >> 1);
        x = ((x & 0x33333333u) << 2) | ((x & 0xCCCCCCCCu) >> 2);
        x = ((x & 0x0F0F0F0Fu) << 4) | ((x & 0xF0F0F0F0u) >> 4);
        x = ((x & 0x00FF00FFu) << 8) | ((x & 0xFF00FF00u) >> 8);
        return (x << 16) | (x >> 16);
    }

    /// <summary>
    /// Быстрое умножение вектора на бинарную матрицу Паскаля над GF(2) (Ahmed, EGSR 2024).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MultiplyPascalMatrix(uint v)
    {
        v ^= v << 16;
        v ^= (v & 0x00FF00FFu) << 8;
        v ^= (v & 0x0F0F0F0Fu) << 4;
        v ^= (v & 0x33333333u) << 2;
        v ^= (v & 0x55555555u) << 1;
        return v;
    }

    #endregion

    #region Halton & Radical Inverse

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float RadicalInverseBase2(uint index)
        => ReverseBits(index) * InvTwoPow32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float RadicalInverseBase3(uint index)
    {
        uint reversed = 0;
        uint divisor = 1;
        uint i = index;
        while (i > 0)
        {
            uint next = i / 3;
            reversed = reversed * 3 + (i - next * 3);
            divisor *= 3;
            i = next;
        }
        return (float)reversed / divisor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float RadicalInverse(uint index, uint @base)
    {
        if (@base == 2) return RadicalInverseBase2(index);
        if (@base == 3) return RadicalInverseBase3(index);

        uint reversed = 0;
        uint divisor = 1;
        uint i = index;
        while (i > 0)
        {
            uint next = i / @base;
            reversed = reversed * @base + (i - next * @base);
            divisor *= @base;
            i = next;
        }
        return (float)reversed / divisor;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 Halton2D(uint index)
        => new Vector2(RadicalInverseBase2(index), RadicalInverseBase3(index));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 HaltonJitter(uint frameIndex, uint phaseCount = 16)
    {
        uint index = (frameIndex % phaseCount) + 1;
        return new Vector2(RadicalInverseBase2(index) - 0.5f, RadicalInverseBase3(index) - 0.5f);
    }

    #endregion

    #region R2 Sequence (Plastic Constant)

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 R2Sample(uint index, Vector2 offset = default)
    {
        float x = offset.X + unchecked(index * R2Const1) * InvTwoPow32;
        float y = offset.Y + unchecked(index * R2Const2) * InvTwoPow32;
        return new Vector2(x - MathF.Floor(x), y - MathF.Floor(y));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 R2CycleOffset(uint cycle)
    {
        uint t1 = unchecked(cycle * R2Const1);
        uint t2 = unchecked(cycle * R2Const2);
        return new Vector2((t1 >> 8) * (1.0f / 16777216.0f), (t2 >> 8) * (1.0f / 16777216.0f));
    }

    #endregion

    #region Sobol Sequence

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector2 Sobol2D(uint index)
    {
        uint x0 = ReverseBits(index);
        uint x1 = MultiplyPascalMatrix(x0);
        return new Vector2(x0 * InvTwoPow32, x1 * InvTwoPow32);
    }

    #endregion
}