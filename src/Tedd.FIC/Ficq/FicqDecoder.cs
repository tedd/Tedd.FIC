using System.Buffers;

namespace Tedd.FIC;

/// <summary>Decodes independent FICQ strips and combines their pixel CRCs in image order.</summary>
internal static unsafe class FicqDecoder
{
    /// <summary>Validates the payload and decodes its strips into the caller's buffer.</summary>
    /// <remarks>Sets info once the header and destination are valid, even if a later strip or checksum fails.</remarks>
    public static bool TryDecode(ReadOnlySpan<byte> data, Span<byte> dst, int threads, bool verifyCrc, out FicImageInfo info, bool simd = true,
        FicCompression stripCompression = FicCompression.None, int maxCompressedPayloadBytes = Fic.DefaultMaxCompressedPayloadBytes, int expectedExpandedLength = 0)
    {
        info = default;
        using var hd = FicqHeader.TryParse(data, stripCompression, maxCompressedPayloadBytes, expectedExpandedLength);
        if (hd == null || dst.Length < hd.OutputBytes) return false;
        info = new FicImageInfo(hd.W, hd.H, hd.Ch, hd.Tier == Ficq.TierFast ? FicTier.Fast : FicTier.Compact);
        return TryDecode(data, hd, dst, threads, verifyCrc, simd);
    }

