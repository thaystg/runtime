// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace Microsoft.Diagnostics.DataContractReader;

/// <summary>
/// Experimental cache of immutable runtime data that survives <see cref="FlushScope.ForwardExecution"/> flushes.
/// </summary>
/// <remarks>
/// Available only when <c>DOTNET_CDAC_CROSS_STOP_CACHE=1</c>.
/// When off, every code path behaves as without the cache.
/// <c>DOTNET_CDAC_CROSS_STOP_LOG_DIR</c> enables stats records (no extra target reads), and
/// <c>DOTNET_CDAC_CROSS_STOP_VERIFY=1</c> additionally re-reads each kept entry on its first use in a stop and
/// records mismatches. Notifications from the debugger (target writes, invalidate-all) are process-wide and applied
/// by each target on its own thread.
/// </remarks>
public static class CrossStopCache
{
    public const string EnabledVariable = "DOTNET_CDAC_CROSS_STOP_CACHE";
    public const string LogDirVariable = "DOTNET_CDAC_CROSS_STOP_LOG_DIR";
    public const string VerifyVariable = "DOTNET_CDAC_CROSS_STOP_VERIFY";

    private static readonly object s_pendingLock = new();
    private static readonly List<(int Version, ulong Address, ulong Size)> s_pendingWrites = [];
    private static int s_pendingVersion;
    private static int s_invalidateAllVersion;
    private static bool s_forcedForAllTargets;
    private static Log? s_log;

    // Targets consume writes by version but never acknowledge them; past this many, collapse into invalidate-all.
    public const int MaxPendingWrites = 1024;

    [ThreadStatic]
    private static string? t_phase;

#pragma warning disable CA1810 // Initialize reference type static fields inline
    static CrossStopCache()
    {
        try
        {
            string? enabledValue = Environment.GetEnvironmentVariable(EnabledVariable);
            Enabled = IsEnabledValue(enabledValue);
            s_forcedForAllTargets = Enabled;
            if (!Enabled)
                return;

            string? directory = Environment.GetEnvironmentVariable(LogDirVariable);
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                bool verify = Environment.GetEnvironmentVariable(VerifyVariable) == "1";
                s_log = new Log(directory, verify);
                Verify = verify;
            }
        }
        catch
        {
            s_log = null;
            Verify = false;
        }
    }
