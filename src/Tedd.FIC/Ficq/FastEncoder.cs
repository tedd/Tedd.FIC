using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Tedd.FIC;

/// <summary>Fast-tier strip selection and trial settings.</summary>
internal sealed record FastSettings
{
    public static readonly FastSettings Default = new();

    public int Rows { get; init; } = 32;
    public double PenaltyGW { get; init; } = 0.05;
    public int MinStripPixels { get; init; } = Ficq.MinStripPixels;
    public StripCodec? Force { get; init; }
    public bool Oracle { get; init; }
    public bool LegacyLazy { get; init; }
    public double RepT { get; init; } = 0.4;
    public double RepHi { get; init; } = 0.9;
    public double LiteralLo { get; init; } = 1.1;
    public double LiteralHi { get; init; } = 1.5;
    public double PhotoShare { get; init; } = 0.5;
    public bool PhotoRepF { get; init; } = true;
    public double PhotoGwLiteral { get; init; } = 1.0;
    public double PhotoGwF0cRep { get; init; } = 0.6;
    public int PilotMinStrips { get; init; } = 16;
    public int PilotStep { get; init; } = 8;
    public double PilotGain { get; init; } = 0.01;
    public double PhotoGwRep { get; init; } = 0.2;
    public bool GfxEstQ { get; init; } = true;
    public int SampleRows { get; init; } = 2;
    public bool GwAbort { get; init; } = true;
    public bool F0cAbort { get; init; } = true;
    public bool Guarantee { get; init; } = true;
    public bool Simd { get; init; } = Isa.Simd;

    public const int LazyRepStep = 8, LazyEstStep = 16;
}

/// <summary>Encodes independent fast-tier strips, with a literal fallback to bound their size.</summary>
internal static unsafe class FastEncoder
{
    internal static long[]? Counts;

    private struct StripResult
    {
        public NativePayload Payload;
        public int Slot;
        public uint Crc;
        public double Rep, Est;
        public bool Evidence, GfxEvidence, Done;
        public long GwGain;
        public int NforLen;
        public int RawLen;
    }

    internal static void CompressStrip(ref NativePayload payload, StripArena ar, FicCompression comp, int zstdLevel, out int rawLen)
    {
        rawLen = 0;
        int len = payload.Len;
        if (comp == FicCompression.None || len < 16) return;
        byte[] tmp = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            if (OuterCompression.TryCompress(payload.Span, tmp.AsSpan(0, len), comp, zstdLevel, out int cw) && cw > 0 && cw < len)
            {
                rawLen = len;
                payload.Dispose();
                fixed (byte* tp = tmp) payload = ar.Copy(tp, cw);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(tmp); }
    }

    /// <summary>Encodes the image payload into a newly allocated FICQ byte array, optionally reserving leading prefix bytes.</summary>
    public static byte[] Encode(ReadOnlySpan<byte> pixels, int w, int h, int ch, FastSettings s, int threads, int prefix = 0) =>
        Encode(pixels, w, h, ch, s, threads, prefix, FicCompression.None, 0, out _, out _);

    public static byte[] Encode(ReadOnlySpan<byte> pixels, int w, int h, int ch, FastSettings s, int threads, int prefix,
        FicCompression stripComp, int zstdLevel, out bool anyCompressed, out int expandedLength)
    {
        using var arenas = new StripArenaScope();
        var res = EncodeParts(pixels, w, h, ch, s, threads, arenas, stripComp, zstdLevel, out var header, out long total, out uint pixCrc, out anyCompressed, out expandedLength);
        try
        {
            var o = GC.AllocateUninitializedArray<byte>(checked((int)total + prefix));
            Assemble(header, res, pixCrc, (long)w * h * ch, threads, anyCompressed, o.AsSpan(prefix));
            return o;
        }
        finally { Free(res); }
    }

    /// <summary>Assembles a FICQ payload in dst when it fits; reports zero bytes on failure.</summary>
    public static bool TryEncode(ReadOnlySpan<byte> pixels, int w, int h, int ch, FastSettings s, int threads, Span<byte> dst, out int written) =>
        TryEncode(pixels, w, h, ch, s, threads, dst, out written, FicCompression.None, 0, out _, out _);

