namespace MinecraftPT.StbnGenerator;

internal static class Program
{
    private static int Main(string[] args)
    {
        string outPath = args.Length > 0
            ? Path.GetFullPath(args[0])
            : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "MinecraftPT", "Assets", "Textures", "stbn_rgba_128x128x128.bin"));

        int depth = StbnGenerator.DefaultDepth;
        for (int i = 1; i < args.Length - 1; i++)
        {
            if (args[i] == "--depth" && int.TryParse(args[i + 1], out int d)) depth = d;
        }

        var dir = Path.GetDirectoryName(outPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var totalSw = System.Diagnostics.Stopwatch.StartNew();
        byte[] data = StbnGenerator.GenerateRgba(depth: depth);
        File.WriteAllBytes(outPath, data);
        Console.WriteLine($"[STBN] Wrote {data.Length:N0} bytes -> {outPath} in {totalSw.Elapsed.TotalSeconds:F2}s");
        return 0;
    }
}
