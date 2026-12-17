using System.Runtime.InteropServices;

namespace Tedd.FIC;

/// <summary>Per-worker aligned native buffers, retained on the same thread only within bounded cache limits.</summary>
internal sealed unsafe class EncScratch : IDisposable
{
    public const int CandA = 0, CandB = 1, R0 = 2, QpPixels = 3, QpPred = 4, QpMasks = 5, Blk = 6, Count = 7;

    public static long RetainBytes = 8L << 20;
    public static long RetainTotal = Math.Max(16L << 20, (long)Environment.ProcessorCount * (4L << 20));
    private static long _retained;

    public static long Retained => Volatile.Read(ref _retained);
    private long _held;

    [ThreadStatic] private static EncScratch? _cached;

    private readonly byte*[] _p = new byte*[Count];
    private readonly long[] _n = new long[Count];
    private long _total;

    /// <summary>Takes the calling thread's cached scratch, or allocates a new instance.</summary>
    public static EncScratch Rent()
    {
        var s = _cached;
        _cached = null;
        if (s == null) return new EncScratch();
        Interlocked.Add(ref _retained, -s._held);
        s._held = 0;
        return s;
    }

    /// <summary>Returns scratch to the calling thread's bounded cache or frees it.</summary>
    public static void Return(EncScratch s)
    {
        if (s._total <= RetainBytes && _cached == null)
        {
            if (Interlocked.Add(ref _retained, s._total) <= RetainTotal) { s._held = s._total; _cached = s; return; }
            Interlocked.Add(ref _retained, -s._total);
        }
        s.Dispose();
    }

    internal static bool Poison;
    private static int _poisonSeed;

    /// <summary>Gets at least the requested capacity in a 64-byte-aligned slot; contents are unspecified.</summary>
    public byte* Get(int slot, long bytes)
    {
        if (Poison)
        {
            byte* q = GetRaw(slot, bytes);
            var rnd = new Random(Interlocked.Increment(ref _poisonSeed));
            rnd.NextBytes(new Span<byte>(q, (int)Math.Min(bytes, int.MaxValue)));
            return q;
        }
        return GetRaw(slot, bytes);
    }

    private byte* GetRaw(int slot, long bytes)
    {
        if (bytes > _n[slot])
        {
            if (_p[slot] != null) NativeMemory.AlignedFree(_p[slot]);
            _total -= _n[slot];
            _p[slot] = null;
            _n[slot] = 0;
            _p[slot] = (byte*)NativeMemory.AlignedAlloc((nuint)Math.Max(bytes, 64), 64);
            _n[slot] = bytes;
            _total += bytes;
        }
        return _p[slot];
    }

    /// <summary>Frees the native buffers owned by this instance.</summary>
    public void Dispose()
    {
        Free();
        GC.SuppressFinalize(this);
    }

    ~EncScratch()
    {
        if (_held != 0) Interlocked.Add(ref _retained, -_held);
        Free();
    }

    private void Free()
    {
        for (int i = 0; i < Count; i++)
        {
            if (_p[i] != null) NativeMemory.AlignedFree(_p[i]);
            _p[i] = null;
            _n[i] = 0;
        }
        _total = 0;
    }

    /// <summary>Runs each strip action with worker-local scratch and returns all scratch before completion.</summary>
    public static void ForStrips(int n, int threads, Action<int, EncScratch> body)
    {
        if (threads <= 1 || n == 1)
        {
            var s = Rent();
            try { for (int i = 0; i < n; i++) body(i, s); }
            finally { Return(s); }
            return;
        }
        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = threads },
            Rent,
            (i, _, s) => { body(i, s); return s; },
            Return);
    }

    /// <summary>Runs each strip action with worker-local scratch and worker-local StripArena; caller disposes arenas after Assemble.</summary>
    public static void ForStrips(int n, int threads, StripArenaScope arenas, Action<int, EncScratch, StripArena> body)
    {
        if (threads <= 1 || n == 1)
        {
            var s = Rent();
            var a = arenas.RentSingle();
            try { for (int i = 0; i < n; i++) body(i, s, a); }
            finally { Return(s); }
            return;
        }
        Parallel.For(0, n, new ParallelOptions { MaxDegreeOfParallelism = threads },
            () => (Sc: Rent(), Ar: arenas.RentWorker()),
            (i, _, st) => { body(i, st.Sc, st.Ar); return st; },
            st => Return(st.Sc));
    }
}

