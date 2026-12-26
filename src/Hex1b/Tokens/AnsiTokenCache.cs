using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace Hex1b.Tokens;

/// <summary>
/// Internal pool of frequently-emitted token instances so the renderer hot path
/// can reuse <see cref="SgrToken"/> / <see cref="TextToken"/> values instead of
/// allocating a fresh record per cell every frame.
/// </summary>
/// <remarks>
/// <para>
/// Tokens are <see langword="public sealed record"/> types with value-based equality
/// and no mutable state, so two callers receiving the same cached instance behave
/// identically to two callers receiving distinct equal instances. The caches are
/// bounded to avoid unbounded growth from pathological workloads; on overflow the
/// fallback path simply allocates a fresh record.
/// </para>
/// <para>
/// Cursor and mode tokens parsed from terminal output are in fixed tables that all
/// threads share without a lock. Every hit compares the token with the input, so a
/// write lost to another thread only costs one more allocation.
/// </para>
/// <para>
/// The SGR cache is keyed by a hash of the assembled <see cref="StringBuilder"/>
/// contents with a span-vs-string equality verification on lookup, so cache hits
/// never materialise the SGR text into a heap string.
/// </para>
/// <para>
/// Per-thread state (<see cref="ThreadStaticAttribute">thread-static</see>) avoids
/// lock contention when multiple Hex1bApp instances render concurrently in tests.
/// </para>
/// <para>
/// Parsed SGR codes use a separate fixed table that all threads share without a
/// lock, because terminal output moves between thread-pool threads and may contain
/// any number of different codes.
/// </para>
/// </remarks>
internal static class AnsiTokenCache
{
    [ThreadStatic] private static StringBuilder? t_sgrBuilder;
    [ThreadStatic] private static Dictionary<ulong, SgrEntry>? t_sgrCache;
    [ThreadStatic] private static Dictionary<ulong, SgrEntry>? t_sgrBytesCache;

    private static readonly ConcurrentDictionary<string, TextToken> s_textCache = new();

    private const int MaxCursorPositionLength = 9;
    private const int CursorMoveDirections = 6;
    private const int CursorMoveCounts = 16;

    private static readonly CursorPositionToken?[] s_cursorPositions = new CursorPositionToken?[1024];
    private static readonly CursorMoveToken?[] s_cursorMoves = new CursorMoveToken?[CursorMoveDirections * CursorMoveCounts];
    // A prime size gives the common modes different slots.
    private static readonly PrivateModeToken?[] s_privateModes = new PrivateModeToken?[61];
    // Indexed by ClearMode. ClearMode.AllAndScrollback does not exist for a line.
    private static readonly ClearScreenToken[] s_clearScreens =
        [new(ClearMode.ToEnd), new(ClearMode.ToStart), new(ClearMode.All), new(ClearMode.AllAndScrollback)];
    private static readonly ClearLineToken[] s_clearLines =
        [new(ClearMode.ToEnd), new(ClearMode.ToStart), new(ClearMode.All)];

    private const int MaxSgrCache = 4096;
    private const int MaxTextCache = 2048;

    private const int ParsedSgrSlotBits = 10;
    // Fits the longest common code: attributes plus an RGB foreground and background.
    private const int MaxParsedSgrLength = 40;

    private static readonly ParsedSgrSlot[] s_parsedSgrSlots = new ParsedSgrSlot[1 << ParsedSgrSlotBits];

    // Threads race on both fields. Tokens are immutable and checked against the input,
    // so a lost or stale write costs at most one more allocation.
    private struct ParsedSgrSlot
    {
        public SgrToken? Token;
        public ulong LastMissHash;
    }

    private readonly struct SgrEntry
    {
        public readonly string Parameters;
        public readonly SgrToken Token;
        public SgrEntry(string parameters, SgrToken token)
        {
            Parameters = parameters;
            Token = token;
        }
    }

    /// <summary>
    /// Returns a cleared <see cref="StringBuilder"/> for assembling SGR parameter
    /// strings on the current thread.
    /// </summary>
    public static StringBuilder GetSgrBuilder()
    {
        var sb = t_sgrBuilder ??= new StringBuilder(64);
        sb.Clear();
        return sb;
    }

