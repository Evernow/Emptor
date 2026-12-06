using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Emptor.Logging;

/// <summary>Log and capture file names and the timestamps in them.</summary>
public static class LogNames
{
    private static readonly Regex LogRx = new(@"^emptor-(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})_[0-9a-f]{8}\.log\.gz$", RegexOptions.CultureInvariant);
    private static readonly Regex CaptureRx = new(@"^session-(\d{8}-\d{6})", RegexOptions.CultureInvariant);

    public static string File(DateTime local, string session)
        => $"emptor-{local.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}_{session}.log.gz";

    public static bool IsLog(string fileName) => LogRx.IsMatch(fileName);

    /// <summary>The time in a log or capture name (logs local, captures UTC), or null.</summary>
    public static DateTime? Stamp(string fileName)
    {
        var m = LogRx.Match(fileName);
        if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var t))
            return t.ToUniversalTime();
        m = CaptureRx.Match(fileName);
        if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var c))
            return c;
        return null;
    }
}

/// <summary>A file the size cap may count or delete.</summary>
public sealed record CapFile(string Path, long Bytes, DateTime StampUtc);

/// <summary>Keeps logs plus captures under the cap, oldest first, never the open file.</summary>
public static class Retention
{
    /// <summary>Which files to delete, oldest first, so the total is at or under the cap. Pure.</summary>
    public static List<string> PickDeletions(IReadOnlyList<CapFile> files, long capBytes, string? keep)
    {
        var total = files.Sum(f => f.Bytes);
        var delete = new List<string>();
        foreach (var f in files.OrderBy(f => f.StampUtc).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (total <= capBytes)
                break;
            if (keep is not null && string.Equals(f.Path, keep, StringComparison.OrdinalIgnoreCase))
                continue;
            delete.Add(f.Path);
            total -= f.Bytes;
        }
        return delete;
    }

    public static List<CapFile> Scan(LogWriterOptions o)
    {
        var list = new List<CapFile>();
        foreach (var dir in new[] { o.Folder }.Concat(o.CapFolders))
        {
            if (!Directory.Exists(dir))
                continue;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                var name = System.IO.Path.GetFileName(path);
                if (name.Equals(LogWriter.LockName, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var info = new FileInfo(path);
                    list.Add(new CapFile(path, info.Length, LogNames.Stamp(name) ?? info.LastWriteTimeUtc));
                }
                catch (IOException) { /* gone meanwhile */ }
            }
        }
        return list;
    }

    public static long TotalBytes(LogWriterOptions o) => Scan(o).Sum(f => f.Bytes);

    /// <summary>Delete the oldest files until logs plus captures fit the cap. Returns how many went.</summary>
    public static int Enforce(LogWriterOptions o, string? keep)
    {
        var n = 0;
        foreach (var path in PickDeletions(Scan(o), o.CapBytes, keep))
        {
            try { File.Delete(path); n++; }
            catch (IOException) { /* in use: next roll */ }
            catch (UnauthorizedAccessException) { }
        }
        return n;
    }
}

/// <summary>Reading gzip logs and captures, the text export, and the capture migration.</summary>
public static class LogFiles
{
    /// <summary>
    /// All text in a gzip file of one or more members. A truncated or damaged last
    /// member ends the read; everything before it is returned.
    /// </summary>
    public static string ReadGzipText(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        try
        {
            int n;
            while ((n = gz.Read(buffer, 0, buffer.Length)) > 0)
                output.Write(buffer, 0, n);
        }
        catch (InvalidDataException) { }
        catch (EndOfStreamException) { }
        catch (IOException) { }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }

    /// <summary>A capture's JSON, from either a .json or a .json.gz file.</summary>
    public static string ReadCapture(string path)
        => path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? ReadGzipText(path) : File.ReadAllText(path);

    /// <summary>Write bytes as one gzip file: .tmp first, flushed, then renamed over the target.</summary>
    public static void WriteGzipAtomic(string target, byte[] data)
    {
        var tmp = target + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var gz = new GZipStream(fs, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(data, 0, data.Length);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, target, overwrite: true);
    }

    /// <summary>
    /// Turn every .json capture into .json.gz and delete the .json. A .json.gz left
    /// next to its .json by an interrupted run is kept only if it decompresses to the
    /// same bytes; otherwise it is written again. A .tmp left by an interrupted migration is removed.
    /// </summary>
    public static int MigrateCaptures(string folder)
    {
        if (!Directory.Exists(folder))
            return 0;
        foreach (var tmp in Directory.EnumerateFiles(folder, "*.json.gz.tmp"))
            if (File.Exists(tmp[..^".gz.tmp".Length]))
                TryDelete(tmp); // an interrupted migration; a capture being saved has no .json
        var converted = 0;
        foreach (var json in Directory.EnumerateFiles(folder, "*.json").ToList())
        {
            var gz = json + ".gz";
            var data = File.ReadAllBytes(json);
            if (!(File.Exists(gz) && SameContent(gz, data)))
                WriteGzipAtomic(gz, data);
            File.Delete(json);
            converted++;
        }
        return converted;
    }

    private static bool SameContent(string gzPath, byte[] expected)
    {
        try
        {
            using var fs = File.OpenRead(gzPath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            return ms.Length == expected.Length && ms.GetBuffer().AsSpan(0, (int)ms.Length).SequenceEqual(expected);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Decompress the logs that cover the last <paramref name="span"/> into one .txt in
    /// the log folder. Returns its path, or null when there is nothing to export.
    /// </summary>
    public static string? ExportText(string folder, TimeSpan span, DateTime nowUtc)
    {
        if (!Directory.Exists(folder))
            return null;
        var logs = Directory.EnumerateFiles(folder, "emptor-*.log.gz")
            .Select(p => (Path: p, Stamp: LogNames.Stamp(Path.GetFileName(p))))
            .Where(x => x.Stamp is not null)
            .OrderBy(x => x.Stamp)
            .ToList();
        var from = nowUtc - span;
        // A file holds lines from its start until the next file of any session started.
        var pick = new List<string>();
        for (var i = 0; i < logs.Count; i++)
        {
            var end = i + 1 < logs.Count ? logs[i + 1].Stamp!.Value : DateTime.MaxValue;
            if (end >= from)
                pick.Add(logs[i].Path);
        }
        if (pick.Count == 0)
            return null;
        var cutoff = from.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        var target = Path.Combine(folder, $"emptor-last-24h-{DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}.txt");
        using var w = new StreamWriter(target, false, new UTF8Encoding(false));
        foreach (var p in pick)
            foreach (var line in ReadGzipText(p).Split('\n'))
                if (line.Length >= 19 && string.CompareOrdinal(line, 0, cutoff, 0, 19) >= 0)
                    w.Write(line + "\n");
        return target;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
