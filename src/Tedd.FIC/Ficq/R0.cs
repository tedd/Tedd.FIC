using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Tedd.FIC;

/// <summary>Shared MED prediction, Rice modeling, and row transforms for the R0 strip codec.</summary>
internal static unsafe class R0
{
    public const int L = 16;
    public const int MaxK = 8;
    public const int Pad = 32;
    public const int AMax = 255;

    public static readonly short[] Th =
    [
        6, 13, 30, 70, 157, 256, 256, 256,
        7, 18, 35, 86, 213, 256, 256, 256,
        7, 17, 35, 82, 209, 256, 256, 256,
        8, 16, 32, 64, 128, 256, 256, 256,
    ];

    /// <summary>Gets the Rice bit cost of a zigzag residual, including an escape for large quotients.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RiceBits(int k, int z)
    {
        int q = z >> k;
        return q < L ? q + 1 + k : L + 1 + k + 8;
    }

    private static readonly Vector256<sbyte>[] ThVec = InitThVec();

    private static Vector256<sbyte>[] InitThVec()
    {
        var v = new Vector256<sbyte>[4 * 5];
        for (int p = 0; p < 4; p++)
            for (int i = 0; i < 5; i++)
                v[p * 5 + i] = Vector256.Create((sbyte)((Th[p * 8 + i] - 1) ^ 0x80));
        return v;
    }

    /// <summary>Fuses activity computation and Rice-parameter mapping in 32-wide unsigned-byte AVX2 with zero act[] memory traffic.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ActKRow(int p, byte* zn, byte* znn, byte* k, int w)
    {
        int ti = p * 5;
        var tv = ThVec;
        var sign = Vector256.Create((byte)0x80);
        var t0 = tv[ti];
        var t1 = tv[ti + 1];
        var t2 = tv[ti + 2];
        var t3 = tv[ti + 3];
        var t4 = tv[ti + 4];
        var zero = Vector256<sbyte>.Zero;
        int x = 0;
        for (; x + 32 <= w; x += 32)
        {
            var n = Vector256.Load(zn + x);
            var nw = Vector256.Load(zn + x - 1);
            var ne = Vector256.Load(zn + x + 1);
            var nn = Vector256.Load(znn + x);
            var a = Avx2.AddSaturate(Avx2.AddSaturate(Avx2.AddSaturate(n, n), Avx2.AddSaturate(nw, ne)), nn);
            var sa = (a ^ sign).AsSByte();
            var c01 = Avx2.CompareGreaterThan(sa, t0) + Avx2.CompareGreaterThan(sa, t1);
            var c23 = Avx2.CompareGreaterThan(sa, t2) + Avx2.CompareGreaterThan(sa, t3);
            var kv = zero - ((c01 + c23) + Avx2.CompareGreaterThan(sa, t4));
            kv.AsByte().Store(k + x);
        }
        if (x < w)
        {
            var sign128 = Vector128.Create((byte)0x80);
            var t0_128 = t0.GetLower(); var t1_128 = t1.GetLower(); var t2_128 = t2.GetLower();
            var t3_128 = t3.GetLower(); var t4_128 = t4.GetLower();
            var zero128 = Vector128<sbyte>.Zero;
            for (; x < w; x += 16)
            {
                var n = Vector128.Load(zn + x);
                var nw = Vector128.Load(zn + x - 1);
                var ne = Vector128.Load(zn + x + 1);
                var nn = Vector128.Load(znn + x);
                var a = Sse2.AddSaturate(Sse2.AddSaturate(Sse2.AddSaturate(n, n), Sse2.AddSaturate(nw, ne)), nn);
                var sa = (a ^ sign128).AsSByte();
                var kv = zero128 - Sse2.CompareGreaterThan(sa, t0_128) - Sse2.CompareGreaterThan(sa, t1_128) - Sse2.CompareGreaterThan(sa, t2_128) -
                         Sse2.CompareGreaterThan(sa, t3_128) - Sse2.CompareGreaterThan(sa, t4_128);
                kv.AsByte().Store(k + x);
            }
        }
    }

    /// <summary>Computes activity from neighboring residual rows with AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Act(byte* zn, byte* znn, ushort* act, int w)
    {
        var cap = Vector256.Create((ushort)AMax);
        for (int x = 0; x < w; x += 16)
        {
            var n = Avx2.ConvertToVector256Int16(zn + x).AsUInt16();
            var nw = Avx2.ConvertToVector256Int16(zn + x - 1).AsUInt16();
            var ne = Avx2.ConvertToVector256Int16(zn + x + 1).AsUInt16();
            var nn = Avx2.ConvertToVector256Int16(znn + x).AsUInt16();
            Avx2.Min((n << 1) + nw + ne + nn, cap).Store(act + x);
        }
    }

    /// <summary>Maps activity to per-pixel Rice parameters for a color plane.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void KRow(int p, ushort* act, byte* k, int w)
    {
        fixed (short* th = Th)
        {
            short* t = th + p * 8;
            var t0 = Vector256.Create((short)(t[0] - 1)); var t1 = Vector256.Create((short)(t[1] - 1));
            var t2 = Vector256.Create((short)(t[2] - 1)); var t3 = Vector256.Create((short)(t[3] - 1));
            var t4 = Vector256.Create((short)(t[4] - 1));
            for (int x = 0; x < w; x += 16)
            {
                var a = Vector256.Load((short*)act + x);
                var kv = Vector256<short>.Zero - Avx2.CompareGreaterThan(a, t0) - Avx2.CompareGreaterThan(a, t1) - Avx2.CompareGreaterThan(a, t2) -
                         Avx2.CompareGreaterThan(a, t3) - Avx2.CompareGreaterThan(a, t4);
                var pk = Avx2.PackUnsignedSaturate(kv, kv);
                Avx2.Permute4x64(pk.AsUInt64(), 0b1000).GetLower().AsByte().Store(k + x);
            }
        }
    }

    /// <summary>Portable activity calculation for a residual row.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ActS(byte* zn, byte* znn, ushort* act, int w)
    {
        var cap = Vector128.Create((ushort)AMax);
        int x = 0;
        for (; x + 8 <= w; x += 8)
        {
            var n = Vector128.WidenLower(Vector128.Load(zn + x));
            var nw = Vector128.WidenLower(Vector128.Load(zn + x - 1));
            var ne = Vector128.WidenLower(Vector128.Load(zn + x + 1));
            var nn = Vector128.WidenLower(Vector128.Load(znn + x));
            Vector128.Min((n << 1) + nw + ne + nn, cap).Store(act + x);
        }
        for (; x < w; x++)
        {
            int a = 2 * zn[x] + zn[x - 1] + zn[x + 1] + znn[x] - AMax;
            act[x] = (ushort)(AMax + (a & (a >> 31))); // min(a, 255), branch-free
        }
    }

    /// <summary>Portable activity-to-Rice-parameter mapping.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void KRowS(int p, ushort* act, byte* k, int w)
    {
        int t0 = Th[p * 8], t1 = Th[p * 8 + 1], t2 = Th[p * 8 + 2], t3 = Th[p * 8 + 3], t4 = Th[p * 8 + 4];
        var v0 = Vector128.Create((ushort)t0); var v1 = Vector128.Create((ushort)t1); var v2 = Vector128.Create((ushort)t2);
        var v3 = Vector128.Create((ushort)t3); var v4 = Vector128.Create((ushort)t4);
        int x = 0;
        for (; x + 8 <= w; x += 8)
        {
            var a = Vector128.Load(act + x);
            var kv = Vector128<ushort>.Zero - Vector128.GreaterThanOrEqual(a, v0) - Vector128.GreaterThanOrEqual(a, v1) - Vector128.GreaterThanOrEqual(a, v2) -
                     Vector128.GreaterThanOrEqual(a, v3) - Vector128.GreaterThanOrEqual(a, v4);
            *(ulong*)(k + x) = Vector128.Narrow(kv, kv).AsUInt64().ToScalar();
        }
        for (; x < w; x++)
        {
            int a = act[x];
            k[x] = (byte)((a >= t0 ? 1 : 0) + (a >= t1 ? 1 : 0) + (a >= t2 ? 1 : 0) + (a >= t3 ? 1 : 0) + (a >= t4 ? 1 : 0));
        }
    }

    /// <summary>Predicts one channel from west, north, and northwest values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Med(int W, int N, int NW)
    {
        int d = W - N, m = d & (d >> 31);
        int lo = N + m, hi = W - m;
        int p = W + N - NW;
        int a = p - lo; p = lo + (a & ~(a >> 31));   // max(p, lo)
        int b = p - hi; return hi + (b & (b >> 31)); // min(p, hi)
    }

    /// <summary>Applies MED independently to four packed byte channels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Med4(uint w, uint n, uint nw) =>
        (uint)Med((int)(w & 255), (int)(n & 255), (int)(nw & 255)) |
        (uint)Med((int)(w >> 8 & 255), (int)(n >> 8 & 255), (int)(nw >> 8 & 255)) << 8 |
        (uint)Med((int)(w >> 16 & 255), (int)(n >> 16 & 255), (int)(nw >> 16 & 255)) << 16 |
        (uint)Med((int)(w >> 24), (int)(n >> 24), (int)(nw >> 24)) << 24;