    /// <summary>
    /// Looks up a cached <see cref="SgrToken"/> matching the assembled contents of
    /// <paramref name="builder"/>, allocating one (and the backing string) only on
    /// cache miss. Lookup hashes the builder contents and verifies span equality
    /// against the stored key without materialising a string on the hot path.
    /// </summary>
    public static SgrToken GetSgrToken(StringBuilder builder)
    {
        if (builder.Length == 0)
            return SgrToken.Reset;

        var cache = t_sgrCache ??= new Dictionary<ulong, SgrEntry>(capacity: 256);
        var hash = HashBuilder(builder);

        if (cache.TryGetValue(hash, out var entry) && BuilderEqualsString(builder, entry.Parameters))
            return entry.Token;

        // Cache miss (or once-in-a-blue-moon hash collision) — materialise the string.
        var parameters = builder.ToString();
        var token = new SgrToken(parameters);
        if (cache.Count < MaxSgrCache)
            cache[hash] = new SgrEntry(parameters, token);
        return token;
    }

    /// <summary>
    /// Returns an <see cref="SgrToken"/> for parameters parsed from terminal output.
    /// A cache hit allocates nothing.
    /// </summary>
    /// <remarks>
    /// Each code has one possible slot. A code replaces the token in its slot only when
    /// it misses there twice in a row, so a stream of codes that never repeat keeps no
    /// tokens alive and does not push out the codes that do.
    /// </remarks>
    public static SgrToken GetSgrToken(ReadOnlySpan<char> parameters)
    {
        if (parameters.IsEmpty)
            return SgrToken.Reset;

        // The range includes only ASCII digits, colon subparameters and semicolon separators.
        if (parameters.Length > MaxParsedSgrLength || parameters.ContainsAnyExceptInRange('0', ';'))
            return new SgrToken(parameters.ToString());

        var hash = HashChars(parameters);
        ref var slot = ref s_parsedSgrSlots[(int)(hash >> (64 - ParsedSgrSlotBits))];
        var cached = slot.Token;
        if (cached is not null && parameters.SequenceEqual(cached.Parameters))
            return cached;

        var token = new SgrToken(parameters.ToString());
        if (slot.LastMissHash == hash)
            slot.Token = token;
        else
            slot.LastMissHash = hash;
        return token;
    }

    // Multiplicative hash over four chars at a time. The input chooses which codes share
    // a slot, but a shared slot only costs the allocation that a miss needs anyway.
    private static ulong HashChars(ReadOnlySpan<char> text)
    {
        const ulong multiplier = 0x9E3779B97F4A7C15UL;
        var hash = 0UL;
        while (text.Length >= 4)
        {
            var block = MemoryMarshal.Read<ulong>(MemoryMarshal.AsBytes(text));
            hash = (BitOperations.RotateLeft(hash, 5) ^ block) * multiplier;
            text = text[4..];
        }

        foreach (var ch in text)
            hash = (BitOperations.RotateLeft(hash, 5) ^ ch) * multiplier;

        // The slot comes from the high bits, which this lets every char reach.
        return (hash ^ (hash >> 32)) * multiplier;
    }

    /// <summary>
    /// Returns a cached <see cref="TextToken"/> for the given text, allocating
    /// one on cache miss. Short strings (single graphemes — the common case for
    /// the per-cell text emission path) are cached aggressively; long strings
    /// bypass the cache entirely since they're unlikely to recur.
    /// </summary>
    public static TextToken GetTextToken(string text)
    {
        if (text.Length > 8)
            return new TextToken(text);

        if (s_textCache.TryGetValue(text, out var token))
            return token;

        token = new TextToken(text);
        if (s_textCache.Count < MaxTextCache)
            s_textCache.TryAdd(text, token);
        return token;
    }

    /// <summary>
    /// Returns a token for a cursor position that keeps <paramref name="parameters"/> as its
    /// original parameters. A position that is still in its slot allocates nothing.
    /// </summary>
    public static CursorPositionToken GetCursorPositionToken(int row, int column, ReadOnlySpan<char> parameters)
    {
        // Long parameters bypass the table, so that it cannot hold on to large strings.
        if (parameters.Length > MaxCursorPositionLength)
            return new CursorPositionToken(row, column, parameters.ToString());

        // The factor is odd, so neighboring rows and columns get different slots.
        var index = (uint)(row * 37 + column + parameters.Length) % (uint)s_cursorPositions.Length;
        var token = s_cursorPositions[index];
        if (token is null || token.Row != row || token.Column != column || !parameters.SequenceEqual(token.OriginalParams))
        {
            token = new CursorPositionToken(row, column, parameters.ToString());
            if (IsCursorPositionSyntax(parameters))
                s_cursorPositions[index] = token;
        }
        return token;
    }