#pragma warning restore CA1810

    /// <summary>True when kept data survives forward-execution flushes.</summary>
    public static bool Enabled { get; private set; }

    /// <summary>Interprets <see cref="EnabledVariable"/>: the cache is on only when the variable is "1".</summary>
    public static bool IsEnabledValue(string? value) => value == "1";

    /// <summary>True when a forward-execution flush of a target may keep data across stops.</summary>
    /// <param name="isWasmTarget">Whether the target runtime is WASM.</param>
    public static bool AppliesTo(bool isWasmTarget)
    {
        _ = isWasmTarget;
        return Enabled && s_forcedForAllTargets;
    }

    /// <summary>True when kept entries are re-read and compared on first use in each stop.</summary>
    public static bool Verify { get; private set; }

    /// <summary>True when stats or verify records are written.</summary>
    public static bool Logging => s_log is not null;

    /// <summary>Version of the most recent debugger notification; targets compare it with the version they applied.</summary>
    public static int PendingVersion => Volatile.Read(ref s_pendingVersion);

    /// <summary>Records a target write made outside the cDAC (for example by the debugger's WriteMemory).</summary>
    public static void NotifyTargetWrite(ulong address, ulong size)
    {
        if (!Enabled)
            return;

        lock (s_pendingLock)
        {
            int version = ++s_pendingVersion;
            if (s_pendingWrites.Count >= MaxPendingWrites)
            {
                s_pendingWrites.Clear();
                s_invalidateAllVersion = version;
                return;
            }

            s_pendingWrites.Add((version, address, size));
        }
    }

    /// <summary>Requests that the next flush of every target clears all kept data.</summary>
    public static void InvalidateAll(string cause)
    {
        if (!Enabled)
            return;

        lock (s_pendingLock)
        {
            s_invalidateAllVersion = ++s_pendingVersion;
        }

        s_log?.Invalidate(cause, 0, 0, -1);
    }

    /// <summary>Returns notifications newer than <paramref name="seenVersion"/>.</summary>
    public static int GetPending(int seenVersion, List<(ulong Address, ulong Size)> writes, out bool invalidateAll)
    {
        lock (s_pendingLock)
        {
            foreach ((int version, ulong address, ulong size) in s_pendingWrites)
            {
                if (version > seenVersion)
                    writes.Add((address, size));
            }

            invalidateAll = s_invalidateAllVersion > seenVersion;
            return s_pendingVersion;
        }
    }

    /// <summary>
    /// Attributes data-target reads on this thread to a cross-stop phase ("flush", "materialize", "refresh" or
    /// "verify") until <see cref="ExitPhase"/>. Returns the previous phase.
    /// </summary>
    public static string? EnterPhase(string phase)
    {
        string? previous = t_phase;
        t_phase = phase;
        return previous;
    }

    public static void ExitPhase(string? previous) => t_phase = previous;

    /// <summary>Called for every data-target read while the cache is enabled.</summary>
    public static void RecordRead(ulong address, int size) => s_log?.Read(t_phase, address, size);

    public static void RecordInvalidation(string cause, ulong address, ulong size, int evicted) => s_log?.Invalidate(cause, address, size, evicted);

    public static void RecordKept(string cache, int count) => s_log?.Kept(cache, count);

    public static void RecordDropped(int count) => s_log?.Dropped(count);

    public static void RecordKeptHit(string type) => s_log?.KeptHit(type);

    public static void RecordFlush(int epoch, string requested, string effective, string? reason) => s_log?.Flush(epoch, requested, effective, reason);

    /// <summary>Records one verify comparison of a kept entry or cached result with a fresh read.</summary>
    public static void RecordVerify(int epoch, string kind, string type, ulong address, string? field, int offset, string? kept, string? fresh, bool match, bool isVolatile = false)
        => s_log?.Verify(epoch, kind, type, address, field, offset, kept, fresh, match, isVolatile);

    /// <summary>Test hook: configures the cache, optionally logging to <paramref name="directory"/>; returns the log path.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string? ConfigureForTesting(bool enabled, bool verify, string? directory, bool forceAllTargets = false)
    {
        s_log?.Dispose();
        s_log = null;
        lock (s_pendingLock)
        {
            s_pendingWrites.Clear();
        }

        Enabled = enabled;
        s_forcedForAllTargets = forceAllTargets;
        Verify = false;
        if (enabled && directory is not null)
        {
            s_log = new Log(directory, verify);
            Verify = verify;
        }

        return s_log?.Path;
    }

    /// <summary>Test hook: writes buffered records to the log file.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void FlushLogForTesting() => s_log?.WriteBuffered();

    private sealed class Log : IDisposable
    {
        private readonly object _sync = new();
        private readonly StringBuilder _buffer = new();
        private readonly FileStream _file;
        private readonly Dictionary<string, int> _kept = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _keptHits = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _invalidations = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _reads = new(StringComparer.Ordinal);
        private int _dropped;
        private long _checked;
        private long _mismatches;
        private long _volatileMismatches;
        private long _totalChecked;
        private long _totalMismatches;
        private long _totalVolatileMismatches;
        private long _totalKeptHits;

        public string Path { get; }

        public Log(string directory, bool verify)
        {
            long now = Stopwatch.GetTimestamp();
            int pid = Environment.ProcessId;
            Path = System.IO.Path.Combine(directory, $"xstop-{pid}-{now}.jsonl");
            _file = new FileStream(Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            _buffer.Append(CultureInfo.InvariantCulture, $"{{\"t\":\"hdr\",\"q0\":{now},\"pid\":{pid},\"process\":{Json(Environment.ProcessPath)},\"qpcFreq\":{Stopwatch.Frequency},\"verify\":{(verify ? "true" : "false")},\"formatVersion\":2}}\n");
            WriteBuffered();
            AppDomain.CurrentDomain.ProcessExit += (_, _) => WriteBuffered();
        }

        public void Kept(string cache, int count)
        {
            lock (_sync)
            {
                _kept[cache] = _kept.TryGetValue(cache, out int existing) ? existing + count : count;
            }
        }

        // Reads in the "materialize" phase (or no phase) are only counted; other cross-stop reads are each recorded.
        public void Read(string? phase, ulong address, int size)
        {
            lock (_sync)
            {
                string key = phase ?? "api";
                _reads[key] = _reads.TryGetValue(key, out int existing) ? existing + 1 : 1;
                if (phase is null or "materialize")
                    return;

                _buffer.Append(CultureInfo.InvariantCulture, $"{{\"t\":\"rd\",\"q0\":{Stopwatch.GetTimestamp()},\"phase\":{Json(phase)},\"addr\":\"0x{address:x}\",\"size\":{size}}}\n");
            }
        }

        public void Dropped(int count)
        {
            lock (_sync)
            {
                _dropped += count;
            }
        }

        public void KeptHit(string type)
        {
            lock (_sync)
            {
                _keptHits[type] = _keptHits.TryGetValue(type, out int existing) ? existing + 1 : 1;
                _totalKeptHits++;
            }
        }

        public void Invalidate(string cause, ulong address, ulong size, int evicted)
        {
            lock (_sync)
            {
                _invalidations[cause] = _invalidations.TryGetValue(cause, out int existing) ? existing + 1 : 1;
                _buffer.Append(CultureInfo.InvariantCulture, $"{{\"t\":\"invalidate\",\"q0\":{Stopwatch.GetTimestamp()},\"cause\":{Json(cause)},\"addr\":\"0x{address:x}\",\"size\":{size},\"evicted\":{evicted}}}\n");
            }
        }

        public void Verify(int epoch, string kind, string type, ulong address, string? field, int offset, string? kept, string? fresh, bool match, bool isVolatile)
        {
            lock (_sync)
            {
                _checked++;
                _totalChecked++;
                if (match)
                    return;

                if (isVolatile)
                {
                    _volatileMismatches++;
                    _totalVolatileMismatches++;
                }
                else
                {
                    _mismatches++;
                    _totalMismatches++;
                }

                _buffer.Append(CultureInfo.InvariantCulture, $"{{\"t\":\"mismatch\",\"q0\":{Stopwatch.GetTimestamp()},\"epoch\":{epoch},\"kind\":{Json(kind)},\"type\":{Json(type)},\"addr\":\"0x{address:x}\",\"field\":{Json(field)},\"offset\":{offset},\"kept\":{Json(kept)},\"fresh\":{Json(fresh)},\"volatile\":{(isVolatile ? "true" : "false")}}}\n");
            }
        }

        // Writes the stats for the stop that ends with this flush, then the cumulative verify summary.
        public void Flush(int epoch, string requested, string effective, string? reason)
        {
            lock (_sync)
            {
                long now = Stopwatch.GetTimestamp();
                _buffer.Append(CultureInfo.InvariantCulture, $"{{\"t\":\"flush\",\"q0\":{now},\"epoch\":{epoch},\"requested\":{Json(requested)},\"effective\":{Json(effective)},\"reason\":{Json(reason)},\"kept\":");
                AppendCounts(_kept);
                _buffer.Append(CultureInfo.InvariantCulture, $",\"dropped\":{_dropped},\"keptHits\":");
                AppendCounts(_keptHits);
                _buffer.Append(",\"invalidations\":");
                AppendCounts(_invalidations);
                _buffer.Append(",\"reads\":");
                AppendCounts(_reads);
                _buffer.Append("}\n");
                _buffer.Append(CultureInfo.InvariantCulture, $"{{\"t\":\"summary\",\"q0\":{now},\"epoch\":{epoch},\"checked\":{_checked},\"mismatches\":{_mismatches},\"volatileMismatches\":{_volatileMismatches},\"totalChecked\":{_totalChecked},\"totalMismatches\":{_totalMismatches},\"totalVolatileMismatches\":{_totalVolatileMismatches},\"totalKeptHits\":{_totalKeptHits}}}\n");
                _kept.Clear();
                _keptHits.Clear();
                _invalidations.Clear();
                _reads.Clear();
                _dropped = 0;
                _checked = 0;
                _mismatches = 0;
                _volatileMismatches = 0;
            }

            WriteBuffered();
        }

        private void AppendCounts(Dictionary<string, int> counts)
        {
            _buffer.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, int> pair in counts)
            {
                if (!first)
                    _buffer.Append(',');
                first = false;
                _buffer.Append(Json(pair.Key)).Append(':').Append(pair.Value.ToString(CultureInfo.InvariantCulture));
            }
            _buffer.Append('}');
        }

        public void WriteBuffered()
        {
            try
            {
                byte[] bytes;
                lock (_sync)
                {
                    if (_buffer.Length == 0)
                        return;

                    bytes = Encoding.UTF8.GetBytes(_buffer.ToString());
                    _buffer.Clear();
                }

                lock (_file)
                {
                    _file.Write(bytes);
                    _file.Flush();
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            WriteBuffered();
            lock (_file)
            {
                _file.Dispose();
            }
        }

        private static string Json(string? value)
        {
            if (value is null)
                return "null";

            StringBuilder sb = new(value.Length + 2);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
    }
}