/// <summary>Owns an exact-sized native copy of one encoded strip, or borrows a slice from a StripArena.</summary>
internal unsafe struct NativePayload : IDisposable
{
    public byte* Ptr;
    public int Len;
    public bool Owned;

    /// <summary>Copies a strip payload into owned native memory.</summary>
    public static NativePayload Copy(byte* src, int len)
    {
        var p = new NativePayload { Ptr = (byte*)NativeMemory.Alloc((nuint)Math.Max(len, 1)), Len = len, Owned = true };
        Buffer.MemoryCopy(src, p.Ptr, len, len);
        return p;
    }

    public readonly ReadOnlySpan<byte> Span => new(Ptr, Len);

    /// <summary>Releases the payload if individually owned and clears its pointer and length.</summary>
    public void Dispose()
    {
        if (Owned && Ptr != null) NativeMemory.Free(Ptr);
        Ptr = null;
        Len = 0;
        Owned = false;
    }
}

/// <summary>Thread-local bump allocator for strip payloads to avoid per-strip OS malloc/free calls.</summary>
internal sealed unsafe class StripArena : IDisposable
{
    private const long InitialChunkBytes = 2L << 20;
    private const long MaxRetainBytes = 8L << 20;

    [ThreadStatic] private static StripArena? _cached;

    private nint[] _chunks = new nint[4];
    private long[] _caps = new long[4];
    private int _chunkCount;
    private int _curChunk;
    private long _curPos;
    private long _totalCap;

    public static StripArena Rent()
    {
        var a = _cached;
        _cached = null;
        if (a != null) { a._curChunk = 0; a._curPos = 0; return a; }
        return new StripArena();
    }

    public static void Return(StripArena a)
    {
        a._curChunk = 0;
        a._curPos = 0;
        if (a._totalCap <= MaxRetainBytes && _cached == null) { _cached = a; return; }
        a.Dispose();
    }

    public byte* Alloc(int len)
    {
        long need = Math.Max(len, 1);
        while (_curChunk < _chunkCount)
        {
            if (_curPos + need <= _caps[_curChunk])
            {
                byte* p = (byte*)_chunks[_curChunk] + _curPos;
                _curPos += need;
                return p;
            }
            _curChunk++;
            _curPos = 0;
        }
        long cap = Math.Max(InitialChunkBytes, need);
        if (_chunkCount == _chunks.Length)
        {
            Array.Resize(ref _chunks, _chunks.Length * 2);
            Array.Resize(ref _caps, _caps.Length * 2);
        }
        byte* mem = (byte*)NativeMemory.AlignedAlloc((nuint)cap, 64);
        _chunks[_chunkCount] = (nint)mem;
        _caps[_chunkCount] = cap;
        _curChunk = _chunkCount;
        _chunkCount++;
        _totalCap += cap;
        _curPos = need;
        return mem;
    }

    public NativePayload Copy(byte* src, int len)
    {
        byte* dst = Alloc(len);
        if (len > 0) Buffer.MemoryCopy(src, dst, len, len);
        return new NativePayload { Ptr = dst, Len = len, Owned = false };
    }

    public void Dispose()
    {
        for (int i = 0; i < _chunkCount; i++)
        {
            if (_chunks[i] != 0) NativeMemory.AlignedFree((void*)_chunks[i]);
            _chunks[i] = 0;
            _caps[i] = 0;
        }
        _chunkCount = _curChunk = 0;
        _curPos = _totalCap = 0;
        GC.SuppressFinalize(this);
    }

    ~StripArena() => Dispose();
}

/// <summary>Holds all worker StripArenas borrowed during an encode call and returns them after final assembly.</summary>
internal sealed class StripArenaScope : IDisposable
{
    private StripArena? _single;
    private List<StripArena>? _many;

    public StripArena RentSingle() => _single ??= StripArena.Rent();

    public StripArena RentWorker()
    {
        var a = StripArena.Rent();
        lock (this)
        {
            (_many ??= new List<StripArena>(8)).Add(a);
        }
        return a;
    }

    public void Dispose()
    {
        if (_single != null)
        {
            StripArena.Return(_single);
            _single = null;
        }
        if (_many != null)
        {
            for (int i = 0; i < _many.Count; i++) StripArena.Return(_many[i]);
            _many.Clear();
        }
    }
}
