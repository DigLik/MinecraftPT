using System.Runtime.InteropServices;

namespace MinecraftPT.Engine.Abstractions.Graphics;

[StructLayout(LayoutKind.Sequential, Size = 16)]
public struct MaterialData
{
    public Half AbsorptionR;
    public Half AbsorptionG;
    public Half AbsorptionB;
    public Half Ior;
    public float Type;
    public uint Pad;
}
