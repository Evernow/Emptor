using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Emptor.Logging;

public enum LogLevel : byte
{
    /// <summary>Step-by-step runner detail; dropped first when the queue is too full.</summary>
    Diag,
    Info,
    Warn,
    /// <summary>Per-order summaries; never dropped.</summary>
    Summary,
}

/// <summary>Where and how a <see cref="LogWriter"/> writes. Defaults are the plugin's.</summary>
public sealed class LogWriterOptions
{
    public string Folder { get; set; } = string.Empty;

    /// <summary>Other folders whose files count toward (and may be deleted under) the cap.</summary>
    public string[] CapFolders { get; set; } = Array.Empty<string>();

    public long CapBytes { get; set; } = 200L * 1024 * 1024;
    public long RollBytes { get; set; } = 8L * 1024 * 1024;
    public int ChunkChars { get; set; } = 64 * 1024;
    public TimeSpan FlushAfter { get; set; } = TimeSpan.FromSeconds(5);
    public long MaxQueuedChars { get; set; } = 32L * 1024 * 1024;
    public TimeSpan LockRetry { get; set; } = TimeSpan.FromMilliseconds(250);
    public CompressionLevel Compression { get; set; } = CompressionLevel.Optimal;
}

/// <summary>
/// The Emptor log file writer. Callers only enqueue; one background thread
/// formats, gzips each chunk into its own gzip member and appends it, so a crash
/// loses at most the last few seconds and every earlier member stays readable.
/// Only the holder of writer.lock writes; a second instance buffers until the
/// lock frees. Each session writes only its own new files.
/// </summary>
public sealed class LogWriter : IDisposable
{
    public const string LockName = "writer.lock";

    private readonly struct Entry
    {
        public readonly long Ticks;
        public readonly LogLevel Level;
        public readonly string Text;

        public Entry(long ticks, LogLevel level, string text)
        {
            Ticks = ticks;
            Level = level;
            Text = text;
        }
    }

    private readonly LogWriterOptions o;
    private readonly ConcurrentQueue<Entry> queue = new();
    private readonly AutoResetEvent signal = new(false);
    private readonly Thread thread;
    private readonly string session = RandomHex();
    private long queuedChars;
    private long dropped;
    private volatile bool accepting = true;
    private volatile bool stopping;

    // writer thread only
    private readonly StringBuilder text = new();
    private readonly MemoryStream packed = new();
    private byte[] bytes = new byte[256 * 1024];
    private FileStream? lockFile;
    private FileStream? file;
    private DateTime fileDay;
    private long oldestPendingTicks;

