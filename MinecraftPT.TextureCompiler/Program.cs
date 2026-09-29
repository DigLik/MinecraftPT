using System.IO.Compression;

using StbImageSharp;

if (args.Length < 2)
{
    Console.WriteLine("Usage: TextureCompiler <input.png> <output.ztex>");
    return;
}

string inputPath = args[0];
string outputPath = args[1];

using var stream = File.OpenRead(inputPath);
var image = ImageResult.FromStream(stream, ColorComponents.RedGreenBlueAlpha);

int maxLen = checked((int)ZstandardEncoder.GetMaxCompressedLength(image.Data.Length));
byte[] compressedData = new byte[maxLen];
if (!ZstandardEncoder.TryCompress(image.Data, compressedData, out int bytesWritten, quality: 3, windowLog2: ZstandardCompressionOptions.DefaultWindowLog2))
    throw new InvalidOperationException($"Failed to compress texture '{inputPath}' with Zstandard.");

File.WriteAllBytes(outputPath, compressedData.AsSpan(0, bytesWritten));