    public static bool TryEncode(ReadOnlySpan<byte> pixels, int w, int h, int ch, FastSettings s, int threads, Span<byte> dst, out int written,
        FicCompression stripComp, int zstdLevel, out bool anyCompressed, out int expandedLength)
    {
        using var arenas = new StripArenaScope();
        var res = EncodeParts(pixels, w, h, ch, s, threads, arenas, stripComp, zstdLevel, out var header, out long total, out uint pixCrc, out anyCompressed, out expandedLength);
        try
        {
            written = 0;
            if (total > dst.Length) return false;
            Assemble(header, res, pixCrc, (long)w * h * ch, threads, anyCompressed, dst);
            written = (int)total;
            return true;
        }
        finally { Free(res); }
    }

    private static void Free(StripResult[] res)
    {
        for (int i = 0; i < res.Length; i++) res[i].Payload.Dispose();
    }

    /// <summary>Writes header, strip table, payloads, and the CRC of header plus decoded pixels.</summary>
    private static void Assemble(byte[] header, StripResult[] res, uint pixCrc, long pixBytes, int threads, bool stripCompressed, Span<byte> o)
    {
        header.CopyTo(o);
        int op = header.Length;
        if (stripCompressed)
        {
            for (int i = 0; i < res.Length; i++)
            {
                bool comp = res[i].RawLen > 0;
                op += Ficq.WriteVarint(o[op..], Ficq.CompressedTableEntry(res[i].Payload.Len, res[i].Slot, comp));
                if (comp) op += Ficq.WriteVarint(o[op..], res[i].RawLen);
            }
        }
        else
        {
            for (int i = 0; i < res.Length; i++) op += Ficq.WriteVarint(o[op..], Ficq.TableEntry(res[i].Payload.Len, res[i].Slot));
        }
        if (threads > 1 && res.Length >= 8)
        {
            int[] offs = ArrayPool<int>.Shared.Rent(res.Length);
            try
            {
                for (int i = 0; i < res.Length; i++) { offs[i] = op; op += res[i].Payload.Len; }
                fixed (byte* dstPtr = o)
                {
                    nint dstAddr = (nint)dstPtr;
                    Parallel.For(0, res.Length, new ParallelOptions { MaxDegreeOfParallelism = threads }, i =>
                    {
                        var p = res[i].Payload;
                        if (p.Len > 0) Buffer.MemoryCopy(p.Ptr, (byte*)dstAddr + offs[i], p.Len, p.Len);
                    });
                }
            }
            finally { ArrayPool<int>.Shared.Return(offs); }
        }
        else
        {
            for (int i = 0; i < res.Length; i++) { res[i].Payload.Span.CopyTo(o[op..]); op += res[i].Payload.Len; }
        }
        uint crc = Crc32C.Combine(Crc32C.Append(0, header), pixCrc, pixBytes);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(o[op..], crc);
    }

    /// <summary>Raises strip height as needed to satisfy the minimum pixel count on narrow images.</summary>
    internal static int StripRows(int w, int h, int rows, int minStripPixels) =>
        Math.Max(Ficq.MinStripRows(w, h), (int)Math.Min(h, Math.Max(rows, ((long)minStripPixels + w - 1) / w)));

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static bool HasTransparentAlpha(byte* p, int byteLen)
    {
        int i = 0;
        if (Vector256.IsHardwareAccelerated && byteLen >= 128)
        {
            var all = Vector256.Create((byte)0xFF);
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            int end128 = byteLen - 128;
            while (i <= end128)
            {
                int chunkEnd = Math.Min(end128, i + 4096);
                var acc0 = all;
                var acc1 = all;
                var acc2 = all;
                var acc3 = all;
                for (; i <= chunkEnd; i += 128)
                {
                    acc0 &= Vector256.Load(p + i);
                    acc1 &= Vector256.Load(p + i + 32);
                    acc2 &= Vector256.Load(p + i + 64);
                    acc3 &= Vector256.Load(p + i + 96);
                }
                var acc = (acc0 & acc1) & (acc2 & acc3);
                if ((acc & alphaMask) != alphaMask) return true;
            }
        }
        if (Vector128.IsHardwareAccelerated && i <= byteLen - 16)
        {
            var acc = Vector128.Create((byte)0xFF);
            var alphaMask = Vector128.Create(0xFF000000u).AsByte();
            for (; i <= byteLen - 16; i += 16)
                acc &= Vector128.Load(p + i);
            if ((acc & alphaMask) != alphaMask) return true;
        }
        for (int j = i + 3; j < byteLen; j += 4)
            if (p[j] != 255) return true;
        return false;
    }