    private static bool IsCursorPositionSyntax(ReadOnlySpan<char> parameters)
    {
        var separator = parameters.IndexOf(';');
        return separator < 0
            ? !parameters.ContainsAnyExceptInRange('0', '9')
            : !parameters[..separator].ContainsAnyExceptInRange('0', '9') &&
              !parameters[(separator + 1)..].ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>
    /// Returns a token for a relative cursor move, which is shared if the count is small.
    /// </summary>
    public static CursorMoveToken GetCursorMoveToken(CursorMoveDirection direction, int count)
    {
        if ((uint)count >= CursorMoveCounts)
            return new CursorMoveToken(direction, count);

        return s_cursorMoves[(int)direction * CursorMoveCounts + count] ??= new CursorMoveToken(direction, count);
    }

    /// <summary>
    /// Returns a token for a private mode change. Programs switch a few modes all the time,
    /// for example to hide the cursor while they draw.
    /// </summary>
    public static PrivateModeToken GetPrivateModeToken(int mode, bool enable)
    {
        var index = (uint)(mode * 2 + (enable ? 1 : 0)) % (uint)s_privateModes.Length;
        var token = s_privateModes[index];
        if (token is null || token.Mode != mode || token.Enable != enable)
        {
            token = new PrivateModeToken(mode, enable);
            s_privateModes[index] = token;
        }
        return token;
    }

    /// <summary>
    /// Returns a token for an erase in the display, which is shared unless it is selective.
    /// </summary>
    public static ClearScreenToken GetClearScreenToken(ClearMode mode, bool selective) =>
        selective ? new ClearScreenToken(mode, selective) : s_clearScreens[(int)mode];

    /// <summary>
    /// Returns a token for an erase in a line, which is shared unless it is selective.
    /// </summary>
    public static ClearLineToken GetClearLineToken(ClearMode mode, bool selective) =>
        selective ? new ClearLineToken(mode, selective) : s_clearLines[(int)mode];

    // FNV-1a 64-bit hash over the builder's chars. Cheap, allocation-free, good
    // collision resistance for short SGR strings (<128 chars).
    private static ulong HashBuilder(StringBuilder builder)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffset;
        var len = builder.Length;
        for (var i = 0; i < len; i++)
        {
            var ch = builder[i];
            hash ^= ch;
            hash *= fnvPrime;
        }
        return hash;
    }

    /// <summary>
    /// Returns a cached <see cref="SgrToken"/> whose <see cref="SgrToken.PreformattedBytes"/>
    /// is the wire-ready UTF-8 representation of the SGR parameters (without the
    /// surrounding <c>ESC[</c> ... <c>m</c>). Lookup is keyed by an FNV-1a hash
    /// over <paramref name="parameterBytes"/> with a span-vs-array equality verify
    /// on lookup, so cache hits allocate nothing.
    /// </summary>
    /// <remarks>
    /// On miss this copies the bytes into a heap byte[] and materialises an ASCII
    /// string for <see cref="SgrToken.Parameters"/> (one-time cost; cache hits skip
    /// both). SGR parameters are pure ASCII (digits, semicolons, colons), so ASCII
    /// decode is exact.
    /// </remarks>
    public static SgrToken GetSgrTokenFromBytes(ReadOnlySpan<byte> parameterBytes)
    {
        if (parameterBytes.Length == 0)
            return SgrToken.Reset;

        var cache = t_sgrBytesCache ??= new Dictionary<ulong, SgrEntry>(capacity: 256);
        var hash = HashBytes(parameterBytes);

        if (cache.TryGetValue(hash, out var entry) && BytesEqualsBytes(parameterBytes, entry.Token.PreformattedBytes))
            return entry.Token;

        // Cache miss — materialise the wire bytes + the parameter string.
        var bytes = parameterBytes.ToArray();
        var parameters = System.Text.Encoding.ASCII.GetString(bytes);
        var token = new SgrToken(parameters) { PreformattedBytes = bytes };
        if (cache.Count < MaxSgrCache)
            cache[hash] = new SgrEntry(parameters, token);
        return token;
    }

    // FNV-1a 64-bit hash over a byte span.
    private static ulong HashBytes(ReadOnlySpan<byte> data)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;
        ulong hash = fnvOffset;
        for (var i = 0; i < data.Length; i++)
        {
            hash ^= data[i];
            hash *= fnvPrime;
        }
        return hash;
    }

    private static bool BytesEqualsBytes(ReadOnlySpan<byte> a, byte[]? b)
    {
        if (b is null) return false;
        return a.SequenceEqual(b);
    }

    private static bool BuilderEqualsString(StringBuilder builder, string s)
    {
        if (builder.Length != s.Length) return false;
        for (var i = 0; i < builder.Length; i++)
        {
            if (builder[i] != s[i]) return false;
        }
        return true;
    }
}


