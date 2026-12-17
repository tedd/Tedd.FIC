using System.Buffers.Binary;
using Xunit;

namespace Tedd.FIC.Tests;

public class ContainerTests
{
    [Theory]
    [InlineData(3, FicEffort.Fast)]
    [InlineData(4, FicEffort.Default)]
    [InlineData(4, FicEffort.Max)]
    public void RoundTripsPixelsAndExif(int channels, FicEffort effort)
    {
        const int width = 97, height = 41;
        byte[] pixels = new byte[width * height * channels];
        new Random(123).NextBytes(pixels);
        byte[] exif = [0x49, 0x49, 0x2a, 0x00, 0x08, 0, 0, 0];
        byte[] encoded = Fic.Encode(pixels, width, height, channels, effort, exif: exif, compression: FicCompression.None);
        Assert.Equal("FIC\0"u8.ToArray(), encoded[..4]);
        Assert.Equal(0, encoded[4]);
        Assert.Equal((uint)exif.Length, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(5)));
        Assert.True(Fic.TryGetInfo(encoded, out var info));
        Assert.Equal((width, height, channels), (info.Width, info.Height, info.Channels));
        Assert.True(Fic.TryGetExif(encoded, out var readExif));
        Assert.Equal(exif, readExif.ToArray());
        Assert.Equal(pixels, Fic.Decode(encoded, out _, out _, out _));
        byte[] buffer = new byte[encoded.Length];
        Assert.True(Fic.TryEncode(pixels, width, height, channels, buffer, out int written, effort, exif: exif, compression: FicCompression.None));
        Assert.Equal(encoded, buffer[..written]);
    }

    [Fact]
    public void MaxSelectsLongerStripPassWhenItProducesLessData()
    {
        const int width = 512, height = 512;
        byte[] pixels = new byte[width * height * 4];
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;

        byte[] encoded = Fic.Encode(pixels, width, height, 4, FicEffort.Max, compression: FicCompression.None);
        int position = 9 + 6; // FIC version 00 header, then FICQ magic, version, and tier.
        Assert.Equal(width, ReadVarint(encoded, ref position));
        Assert.Equal(height, ReadVarint(encoded, ref position));
        position++; // FICQ flags.
        Assert.Equal(512, ReadVarint(encoded, ref position));
        Assert.Equal(pixels, Fic.Decode(encoded, out _, out _, out _));

        byte[] destination = new byte[encoded.Length];
        Assert.True(Fic.TryEncode(pixels, width, height, 4, destination, out int written,
            FicEffort.Max, compression: FicCompression.None));
        Assert.Equal(encoded, destination[..written]);
    }

    private static int ReadVarint(byte[] data, ref int position)
    {
        int value = 0;
        for (int shift = 0; shift <= 28; shift += 7)
        {
            int next = data[position++];
            value |= (next & 127) << shift;
            if (next < 128) return value;
        }
        throw new InvalidDataException("Invalid varint in test output.");
    }

    [Fact]
    public void RejectsInvalidContainerHeaders()
    {
        byte[] pixels = new byte[3 * 16 * 16];
        byte[] valid = Fic.Encode(pixels, 16, 16, 3, compression: FicCompression.None);
        foreach (Action<byte[]> corrupt in new Action<byte[]>[]
        {
            d => d[0] = 0,
            d => d[0] = 84,
            d => d[4] = 2,
            d => BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(5), uint.MaxValue),
        })
        {
            byte[] copy = (byte[])valid.Clone();
            corrupt(copy);
            Assert.False(Fic.TryGetInfo(copy, out _));
            Assert.False(Fic.TryDecode(copy, pixels, out _));
        }
    }

    [Theory]
    [InlineData(FicEffort.Default, FicCompression.Auto)]
    [InlineData(FicEffort.Max, FicCompression.Auto)]
    [InlineData(FicEffort.Fast, FicCompression.Rans)]
    [InlineData(FicEffort.Default, FicCompression.Rans)]
    [InlineData(FicEffort.Default, FicCompression.Zstd)]
    [InlineData(FicEffort.Default, FicCompression.Brotli)]
    public void CompressedContainerRoundTripsAndPreservesExif(FicEffort effort, FicCompression compression)
    {
        const int width = 512, height = 512;
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)((i / 4) % width);
            pixels[i + 1] = (byte)((i / 4) / width);
            pixels[i + 2] = 90;
            pixels[i + 3] = 255;
        }
        byte[] exif = [0x49, 0x49, 0x2a, 0, 8, 0, 0, 0];
        byte[] encoded = Fic.Encode(pixels, width, height, 4, effort, exif: exif, compression: compression);
        Assert.Equal((byte)3, encoded[4]);
        Assert.Equal((byte)(compression == FicCompression.Auto ? effort == FicEffort.Max ? FicCompression.Brotli : FicCompression.Zstd : compression), encoded[5]);
        Assert.Equal((uint)exif.Length, BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(6)));
        Assert.True(BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(10)) > 0);
        Assert.True(Fic.TryGetInfo(encoded, out var info));
        Assert.Equal((width, height, 4), (info.Width, info.Height, info.Channels));
        Assert.True(Fic.TryGetExif(encoded, out var readExif));
        Assert.Equal(exif, readExif.ToArray());
        byte[] decoded = new byte[pixels.Length];
        Assert.True(Fic.TryDecode(encoded, decoded, out _));
        Assert.Equal(pixels, decoded);
        Assert.Equal(pixels, Fic.Decode(encoded, out _, out _, out _));
        Assert.True(encoded.Length <= Fic.GetMaxEncodedLength(width, height, 4, exif.Length, compression));
        byte[] buffer = new byte[encoded.Length];
        Assert.True(Fic.TryEncode(pixels, width, height, 4, buffer, out int written, effort, exif: exif, compression: compression));
        Assert.Equal(encoded, buffer[..written]);
        Assert.False(Fic.TryEncode(pixels, width, height, 4, buffer.AsSpan(0, encoded.Length - 1), out written,
            effort, exif: exif, compression: compression));
        Assert.Equal(0, written);
    }

    [Fact]
    public void FastAutoWritesVersionZero()
    {
        byte[] pixels = new byte[256 * 256 * 4];
        byte[] automatic = Fic.Encode(pixels, 256, 256, 4, FicEffort.Fast);
        byte[] explicitNone = Fic.Encode(pixels, 256, 256, 4, FicEffort.Fast, compression: FicCompression.None);
        Assert.Equal((byte)0, automatic[4]);
        Assert.Equal(explicitNone, automatic);
    }

    private static byte[] MakeGradient(int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        var rng = new Random(42);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int px = i / 4;
            int j = rng.Next(-4, 5);
            pixels[i] = (byte)Math.Clamp(px % width + j, 0, 255);
            pixels[i + 1] = (byte)Math.Clamp(px / width + j, 0, 255);
            pixels[i + 2] = (byte)Math.Clamp(((px % width) + (px / width)) / 2 + j, 0, 255);
            pixels[i + 3] = 255;
        }
        return pixels;
    }

    [Fact]
    public void ExplicitZstandardLevelThreeRoundTrips()
    {
        byte[] pixels = MakeGradient(256, 256);
        byte[] encoded = Fic.Encode(pixels, 256, 256, 4, FicEffort.Fast,
            compression: FicCompression.Zstd, zstdLevel: 3);
        Assert.Equal((byte)3, encoded[4]);
        Assert.Equal((byte)3, encoded[5]);
        Assert.Equal(pixels, Fic.Decode(encoded, out _, out _, out _));
        byte[] buffer = new byte[encoded.Length];
        Assert.True(Fic.TryEncode(pixels, 256, 256, 4, buffer, out int written, FicEffort.Fast,
            compression: FicCompression.Zstd, zstdLevel: 3));
        Assert.Equal(encoded, buffer[..written]);
        Assert.Throws<ArgumentOutOfRangeException>(() => Fic.Encode(pixels, 256, 256, 4,
            compression: FicCompression.Brotli, zstdLevel: 3));
    }

    [Fact]
    public void ZstdRequestFallsBackToUncompressedPayloadWhenLarger()
    {
        byte[] pixels = [12, 34, 56];
        byte[] legacy = Fic.Encode(pixels, 1, 1, 3, FicEffort.Fast, compression: FicCompression.None);
        byte[] encoded = Fic.Encode(pixels, 1, 1, 3, FicEffort.Fast, compression: FicCompression.Zstd);
        Assert.Equal((byte)0, legacy[4]);
        Assert.Equal((byte)3, encoded[4]);
        Assert.Equal((byte)0, encoded[5]);
        Assert.Equal(legacy.AsSpan(9).ToArray(), encoded.AsSpan(14).ToArray());
        Assert.Equal(pixels, Fic.Decode(encoded, out _, out _, out _));
    }

    [Fact]
    public void RejectsCorruptOrOversizedZstdPayload()
    {
        byte[] pixels = MakeGradient(512, 512);
        byte[] encoded = Fic.Encode(pixels, 512, 512, 4, FicEffort.Fast, compression: FicCompression.Zstd);
        Assert.Equal((byte)3, encoded[4]);
        Assert.Equal((byte)3, encoded[5]);
        Assert.False(Fic.TryGetInfo(encoded, out _, maxCompressedPayloadBytes: 16));
        Assert.False(Fic.TryDecode(encoded, pixels, out _, maxCompressedPayloadBytes: 16));
        Assert.Throws<InvalidDataException>(() => Fic.Decode(encoded, out _, out _, out _, maxCompressedPayloadBytes: 16));
        Assert.False(Fic.TryGetInfo([.. encoded, 0], out _));
        foreach (Action<byte[]> corrupt in new Action<byte[]>[]
        {
            data => data[5] = 1,
            data => data[5] = 2,
            data => data[5] = 6,
            data => data[14] = 0,
        })
        {
            byte[] copy = (byte[])encoded.Clone();
            corrupt(copy);
            Assert.False(Fic.TryGetInfo(copy, out _));
            Assert.False(Fic.TryDecode(copy, pixels, out _));
            Assert.False(Fic.TryGetExif(copy, out _));
        }
    }

    [Fact]
    public void ReadsVersionOneAndVersionTwoCompressedFiles()
    {
        byte[] pixels = MakeGradient(128, 128);
        byte[] raw = Fic.Encode(pixels, 128, 128, 4, FicEffort.Fast, compression: FicCompression.None);
        ReadOnlySpan<byte> ficq = raw.AsSpan(9);

        // Build legacy v2 whole-image Brotli container
        byte[] brBuf = new byte[ficq.Length + 64];
        Assert.True(System.IO.Compression.BrotliEncoder.TryCompress(ficq, brBuf, out int brLen, 4, 22));
        byte[] v2 = new byte[14 + brLen];
        "FIC\0"u8.CopyTo(v2);
        v2[4] = 2;
        v2[5] = (byte)FicCompression.Brotli;
        BinaryPrimitives.WriteUInt32LittleEndian(v2.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(v2.AsSpan(10), (uint)ficq.Length);
        brBuf.AsSpan(0, brLen).CopyTo(v2.AsSpan(14));
        Assert.True(Fic.TryGetInfo(v2, out var v2Info));
        Assert.Equal((128, 128, 4), (v2Info.Width, v2Info.Height, v2Info.Channels));
        Assert.Equal(pixels, Fic.Decode(v2, out _, out _, out _));

        // Build legacy v2 whole-image Deflate container
        using var ms = new MemoryStream();
        using (var ds = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            ds.Write(ficq);
        byte[] defBytes = ms.ToArray();
        byte[] v2Def = new byte[14 + defBytes.Length];
        "FIC\0"u8.CopyTo(v2Def);
        v2Def[4] = 2;
        v2Def[5] = (byte)FicCompression.Deflate;
        BinaryPrimitives.WriteUInt32LittleEndian(v2Def.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(v2Def.AsSpan(10), (uint)ficq.Length);
        defBytes.CopyTo(v2Def.AsSpan(14));
        Assert.Equal(pixels, Fic.Decode(v2Def, out _, out _, out _));

        // Build legacy v2 whole-image GZip container
        using var gzMs = new MemoryStream();
        using (var gs = new System.IO.Compression.GZipStream(gzMs, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            gs.Write(ficq);
        byte[] gzBytes = gzMs.ToArray();
        byte[] v2Gz = new byte[14 + gzBytes.Length];
        "FIC\0"u8.CopyTo(v2Gz);
        v2Gz[4] = 2;
        v2Gz[5] = (byte)FicCompression.Gzip;
        BinaryPrimitives.WriteUInt32LittleEndian(v2Gz.AsSpan(6), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(v2Gz.AsSpan(10), (uint)ficq.Length);
        gzBytes.CopyTo(v2Gz.AsSpan(14));
        Assert.Equal(pixels, Fic.Decode(v2Gz, out _, out _, out _));
    }

    [Theory]
    [InlineData(FicCompression.Deflate)]
    [InlineData(FicCompression.Gzip)]
    public void LegacyDeflateAndGzipThrowOnEncode(FicCompression codec)
    {
        byte[] pixels = MakeGradient(64, 64);
        Assert.Throws<NotSupportedException>(() => Fic.Encode(pixels, 64, 64, 4, compression: codec));
        byte[] dst = new byte[64 * 64 * 4 + 1024];
        Assert.Throws<NotSupportedException>(() => Fic.TryEncode(pixels, 64, 64, 4, dst, out _, compression: codec));
    }

    [Theory]
    [InlineData(FicCompression.Zstd)]
    [InlineData(FicCompression.Brotli)]
    [InlineData(FicCompression.Rans)]
    public void RejectsWrongExpandedLength(FicCompression codec)
    {
        byte[] pixels = MakeGradient(128, 128);
        byte[] encoded = Fic.Encode(pixels, 128, 128, 4, FicEffort.Fast, compression: codec);
        Assert.Equal((byte)3, encoded[4]);
        Assert.Equal((byte)codec, encoded[5]);
        BinaryPrimitives.WriteUInt32LittleEndian(encoded.AsSpan(10), 1);
        Assert.False(Fic.TryGetInfo(encoded, out _));
    }

    [Theory]
    [InlineData(FicCompression.Zstd)]
    [InlineData(FicCompression.Brotli)]
    [InlineData(FicCompression.Rans)]
    public void RejectsTrailingCompressedBytes(FicCompression codec)
    {
        byte[] encoded = Fic.Encode(MakeGradient(128, 128), 128, 128, 4, FicEffort.Fast, compression: codec);
        Assert.Equal((byte)3, encoded[4]);
        Assert.Equal((byte)codec, encoded[5]);
        Assert.False(Fic.TryGetInfo([.. encoded, 0], out _));
    }
}