    /// <summary>Selects codecs per strip, computes ordered pixel CRCs, and returns owned strip payloads.</summary>
    private static StripResult[] EncodeParts(ReadOnlySpan<byte> pixelsSpan, int w, int h, int ch, FastSettings s, int threads, StripArenaScope arenas,
        FicCompression stripComp, int zstdLevel, out byte[] header, out long total, out uint pixCrc, out bool anyCompressed, out int expandedLength)
    {
        int rows = StripRows(w, h, s.Rows, s.MinStripPixels);
        int N = (h + rows - 1) / rows;
        bool small = (long)w * h < CompactSettings.SmallPixels;
        double pen = small ? 0 : s.PenaltyGW;
        long stride = (long)w * ch;
        var res = new StripResult[N];
        long[] marks = ArrayPool<long>.Shared.Rent(checked(N * (rows + 1)));
        try
        {
            fixed (byte* pixPtr = pixelsSpan)
            {
                nint pix = (nint)pixPtr;
                int alpha = 0;
                if (ch == 4)
                {
                    if (threads <= 1 || N == 1)
                    {
                        if (HasTransparentAlpha(pixPtr, pixelsSpan.Length)) alpha = 1;
                    }
                    else
                    {
                        EncScratch.ForStrips(N, threads, (i, _) =>
                        {
                            if (Volatile.Read(ref alpha) != 0) return;
                            int r = Math.Min(rows, h - i * rows);
                            if (HasTransparentAlpha((byte*)pix + i * rows * stride, (int)(r * stride)))
                                Volatile.Write(ref alpha, 1);
                        });
                    }
                }
                int P = alpha != 0 ? 4 : 3;
                EncScratch.ForStrips(N, threads, arenas, (i, sc, ar) =>
                {
                    int r = Math.Min(rows, h - i * rows);
                    fixed (long* mk = &marks[(long)i * (rows + 1)])
                        res[i] = First((byte*)pix + i * rows * stride, w, r, ch, P, s, small, sc, mk, ar);
                });
                long evPx = 0;
                for (int i = 0; i < N; i++) if (res[i].GfxEvidence) evPx += (long)w * Math.Min(rows, h - i * rows);
                bool photo = evPx < s.PhotoShare * ((long)w * h);
                void Pass2(int i, EncScratch sc, StripArena ar, bool ph, bool pgf)
                {
                    int r = Math.Min(rows, h - i * rows);
                    byte* sp = (byte*)pix + i * rows * stride;
                    fixed (long* mk = &marks[(long)i * (rows + 1)])
                        Second(ref res[i], sp, w, r, ch, P, s, pen, small, ph, pgf, sc, mk, ar);
                    CompressStrip(ref res[i].Payload, ar, stripComp, zstdLevel, out res[i].RawLen);
                    res[i].Crc = Crc32C.Compute(new ReadOnlySpan<byte>(sp, (int)(r * stride)));
                    res[i].Done = true;
                }
                bool pgfOn = true;
                if (!small && s.Force == null && !s.Oracle && !s.LegacyLazy && Ficq.PlanarWidth(w) && N >= s.PilotMinStrips)
                {
                    int step = s.PilotStep, np = (N - step / 2 + step - 1) / step;
                    bool ph0 = photo;
                    EncScratch.ForStrips(np, threads, arenas, (j, sc, ar) => Pass2(j * step + step / 2, sc, ar, ph0, true));
                    long gain = 0, nforBytes = 0;
                    for (int j = 0; j < np; j++) { int i = j * step + step / 2; gain += res[i].GwGain; nforBytes += res[i].NforLen; }
                    if (gain < s.PilotGain * nforBytes) { photo = true; pgfOn = false; }
                }
                if (Counts != null) Interlocked.Increment(ref Counts[photo ? 0 : 1]);
                bool ph1 = photo;
                EncScratch.ForStrips(N, threads, arenas, (i, sc, ar) => { if (!res[i].Done) Pass2(i, sc, ar, ph1, pgfOn); });
                bool anyComp = false;
                if (stripComp != FicCompression.None)
                    for (int i = 0; i < N; i++) if (res[i].RawLen > 0) { anyComp = true; break; }
                anyCompressed = anyComp;
                Span<byte> hb = stackalloc byte[Ficq.MaxHeaderSize];
                int hl = Ficq.WriteHeader(hb, Ficq.TierFast, w, h, ch, P, rows, null, null, anyComp);
                header = hb[..hl].ToArray();
                uint crc = 0;
                for (int i = 0; i < N; i++) crc = Crc32C.Combine(crc, res[i].Crc, Math.Min(rows, h - i * rows) * stride);
                pixCrc = crc;
                total = hl + Ficq.CrcSize;
                long expTotal = hl + Ficq.CrcSize;
                if (anyComp)
                {
                    for (int i = 0; i < N; i++)
                    {
                        bool comp = res[i].RawLen > 0;
                        total += res[i].Payload.Len + Ficq.VarintLength(Ficq.CompressedTableEntry(res[i].Payload.Len, res[i].Slot, comp));
                        if (comp) total += Ficq.VarintLength(res[i].RawLen);
                        expTotal += comp ? res[i].RawLen : res[i].Payload.Len;
                    }
                    expandedLength = checked((int)expTotal);
                }
                else
                {
                    for (int i = 0; i < N; i++) total += res[i].Payload.Len + Ficq.VarintLength(Ficq.TableEntry(res[i].Payload.Len, res[i].Slot));
                    expandedLength = checked((int)total);
                }
            }
            return res;
        }
        catch
        {
            Free(res);
            throw;
        }
        finally
        {
            ArrayPool<long>.Shared.Return(marks);
        }
    }

