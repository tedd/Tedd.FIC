using System.Diagnostics;
using System.Runtime.InteropServices;
using Tedd.FIC.Benchmark;

if (args.Length > 0 && args[0] == "--corpus")
{
    CorpusBenchmark.Run(args);
    return;
}

const int width = 512, height = 512;
int iterations = args.Length > 0 ? int.Parse(args[0]) : 7;
Console.WriteLine($"Runtime: {Environment.Version}; OS: {RuntimeInformation.OSDescription}; CPU: {Environment.ProcessorCount} logical processors; 100 warmups and {iterations} timed repetitions per operation; {width}x{height} RGBA");
Console.WriteLine("Image,Codec,Bytes,EncodeMs,DecodeMs");

foreach (string pattern in new[] { "gradient", "graphics", "noise" })
{
    byte[] pixels = Generate(pattern);
    foreach (Codec codec in BenchmarkCodecs.All)
    {
        byte[] encoded = codec.Encode(pixels, width, height);
        byte[] decoded = codec.Decode(encoded);
        if (decoded.Length != pixels.Length) throw new InvalidDataException($"{codec.Name}: decoded size mismatch");
        if (codec.Lossless && !decoded.AsSpan().SequenceEqual(pixels))
            throw new InvalidDataException($"{codec.Name}: lossless round trip failed");
        double encodeMs = Median(() => codec.Encode(pixels, width, height));
        double decodeMs = Median(() => codec.Decode(encoded));
        Console.WriteLine($"{pattern},{codec.Name},{encoded.Length},{encodeMs:F3},{decodeMs:F3}");
    }
}

double Median(Action action)
{
    for (int i = 0; i < 100; i++) action();
    double[] measurements = new double[iterations];
    for (int i = 0; i < iterations; i++)
    {
        long start = Stopwatch.GetTimestamp();
        action();
        measurements[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }
    Array.Sort(measurements);
    return measurements[measurements.Length / 2];
}

byte[] Generate(string pattern)
{
    byte[] pixels = new byte[width * height * 4];
    Random random = new(12345);
    for (int y = 0; y < height; y++)
    for (int x = 0; x < width; x++)
    {
        int i = (y * width + x) * 4;
        int jitter = pattern == "gradient" ? random.Next(-8, 9) : 0;
        pixels[i] = pattern switch { "graphics" => (byte)(((x / 64 + y / 64) % 3) * 95), "noise" => (byte)random.Next(256), _ => (byte)Math.Clamp(x / 2 + jitter, 0, 255) };
        pixels[i + 1] = pattern switch { "graphics" => (byte)((x / 32 % 2) * 185), "noise" => (byte)random.Next(256), _ => (byte)Math.Clamp(y / 2 + jitter, 0, 255) };
        pixels[i + 2] = pattern switch { "graphics" => (byte)((y / 32 % 2) * 220), "noise" => (byte)random.Next(256), _ => (byte)Math.Clamp((x + y) / 4 + jitter, 0, 255) };
        pixels[i + 3] = 255;
    }
    return pixels;
}
