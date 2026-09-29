using Xunit;

namespace MinecraftPT.Tests.Sampling;

public class StbnSamplerTests
{
    private const int Width = 128;
    private const int Height = 128;
    private const int Slices = 128;
    private const int Channels = 4;
    private const int ExpectedSize = Width * Height * Slices * Channels;

    private static string FindStbnPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "MinecraftPT", "Assets", "Textures", "stbn_rgba_128x128x128.bin");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Could not locate MinecraftPT/Assets/Textures/stbn_rgba_128x128x128.bin");
    }

    private static uint Hash(uint x)
    {
        x = ((x >> 16) ^ x) * 0x45d9f3bu;
        x = ((x >> 16) ^ x) * 0x45d9f3bu;
        x = (x >> 16) ^ x;
        return x;
    }

    private static float Rnd(ref uint seed)
    {
        seed = seed * 747796405u + 2891336453u;
        uint word = ((seed >> ((int)(seed >> 28) + 4)) ^ seed) * 277803737u;
        return ((word >> 22) ^ word) / 4294967296.0f;
    }

    private static (float u, float v) SampleStbn2D(byte[] data, int x, int y, uint sampleSeed, uint dimension, int bounce)
    {
        uint cycle = sampleSeed >> 7;
        uint slice = sampleSeed & 127u;
        uint dimHash = Hash(dimension * 7919u + (uint)bounce * 104729u + 12345u);
        uint cycHash = Hash((cycle * 2654435761u) ^ dimHash);
        int sx = (int)(dimHash & 127u);
        int sy = (int)((dimHash >> 7) & 127u);
        int cx = (x + sx) & 127;
        int cy = (y + sy) & 127;
        int offset = ((int)slice * Width * Height + cy * Width + cx) * Channels;
        float r = data[offset] / 255.0f;
        float g = data[offset + 1] / 255.0f;
        float shiftX = Rnd(ref cycHash);
        float shiftY = Rnd(ref cycHash);
        float u = r + shiftX;
        float v = g + shiftY;
        return (u - MathF.Floor(u), v - MathF.Floor(v));
    }

    private static float ToroidalDelta(float a, float b)
    {
        float d = a - b;
        return d - MathF.Floor(d + 0.5f);
    }

    [Fact]
    public void StbnBinary_HasExactPerSliceUniformity_And_StrongSpatialTemporalBlueNoise()
    {
        byte[] data = File.ReadAllBytes(FindStbnPath());
        Assert.Equal(ExpectedSize, data.Length);

        const int slicePixels = Width * Height;
        const int expectedBinCount = slicePixels / 16;
        var hist = new int[16];

        // Exact 0.00% 16-bin deviation on every single slice and channel
        for (int z = 0; z < Slices; z++)
        {
            int zBase = z * slicePixels * Channels;
            for (int c = 0; c < Channels; c++)
            {
                Array.Clear(hist);
                for (int i = 0; i < slicePixels; i++)
                {
                    hist[data[zBase + i * Channels + c] >> 4]++;
                }
                for (int b = 0; b < 16; b++)
                {
                    Assert.Equal(expectedBinCount, hist[b]);
                }
            }
        }

        // Spatial and temporal high-pass checks across all 4 channels
        for (int c = 0; c < Channels; c++)
        {
            double varVal = 0, varDiffX = 0, varDiffY = 0, varDiffT = 0;
            for (int z = 0; z < Slices; z++)
            {
                int zNext = (z + 1) & 127;
                for (int y = 0; y < Height; y++)
                {
                    int yNext = (y + 1) & 127;
                    for (int x = 0; x < Width; x++)
                    {
                        int xNext = (x + 1) & 127;
                        float v = data[(z * slicePixels + y * Width + x) * Channels + c] / 255.0f;
                        float vx = data[(z * slicePixels + y * Width + xNext) * Channels + c] / 255.0f;
                        float vy = data[(z * slicePixels + yNext * Width + x) * Channels + c] / 255.0f;
                        float vt = data[(zNext * slicePixels + y * Width + x) * Channels + c] / 255.0f;
                        double d = v - 0.5;
                        varVal += d * d;
                        varDiffX += (v - vx) * (v - vx);
                        varDiffY += (v - vy) * (v - vy);
                        varDiffT += (v - vt) * (v - vt);
                    }
                }
            }
            Assert.True(varDiffX / varVal > 2.25, $"Channel {c}: expected spatial X high-pass > 2.25, got {varDiffX / varVal:F4}");
            Assert.True(varDiffY / varVal > 2.25, $"Channel {c}: expected spatial Y high-pass > 2.25, got {varDiffY / varVal:F4}");
            Assert.True(varDiffT / varVal > 2.80, $"Channel {c}: expected temporal T high-pass > 2.80, got {varDiffT / varVal:F4}");
        }

        // RG 2D toroidal neighbor separation & cross-channel independence
        double sumDistX = 0, sumDistT = 0, sumCorrRG = 0;
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = (y * Width + x) * Channels;
                int ix = (y * Width + ((x + 1) & 127)) * Channels;
                int it = (slicePixels + y * Width + x) * Channels;
                float r = data[i] / 255.0f, g = data[i + 1] / 255.0f;
                float rx = data[ix] / 255.0f, gx = data[ix + 1] / 255.0f;
                float rt = data[it] / 255.0f, gt = data[it + 1] / 255.0f;
                float dxr = ToroidalDelta(r, rx), dxg = ToroidalDelta(g, gx);
                float dtr = ToroidalDelta(r, rt), dtg = ToroidalDelta(g, gt);
                sumDistX += MathF.Sqrt(dxr * dxr + dxg * dxg);
                sumDistT += MathF.Sqrt(dtr * dtr + dtg * dtg);
                sumCorrRG += (r - 0.5) * (g - 0.5);
            }
        }
        double meanDistX = sumDistX / slicePixels;
        double meanDistT = sumDistT / slicePixels;
        double corrRG = sumCorrRG / (slicePixels * (1.0 / 12.0));
        Assert.True(meanDistX > 0.41, $"Expected RG spatial toroidal separation > 0.41, got {meanDistX:F4}");
        Assert.True(meanDistT > 0.46, $"Expected RG temporal toroidal separation > 0.46, got {meanDistT:F4}");
        Assert.InRange(corrRG, -0.05, 0.05);
    }

    [Fact]
    public void CranleyPattersonRotation_Breaks128FrameCycle_And_PreservesSliceDeltas()
    {
        byte[] data = File.ReadAllBytes(FindStbnPath());

        var c0 = SampleStbn2D(data, 17, 42, 5, 2, 0);
        var c1 = SampleStbn2D(data, 17, 42, 5 + 128, 2, 0);
        var c2 = SampleStbn2D(data, 17, 42, 5 + 256, 2, 0);

        Assert.True(MathF.Abs(c0.u - c1.u) > 1e-3f || MathF.Abs(c0.v - c1.v) > 1e-3f);
        Assert.True(MathF.Abs(c1.u - c2.u) > 1e-3f || MathF.Abs(c1.v - c2.v) > 1e-3f);

        var pA = SampleStbn2D(data, 10, 20, 3, 0, 1);
        var pB = SampleStbn2D(data, 11, 20, 3, 0, 1);
        var pA0 = SampleStbn2D(data, 10, 20, 3 + 128, 0, 1);
        var pB0 = SampleStbn2D(data, 11, 20, 3 + 128, 0, 1);

        Assert.InRange(MathF.Abs(ToroidalDelta(pA.u, pB.u) - ToroidalDelta(pA0.u, pB0.u)), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(ToroidalDelta(pA.v, pB.v) - ToroidalDelta(pA0.v, pB0.v)), 0f, 1e-5f);
    }
}