    private static long MaxStrip(int w, int r) =>
        Math.Max(Math.Max(BlkCodec.MaxBytes(w, r, 4), QpCodec.MaxEncodedSize(w, r)), LiteralStrip.MaxEncodedSize((long)w * r)) + 64;

    /// <summary>Encodes the N-FOR baseline and gathers evidence for later graphics trials.</summary>
    private static StripResult First(byte* sp, int w, int r, int ch, int P, FastSettings s, bool small, EncScratch sc, long* marks, StripArena? arena)
    {
        var res = new StripResult { Slot = -1 };
        if (s.Force != null || !Ficq.PlanarWidth(w)) return res;
        long stride = (long)w * ch;
        byte* buf = sc.Get(EncScratch.CandA, MaxStrip(w, r));
        int nfor = BlkCodec.Encode(StripCodec.NFor, sp, stride, w, r, ch, P, buf, sc, marks, null, s.Simd);
        res.Payload = arena != null ? arena.Copy(buf, nfor) : NativePayload.Copy(buf, nfor);
        res.Slot = 0;
        res.NforLen = nfor;
        if (small || s.Oracle || s.LegacyLazy) return res;
        res.Rep = RepRate(sp, w, r, ch, FastSettings.LazyRepStep);
        if (res.Rep >= s.RepHi) { res.Est = 0; res.Evidence = res.GfxEvidence = true; return res; }
        int y0 = Math.Max(0, (r - s.SampleRows) / 2), ns = Math.Min(s.SampleRows, r);
        res.Est = (double)LiteralStrip.Size(sp + y0 * stride, w, ns, ch, s.Simd) * r / ns;
        res.Evidence = res.Est < s.LiteralLo * nfor || (res.Rep >= s.RepT && res.Est < s.LiteralHi * nfor);
        res.GfxEvidence = res.Est < s.PhotoGwLiteral * nfor || (res.Rep >= s.PhotoGwRep && res.Est < s.LiteralLo * nfor) || (res.Rep >= s.RepT && res.Est < s.LiteralHi * nfor);
        return res;
    }