    internal static bool TryDecode(ReadOnlySpan<byte> data, FicqHeader hd, Span<byte> dst, int threads, bool verifyCrc, bool simd = true)
    {
        simd = Isa.Use(simd && Isa.Simd);
        if (dst.Length < hd.OutputBytes) return false;
        uint* stackCrcs = stackalloc uint[64];
        uint[]? rentedCrcs = hd.N > 64 ? ArrayPool<uint>.Shared.Rent(hd.N) : null;
        try
        {
            fixed (byte* dp = data, op = dst)
            fixed (uint* rentedPtr = rentedCrcs)
            {
                uint* crcs = rentedCrcs != null ? rentedPtr : stackCrcs;
                nint dAddr = (nint)dp, oAddr = (nint)op, cAddr = (nint)crcs;
                long dLen = data.Length;
                if (threads <= 1 || hd.N == 1)
                {
                    for (int i = 0; i < hd.N; i++)
                        if (!Strip(hd, i, (byte*)dAddr, dLen, (byte*)oAddr, verifyCrc, simd, out crcs[i])) return false;
                }
                else
                {
                    if (!DecodeParallel(hd, dAddr, dLen, oAddr, cAddr, threads, verifyCrc, simd)) return false;
                }
                if (!verifyCrc) return true;
                uint crc = Crc32C.Append(0, data[..hd.HeaderLength]);
                long stride = (long)hd.W * hd.Ch;
                for (int i = 0; i < hd.N; i++) crc = Crc32C.Combine(crc, crcs[i], hd.StripRows(i) * stride);
                return crc == hd.StoredCrc;
            }
        }
        finally { if (rentedCrcs != null) ArrayPool<uint>.Shared.Return(rentedCrcs); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool DecodeParallel(FicqHeader hd, nint dAddr, long dLen, nint oAddr, nint cAddr, int threads, bool verifyCrc, bool simd)
    {
        int bad = 0;
        Parallel.For(0, hd.N, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
        {
            if (Volatile.Read(ref bad) != 0) return;
            if (!Strip(hd, i, (byte*)dAddr, dLen, (byte*)oAddr, verifyCrc, simd, out ((uint*)cAddr)[i])) Volatile.Write(ref bad, 1);
        });
        return bad == 0;
    }

    /// <summary>Decodes one strip into its assigned image rows and computes its pixel CRC when requested.</summary>
    private static bool Strip(FicqHeader hd, int i, byte* data, long dataLen, byte* dst, bool verifyCrc, bool simd, out uint crc)
    {
        crc = 0;
        int r = hd.StripRows(i), w = hd.W, ch = hd.Ch;
        long stride = (long)w * ch;
        long outLen = r * stride;
        byte* sd = dst + (long)i * hd.Rows * stride;
        int off = hd.Off[i], len = hd.Len[i];
        int rawLen = hd.RawLen.Length > 0 ? hd.RawLen[i] : 0;
        var c = hd.Codec[i];
        byte[]? decompBuf = null;
        try
        {
            byte* stripPtr = data + off;
            long stripAvail = dataLen - off;
            int stripLen = len;
            if (rawLen > 0)
            {
                decompBuf = ArrayPool<byte>.Shared.Rent(rawLen + Ficq.Padding);
                if (!OuterCompression.TryDecompress(new ReadOnlySpan<byte>(data + off, len), decompBuf.AsSpan(0, rawLen), hd.StripCompression, out int dw) || dw != rawLen)
                    return false;
                decompBuf.AsSpan(rawLen, Ficq.Padding).Clear();
                stripLen = rawLen;
                stripAvail = rawLen + Ficq.Padding;
                fixed (byte* dbp = decompBuf)
                {
                    bool okComp = DecodeStripBody(hd, c, dbp, stripLen, stripAvail, w, r, ch, stride, outLen, sd, simd);
                    if (okComp && verifyCrc) crc = Crc32C.Compute(new ReadOnlySpan<byte>(sd, (int)outLen));
                    return okComp;
                }
            }
            bool ok = DecodeStripBody(hd, c, stripPtr, stripLen, stripAvail, w, r, ch, stride, outLen, sd, simd);
            if (ok && verifyCrc) crc = Crc32C.Compute(new ReadOnlySpan<byte>(sd, (int)outLen));
            return ok;
        }
        finally
        {
            if (decompBuf != null) ArrayPool<byte>.Shared.Return(decompBuf);
        }
    }

    private static bool DecodeStripBody(FicqHeader hd, StripCodec c, byte* ptr, int len, long avail, int w, int r, int ch, long stride, long outLen, byte* sd, bool simd)
    {
        switch (c)
        {
            case StripCodec.R0:
                return R0Decoder.Local.Decode(ptr, len, avail, w, r, ch, hd.P, sd, simd);
            case StripCodec.NFor:
            case StripCodec.F0C:
                return BlkCodec.Decode(c, ptr, len, avail, sd, stride, w, r, ch, hd.P, simd);
            case StripCodec.GW:
            case StripCodec.GM:
            case StripCodec.Pal:
            case StripCodec.Literal:
            {
                var outSpan = new Span<byte>(sd, (int)outLen);
                if ((long)len + Ficq.Padding <= avail)
                {
                    var src = new ReadOnlySpan<byte>(ptr, len + Ficq.Padding);
                    return ByteMode(c, src, 0, outSpan, w, r, ch, hd.Palette, simd);
                }
                else
                {
                    // Byte-mode decoders may read past a payload, so the final strip needs an eight-byte padded copy.
                    byte[] pad = ArrayPool<byte>.Shared.Rent(len + Ficq.Padding);
                    try
                    {
                        new ReadOnlySpan<byte>(ptr, len).CopyTo(pad);
                        pad.AsSpan(len, Ficq.Padding).Clear();
                        var src = new ReadOnlySpan<byte>(pad, 0, len + Ficq.Padding);
                        return ByteMode(c, src, 0, outSpan, w, r, ch, hd.Palette, simd);
                    }
                    finally { ArrayPool<byte>.Shared.Return(pad); }
                }
            }
            default:
                return false;
        }
    }

    /// <summary>Dispatches a byte-mode strip with readable padding after its payload.</summary>
    private static bool ByteMode(StripCodec c, ReadOnlySpan<byte> src, int s0, Span<byte> dst, int w, int r, int ch, PalTables? pal, bool simd) => c switch
    {
        StripCodec.Pal => PalCodec.Decode(src, s0, dst, w, r, ch, pal!, simd),
        StripCodec.Literal => LiteralStrip.Decode(src, s0, dst, w, r, ch),
        _ => QpCodec.Decode(c == StripCodec.GW ? QpLayout.GW : QpLayout.GM, src, s0, dst, w, r, ch, simd),
    };
}