    /// <summary>Produces planar zigzag residual rows through the portable path.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ZRowsS(int w, uint* cur, uint* prv, byte* z0, byte* z1, byte* z2, byte* z3)
    {
        int x = 0;
        if (w >= 3)
        {
            ZRowsOne(0, cur, prv, z0, z1, z2, z3);
            for (x = 1; x + 2 <= w; x += 2)
            {
                var V = Vector128.WidenLower(Vector128.CreateScalarUnsafe(*(ulong*)(cur + x)).AsByte()).AsInt16();
                var W = Vector128.WidenLower(Vector128.CreateScalarUnsafe(*(ulong*)(cur + x - 1)).AsByte()).AsInt16();
                var N = Vector128.WidenLower(Vector128.CreateScalarUnsafe(*(ulong*)(prv + x)).AsByte()).AsInt16();
                var NW = Vector128.WidenLower(Vector128.CreateScalarUnsafe(*(ulong*)(prv + x - 1)).AsByte()).AsInt16();
                var pred = Vector128.Min(Vector128.Max(W + N - NW, Vector128.Min(W, N)), Vector128.Max(W, N));
                var d = Vector128.ShiftRightArithmetic(Vector128.ShiftLeft(V - pred, 8), 8);
                var zz = (d << 1) ^ Vector128.ShiftRightArithmetic(d, 15);
                ulong zv = Vector128.Narrow(zz.AsUInt16(), zz.AsUInt16()).AsUInt64().ToScalar();
                z0[x] = (byte)zv; z1[x] = (byte)(zv >> 8); z2[x] = (byte)(zv >> 16); z3[x] = (byte)(zv >> 24);
                z0[x + 1] = (byte)(zv >> 32); z1[x + 1] = (byte)(zv >> 40); z2[x + 1] = (byte)(zv >> 48); z3[x + 1] = (byte)(zv >> 56);
            }
        }
        for (; x < w; x++) ZRowsOne(x, cur, prv, z0, z1, z2, z3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ZRowsOne(int x, uint* cur, uint* prv, byte* z0, byte* z1, byte* z2, byte* z3)
    {
        {
            uint v = cur[x], n = prv[x], wv = x > 0 ? cur[x - 1] : n, nw = x > 0 ? prv[x - 1] : n;
            uint pred = Med4(wv, n, nw);
            static byte Z(uint v, uint p, int b) { int d = (sbyte)(byte)((v >> b) - (p >> b)); return (byte)((d << 1) ^ (d >> 31)); }
            z0[x] = Z(v, pred, 0); z1[x] = Z(v, pred, 8); z2[x] = Z(v, pred, 16); z3[x] = Z(v, pred, 24);
        }
    }

    /// <summary>Replicates edge residuals into the row padding read by the activity kernels.</summary>
    public static void PadRow(byte* z, int w)
    {
        z[-1] = z[-2] = z[0];
        z[w] = z[w + 1] = z[w - 1];
    }

    private static readonly Vector256<byte> PlaneSplit = Vector256.Create((byte)0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15,
                                                                          0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15);
    private static readonly Vector256<int> PlaneGather = Vector256.Create(0, 4, 1, 5, 2, 6, 3, 7);

    /// <summary>Produces planar zigzag residual rows eight pixels at a time with AVX2.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void ZRows8(int w, uint* cur, uint* prv, byte* z0, byte* z1, byte* z2, byte* z3)
    {
        {
            int d0 = 0;
            uint v = cur[0], n = prv[0];
            for (int b = 0; b < 32; b += 8)
            {
                int d = (sbyte)(byte)((v >> b) - (n >> b));
                d0 |= ((d << 1) ^ (d >> 31)) << b;
            }
            z0[0] = (byte)d0; z1[0] = (byte)(d0 >> 8); z2[0] = (byte)(d0 >> 16); z3[0] = (byte)(d0 >> 24);
        }
        var split = PlaneSplit;
        var gather = PlaneGather;
        int x = 1;
        for (; x + 16 <= w; x += 16)
        {
            var V0 = Vector256.Load((byte*)(cur + x));
            var W0 = Vector256.Load((byte*)(cur + x - 1));
            var N0 = Vector256.Load((byte*)(prv + x));
            var NW0 = Vector256.Load((byte*)(prv + x - 1));
            var g0 = Avx2.SubtractSaturate(Avx2.AddSaturate(W0, Avx2.SubtractSaturate(N0, NW0)), Avx2.SubtractSaturate(NW0, N0));
            var pred0 = Avx2.Min(Avx2.Max(g0, Avx2.Min(W0, N0)), Avx2.Max(W0, N0));
            var d0 = V0 - pred0;
            var zz0 = (d0 + d0) ^ Avx2.CompareGreaterThan(Vector256<sbyte>.Zero, d0.AsSByte()).AsByte();
            var t0 = Avx2.PermuteVar8x32(Avx2.Shuffle(zz0, split).AsInt32(), gather).AsUInt64();

            var V1 = Vector256.Load((byte*)(cur + x + 8));
            var W1 = Vector256.Load((byte*)(cur + x + 7));
            var N1 = Vector256.Load((byte*)(prv + x + 8));
            var NW1 = Vector256.Load((byte*)(prv + x + 7));
            var g1 = Avx2.SubtractSaturate(Avx2.AddSaturate(W1, Avx2.SubtractSaturate(N1, NW1)), Avx2.SubtractSaturate(NW1, N1));
            var pred1 = Avx2.Min(Avx2.Max(g1, Avx2.Min(W1, N1)), Avx2.Max(W1, N1));
            var d1 = V1 - pred1;
            var zz1 = (d1 + d1) ^ Avx2.CompareGreaterThan(Vector256<sbyte>.Zero, d1.AsSByte()).AsByte();
            var t1 = Avx2.PermuteVar8x32(Avx2.Shuffle(zz1, split).AsInt32(), gather).AsUInt64();

            var u02 = Avx2.UnpackLow(t0, t1);
            var u13 = Avx2.UnpackHigh(t0, t1);
            u02.GetLower().AsByte().Store(z0 + x);
            u13.GetLower().AsByte().Store(z1 + x);
            u02.GetUpper().AsByte().Store(z2 + x);
            u13.GetUpper().AsByte().Store(z3 + x);
        }
        for (; x < w; x += 8)
        {
            var V = Vector256.Load((byte*)(cur + x));
            var W = Vector256.Load((byte*)(cur + x - 1));
            var N = Vector256.Load((byte*)(prv + x));
            var NW = Vector256.Load((byte*)(prv + x - 1));
            var g = Avx2.SubtractSaturate(Avx2.AddSaturate(W, Avx2.SubtractSaturate(N, NW)), Avx2.SubtractSaturate(NW, N));
            var pred = Avx2.Min(Avx2.Max(g, Avx2.Min(W, N)), Avx2.Max(W, N));
            var d = V - pred;
            var zz = (d + d) ^ Avx2.CompareGreaterThan(Vector256<sbyte>.Zero, d.AsSByte()).AsByte();
            var t = Avx2.PermuteVar8x32(Avx2.Shuffle(zz, split).AsInt32(), gather).AsUInt64();
            *(ulong*)(z0 + x) = t.GetElement(0);
            *(ulong*)(z1 + x) = t.GetElement(1);
            *(ulong*)(z2 + x) = t.GetElement(2);
            *(ulong*)(z3 + x) = t.GetElement(3);
        }
    }

    /// <summary>Produces planar zigzag residual rows with the SSE implementation.</summary>
    public static void ZRows(int w, uint* cur, uint* prv, byte* z0, byte* z1, byte* z2, byte* z3)
    {
        var sel = Vector128.Create((byte)0, 4, 1, 5, 2, 6, 3, 7, 8, 8, 8, 8, 8, 8, 8, 8);
        {
            var N = Sse41.ConvertToVector128Int16((byte*)prv);
            var V = Sse41.ConvertToVector128Int16((byte*)cur);
            var d = Sse2.ShiftRightArithmetic(Sse2.ShiftLeftLogical(V - N, 8), 8);
            var zz = (d << 1) ^ Sse2.ShiftRightArithmetic(d, 15);
            uint zv = Sse2.PackUnsignedSaturate(zz, zz).AsUInt32().ToScalar();
            z0[0] = (byte)zv; z1[0] = (byte)(zv >> 8); z2[0] = (byte)(zv >> 16); z3[0] = (byte)(zv >> 24);
        }
        for (int x = 1; x < w; x += 2)
        {
            var N = Sse41.ConvertToVector128Int16((byte*)(prv + x));
            var W = Sse41.ConvertToVector128Int16((byte*)(cur + x - 1));
            var NW = Sse41.ConvertToVector128Int16((byte*)(prv + x - 1));
            var V = Sse41.ConvertToVector128Int16((byte*)(cur + x));
            var pred = Vector128.Min(Vector128.Max(W - NW + N, Vector128.Min(W, N)), Vector128.Max(W, N));
            var d = Sse2.ShiftRightArithmetic(Sse2.ShiftLeftLogical(V - pred, 8), 8);
            var zz = (d << 1) ^ Sse2.ShiftRightArithmetic(d, 15);
            ulong zv = Ssse3.Shuffle(Sse2.PackUnsignedSaturate(zz, zz), sel).AsUInt64().ToScalar();
            *(ushort*)(z0 + x) = (ushort)zv; *(ushort*)(z1 + x) = (ushort)(zv >> 16);
            *(ushort*)(z2 + x) = (ushort)(zv >> 32); *(ushort*)(z3 + x) = (ushort)(zv >> 48);
        }
    }

    /// <summary>Writes an unsigned LEB128 length and returns its byte count.</summary>
    public static int PutVarint(byte* p, long v)
    {
        int n = 0;
        while (v >= 0x80) { p[n++] = (byte)(v | 0x80); v >>= 7; }
        p[n++] = (byte)v;
        return n;
    }

    /// <summary>Reads a minimal unsigned LEB128 length, or -1 for malformed input.</summary>
    public static long GetVarint(byte* p, byte* end, ref int pos)
    {
        long v = 0;
        for (int sh = 0; sh <= 28; sh += 7)
        {
            if (p + pos >= end) return -1;
            int b = p[pos++];
            v |= (long)(b & 0x7F) << sh;
            if (b < 0x80) return b == 0 && sh > 0 ? -1 : v;
        }
        return -1;
    }

    /// <summary>Gets a padded scratch stride for residual rows and vector reads.</summary>
    public static int RowStride(int w) => Math.Max(w, 64) + 2 * Pad + 64;

    /// <summary>Rounds a native pointer up to a 64-byte boundary.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte* Align64(byte* p) => (byte*)(((nint)p + 63) & ~(nint)63);
}

/// <summary>Encodes planar MED residuals with adaptive Rice parameters and optional zero-group masks.</summary>
internal sealed unsafe class R0Encoder
{
    private const int Pad = R0.Pad;
    private readonly int[] _hist = new int[4 * 256];

    [ThreadStatic] private static R0Encoder? _local;
    public static R0Encoder Local => _local ??= new R0Encoder();

    public bool Masks = true;

    /// <summary>Gets a safe output capacity for one R0 strip.</summary>
    public static long MaxPayload(int w, int rows, int P) => 3 + 15 + (long)w * rows * P * (25 + 8 + 8 + 1) / 8 + (long)rows * P + 64;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> ToPlanes8(Vector256<uint> v, Vector256<uint> amask)
    {
        var b80 = Vector256.Create((byte)0x80);
        var one = Vector256.Create((byte)1);
        var vs = (v << 8).AsByte();
        var vb = v.AsByte();
        var v1 = vs - vb + b80;
        var av = Avx2.Average(vs, vb) - ((vs ^ vb) & one);
        var v2 = vb - (av.AsUInt32() << 8).AsByte() + b80;
        return ((v >> 8) & Vector256.Create(0xFFu)) | (v1.AsUInt32() & Vector256.Create(0xFF00u)) |
               (v2.AsUInt32() & Vector256.Create(0xFF0000u)) | (v & amask);
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Planes4(byte* s, uint* cur, int w, uint amask, bool simd)
    {
        var am = Vector256.Create(amask);
        int x = 0;
        for (; simd && x + 16 <= w; x += 16)
        {
            ToPlanes8(Vector256.Load((uint*)(s + x * 4)), am).Store(cur + x);
            ToPlanes8(Vector256.Load((uint*)(s + (x + 8) * 4)), am).Store(cur + x + 8);
        }
        for (; simd && x + 8 <= w; x += 8) ToPlanes8(Vector256.Load((uint*)(s + x * 4)), am).Store(cur + x);
        for (; x < w; x++)
        {
            uint v = *(uint*)(s + x * 4);
            int r = (int)(v & 255), g = (int)(v >> 8 & 255), b = (int)(v >> 16 & 255);
            cur[x] = (uint)g | ((uint)(r - g + 128) & 255) << 8 | ((uint)(b - ((r + g) >> 1) + 128) & 255) << 16 | (v & amask);
        }
    }

    private static readonly Vector128<byte> Rgb3to4 = Vector128.Create((byte)0, 1, 2, 128, 3, 4, 5, 128, 6, 7, 8, 128, 9, 10, 11, 128);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Planes3(byte* s, uint* cur, int w, bool simd)
    {
        var sh = Rgb3to4;
        int x = 0;
        for (; simd && x + 10 <= w; x += 8)
        {
            var lo = Ssse3.Shuffle(Vector128.Load(s + x * 3), sh);
            var hi = Ssse3.Shuffle(Vector128.Load(s + x * 3 + 12), sh);
            ToPlanes8(Vector256.Create(lo, hi).AsUInt32(), Vector256<uint>.Zero).Store(cur + x);
        }
        for (; x < w; x++)
        {
            int r = s[x * 3], g = s[x * 3 + 1], b = s[x * 3 + 2];
            cur[x] = (uint)g | ((uint)(r - g + 128) & 255) << 8 | ((uint)(b - ((r + g) >> 1) + 128) & 255) << 16;
        }
    }

    private struct Bits
    {
        public ulong Qa, Ra;
        public int Qn, Rn, En;
        public byte* Qp, Rp, Ep;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Append(ref byte* p, ref ulong acc, ref int nb, ulong v, int n)
    {
        ulong lo = acc | (v << nb);
        ulong hi = nb == 0 ? 0 : v >> (64 - nb);
        *(ulong*)p = lo;
        *(ulong*)(p + 8) = hi;
        int total = nb + n, bytes = total >> 3;
        p += bytes;
        acc = bytes == 8 ? hi : (lo >> (bytes * 8)) | ((hi << 1) << (63 - bytes * 8));
        nb = total & 7;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Put(ref byte* p, ref ulong acc, ref int nb, ulong v, int n)
    {
        ulong a = acc | (v << nb);
        int t = nb + n;
        *(ulong*)p = a;
        int bytes = t >> 3;
        p += bytes;
        acc = a >> (bytes << 3);
        nb = t & 7;
    }

    private static readonly Vector128<byte> MaskLut = Vector128.Create((byte)0, 1, 3, 7, 15, 31, 63, 127, 255, 255, 255, 255, 255, 255, 255, 255);

    /// <summary>Writes Rice quotients, remainders, and escaped values for one plane row.</summary>
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void Emit(byte* z, byte* kp, int w, ref Bits st, bool simd)
    {
        ulong qa = st.Qa, ra = st.Ra;
        int qn = st.Qn, rn = st.Rn, en = st.En;
        byte* qp = st.Qp, rp = st.Rp, ep = st.Ep;
        var maskLut = MaskLut;
        var fifteen = Vector256.Create(15u);
        int x = 0;
        for (; simd && x + 8 <= w; x += 8)
        {
            ulong k8 = *(ulong*)(kp + x);
            var zv = Avx2.ConvertToVector256Int32(z + x).AsUInt32();
            var kv = Avx2.ConvertToVector256Int32(kp + x).AsUInt32();
            var qv = Avx2.ShiftRightLogicalVariable(zv, kv);
            if (!Vector256.LessThanOrEqualAll(qv, fifteen))
            {
                for (int j = 0; j < 8; j++)
                {
                    int zz = z[x + j], k = kp[x + j];
                    int q = zz >> k;
                    if (q >= R0.L) { ep[en++] = (byte)q; q = R0.L; }
                    Append(ref qp, ref qa, ref qn, 1ul << q, q + 1);
                    Append(ref rp, ref ra, ref rn, (ulong)(uint)(zz & ((1 << k) - 1)), k);
                }
                continue;
            }
            ulong kmask = Ssse3.Shuffle(maskLut, Vector128.CreateScalarUnsafe(k8).AsByte()).AsUInt64().ToScalar();
            ulong z8 = *(ulong*)(z + x);
            int nr = BitOperations.PopCount(kmask);
            ulong rb = Bmi2.X64.ParallelBitExtract(z8, kmask);
            if (nr <= 56) Put(ref rp, ref ra, ref rn, rb, nr);
            else Append(ref rp, ref ra, ref rn, rb, nr);
            var code = Avx2.ShiftLeftLogicalVariable(Vector256<uint>.One, qv);
            var lens = (code << 1) - Vector256<uint>.One;
            var cp = Avx2.PackUnsignedSaturate(code.AsInt32(), lens.AsInt32()).AsUInt64();
            ulong mLo = cp.GetElement(1), mHi = cp.GetElement(3);
            ulong bLo = Bmi2.X64.ParallelBitExtract(cp.GetElement(0), mLo), bHi = Bmi2.X64.ParallelBitExtract(cp.GetElement(2), mHi);
            int nLo = BitOperations.PopCount(mLo), nHi = BitOperations.PopCount(mHi);
            if (nLo + nHi <= 56) Put(ref qp, ref qa, ref qn, bLo | bHi << nLo, nLo + nHi);
            else if (nLo + nHi <= 64) Append(ref qp, ref qa, ref qn, bLo | bHi << nLo, nLo + nHi);
            else
            {
                Append(ref qp, ref qa, ref qn, bLo, nLo);
                Append(ref qp, ref qa, ref qn, bHi, nHi);
            }
        }
        for (; x < w; x++)
        {
            int zz = z[x], k = kp[x];
            int q = zz >> k;
            if (q >= R0.L) { ep[en++] = (byte)q; q = R0.L; }
            Put(ref qp, ref qa, ref qn, 1ul << q, q + 1);
            Put(ref rp, ref ra, ref rn, (ulong)(uint)(zz & ((1 << k) - 1)), k);
        }
        st.Qa = qa; st.Ra = ra; st.Qn = qn; st.Rn = rn; st.En = en; st.Qp = qp; st.Rp = rp;
    }

    /// <summary>Encodes a strip and returns the number of payload bytes written.</summary>
    public int Encode(byte* src, int w, int rows, int ch, int P, byte* o, EncScratch? sc = null, bool simd = true)
    {
        long n = (long)w * rows;
        int cap = Math.Max(w, 64);
        int rs = R0.RowStride(w);
        int gw = ((w + 7) >> 3) / 64 + 1;
        long rowBytes = 12L * rs + rs + rs + 2L * rs + 8L * (cap + 16) + rs + rs + 8L * (cap / 512 + 4) + 12 * 64;
        long mmax = n * 4 / 8 + (n / Math.Max(w, 1) + 1) * 4 / 8 + 64;
        long qmax = n * 4 * 25 / 8 + 64, rmax = n * 4 + 64, emax = n * 4 + 64;
        long total = rowBytes + mmax + qmax + rmax + emax + 6 * 64;
        var own = sc == null ? new EncScratch() : null;
        try
        {
            {
                byte* b = R0.Align64((sc ?? own)!.Get(EncScratch.R0, total + 64));
                byte* zb = b; b = R0.Align64(b + 12L * rs);
                byte* kp = b; b = R0.Align64(b + rs);
                byte* zero0 = b; b = R0.Align64(b + rs);
                new Span<byte>(zero0, rs).Clear();
                ushort* act = (ushort*)b; b = R0.Align64(b + 2L * rs);
                uint* plb = (uint*)b; b = R0.Align64(b + 8L * (cap + 16));
                byte* zc = b; b = R0.Align64(b + rs);
                byte* kc = b; b = R0.Align64(b + rs);
                ulong* gbits = (ulong*)b; b = R0.Align64(b + 8L * (cap / 512 + 4));
                byte* mo = b; b = R0.Align64(b + mmax);
                byte* qo = b; b = R0.Align64(b + qmax);
                byte* ro = b; b = R0.Align64(b + rmax);
                byte* eo = b;
                return EncodeCore(src, w, rows, ch, P, o, rs, cap, gw, zb, kp, zero0, act, plb, zc, kc, gbits, mo, qo, ro, eo, Isa.Use(simd));
            }
        }
        finally { own?.Dispose(); }
    }

    /// <summary>Transforms rows, chooses Rice parameters, and emits the mask, quotient, remainder, and escape streams.</summary>
    private int EncodeCore(byte* src, int w, int rows, int ch, int P, byte* o, int rs, int cap, int gw, byte* zb, byte* kp, byte* zero0,
        ushort* act, uint* plb, byte* zc, byte* kc, ulong* gbits, byte* mo, byte* qo, byte* ro, byte* eo, bool simd)
    {
        int qlen, rlen, le, mlen;
        bool plain0 = false;
        bool masks = Masks;
        int* ks = stackalloc int[4];
        ulong ma = 0; int mn = 0;
        fixed (int* hist = _hist)
        {
            byte* zero = zero0 + Pad;
            byte* mp = mo;
            uint* prv = plb, cur = plb + cap + 16;
            new Span<uint>(prv, w + 16).Clear();
            var st = new Bits { Qp = qo, Rp = ro, Ep = eo };
            int slot = 0;
            for (int y = 0; y < rows; y++)
            {
                byte* srow = src + (long)y * w * ch;
                if (ch == 4) Planes4(srow, cur, w, P == 4 ? 0xFF000000u : 0, simd); else Planes3(srow, cur, w, simd);
                byte* z0 = zb + (0 * 3 + slot) * rs + Pad, z1 = zb + (1 * 3 + slot) * rs + Pad;
                byte* z2 = zb + (2 * 3 + slot) * rs + Pad, z3 = zb + (3 * 3 + slot) * rs + Pad;
                if (simd) R0.ZRows8(w, cur, prv, z0, z1, z2, z3);
                else R0.ZRowsS(w, cur, prv, z0, z1, z2, z3);
                for (int p = 0; p < P; p++) R0.PadRow(zb + (p * 3 + slot) * rs + Pad, w);
                if (y == 0)
                {
                    long plain = 0, model = 0;
                    new Span<int>(hist, 4 * 256).Clear();
                    for (int p = 0; p < P; p++)
                    {
                        byte* z = zb + (p * 3 + slot) * rs + Pad;
                        int* hp = hist + p * 256;
                        for (int x = 0; x < w; x++) hp[z[x]]++;
                        long best = long.MaxValue;
                        for (int k = 0; k <= R0.MaxK; k++)
                        {
                            long c = 4;
                            for (int v = 0; v < 256; v++) if (hp[v] != 0) c += (long)hp[v] * R0.RiceBits(k, v);
                            if (c < best) { best = c; ks[p] = k; }
                        }
                        plain += best;
                        int k0 = 0;
                        while (k0 < 8 && R0.Th[p * 8 + k0] <= 0) k0++;
                        for (int v = 0; v < 256; v++) if (hp[v] != 0) model += (long)hp[v] * R0.RiceBits(k0, v);
                    }
                    plain0 = plain < model;
                }
                for (int p = 0; p < P; p++)
                {
                    byte* z = zb + (p * 3 + slot) * rs + Pad;
                    if (y == 0 && plain0) new Span<byte>(kp, w + 8).Fill((byte)ks[p]);
                    else
                    {
                        byte* zn = y == 0 ? zero : zb + (p * 3 + (slot + 2) % 3) * rs + Pad;
                        byte* znn = y <= 1 ? zn : zb + (p * 3 + (slot + 1) % 3) * rs + Pad;
                        if (simd) R0.ActKRow(p, zn, znn, kp, w);
                        else { R0.ActS(zn, znn, act, w); R0.KRowS(p, act, kp, w); }
                    }
                    if (!masks) { Emit(z, kp, w, ref st, simd); continue; }
                    int G = (w + 7) >> 3, tail = w & 7, Gf = w >> 3;
                    long saved;
                    for (int i = 0; i < gw; i++) gbits[i] = 0;
                    {
                        var sacc = Vector256<ulong>.Zero;
                        int g = 0;
                        for (; simd && g + 4 <= Gf; g += 4)
                        {
                            var eq = Avx2.CompareEqual(Vector256.Load((ulong*)(z + 8 * g)), Vector256<ulong>.Zero);
                            int b4 = Avx.MoveMask(eq.AsDouble());
                            var sad = Avx2.SumAbsoluteDifferences(Vector256.Load(kp + 8 * g), Vector256<byte>.Zero).AsUInt64() & eq;
                            sacc += sad + (Vector256.Create(8ul) & eq);
                            gbits[g >> 6] |= (ulong)b4 << (g & 63);
                        }
                        saved = (long)Vector256.Sum(sacc);
                        for (; g < G; g++)
                        {
                            ulong lane = g == Gf ? (1ul << (8 * tail)) - 1 : ulong.MaxValue;
                            if ((*(ulong*)(z + 8 * g) & lane) != 0) continue;
                            ulong kk = *(ulong*)(kp + 8 * g) & lane;
                            saved += (g == Gf ? tail : 8) + (long)((kk * 0x0101010101010101UL) >> 56);
                            gbits[g >> 6] |= 1ul << (g & 63);
                        }
                    }
                    bool masked = saved > G;
                    MPut(ref mp, ref ma, ref mn, masked ? 1u : 0u, 1);
                    if (!masked) { Emit(z, kp, w, ref st, simd); continue; }
                    int j = 0;
                    for (int g = 0; g < G; g++)
                    {
                        *(ulong*)(zc + 8 * j) = *(ulong*)(z + 8 * g);
                        *(ulong*)(kc + 8 * j) = *(ulong*)(kp + 8 * g);
                        j += 1 - (int)(gbits[g >> 6] >> (g & 63) & 1);
                    }
                    for (int g = 0; g < G; g += 32) MPut(ref mp, ref ma, ref mn, (uint)(gbits[g >> 6] >> (g & 63)), Math.Min(32, G - g));
                    int ncomp = 8 * j;
                    if (tail != 0 && (gbits[Gf >> 6] >> (Gf & 63) & 1) == 0) ncomp -= 8 - tail;
                    Emit(zc, kc, ncomp, ref st, simd);
                }
                { uint* t = prv; prv = cur; cur = t; }
                slot = (slot + 1) % 3;
            }
            if (st.Qn > 0) { *st.Qp = (byte)st.Qa; st.Qp++; }
            if (st.Rn > 0) { *st.Rp = (byte)st.Ra; st.Rp++; }
            qlen = (int)(st.Qp - qo);
            rlen = (int)(st.Rp - ro);
            le = st.En;
            while (mn > 0) { *mp++ = (byte)ma; ma >>= 8; mn = Math.Max(0, mn - 8); }
            mlen = (int)(mp - mo);
        }
        int pos = 0;
        ulong x0 = plain0 ? 1ul : 0;
        int xbits = 1;
        if (plain0) for (int p = 0; p < P; p++) { x0 |= (ulong)ks[p] << xbits; xbits += 4; }
        if (masks) x0 |= 1ul << xbits;
        xbits++;
        for (int i = 0; i < (xbits + 7) / 8; i++) o[pos++] = (byte)(x0 >> (8 * i));
        pos += R0.PutVarint(o + pos, le);
        pos += R0.PutVarint(o + pos, rlen);
        if (masks) pos += R0.PutVarint(o + pos, mlen);
        Buffer.MemoryCopy(eo, o + pos, le, le); pos += le;
        Buffer.MemoryCopy(ro, o + pos, rlen, rlen); pos += rlen;
        Buffer.MemoryCopy(mo, o + pos, mlen, mlen); pos += mlen;
        Buffer.MemoryCopy(qo, o + pos, qlen, qlen); pos += qlen;
        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MPut(ref byte* p, ref ulong acc, ref int nb, uint v, int n)
    {
        acc |= (ulong)v << nb;
        nb += n;
        if (nb >= 32) { *(uint*)p = (uint)acc; p += 4; acc >>= 32; nb -= 32; }
    }
}

/// <summary>Validates R0 substreams and reconstructs planar MED-coded strips.</summary>
internal sealed unsafe class R0Decoder
{
    private const int L = R0.L;
    private const int Pad = R0.Pad;

    [ThreadStatic] private static R0Decoder? _local;
    public static R0Decoder Local => _local ??= new R0Decoder();

    private byte* _rbp, _qp, _ep, _qbp, _mp;
    private byte* _scratch;
    private long _scratchCap;
    private int _zeroCap;
    private byte* _zeroBuf;
    private long _roff, _rbits, _qpos, _qdone, _qlenB, _mpos, _mbits, _mbytes, _mavail, _nsymDec;

    ~R0Decoder()
    {
        if (_scratch != null) { NativeMemory.AlignedFree(_scratch); _scratch = null; }
        if (_zeroBuf != null) { NativeMemory.AlignedFree(_zeroBuf); _zeroBuf = null; }
    }

    private byte* EnsureScratch(long bytes)
    {
        if (bytes > _scratchCap)
        {
            if (_scratch != null) NativeMemory.AlignedFree(_scratch);
            _scratch = null; _scratchCap = 0;
            _scratch = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(bytes, 64), 64);
            _scratchCap = bytes;
        }
        return _scratch;
    }

    private byte* EnsureZero(int rs)
    {
        if (rs > _zeroCap)
        {
            if (_zeroBuf != null) NativeMemory.AlignedFree(_zeroBuf);
            _zeroBuf = null; _zeroCap = 0;
            _zeroBuf = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(rs, 64), 64);
            new Span<byte>(_zeroBuf, rs).Clear();
            _zeroCap = rs;
        }
        return _zeroBuf;
    }
    private ulong _qcarry;
    private int _qi, _qn, _ei, _elen;
    private bool _bad, _simd;
    private Vector128<byte> _zbad;

    private static readonly Vector128<byte> MaskLut = Vector128.Create((byte)0, 1, 3, 7, 15, 31, 63, 127, 255, 255, 255, 255, 255, 255, 255, 255);
    private static readonly Vector128<byte> Pow2Lut = Vector128.Create((byte)1, 2, 4, 8, 16, 32, 64, 128, 0, 0, 0, 0, 0, 0, 0, 0);
    private static readonly Vector128<byte> QLimLut = Vector128.Create((byte)255, 127, 63, 31, 15, 7, 3, 1, 0, 0, 0, 0, 0, 0, 0, 0);
    private static readonly Vector128<byte> Rgb12 = Vector128.Create((byte)0, 1, 2, 4, 5, 6, 8, 9, 10, 12, 13, 14, 128, 128, 128, 128);
    private static readonly ulong* LutQ = InitLutQ();
    private static readonly byte* LutC = InitLutC();
    private static readonly byte* LutT = InitLutT();

    private static ulong* InitLutQ()
    {
        var p = (ulong*)NativeMemory.AlignedAlloc(256 * sizeof(ulong), 64);
        for (int v = 0; v < 256; v++)
        {
            ulong q = 0; int c = 0, z = 0;
            for (int b = 0; b < 8; b++)
            {
                if ((v >> b & 1) != 0) { q |= (ulong)z << (8 * c); c++; z = 0; }
                else z++;
            }
            p[v] = q;
        }
        return p;
    }

    private static byte* InitLutC()
    {
        var p = (byte*)NativeMemory.AlignedAlloc(256, 64);
        for (int v = 0; v < 256; v++) p[v] = (byte)BitOperations.PopCount((uint)v);
        return p;
    }

    private static byte* InitLutT()
    {
        var p = (byte*)NativeMemory.AlignedAlloc(256, 64);
        for (int v = 0; v < 256; v++)
        {
            int z = 0;
            for (int b = 0; b < 8; b++) { if ((v >> b & 1) != 0) z = 0; else z++; }
            p[v] = (byte)z;
        }
        return p;
    }

    /// <summary>Validates an R0 strip, decodes its substreams, and reconstructs the pixels.</summary>
    public bool Decode(byte* data, int len, long avail, int w, int rows, int ch, int P, byte* dst, bool simd = true)
    {
        if (len < 3 || w <= 0 || rows <= 0 || w > Ficq.MaxPlanarWidth || avail < len) return false;
        byte* end = data + len;
        bool plain0 = (data[0] & 1) != 0;
        int xbits = plain0 ? 1 + 4 * P : 1;
        ulong xv = 0;
        int xbytes = (xbits + 1 + 7) / 8;
        if (xbytes > len) return false;
        for (int i = 0; i < xbytes; i++) xv |= (ulong)data[i] << (8 * i);
        bool masks = (xv >> xbits & 1) != 0;
        if ((xv >> (xbits + 1)) != 0) return false; // unused bits must be 0
        int pos = xbytes;
        long le = R0.GetVarint(data, end, ref pos);
        long lr = R0.GetVarint(data, end, ref pos);
        long lm = masks ? R0.GetVarint(data, end, ref pos) : 0;
        if (le < 0 || lr < 0 || lm < 0 || pos + le + lr + lm > len) return false;
        long lq = len - pos - le - lr - lm;
        long nsym = (long)w * rows * P;
        if ((!masks && lq * 8 < nsym) || le > nsym || lm > ((long)rows * P * (1 + ((w + 7) >> 3)) + 7) / 8) return false;
        byte* ep = data + pos;
        byte* rp = ep + le;
        byte* mp = rp + lr;
        byte* qp = mp + lm;
        _mp = mp; _mpos = 0; _mbits = lm * 8; _mbytes = lm; _mavail = avail - (mp - data);
        int cap = Math.Max(w, 64);
        int rs = R0.RowStride(w);
        int qbCap = Math.Max(8 * cap + 512, 16384);
        long rowBytes = rs + 12L * rs + 2L * rs + 36L * (cap + 16) + 32L * (cap + 16) + qbCap + 4L * (cap / 256 + 4) + 10 * 64;
        long need = (rp - data) + lr + (long)P * w + 64;
        long rcopy = need > avail ? lr + (long)P * w + 64 : 0;
        long totalNeed = rowBytes + rcopy + 64;
        byte* ownScratch = null;
        try
        {
            byte* basePtr;
            if (totalNeed <= (8L << 20)) basePtr = EnsureScratch(totalNeed);
            else { ownScratch = (byte*)NativeMemory.AlignedAlloc((nuint)totalNeed, 64); basePtr = ownScratch; }
            byte* b = R0.Align64(basePtr);
            var s = new Scr();
            s.K = b; b = R0.Align64(b + rs);
            s.Z = b; b = R0.Align64(b + 12L * rs);
            s.Zero = EnsureZero(rs);
            s.Act = (ushort*)b; b = R0.Align64(b + 2L * rs);
            s.Pl = (uint*)b; b = R0.Align64(b + 36L * (cap + 16));
            s.Eb = (uint*)b; b = R0.Align64(b + 32L * (cap + 16));
            s.Qb = b; b = R0.Align64(b + qbCap);
            s.Gm = (uint*)b; b = R0.Align64(b + 4L * (cap / 256 + 4));
            s.Cap = cap; s.Rs = rs; s.QbCap = qbCap;
            {
                int plLen = w + 8;
                int pi = 0;
                if (Avx2.IsSupported)
                {
                    var z256 = Vector256<uint>.Zero;
                    for (; pi + 8 <= plLen; pi += 8) z256.Store(s.Pl + pi);
                }
                for (; pi < plLen; pi++) s.Pl[pi] = 0;
            }
            if (rcopy > 0)
            {
                byte* rb = b;
                Buffer.MemoryCopy(rp, rb, lr, lr);
                new Span<byte>(rb + lr, (int)(rcopy - lr)).Clear();
                rp = rb;
            }
            _simd = Isa.Use(simd);
            return Run(xv, plain0, masks, ep, (int)le, rp, lr, qp, lq, w, rows, ch, P, dst, ref s);
        }
        finally
        {
            if (ownScratch != null) NativeMemory.AlignedFree(ownScratch);
            _rbp = _qp = _ep = _qbp = _mp = null;
        }
    }

    private struct Scr
    {
        public byte* K, Z, Zero, Qb;
        public ushort* Act;
        public uint* Pl, Eb, Gm;
        public int Cap, Rs, QbCap;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint MBits(int n)
    {
        if (_mpos + n > _mbits) { _bad = true; return 0; }
        long bo = _mpos >> 3;
        int sh = (int)(_mpos & 7);
        ulong v;
        if (bo + 8 <= _mavail) v = *(ulong*)(_mp + bo) >> sh;
        else
        {
            v = 0;
            for (int i = 0; i < 8 && bo + i < _mbytes; i++) v |= (ulong)_mp[bo + i] << (8 * i);
            v >>= sh;
        }
        _mpos += n;
        return (uint)(v & ((1ul << n) - 1));
    }

    private void PlaneRow(bool masks, byte* kp, byte* zo, int w, uint* gm, bool safe56)
    {
        if (!masks || MBits(1) == 0)
        {
            if (_simd) Seg(kp, 0, w, zo, safe56);
            else SegS(kp, 0, w, zo);
            _nsymDec += w;
            return;
        }
        int G = (w + 7) >> 3;
        for (int g = 0; g < G; g += 32) gm[g >> 5] = MBits(Math.Min(32, G - g));
        if (_simd) SegMasked(kp, w, zo, gm, safe56);
        else SegMaskedS(kp, w, zo, gm);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SegS(byte* k, int x0, int x1, byte* z)
    {
        byte* qb = _qbp, rb = _rbp;
        long roff = _roff;
        int qi = _qi;
        uint bad = 0;
        for (int x = x0; x < x1; x++)
        {
            int kk = k[x];
            uint q = qb[qi++];
            uint r = (*(uint*)(rb + (roff >> 3)) >> (int)(roff & 7)) & ((1u << kk) - 1);
            roff += kk;
            if (q >= L) q = Escape(q);
            uint v = (q << kk) | r;
            bad |= v >> 8;
            z[x] = (byte)v;
        }
        _roff = roff; _qi = qi;
        if (bad != 0) _bad = true;
    }

    private void SegMaskedS(byte* k, int w, byte* z, uint* gm)
    {
        int G = (w + 7) >> 3;
        long coded = 0;
        for (int g = 0; g < G; g++)
        {
            int x = g << 3, n = Math.Min(8, w - x);
            if ((gm[g >> 5] >> (g & 31) & 1) != 0) { for (int j = 0; j < n; j++) z[x + j] = 0; continue; }
            SegS(k, x, x + n, z);
            coded += n;
        }
        _nsymDec += coded;
    }

    /// <summary>Consumes each plane row and checks that all coded substreams end at their declared lengths.</summary>
    private bool Run(ulong xv, bool plain0, bool masks, byte* ep, int le, byte* rp, long lr, byte* qp, long lq, int w, int rows, int ch, int P, byte* dst, ref Scr sc)
    {
        byte* zb = sc.Z, kp = sc.K, zero0 = sc.Zero;
        ushort* act = sc.Act;
        uint* plb = sc.Pl, eb = sc.Eb, gm = sc.Gm;
        int cap = sc.Cap, rs = sc.Rs;
        _nsymDec = 0;
        _rbp = rp; _roff = 0; _rbits = lr * 8;
        _ep = ep; _ei = 0; _elen = le;
        _qp = qp; _qpos = 0; _qlenB = lq; _qcarry = 0; _qdone = 0; _qbp = sc.Qb; _qi = 0; _qn = 0; _qbCap = sc.QbCap;
        _bad = false;
        _zbad = Vector128<byte>.Zero;
        byte* zero = zero0 + Pad;
        int rowStrideU = cap + 16;
        uint* prv = plb, ra = plb + rowStrideU, rb = plb + 2 * rowStrideU, rc = plb + 3 * rowStrideU, rd = plb + 4 * rowStrideU;
        uint* re = plb + 5 * rowStrideU, rf = plb + 6 * rowStrideU, rg = plb + 7 * rowStrideU, rh = plb + 8 * rowStrideU;
        uint* ebA = eb, ebB = eb + rowStrideU, ebC = eb + 2 * rowStrideU, ebD = eb + 3 * rowStrideU;
        uint* ebE = eb + 4 * rowStrideU, ebF = eb + 5 * rowStrideU, ebG = eb + 6 * rowStrideU, ebH = eb + 7 * rowStrideU;
        int pendCount = 0;
        int pendY0 = 0;
        long stride = (long)w * ch;
        int slot = 0;
        bool use8 = _simd && Avx2.IsSupported && w >= 8 && w <= 1024;
        bool use4 = _simd && w >= 4;
        for (int y = 0; y < rows; y++)
        {
            byte* zc0 = zb + (0 * 3 + slot) * rs + Pad, zc1 = zb + (1 * 3 + slot) * rs + Pad;
            if (y == 0 && plain0)
                for (int p = 0; p < P; p++)
                {
                    int kk = (int)(xv >> (1 + 4 * p)) & 15;
                    if (kk > R0.MaxK) return false;
                    new Span<byte>(kp, w + 8).Fill((byte)kk);
                    QEnsure(w);
                    PlaneRow(masks, kp, zb + (p * 3 + slot) * rs + Pad, w, gm, kk <= 7);
                }
            else
            {
                QEnsure(P * w);
                for (int p = 0; p < P; p++)
                {
                    byte* zn = y == 0 ? zero : zb + (p * 3 + (slot + 2) % 3) * rs + Pad;
                    byte* znn = y <= 1 ? zn : zb + (p * 3 + (slot + 1) % 3) * rs + Pad;
                    if (_simd) R0.ActKRow(p, zn, znn, kp, w);
                    else { R0.ActS(zn, znn, act, w); R0.KRowS(p, act, kp, w); }
                    PlaneRow(masks, kp, zb + (p * 3 + slot) * rs + Pad, w, gm, safe56: true);
                }
            }
            if (_bad || _qi > _qn || _roff > _rbits || !_zbad.Equals(Vector128<byte>.Zero)) return false;
            for (int p = 0; p < P; p++) R0.PadRow(zb + (p * 3 + slot) * rs + Pad, w);
            uint* ebCur = eb + pendCount * rowStrideU;
            PackE(zc0, zc1, zb + (2 * 3 + slot) * rs + Pad, P == 4 ? zb + (3 * 3 + slot) * rs + Pad : zero, ebCur, w, P, _simd);
            if (pendCount == 0) pendY0 = y;
            pendCount++;
            if (use8)
            {
                if (pendCount == 8)
                {
                    Recon8x8(w, rowStrideU, prv, ra, rb, rc, rd, re, rf, rg, rh, ebA, ebB, ebC, ebD, ebE, ebF, ebG, ebH);
                    Colour(w, ch, P, ra, dst + pendY0 * stride, _simd);
                    Colour(w, ch, P, rb, dst + (pendY0 + 1) * stride, _simd);
                    Colour(w, ch, P, rc, dst + (pendY0 + 2) * stride, _simd);
                    Colour(w, ch, P, rd, dst + (pendY0 + 3) * stride, _simd);
                    Colour(w, ch, P, re, dst + (pendY0 + 4) * stride, _simd);
                    Colour(w, ch, P, rf, dst + (pendY0 + 5) * stride, _simd);
                    Colour(w, ch, P, rg, dst + (pendY0 + 6) * stride, _simd);
                    Colour(w, ch, P, rh, dst + (pendY0 + 7) * stride, _simd);
                    uint* t = prv; prv = rh; rh = t;
                    pendCount = 0;
                }
            }
            else if (use4)
            {
                if (pendCount == 4)
                {
                    Recon8x4(w, prv, ra, rb, rc, rd, ebA, ebB, ebC, ebD);
                    Colour(w, ch, P, ra, dst + pendY0 * stride, _simd);
                    Colour(w, ch, P, rb, dst + (pendY0 + 1) * stride, _simd);
                    Colour(w, ch, P, rc, dst + (pendY0 + 2) * stride, _simd);
                    Colour(w, ch, P, rd, dst + (pendY0 + 3) * stride, _simd);
                    uint* t = prv; prv = rd; rd = t;
                    pendCount = 0;
                }
            }
            else if (pendCount == 2)
            {
                if (_simd) Recon8x2(w, prv, ra, rb, ebA, ebB);
                else { ReconS(w, prv, ra, ebA); ReconS(w, ra, rb, ebB); }
                Colour(w, ch, P, ra, dst + pendY0 * stride, _simd);
                Colour(w, ch, P, rb, dst + (pendY0 + 1) * stride, _simd);
                uint* t = prv; prv = rb; rb = t;
                pendCount = 0;
            }
            slot = (slot + 1) % 3;
        }
        int remIdx = 0;
        if (use4 && pendCount >= 4)
        {
            uint* e0 = eb + remIdx * rowStrideU;
            uint* e1 = eb + (remIdx + 1) * rowStrideU;
            uint* e2 = eb + (remIdx + 2) * rowStrideU;
            uint* e3 = eb + (remIdx + 3) * rowStrideU;
            Recon8x4(w, prv, ra, rb, rc, rd, e0, e1, e2, e3);
            Colour(w, ch, P, ra, dst + (pendY0 + remIdx) * stride, _simd);
            Colour(w, ch, P, rb, dst + (pendY0 + remIdx + 1) * stride, _simd);
            Colour(w, ch, P, rc, dst + (pendY0 + remIdx + 2) * stride, _simd);
            Colour(w, ch, P, rd, dst + (pendY0 + remIdx + 3) * stride, _simd);
            uint* t = prv; prv = rd; rd = t;
            remIdx += 4;
            pendCount -= 4;
        }
        while (pendCount >= 2)
        {
            uint* e0 = eb + remIdx * rowStrideU;
            uint* e1 = eb + (remIdx + 1) * rowStrideU;
            if (_simd) Recon8x2(w, prv, ra, rb, e0, e1);
            else { ReconS(w, prv, ra, e0); ReconS(w, ra, rb, e1); }
            Colour(w, ch, P, ra, dst + (pendY0 + remIdx) * stride, _simd);
            Colour(w, ch, P, rb, dst + (pendY0 + remIdx + 1) * stride, _simd);
            uint* t = prv; prv = rb; rb = t;
            remIdx += 2;
            pendCount -= 2;
        }
        if (pendCount == 1)
        {
            uint* e0 = eb + remIdx * rowStrideU;
            if (_simd) Recon8(w, prv, ra, e0);
            else ReconS(w, prv, ra, e0);
            Colour(w, ch, P, ra, dst + (pendY0 + remIdx) * stride, _simd);
        }
        if (_bad || _ei != _elen || _qdone != _nsymDec || _qi != _qn) return false;
        if (_qpos != _qlenB || _qcarry > 7) return false;
        if (_rbits - _roff >= 8 || (_rbits > _roff && (_rbp[_roff >> 3] >> (int)(_roff & 7)) != 0)) return false;
        if (_mbits - _mpos >= 8 || (_mbits > _mpos && (_mp[_mpos >> 3] >> (int)(_mpos & 7)) != 0)) return false;
        return true;
    }

    private int _qbCap;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void QEnsure(int need)
    {
        if (_qn - _qi >= need) return;
        byte* qb = _qbp;
        if (_qi > 0)
        {
            int left = _qn - _qi;
            if (left > 0) Buffer.MemoryCopy(qb + _qi, qb, left, left);
            _qn = left; _qi = 0;
        }
        int target = Math.Max(need, _qbCap - 32);
        ulong* lq = LutQ;
        byte* lc = LutC;
        byte* lt = LutT;
        byte* src = _qp;
        long bp = _qpos, blen = _qlenB;
        ulong carry = _qcarry;
        nuint qn = (nuint)_qn;
        nuint qn0 = qn;
        nuint tgt = (nuint)target;
        while (qn < tgt && bp + 1 < blen)
        {
            nuint v0 = src[bp];
            nuint v1 = src[bp + 1];
            if (v0 != 0 && v1 != 0)
            {
                *(ulong*)(qb + qn) = lq[v0] + carry;
                qn += lc[v0];
                carry = lt[v0];
                *(ulong*)(qb + qn) = lq[v1] + carry;
                qn += lc[v1];
                carry = lt[v1];
                bp += 2;
                continue;
            }
            bp++;
            if (v0 == 0) { carry = Math.Min(carry + 8, 247); continue; }
            *(ulong*)(qb + qn) = lq[v0] + carry;
            qn += lc[v0];
            carry = lt[v0];
        }
        while (qn < tgt && bp < blen)
        {
            nuint v = src[bp++];
            if (v == 0) { carry = Math.Min(carry + 8, 247); continue; }
            *(ulong*)(qb + qn) = lq[v] + carry;
            qn += lc[v];
            carry = lt[v];
        }
        _qpos = bp; _qcarry = carry; _qdone += (long)(qn - qn0); _qn = (int)qn;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int DecOne(int k)
    {
        uint q = _qbp[_qi++];
        uint r = (*(uint*)(_rbp + (_roff >> 3)) >> (int)(_roff & 7)) & ((1u << k) - 1);
        _roff += k;
        if (q >= L) q = Escape(q);
        uint z = (q << k) | r;
        if (z > 255) { _bad = true; return 0; }
        return (int)z;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private uint Escape(uint q)
    {
        if (q > L || _ei >= _elen) { _bad = true; return 0; }
        uint e = _ep[_ei++];
        if (e < L) { _bad = true; return 0; }
        return e;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SegMasked(byte* k, int w, byte* z, uint* gm, bool safe56)
    {
        byte* qb = _qbp;
        byte* rb = _rbp;
        long roff = _roff;
        int qi = _qi;
        long coded = 0;
        var maskLut = MaskLut;
        var pow2 = Pow2Lut;
        var qlim = QLimLut;
        var zbad = _zbad;
        int G = w >> 3;
        for (int g = 0; g < G; g++)
        {
            int x = g << 3;
            if (((gm[g >> 5] >> (g & 31)) & 1) != 0)
            {
                *(ulong*)(z + x) = 0;
                continue;
            }
            ulong kk = *(ulong*)(k + x);
            var kv = Vector128.CreateScalarUnsafe(kk).AsByte();
            ulong mask = Ssse3.Shuffle(maskLut, kv).AsUInt64().ToScalar();
            long bo = roff >> 3;
            int sh = (int)(roff & 7);
            ulong bits = safe56
                ? *(ulong*)(rb + bo) >> sh
                : (*(ulong*)(rb + bo) >> sh) | ((ulong)rb[bo + 8] << (63 - sh) << 1);
            ulong r8 = Bmi2.X64.ParallelBitDeposit(bits, mask);
            ulong q8 = *(ulong*)(qb + qi);
            if (((q8 | (q8 + 0x7070707070707070UL)) & 0x8080808080808080UL) != 0)
            {
                _roff = roff; _qi = qi;
                for (int j = 0; j < 8; j++) z[x + j] = (byte)DecOne(k[x + j]);
                roff = _roff; qi = _qi;
                coded += 8;
                continue;
            }
            roff += BitOperations.PopCount(mask);
            qi += 8;
            coded += 8;
            var q8v = Vector128.CreateScalar(q8).AsByte();
            zbad |= Sse2.SubtractSaturate(q8v, Ssse3.Shuffle(qlim, kv));
            var q16 = Sse41.ConvertToVector128Int16(q8v);
            var p16 = Sse41.ConvertToVector128Int16(Ssse3.Shuffle(pow2, kv));
            var prod = Sse2.MultiplyLow(q16, p16);
            *(ulong*)(z + x) = Sse2.PackUnsignedSaturate(prod, prod).AsUInt64().ToScalar() | r8;
        }
        _zbad = zbad;
        _roff = roff; _qi = qi;
        int tail = w & 7;
        if (tail != 0)
        {
            int x = G << 3;
            if ((gm[G >> 5] >> (G & 31) & 1) != 0) *(ulong*)(z + x) = 0;
            else { for (int j = 0; j < tail; j++) z[x + j] = (byte)DecOne(k[x + j]); coded += tail; }
        }
        _nsymDec += coded;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SegSlow16(byte* k, byte* z, int x)
    {
        byte* qb = _qbp, rb = _rbp;
        long roff = _roff;
        int qi = _qi;
        uint bad = 0;
        for (int j = 0; j < 16; j++)
        {
            int kk = k[x + j];
            uint q = qb[qi++];
            uint r = (*(uint*)(rb + (roff >> 3)) >> (int)(roff & 7)) & ((1u << kk) - 1);
            roff += kk;
            if (q >= L) q = Escape(q);
            uint v = (q << kk) | r;
            bad |= v >> 8;
            z[x + j] = (byte)v;
        }
        _roff = roff;
        _qi = qi;
        if (bad != 0) _bad = true;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void Seg(byte* k, int x0, int x1, byte* z, bool safe56)
    {
        int x = x0;
        byte* qb = _qbp;
        byte* rb = _rbp;
        long roff = _roff;
        int qi = _qi;
        var maskLut = MaskLut;
        var pow2 = Pow2Lut;
        var qlim = QLimLut;
        var maskF0 = Vector128.Create((byte)0xF0);
        var zbad = _zbad;
        if (Avx2.IsSupported)
        {
            var zero128 = Vector128<byte>.Zero;
            if (safe56)
            {
                for (; x + 16 <= x1; x += 16)
                {
                    var q16v = Vector128.Load(qb + qi);
                    if (!Sse41.TestZ(q16v, maskF0))
                    {
                        _roff = roff; _qi = qi;
                        SegSlow16(k, z, x);
                        roff = _roff; qi = _qi;
                        continue;
                    }
                    var kv16 = Vector128.Load(k + x);
                    var masks16 = Ssse3.Shuffle(maskLut, kv16).AsUInt64();
                    var sums16 = Sse2.SumAbsoluteDifferences(kv16, zero128).AsUInt64();
                    long roff0 = roff;
                    long roff1 = roff0 + (long)sums16.ToScalar();
                    roff = roff1 + (long)sums16.GetElement(1);
                    ulong r0 = Bmi2.X64.ParallelBitDeposit(*(ulong*)(rb + (roff0 >> 3)) >> (int)(roff0 & 7), masks16.ToScalar());
                    ulong r1 = Bmi2.X64.ParallelBitDeposit(*(ulong*)(rb + (roff1 >> 3)) >> (int)(roff1 & 7), masks16.GetElement(1));
                    qi += 16;
                    zbad |= Sse2.SubtractSaturate(q16v, Ssse3.Shuffle(qlim, kv16));
                    var prod = Avx2.MultiplyLow(Avx2.ConvertToVector256Int16(q16v), Avx2.ConvertToVector256Int16(Ssse3.Shuffle(pow2, kv16)));
                    var qShift = Sse2.PackUnsignedSaturate(prod.GetLower(), prod.GetUpper());
                    (qShift | Vector128.Create(r0, r1).AsByte()).Store(z + x);
                }
            }
            else
            {
                for (; x + 16 <= x1; x += 16)
                {
                    var kv16 = Vector128.Load(k + x);
                    var q16v = Vector128.Load(qb + qi);
                    if (!Sse41.TestZ(q16v, maskF0))
                    {
                        _roff = roff; _qi = qi;
                        for (int j = 0; j < 16; j++) z[x + j] = (byte)DecOne(k[x + j]);
                        roff = _roff; qi = _qi;
                        continue;
                    }
                    var masks16 = Ssse3.Shuffle(maskLut, kv16).AsUInt64();
                    ulong mask0 = masks16.ToScalar();
                    ulong mask1 = masks16.GetElement(1);
                    long bo0 = roff >> 3;
                    int sh0 = (int)(roff & 7);
                    ulong bits0 = (*(ulong*)(rb + bo0) >> sh0) | ((ulong)rb[bo0 + 8] << (63 - sh0) << 1);
                    ulong r0 = Bmi2.X64.ParallelBitDeposit(bits0, mask0);
                    roff += BitOperations.PopCount(mask0);
                    long bo1 = roff >> 3;
                    int sh1 = (int)(roff & 7);
                    ulong bits1 = (*(ulong*)(rb + bo1) >> sh1) | ((ulong)rb[bo1 + 8] << (63 - sh1) << 1);
                    ulong r1 = Bmi2.X64.ParallelBitDeposit(bits1, mask1);
                    roff += BitOperations.PopCount(mask1);
                    qi += 16;
                    zbad |= Sse2.SubtractSaturate(q16v, Ssse3.Shuffle(qlim, kv16));
                    var q256 = Avx2.ConvertToVector256Int16(q16v);
                    var p256 = Avx2.ConvertToVector256Int16(Ssse3.Shuffle(pow2, kv16));
                    var prod = Avx2.MultiplyLow(q256, p256);
                    var packed = Avx2.PackUnsignedSaturate(prod, prod);
                    *(ulong*)(z + x) = packed.GetLower().AsUInt64().ToScalar() | r0;
                    *(ulong*)(z + x + 8) = packed.GetUpper().AsUInt64().ToScalar() | r1;
                }
            }
        }
        for (; x + 8 <= x1; x += 8)
        {
            ulong kk = *(ulong*)(k + x);
            var kv = Vector128.CreateScalarUnsafe(kk).AsByte();
            ulong mask = Ssse3.Shuffle(maskLut, kv).AsUInt64().ToScalar();
            long bo = roff >> 3;
            int sh = (int)(roff & 7);
            ulong bits = (*(ulong*)(rb + bo) >> sh) | ((ulong)rb[bo + 8] << (63 - sh) << 1);
            ulong r8 = Bmi2.X64.ParallelBitDeposit(bits, mask);
            ulong q8 = *(ulong*)(qb + qi);
            if (((q8 | (q8 + 0x7070707070707070UL)) & 0x8080808080808080UL) != 0)
            {
                _roff = roff; _qi = qi;
                for (int j = 0; j < 8; j++) z[x + j] = (byte)DecOne(k[x + j]);
                roff = _roff; qi = _qi;
                continue;
            }
            roff += BitOperations.PopCount(mask);
            qi += 8;
            var q8v = Vector128.CreateScalar(q8).AsByte();
            zbad |= Sse2.SubtractSaturate(q8v, Ssse3.Shuffle(qlim, kv));
            var q16 = Sse41.ConvertToVector128Int16(q8v);
            var p16 = Sse41.ConvertToVector128Int16(Ssse3.Shuffle(pow2, kv));
            var prod = Sse2.MultiplyLow(q16, p16);
            *(ulong*)(z + x) = Sse2.PackUnsignedSaturate(prod, prod).AsUInt64().ToScalar() | r8;
        }
        _zbad = zbad;
        _roff = roff; _qi = qi;
        for (; x < x1; x++) z[x] = (byte)DecOne(k[x]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void PackE(byte* z0, byte* z1, byte* z2, byte* z3, uint* eb, int w, int P, bool simd)
    {
        if (!simd)
        {
            for (int x = 0; x < w; x++)
            {
                uint zz = z0[x] | (uint)z1[x] << 8 | (uint)z2[x] << 16 | (uint)z3[x] << 24;
                eb[x] = ((zz >> 1) & 0x7F7F7F7Fu) ^ ((zz & 0x01010101u) * 0xFFu);
            }
            return;
        }
        int x2 = 0;
        if (Avx2.IsSupported)
        {
            var one256 = Vector256.Create((byte)1);
            var m7f256 = Vector256.Create((byte)0x7F);
            if (P == 4)
            {
                for (; x2 + 32 <= w; x2 += 32)
                {
                    var a = Vector256.Load(z0 + x2);
                    var b = Vector256.Load(z1 + x2);
                    var c = Vector256.Load(z2 + x2);
                    var d = Vector256.Load(z3 + x2);
                    a = ((a.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(a & one256, one256);
                    b = ((b.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(b & one256, one256);
                    c = ((c.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(c & one256, one256);
                    d = ((d.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(d & one256, one256);
                    var ab0 = Avx2.UnpackLow(a, b).AsUInt16();
                    var ab1 = Avx2.UnpackHigh(a, b).AsUInt16();
                    var cd0 = Avx2.UnpackLow(c, d).AsUInt16();
                    var cd1 = Avx2.UnpackHigh(c, d).AsUInt16();
                    var p0 = Avx2.UnpackLow(ab0, cd0).AsUInt32();
                    var p1 = Avx2.UnpackHigh(ab0, cd0).AsUInt32();
                    var p2 = Avx2.UnpackLow(ab1, cd1).AsUInt32();
                    var p3 = Avx2.UnpackHigh(ab1, cd1).AsUInt32();
                    Avx2.Permute2x128(p0, p1, 0x20).Store(eb + x2);
                    Avx2.Permute2x128(p2, p3, 0x20).Store(eb + x2 + 8);
                    Avx2.Permute2x128(p0, p1, 0x31).Store(eb + x2 + 16);
                    Avx2.Permute2x128(p2, p3, 0x31).Store(eb + x2 + 24);
                }
            }
            else
            {
                var zero256 = Vector256<byte>.Zero;
                for (; x2 + 32 <= w; x2 += 32)
                {
                    var a = Vector256.Load(z0 + x2);
                    var b = Vector256.Load(z1 + x2);
                    var c = Vector256.Load(z2 + x2);
                    a = ((a.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(a & one256, one256);
                    b = ((b.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(b & one256, one256);
                    c = ((c.AsUInt16() >> 1).AsByte() & m7f256) ^ Vector256.Equals(c & one256, one256);
                    var ab0 = Avx2.UnpackLow(a, b).AsUInt16();
                    var ab1 = Avx2.UnpackHigh(a, b).AsUInt16();
                    var cd0 = Avx2.UnpackLow(c, zero256).AsUInt16();
                    var cd1 = Avx2.UnpackHigh(c, zero256).AsUInt16();
                    var p0 = Avx2.UnpackLow(ab0, cd0).AsUInt32();
                    var p1 = Avx2.UnpackHigh(ab0, cd0).AsUInt32();
                    var p2 = Avx2.UnpackLow(ab1, cd1).AsUInt32();
                    var p3 = Avx2.UnpackHigh(ab1, cd1).AsUInt32();
                    Avx2.Permute2x128(p0, p1, 0x20).Store(eb + x2);
                    Avx2.Permute2x128(p2, p3, 0x20).Store(eb + x2 + 8);
                    Avx2.Permute2x128(p0, p1, 0x31).Store(eb + x2 + 16);
                    Avx2.Permute2x128(p2, p3, 0x31).Store(eb + x2 + 24);
                }
            }
        }
        var one = Vector128.Create((byte)1);
        var m7f = Vector128.Create((byte)0x7F);
        for (; x2 < w; x2 += 16)
        {
            var a = Vector128.Load(z0 + x2);
            var b = Vector128.Load(z1 + x2);
            var c = Vector128.Load(z2 + x2);
            var d = Vector128.Load(z3 + x2);
            a = ((a.AsUInt16() >> 1).AsByte() & m7f) ^ Vector128.Equals(a & one, one);
            b = ((b.AsUInt16() >> 1).AsByte() & m7f) ^ Vector128.Equals(b & one, one);
            c = ((c.AsUInt16() >> 1).AsByte() & m7f) ^ Vector128.Equals(c & one, one);
            d = ((d.AsUInt16() >> 1).AsByte() & m7f) ^ Vector128.Equals(d & one, one);
            var ab0 = Sse2.UnpackLow(a, b).AsUInt16();
            var ab1 = Sse2.UnpackHigh(a, b).AsUInt16();
            var cd0 = Sse2.UnpackLow(c, d).AsUInt16();
            var cd1 = Sse2.UnpackHigh(c, d).AsUInt16();
            Sse2.UnpackLow(ab0, cd0).AsUInt32().Store(eb + x2);
            Sse2.UnpackHigh(ab0, cd0).AsUInt32().Store(eb + x2 + 4);
            Sse2.UnpackLow(ab1, cd1).AsUInt32().Store(eb + x2 + 8);
            Sse2.UnpackHigh(ab1, cd1).AsUInt32().Store(eb + x2 + 12);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ReconS(int w, uint* prv, uint* cur, uint* eb)
    {
        static Vector128<short> L(uint v) => Vector128.WidenLower(Vector128.CreateScalarUnsafe(v).AsByte()).AsInt16();
        var m255 = Vector128.Create((short)255);
        var W = L(prv[0]);
        var NW = W;
        for (int x = 0; x < w; x++)
        {
            var N = L(prv[x]);
            var e = Vector128.WidenLower(Vector128.CreateScalarUnsafe(eb[x]).AsSByte());
            var t = Vector128.Min(Vector128.Max(W + N - NW, Vector128.Min(W, N)), Vector128.Max(W, N)) + e;
            W = t & m255;
            NW = N;
            cur[x] = Vector128.Narrow(W.AsUInt16(), W.AsUInt16()).AsUInt32().ToScalar();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Recon8(int w, uint* prv, uint* cur, uint* eb)
    {
        var m255 = Vector128.Create((short)255);
        var W = Sse41.ConvertToVector128Int16((byte*)prv);
        var NW = W;
        for (int x = 0; x < w; x++)
        {
            var N = Sse41.ConvertToVector128Int16((byte*)(prv + x));
            var e = Sse41.ConvertToVector128Int16((sbyte*)(eb + x));
            var dn = N - NW;
            var mx = Vector128.Max(W, N);
            var mn = Vector128.Min(W, N);
            var t = Vector128.Min(Vector128.Max(W + dn, mn), mx) + e;
            W = t & m255;
            NW = N;
            cur[x] = Sse2.PackUnsignedSaturate(W, W).AsUInt32().ToScalar();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint AddBytes4(uint a, uint b) =>
        Sse2.Add(Vector128.CreateScalarUnsafe(a).AsByte(), Vector128.CreateScalarUnsafe(b).AsByte()).AsUInt32().ToScalar();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint MedAddBytes4(uint w, uint n, uint nw, uint e)
    {
        var W = Vector128.CreateScalarUnsafe(w).AsByte();
        var N = Vector128.CreateScalarUnsafe(n).AsByte();
        var NW = Vector128.CreateScalarUnsafe(nw).AsByte();
        var g = Sse2.SubtractSaturate(Sse2.AddSaturate(W, Sse2.SubtractSaturate(N, NW)), Sse2.SubtractSaturate(NW, N));
        var m = Sse2.Min(Sse2.Max(g, Sse2.Min(W, N)), Sse2.Max(W, N));
        return Sse2.Add(m, Vector128.CreateScalarUnsafe(e).AsByte()).AsUInt32().ToScalar();
    }

    private static readonly Vector256<uint> ShiftLeft1Lane = Vector256.Create(0u, 0u, 1u, 2u, 3u, 4u, 5u, 6u);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Recon8x8(int w, int rowStrideU, uint* prv, uint* r0, uint* r1, uint* r2, uint* r3, uint* r4, uint* r5, uint* r6, uint* r7,
        uint* e0, uint* e1, uint* e2, uint* e3, uint* e4, uint* e5, uint* e6, uint* e7)
    {
        // Startup triangle: r0[0..6], r1[0..5], r2[0..4], r3[0..3], r4[0..2], r5[0..1], r6[0]
        r0[0] = AddBytes4(prv[0], e0[0]);
        for (int x = 1; x <= 6; x++) r0[x] = MedAddBytes4(r0[x - 1], prv[x], prv[x - 1], e0[x]);
        r1[0] = AddBytes4(r0[0], e1[0]);
        for (int x = 1; x <= 5; x++) r1[x] = MedAddBytes4(r1[x - 1], r0[x], r0[x - 1], e1[x]);
        r2[0] = AddBytes4(r1[0], e2[0]);
        for (int x = 1; x <= 4; x++) r2[x] = MedAddBytes4(r2[x - 1], r1[x], r1[x - 1], e2[x]);
        r3[0] = AddBytes4(r2[0], e3[0]);
        for (int x = 1; x <= 3; x++) r3[x] = MedAddBytes4(r3[x - 1], r2[x], r2[x - 1], e3[x]);
        r4[0] = AddBytes4(r3[0], e4[0]);
        for (int x = 1; x <= 2; x++) r4[x] = MedAddBytes4(r4[x - 1], r3[x], r3[x - 1], e4[x]);
        r5[0] = AddBytes4(r4[0], e5[0]);
        r5[1] = MedAddBytes4(r5[0], r4[1], r4[0], e5[1]);
        r6[0] = AddBytes4(r5[0], e6[0]);

        var R = Vector256.Create(r0[6], r1[5], r2[4], r3[3], r4[2], r5[1], r6[0], r6[0]).AsByte();
        var Np = Vector256.Create(prv[6], r0[5], r1[4], r2[3], r3[2], r4[1], r5[0], r6[0]).AsByte();
        var shIdx = ShiftLeft1Lane;

        nint rs1 = rowStrideU - 1;
        nint rs2 = rs1 * 2;
        nint rs3 = rs1 * 3;
        nint rs4 = rs1 * 4;
        uint* r7m = r7 - 7;
        nuint end = (nuint)(w + 6);
        for (nuint j = 7; j <= end; j++)
        {
            var shifted = Avx2.PermuteVar8x32(R.AsUInt32(), shIdx);
            var N = Avx2.Blend(shifted, Vector256.CreateScalarUnsafe(prv[j]), 0x01).AsByte();
            uint* ep = e0 + j;
            uint* ep4 = ep + rs4;
            var ev = Vector256.Create(ep[0], ep[rs1], ep[rs2], ep[rs3], ep4[0], ep4[rs1], ep4[rs2], ep4[rs3]).AsByte();
            var mn = Avx2.Min(R, N);
            var mx = Avx2.Max(R, N);
            var g = Avx2.SubtractSaturate(Avx2.AddSaturate(R, Avx2.SubtractSaturate(N, Np)), Avx2.SubtractSaturate(Np, N));
            R = Avx2.Add(Avx2.Min(Avx2.Max(g, mn), mx), ev);
            Np = N;
            uint* rp = r0 + j;
            uint* rp4 = rp + rs4;
            var rLo = R.GetLower().AsUInt64();
            ulong u0 = rLo.ToScalar(), u1 = rLo.GetElement(1);
            rp[0] = (uint)u0;
            rp[rs1] = (uint)(u0 >> 32);
            rp[rs2] = (uint)u1;
            rp[rs3] = (uint)(u1 >> 32);
            var rHi = R.GetUpper().AsUInt64();
            ulong u2 = rHi.ToScalar(), u3 = rHi.GetElement(1);
            rp4[0] = (uint)u2;
            rp4[rs1] = (uint)(u2 >> 32);
            rp4[rs2] = (uint)u3;
            r7m[j] = (uint)(u3 >> 32);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Recon8x4(int w, uint* prv, uint* ra, uint* rb, uint* rc, uint* rd, uint* ea, uint* eb, uint* ec, uint* ed)
    {
        // Startup triangle: ra[0..2], rb[0..1], rc[0]
        ra[0] = AddBytes4(prv[0], ea[0]);
        ra[1] = MedAddBytes4(ra[0], prv[1], prv[0], ea[1]);
        rb[0] = AddBytes4(ra[0], eb[0]);
        ra[2] = MedAddBytes4(ra[1], prv[2], prv[1], ea[2]);
        rb[1] = MedAddBytes4(rb[0], ra[1], ra[0], eb[1]);
        rc[0] = AddBytes4(rb[0], ec[0]);

        var R = Vector128.Create(ra[2], rb[1], rc[0], rc[0]).AsByte();
        var Np = Vector128.Create(prv[2], ra[1], rb[0], rc[0]).AsByte();

        uint* rb1 = rb - 1, rc2 = rc - 2, rd3 = rd - 3;
        uint* eb1 = eb - 1, ec2 = ec - 2, ed3 = ed - 3;
        nuint end = (nuint)(w + 2);
        for (nuint j = 3; j <= end; j++)
        {
            var N = Sse2.Or(Sse2.ShiftLeftLogical128BitLane(R, 4), Vector128.CreateScalar(prv[j]).AsByte());
            var ev = Vector128.Create(ea[j], eb1[j], ec2[j], ed3[j]).AsByte();
            var mn = Sse2.Min(R, N);
            var mx = Sse2.Max(R, N);
            var g = Sse2.SubtractSaturate(Sse2.AddSaturate(R, Sse2.SubtractSaturate(N, Np)), Sse2.SubtractSaturate(Np, N));
            R = Sse2.Add(Sse2.Min(Sse2.Max(g, mn), mx), ev);
            Np = N;
            ulong lo = R.AsUInt64().ToScalar();
            ulong hi = R.AsUInt64().GetElement(1);
            ra[j] = (uint)lo;
            rb1[j] = (uint)(lo >> 32);
            rc2[j] = (uint)hi;
            rd3[j] = (uint)(hi >> 32);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Recon8x2(int w, uint* prv, uint* ra, uint* rb, uint* ea, uint* eb)
    {
        var m255 = Vector128.Create((short)255);
        var n0 = Sse41.ConvertToVector128Int16((byte*)prv);
        var top0 = (n0 + Sse41.ConvertToVector128Int16((sbyte*)ea)) & m255;
        ra[0] = Sse2.PackUnsignedSaturate(top0, top0).AsUInt32().ToScalar();
        var R = Sse2.UnpackLow(top0.AsInt64(), top0.AsInt64()).AsInt16();
        var Np = Sse2.UnpackLow(n0.AsInt64(), top0.AsInt64()).AsInt16();
        for (int j = 1; j <= w; j++)
        {
            var ld = Sse41.ConvertToVector128Int16((byte*)(prv + j));
            var N = Sse2.UnpackLow(ld.AsInt64(), R.AsInt64()).AsInt16();
            ulong ev = ea[j] | (ulong)eb[j - 1] << 32;
            var e = Sse41.ConvertToVector128Int16(Vector128.CreateScalarUnsafe(ev).AsSByte());
            var t = Vector128.Min(Vector128.Max(R - Np + N, Vector128.Min(R, N)), Vector128.Max(R, N)) + e;
            R = t & m255;
            Np = N;
            ulong pk = Sse2.PackUnsignedSaturate(R, R).AsUInt64().ToScalar();
            ra[j] = (uint)pk;
            rb[j - 1] = (uint)(pk >> 32);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Colour(int w, int ch, int P, uint* v, byte* o, bool simd)
    {
        int x = 0;
        if (simd)
        {
            var b80 = Vector256.Create((byte)0x80);
            var one = Vector256.Create((byte)1);
            var mff = Vector256.Create(0xFFu);
            var m16 = Vector256.Create(0xFF0000u);
            if (ch == 4)
            {
                if (P == 3)
                {
                    var aOr = Vector256.Create(0xFF000000u);
                    for (; x + 16 <= w; x += 16)
                    {
                        var vv0 = Vector256.Load(v + x);
                        var gs0 = (vv0 << 8).AsByte();
                        var rr0 = vv0.AsByte() + gs0 + b80;
                        var av0 = Avx2.Average(rr0, gs0) - ((rr0 ^ gs0) & one);
                        var bb0 = vv0.AsByte() + (av0.AsUInt32() << 8).AsByte() + b80;
                        (((rr0.AsUInt32() >> 8) & mff) | ((vv0 & mff) << 8) | (bb0.AsUInt32() & m16) | aOr).Store((uint*)(o + x * 4));

                        var vv1 = Vector256.Load(v + x + 8);
                        var gs1 = (vv1 << 8).AsByte();
                        var rr1 = vv1.AsByte() + gs1 + b80;
                        var av1 = Avx2.Average(rr1, gs1) - ((rr1 ^ gs1) & one);
                        var bb1 = vv1.AsByte() + (av1.AsUInt32() << 8).AsByte() + b80;
                        (((rr1.AsUInt32() >> 8) & mff) | ((vv1 & mff) << 8) | (bb1.AsUInt32() & m16) | aOr).Store((uint*)(o + (x + 8) * 4));
                    }
                    for (; x + 8 <= w; x += 8)
                    {
                        var vv = Vector256.Load(v + x);
                        var gs1 = (vv << 8).AsByte();
                        var rr = vv.AsByte() + gs1 + b80;
                        var av = Avx2.Average(rr, gs1) - ((rr ^ gs1) & one);
                        var bb = vv.AsByte() + (av.AsUInt32() << 8).AsByte() + b80;
                        (((rr.AsUInt32() >> 8) & mff) | ((vv & mff) << 8) | (bb.AsUInt32() & m16) | aOr).Store((uint*)(o + x * 4));
                    }
                }
                else
                {
                    var aMask = Vector256.Create(0xFF000000u);
                    for (; x + 16 <= w; x += 16)
                    {
                        var vv0 = Vector256.Load(v + x);
                        var gs0 = (vv0 << 8).AsByte();
                        var rr0 = vv0.AsByte() + gs0 + b80;
                        var av0 = Avx2.Average(rr0, gs0) - ((rr0 ^ gs0) & one);
                        var bb0 = vv0.AsByte() + (av0.AsUInt32() << 8).AsByte() + b80;
                        (((rr0.AsUInt32() >> 8) & mff) | ((vv0 & mff) << 8) | (bb0.AsUInt32() & m16) | (vv0 & aMask)).Store((uint*)(o + x * 4));

                        var vv1 = Vector256.Load(v + x + 8);
                        var gs1 = (vv1 << 8).AsByte();
                        var rr1 = vv1.AsByte() + gs1 + b80;
                        var av1 = Avx2.Average(rr1, gs1) - ((rr1 ^ gs1) & one);
                        var bb1 = vv1.AsByte() + (av1.AsUInt32() << 8).AsByte() + b80;
                        (((rr1.AsUInt32() >> 8) & mff) | ((vv1 & mff) << 8) | (bb1.AsUInt32() & m16) | (vv1 & aMask)).Store((uint*)(o + (x + 8) * 4));
                    }
                    for (; x + 8 <= w; x += 8)
                    {
                        var vv = Vector256.Load(v + x);
                        var gs1 = (vv << 8).AsByte();
                        var rr = vv.AsByte() + gs1 + b80;
                        var av = Avx2.Average(rr, gs1) - ((rr ^ gs1) & one);
                        var bb = vv.AsByte() + (av.AsUInt32() << 8).AsByte() + b80;
                        (((rr.AsUInt32() >> 8) & mff) | ((vv & mff) << 8) | (bb.AsUInt32() & m16) | (vv & aMask)).Store((uint*)(o + x * 4));
                    }
                }
            }
            else
            {
                var rgb12 = Rgb12;
                int lim = w - 9;
                for (; x < lim; x += 8)
                {
                    var vv = Vector256.Load(v + x);
                    var gs1 = (vv << 8).AsByte();
                    var rr = vv.AsByte() + gs1 + b80;
                    var av = Avx2.Average(rr, gs1) - ((rr ^ gs1) & one);
                    var bb = vv.AsByte() + (av.AsUInt32() << 8).AsByte() + b80;
                    var outv = ((rr.AsUInt32() >> 8) & mff) | ((vv & mff) << 8) | (bb.AsUInt32() & m16);
                    Ssse3.Shuffle(outv.GetLower().AsByte(), rgb12).Store(o + x * 3);
                    Ssse3.Shuffle(outv.GetUpper().AsByte(), rgb12).Store(o + x * 3 + 12);
                }
            }
        }
        for (; x < w; x++)
        {
            uint p = v[x];
            int g = (int)(p & 255), r = (int)((p >> 8) + g + 128) & 255;
            int b = (int)((p >> 16) + 128 + ((r + g) >> 1)) & 255;
            if (ch == 4) *(uint*)(o + x * 4) = (uint)(r | g << 8 | b << 16) | (P == 4 ? p & 0xFF000000u : 0xFF000000u);
            else { o[x * 3] = (byte)r; o[x * 3 + 1] = (byte)g; o[x * 3 + 2] = (byte)b; }
        }
    }
}