    /// <summary>Tries selected alternatives and applies the literal-strip size guarantee.</summary>
    private static void Second(ref StripResult res, byte* sp, int w, int r, int ch, int P, FastSettings s, double pen, bool small, bool photo, bool pgf, EncScratch sc, long* marks, StripArena? arena)
    {
        long stride = (long)w * ch;
        long px = (long)w * r;
        long maxStrip = MaxStrip(w, r);
        byte* cur = sc.Get(EncScratch.CandA, maxStrip), free = sc.Get(EncScratch.CandB, maxStrip);
        bool simd = s.Simd;
        bool planar = Ficq.PlanarWidth(w);
        int best = -1, bestSlot = 0;
        long bestCost = long.MaxValue;
        bool fromCur = false; // the best payload lives in "cur" (else in res.Payload)
        void Offer(int n, int slot)
        {
            long cost = (long)(n * (1 + (slot == 2 ? pen : 0)) * 1024);
            if (cost < bestCost) { bestCost = cost; best = n; bestSlot = slot; fromCur = true; byte* t = cur; cur = free; free = t; }
        }
        int Blk(StripCodec k, long* abortAt = null) => BlkCodec.Encode(k, sp, stride, w, r, ch, P, free, sc, null, abortAt, simd);
        int Gw(long limit = long.MaxValue) => QpCodec.Encode(QpLayout.GW, new ReadOnlySpan<byte>(sp, (int)(r * stride)), w, r, ch, new Span<byte>(free, (int)maxStrip), limit, sc, simd);
        int Literal() => LiteralStrip.Encode(sp, w, r, ch, free);

        if (s.Force is { } f)
        {
            if (f == StripCodec.NFor && planar) Offer(Blk(StripCodec.NFor), 0);
            else if (f == StripCodec.F0C && planar) Offer(Blk(StripCodec.F0C), 1);
            else if (f == StripCodec.Literal) Offer(Literal(), 3);
            else Offer(Gw(), 2);
        }
        else if (!planar) Offer(Gw(), 2);
        else
        {
            best = res.Payload.Len; bestSlot = 0; bestCost = (long)best * 1024;
            int nfor = best;
            bool tryF, tryG;
            if (s.Oracle || small) tryF = tryG = true;
            else if (s.LegacyLazy) tryF = tryG = RepRate(sp, w, r, ch, FastSettings.LazyRepStep) >= 0.4 || EstQ(sp, w, r, ch, FastSettings.LazyEstStep) < nfor;
            else if (photo)
            {
                tryF = res.Evidence || (s.PhotoRepF && res.Rep >= s.RepT);
                tryG = res.Rep >= s.RepHi || res.Est < s.PhotoGwLiteral * nfor ||
                       (res.Est < s.LiteralLo * nfor && (res.Rep >= s.PhotoGwRep || EstQ(sp, w, r, ch, FastSettings.LazyEstStep) < nfor));
            }
            else tryF = tryG = res.Evidence || res.Rep >= s.RepT || (s.GfxEstQ && EstQ(sp, w, r, ch, FastSettings.LazyEstStep) < nfor);
            if (Counts != null) { Interlocked.Increment(ref Counts[2]); if (tryF) Interlocked.Increment(ref Counts[3]); }
            if (tryF)
            {
                int f0 = Blk(StripCodec.F0C, photo && s.F0cAbort && !small && !s.Oracle ? marks : null);
                if (f0 >= 0) Offer(f0, 1);
                if (photo && pgf && !tryG && res.Rep >= s.PhotoGwF0cRep && (f0 < 0 || f0 >= nfor)) tryG = true;
            }
            if (tryG)
            {
                if (Counts != null) Interlocked.Increment(ref Counts[4]);
                int g = Gw(photo && s.GwAbort && !small && !s.Oracle ? (long)(bestCost / 1024 / (1 + pen)) : long.MaxValue);
                long before = best;
                if (g >= 0) Offer(g, 2);
                if (bestSlot == 2) res.GwGain = before - g;
            }
        }
        if (best > 5 * px && bestSlot != 2)
        {
            int n = Gw();
            if (n < best) { best = n; bestSlot = 2; fromCur = true; byte* t = cur; cur = free; free = t; }
        }
        if (s.Guarantee && bestSlot != 3 && s.Force == null && LiteralStrip.SizeBelow(sp, w, r, ch, best, simd) < best)
        {
            int n = Literal();
            if (Counts != null) Interlocked.Increment(ref Counts[5]);
            best = n; bestSlot = 3; fromCur = true; byte* t = cur; cur = free; free = t;
        }
        if (fromCur)
        {
            res.Payload.Dispose();
            res.Payload = arena != null ? arena.Copy(cur, best) : NativePayload.Copy(cur, best);
        }
        res.Slot = bestSlot;
    }

