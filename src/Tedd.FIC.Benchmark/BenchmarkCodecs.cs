using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SkiaSharp;

namespace Tedd.FIC.Benchmark;

internal sealed record Codec(string Name, bool Lossless, Func<byte[], int, int, byte[]> Encode, Func<byte[], byte[]> Decode);

internal static class BenchmarkCodecs
{
    public static readonly Codec[] All =
    [
        new("FIC Fast", true, (p, w, h) => Fic.Encode(p, w, h, 4, FicEffort.Fast, compression: FicCompression.None), b => Fic.Decode(b, out _, out _, out _)),
        new("FIC Default", true, (p, w, h) => Fic.Encode(p, w, h, 4, compression: FicCompression.None), b => Fic.Decode(b, out _, out _, out _)),
        new("ImageSharp PNG", true, (p, w, h) => ImageSharpEncode(p, w, h, new PngEncoder()), ImageSharpDecode),
        new("SkiaSharp PNG", true, (p, w, h) => SkiaEncode(p, w, h, SKEncodedImageFormat.Png), SkiaDecode),
        new("ImageSharp WebP lossless", true, (p, w, h) => ImageSharpEncode(p, w, h, WebpEncoder(true)), ImageSharpDecode),
        new("SkiaSharp WebP lossless", true, (p, w, h) => SkiaWebpEncode(p, w, h, SKWebpEncoderCompression.Lossless), SkiaDecode),
        new("ImageSharp JPEG q90", false, (p, w, h) => ImageSharpEncode(p, w, h, new JpegEncoder { Quality = 90 }), ImageSharpDecode),
        new("SkiaSharp JPEG q90", false, (p, w, h) => SkiaEncode(p, w, h, SKEncodedImageFormat.Jpeg), SkiaDecode),
        new("ImageSharp WebP q90", false, (p, w, h) => ImageSharpEncode(p, w, h, WebpEncoder(false)), ImageSharpDecode),
        new("SkiaSharp WebP q90", false, (p, w, h) => SkiaWebpEncode(p, w, h, SKWebpEncoderCompression.Lossy), SkiaDecode),
    ];

    private static WebpEncoder WebpEncoder(bool lossless) => new()
    {
        FileFormat = lossless ? WebpFileFormatType.Lossless : WebpFileFormatType.Lossy,
        Quality = 90,
        Method = WebpEncodingMethod.Default,
        TransparentColorMode = WebpTransparentColorMode.Preserve,
    };

    private static byte[] ImageSharpEncode(byte[] pixels, int width, int height, IImageEncoder encoder)
    {
        using Image<Rgba32> image = Image.LoadPixelData<Rgba32>(pixels, width, height);
        using MemoryStream stream = new();
        image.Save(stream, encoder);
        return stream.ToArray();
    }

    private static byte[] ImageSharpDecode(byte[] encoded)
    {
        using Image<Rgba32> image = Image.Load<Rgba32>(encoded);
        byte[] pixels = new byte[checked(image.Width * image.Height * 4)];
        image.CopyPixelDataTo(pixels);
        return pixels;
    }

    private static byte[] SkiaEncode(byte[] pixels, int width, int height, SKEncodedImageFormat format)
    {
        using SKBitmap bitmap = Bitmap(pixels, width, height);
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(format, 90);
        return data.ToArray();
    }

    private static byte[] SkiaWebpEncode(byte[] pixels, int width, int height, SKWebpEncoderCompression compression)
    {
        using SKBitmap bitmap = Bitmap(pixels, width, height);
        using SKPixmap pixmap = bitmap.PeekPixels();
        using SKData data = pixmap.Encode(new SKWebpEncoderOptions(compression, 90))
            ?? throw new InvalidDataException("Skia WebP encode failed");
        return data.ToArray();
    }

    private static SKBitmap Bitmap(byte[] pixels, int width, int height)
    {
        SKBitmap bitmap = new(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        return bitmap;
    }

    private static byte[] SkiaDecode(byte[] encoded)
    {
        using SKData data = SKData.CreateCopy(encoded);
        using SKCodec codec = SKCodec.Create(data) ?? throw new InvalidDataException("Skia decode failed");
        // Decode directly to straight RGBA; premultiplication loses translucent RGB precision.
        SKImageInfo info = new(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] pixels = new byte[checked(info.Width * info.Height * 4)];
        if (codec.GetPixels(info, pixels) != SKCodecResult.Success)
            throw new InvalidDataException("Skia decode failed");
        return pixels;
    }
}
