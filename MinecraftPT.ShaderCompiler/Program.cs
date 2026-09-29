using Slangc.NET;

namespace MinecraftPT.ShaderCompiler;

internal class Program
{
    private static int Main(string[] args)
    {
        SlangNativeBootstrap.EnsureInitialized();

        if (args.Length < 2)
        {
            Console.WriteLine("Usage: MinecraftPT.ShaderCompiler <input_shader_path> <output_spv_path> [-I <include_dir>]...");
            return 1;
        }

        string inputPath = Path.GetFullPath(args[0].Trim('"', '\''));
        string outputPath = Path.GetFullPath(args[1].Trim('"', '\''));

        if (!File.Exists(inputPath))
        {
            Console.Error.WriteLine($"Error: Input file '{inputPath}' does not exist.");
            return 1;
        }

        var includeDirs = new List<string>();
        string? inputDir = Path.GetDirectoryName(inputPath);
        if (!string.IsNullOrEmpty(inputDir))
        {
            includeDirs.Add(inputDir);
        }

        for (int i = 2; i < args.Length; i++)
        {
            if (args[i] == "-I" && i + 1 < args.Length)
            {
                string rawDir = args[++i].Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(rawDir))
                {
                    string dir = Path.GetFullPath(rawDir);
                    if (!includeDirs.Contains(dir))
                    {
                        includeDirs.Add(dir);
                    }
                }
            }
        }

        Console.WriteLine($"Compiling with Slang: {inputPath} -> {outputPath}");
        Console.WriteLine($"Include directories: {string.Join(", ", includeDirs)}");

        try
        {
            var compilerArgs = new List<string>
            {
                inputPath,
                "-target", "spirv",
                "-entry", "main",
                "-fvk-use-dx-layout",
                "-matrix-layout-column-major"
            };

            foreach (var inc in includeDirs)
            {
                compilerArgs.Add("-I");
                compilerArgs.Add(inc);
            }

            byte[] spvBytes = SlangCompiler.Compile([.. compilerArgs]);

            string? outDir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(outDir))
            {
                Directory.CreateDirectory(outDir);
            }

            File.WriteAllBytes(outputPath, spvBytes);
            Console.WriteLine($"Successfully compiled to '{outputPath}' ({spvBytes.Length} bytes)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Slang compilation error: {ex.Message}");
            return 1;
        }
    }
}