    /// <summary>Samples the share of pixels equal to a neighboring pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static double RepRate(byte* px, int w, int rows, int ch, int step)
    {
        long rs = (long)w * ch;
        long hit = 0, tot = 0;
        if (ch == 4 && Vector256.IsHardwareAccelerated)
        {
            for (int y = 1; y < rows; y += step)
            {
                uint* row = (uint*)(px + y * rs);
                uint* up = (uint*)(px + (y - 1) * rs);
                if (row[0] == up[0]) hit++;
                int x = 1;
                for (; x + 8 <= w; x += 8)
                {
                    var c = Vector256.Load(row + x);
                    var m = Vector256.Equals(c, Vector256.Load(row + x - 1)) | Vector256.Equals(c, Vector256.Load(up + x));
                    hit += System.Numerics.BitOperations.PopCount(m.ExtractMostSignificantBits());
                }
                uint prev = row[x - 1];
                for (; x < w; x++)
                {
                    uint v = row[x];
                    if (v == prev || v == up[x]) hit++;
                    prev = v;
                }
                tot += w;
            }
            return tot > 0 ? (double)hit / tot : 0;
        }
        uint mask = ch == 3 ? 0xFFFFFFu : 0xFFFFFFFFu;
        for (int y = 1; y < rows; y += step)
        {
            byte* row = px + y * rs;
            byte* up = row - rs;
            uint prev = ch == 3 ? (uint)(row[0] | row[1] << 8 | row[2] << 16) : *(uint*)row;
            uint u0 = ch == 3 ? (uint)(up[0] | up[1] << 8 | up[2] << 16) : *(uint*)up;
            hit += prev == u0 ? 1 : 0;
            int x = 1;
            int fastEnd = ch == 3 ? w - 1 : w;
            for (; x < fastEnd; x++)
            {
                uint v = *(uint*)(row + x * ch) & mask;
                uint u = *(uint*)(up + x * ch) & mask;
                hit += ((ulong)(v ^ prev) * (v ^ u)) == 0 ? 1 : 0;
                prev = v;
            }
            for (; x < w; x++)
            {
                byte* q = row + x * ch, qu = up + x * ch;
                uint v = (uint)(q[0] | q[1] << 8 | q[2] << 16), u = (uint)(qu[0] | qu[1] << 8 | qu[2] << 16);
                hit += (v == prev) | (v == u) ? 1 : 0;
                prev = v;
            }
            tot += w;
        }
        return tot == 0 ? 1.0 : (double)hit / tot;
    }

    /// <summary>Estimates byte-mode coding cost from sampled rows for trial selection.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static double EstQ(byte* px, int w, int rows, int ch, int step)
    {
        long rs = (long)w * ch;
        uint* cache = stackalloc uint[64];
        for (int i = 0; i < 64; i++) cache[i] = 0;
        long cost = 0;
        int nrows = 0;
        uint am = ch == 3 ? 0xFF000000u : 0u;
        uint mask = ch == 3 ? 0x00FFFFFFu : 0xFFFFFFFFu;
        for (int y = 0; y < rows; y += step)
        {
            nrows++;
            byte* row = px + y * rs;
            byte* up = y > 0 ? row - rs : row; // row 0: "up" = the row itself (a copy then equals a run: never cheaper)
            uint prev = (ch == 3 ? (uint)(up[0] | up[1] << 8 | up[2] << 16) | am : *(uint*)up);
            int state = 0;
            int yUp = y > 0 ? 1 : 0;
            int xe = ch == 3 ? w - 1 : w; // 4-byte loads stay inside the row
            for (int x = 0; x < w; x++)
            {
                byte* q = row + x * ch, qu = up + x * ch;
                uint v, u;
                if (x < xe) { v = (*(uint*)q & mask) | am; u = (*(uint*)qu & mask) | am; }
                else { v = (uint)(q[0] | q[1] << 8 | q[2] << 16) | am; u = (uint)(qu[0] | qu[1] << 8 | qu[2] << 16) | am; }
                int isRun = v == prev ? 1 : 0;
                int isCopy = (v == u ? 1 : 0) & (isRun ^ 1) & yUp;
                int lit = 1 - isRun - isCopy;
                int ns = isRun | (isCopy << 1);
                cost += (1 - lit) & (ns != state ? 1 : 0);
                state = ns;
                int hh = LiteralOps.Hash(v);
                int hit = cache[hh] == v ? 1 : 0;
                cache[hh] = v;
                int dr = (sbyte)(byte)(v - prev), dg = (sbyte)(byte)((v >> 8) - (prev >> 8)), db = (sbyte)(byte)((v >> 16) - (prev >> 16));
                int drg = dr - dg, dbg = db - dg;
                int diff = ((uint)(dr + 2) | (uint)(dg + 2) | (uint)(db + 2)) < 4u ? 1 : 0;
                int luma = (((uint)(dg + 32) >> 6) | ((uint)(drg + 8) >> 4) | ((uint)(dbg + 8) >> 4)) == 0 ? 1 : 0;
                int w3 = (((uint)(dg + 64) >> 7) | ((uint)(drg + 32) >> 6) | ((uint)(dbg + 32) >> 6)) == 0 ? 1 : 0;
                int sum = w3 + luma + diff;
                int achg = ((v ^ prev) >> 24) != 0 ? 1 : 0;
                int col = 4 - sum + achg * (1 + sum);
                cost += lit * (col + hit * (1 - col));
                prev = v;
            }
        }
        return nrows == 0 ? 0 : (double)cost * rows / nrows;
    }
}
