namespace DeskLuxWin.Services;

/// <summary>
/// Per-source back-off after repeated wrong API tokens. Only requests that present a token that
/// does not match are counted (a client without credentials is not guessing). After
/// <see cref="FreeFailures"/> misses a source is refused for 1, 2, 4 ... up to
/// <see cref="MaxBlockSeconds"/> seconds, even with the right token; a successful request clears
/// its record. Same rules as AuthThrottle in mcp/desklux_mcp.py and DeskLuxAgentServer.swift.
/// </summary>
public sealed class AuthThrottle
{
    public const int FreeFailures = 5;
    public const double MaxBlockSeconds = 60;
    public const double ForgetAfterSeconds = 900;
    private const int MaxTracked = 4096;

    private sealed class Entry
    {
        public int Failures;
        public DateTime BlockedUntil;
        public DateTime LastFailure;
    }

    private readonly Func<DateTime> _clock;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public AuthThrottle(Func<DateTime>? clock = null)
    {
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Whole seconds the source must still wait (0 when it may try).</summary>
    public int RetryAfter(string source)
    {
        DateTime now = _clock();
        lock (_lock)
        {
            if (!_entries.TryGetValue(source, out var e) || e.BlockedUntil <= now) return 0;
            return Math.Max(1, (int)Math.Ceiling((e.BlockedUntil - now).TotalSeconds));
        }
    }

    public void RecordFailure(string source)
    {
        DateTime now = _clock();
        lock (_lock)
        {
            if (!_entries.TryGetValue(source, out var e) || (now - e.LastFailure).TotalSeconds > ForgetAfterSeconds)
            {
                e = new Entry();
                _entries[source] = e;
            }
            e.Failures++;
            e.LastFailure = now;
            int over = e.Failures - FreeFailures;
            if (over >= 0)
                e.BlockedUntil = now.AddSeconds(Math.Min(MaxBlockSeconds, Math.Pow(2, Math.Min(over, 16))));

            if (_entries.Count > MaxTracked)
            {
                foreach (var key in _entries.Where(kv => kv.Value.BlockedUntil <= now && kv.Key != source).Select(kv => kv.Key).ToList())
                    _entries.Remove(key);
            }
        }
    }

    public void RecordSuccess(string source)
    {
        lock (_lock) _entries.Remove(source);
    }
}