    public LogWriter(LogWriterOptions options)
    {
        o = options;
        thread = new Thread(Run) { IsBackground = true, Name = "Emptor log writer", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    /// <summary>The file this writer appends to now (null while it waits for the lock).</summary>
    public string? CurrentFile { get; private set; }

    /// <summary>This writer holds writer.lock.</summary>
    public bool HasLock => lockFile is not null;

    public string Session => session;

    /// <summary>Set when the writer thread hit an error it could not get past.</summary>
    public string? Error { get; private set; }

    /// <summary>Queue a line. Never blocks or touches the disk.</summary>
    public void Enqueue(LogLevel level, string line)
    {
        if (!accepting || line is null)
            return;
        if (level == LogLevel.Diag && Volatile.Read(ref queuedChars) > o.MaxQueuedChars)
        {
            Interlocked.Increment(ref dropped);
            return;
        }
        var total = Interlocked.Add(ref queuedChars, line.Length);
        queue.Enqueue(new Entry(DateTime.UtcNow.Ticks, level, line));
        var before = total - line.Length;
        if (before == 0 || (total >= o.ChunkChars && before < o.ChunkChars))
            signal.Set(); // the first line starts the flush clock; a full chunk is written at once

    }

    /// <summary>Stop taking lines, write what is queued, close and free the lock, within the budget.</summary>
    public bool Stop(TimeSpan budget)
    {
        accepting = false;
        stopping = true;
        signal.Set();
        return thread.Join(budget);
    }

    public void Dispose()
    {
        Stop(TimeSpan.FromSeconds(2));
    }

    // ---- writer thread ------------------------------------------------------------

    private void Run()
    {
        try
        {
            Directory.CreateDirectory(o.Folder);
            while (!TryLock())
            {
                if (stopping)
                    return; // never got the lock: nothing is written, the queue is dropped with the instance
                signal.WaitOne(o.LockRetry);
            }
            Retention.Enforce(o, null);
            OpenFile();

            while (true)
            {
                var wait = o.FlushAfter;
                if (oldestPendingTicks != 0)
                {
                    var due = new DateTime(oldestPendingTicks, DateTimeKind.Utc) + o.FlushAfter - DateTime.UtcNow;
                    wait = due < TimeSpan.Zero ? TimeSpan.Zero : due;
                }
                else if (!queue.IsEmpty)
                {
                    wait = TimeSpan.Zero;
                }
                if (wait > TimeSpan.Zero && !stopping)
                    signal.WaitOne(wait);

                var finish = stopping;
                Drain(finish);
                if (finish && queue.IsEmpty)
                {
                    WriteMember();
                    break;
                }
                RollIfDue();
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            try { file?.Dispose(); } catch { /* closing */ }
            file = null;
            try { lockFile?.Dispose(); } catch { /* closing */ }
            lockFile = null;
        }
    }

    private bool TryLock()
    {
        try
        {
            lockFile = new FileStream(Path.Combine(o.Folder, LockName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Move queued lines into the text buffer; write a member whenever a chunk fills or the oldest line is due.</summary>
    private void Drain(bool finish)
    {
        while (queue.TryDequeue(out var e))
        {
            Interlocked.Add(ref queuedChars, -e.Text.Length);
            if (oldestPendingTicks == 0)
                oldestPendingTicks = e.Ticks;
            Format(e);
            if (text.Length >= o.ChunkChars)
                WriteMember();
        }

        var lost = Interlocked.Exchange(ref dropped, 0);
        if (lost > 0)
        {
            if (oldestPendingTicks == 0)
                oldestPendingTicks = DateTime.UtcNow.Ticks;
            Format(new Entry(DateTime.UtcNow.Ticks, LogLevel.Warn,
                $"{lost} Diag line(s) dropped: more than {o.MaxQueuedChars / (1024 * 1024)} MB of log text was waiting."));
        }

        if (text.Length > 0 && (finish || text.Length >= o.ChunkChars
            || DateTime.UtcNow.Ticks - oldestPendingTicks >= o.FlushAfter.Ticks))
            WriteMember();
    }

    private void Format(in Entry e)
    {
        var local = new DateTime(e.Ticks, DateTimeKind.Utc).ToLocalTime();
        text.Append(local.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ')
            .Append(e.Level switch
            {
                LogLevel.Diag => "DIAG",
                LogLevel.Warn => "WARN",
                LogLevel.Summary => "SUMM",
                _ => "INFO",
            })
            .Append(' ');
        foreach (var c in e.Text)
            text.Append(c is '\r' or '\n' ? ' ' : c);
        text.Append('\n');
    }

    /// <summary>One gzip member for everything in the text buffer, appended with a single write.</summary>
    private void WriteMember()
    {
        if (text.Length == 0 || file is null)
            return;
        var need = Encoding.UTF8.GetMaxByteCount(text.Length);
        if (bytes.Length < need)
            bytes = new byte[Math.Max(need, bytes.Length * 2)];
        // One encoder across chunks: a surrogate pair split between two chunks stays one character.
        var enc = Encoding.UTF8.GetEncoder();
        var n = 0;
        foreach (var chunk in text.GetChunks())
            n += enc.GetBytes(chunk.Span, bytes.AsSpan(n), flush: false);
        n += enc.GetBytes(ReadOnlySpan<char>.Empty, bytes.AsSpan(n), flush: true);
        text.Clear();
        oldestPendingTicks = 0;

        packed.SetLength(0);
        using (var gz = new GZipStream(packed, o.Compression, leaveOpen: true))
            gz.Write(bytes, 0, n);
        file.Write(packed.GetBuffer(), 0, (int)packed.Length);
        file.Flush();
    }

    private void RollIfDue()
    {
        if (file is null)
            return;
        if (file.Length < o.RollBytes && DateTime.Now.Date == fileDay)
            return;
        WriteMember();
        file.Dispose();
        file = null;
        OpenFile();
        Retention.Enforce(o, CurrentFile);
    }

    private void OpenFile()
    {
        var now = DateTime.Now;
        string path;
        do
        {
            path = Path.Combine(o.Folder, LogNames.File(now, session));
            now = now.AddSeconds(1);
        }
        while (File.Exists(path));
        file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        fileDay = DateTime.Now.Date;
        CurrentFile = path;
    }

    private static string RandomHex()
    {
        Span<byte> b = stackalloc byte[4];
        RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }

    /// <summary>For the self-test: milliseconds to gzip one chunk of typical log text at a level.</summary>
    public static double MeasureChunkMs(CompressionLevel level, int chars = 64 * 1024)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (sb.Length < chars)
            sb.Append("2026-12-05 15:04:05.123 DIAG phase PrepSearch -> TypeSearch  (").Append(i++).Append("ms in PrepSearch)\n");
        var data = Encoding.UTF8.GetBytes(sb.ToString());
        using var ms = new MemoryStream();
        var sw = Stopwatch.StartNew();
        const int rounds = 20;
        for (var r = 0; r < rounds; r++)
        {
            ms.SetLength(0);
            using var gz = new GZipStream(ms, level, leaveOpen: true);
            gz.Write(data, 0, data.Length);
        }
        return sw.Elapsed.TotalMilliseconds / rounds;
    }
}
