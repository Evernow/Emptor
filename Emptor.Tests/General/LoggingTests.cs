using System.IO.Compression;
using System.Text;
using Emptor.Logging;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>The log store: every line once, in order, readable, and the folder within its cap.</summary>
internal static class LoggingTests
{
    public static IEnumerable<SelfTest> Tests()
    {
        yield return GeneralTests.T("Logging", "Writers write every line exactly once, in order, in readable files", ctx =>
        {
            for (var seed = 0; seed < 6; seed++)
                ctx.Note(WriterScenario.Run(ctx, 1300 + seed, capBytes: long.MaxValue / 4));
        }, "Random sequences of lines, rolls (tiny roll size), stops, restarts on the same folder and a second writer waiting on the lock: every line accepted by a writer that got the lock is in its files exactly once and in order; a writer that never got the lock writes nothing; every file decodes cleanly.");

        yield return GeneralTests.T("Logging", "A capped log folder keeps the newest lines and stays under the cap", ctx =>
        {
            for (var seed = 0; seed < 6; seed++)
                ctx.Note(WriterScenario.Run(ctx, 1400 + seed, capBytes: 2_000 + 700 * seed));
        }, "As above with a cap a few files big: no line twice, each writer's surviving lines are the newest ones in order (the oldest files go first), and after retention runs the folder is within the cap.");

        yield return GeneralTests.T("Logging", "Retention deletes oldest first, only as much as needed, never the open file", ctx =>
        {
            var rng = new Random(1313);
            var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (var i = 0; i < 3000; i++)
            {
                var files = Enumerable.Range(0, rng.Next(0, 25))
                    .Select(n => new CapFile($"f{n}", rng.Next(0, 5000), t0.AddSeconds(rng.Next(0, 100_000))))
                    .ToList();
                var total = files.Sum(f => f.Bytes);
                var cap = rng.Next(4) == 0 ? total + rng.Next(0, 100) : rng.NextInt64(0, total + 1);
                var keep = files.Count > 0 && rng.Next(2) == 0 ? files[rng.Next(files.Count)].Path : null;
                var del = Retention.PickDeletions(files, cap, keep);
                var set = del.ToHashSet();
                var left = files.Where(f => !set.Contains(f.Path)).ToList();
                var what = $"case {i}: cap {cap}, keep {keep ?? "none"}, files {string.Join(" ", files.Select(f => $"{f.Path}:{f.Bytes}@{(f.StampUtc - t0).TotalSeconds}"))}; deleted {string.Join(",", del)}";
                ctx.Check(del.Count == set.Count, $"a file deleted twice: {what}");
                ctx.Check(keep is null || !set.Contains(keep), $"the open file was deleted: {what}");
                var leftBytes = left.Sum(f => f.Bytes);
                ctx.Check(leftBytes <= cap || left.All(f => f.Path == keep), $"{leftBytes} bytes left over the cap: {what}");
                foreach (var d in files.Where(f => set.Contains(f.Path)))
                    ctx.Check(!left.Any(l => l.Path != keep && l.StampUtc < d.StampUtc), $"{d.Path} deleted while an older file stays: {what}");
                if (del.Count > 0)
                {
                    var last = files.First(f => f.Path == del[^1]);
                    ctx.Check(leftBytes + last.Bytes > cap, $"deleted more than needed ({last.Path} could stay): {what}");
                }
            }
        }, "Over random file lists, caps and open files: what is left fits the cap (unless only the open file is left), no file is deleted while an older one stays, and the last deletion was needed.");
    }

    /// <summary>One seeded run of real LogWriters on a temp folder with tiny limits.</summary>
    private sealed class WriterScenario
    {
        private sealed class W
        {
            public required int Index;
            public required LogWriter Writer;
            public readonly List<(LogLevel Level, string Text)> Sent = new();
            public bool Dropped;
            public bool Stopped;
        }

        private static readonly LogLevel[] Levels = Enum.GetValues<LogLevel>();

        public static string Run(TestContext ctx, int seed, long capBytes)
        {
            var root = Path.Combine(Path.GetTempPath(), "emptor-logs-" + Guid.NewGuid().ToString("N")[..8]);
            var o = new LogWriterOptions
            {
                Folder = Path.Combine(root, "logs"),
                CapFolders = new[] { Path.Combine(root, "captures") },
                CapBytes = capBytes,
                RollBytes = 400,
                ChunkChars = 300,
                FlushAfter = TimeSpan.FromMilliseconds(1),
                LockRetry = TimeSpan.FromMilliseconds(2),
                Compression = CompressionLevel.Fastest,
            };
            var rng = new Random(seed);
            var all = new List<W>();
            W? holder = null, waiter = null;
            var next = 0;
            var cap = capBytes < long.MaxValue / 8;
            try
            {
                W Start()
                {
                    var w = new W { Index = all.Count, Writer = new LogWriter(o) };
                    all.Add(w);
                    return w;
                }

                void Send(W w, int n)
                {
                    for (var i = 0; i < n; i++)
                    {
                        var level = Levels[rng.Next(Levels.Length)];
                        var text = $"w{w.Index} n{next++} " + Filler(rng);
                        w.Writer.Enqueue(level, text);
                        w.Sent.Add((level, text));
                    }
                }

                void Stop(W w)
                {
                    ctx.Check(w.Writer.Stop(TimeSpan.FromSeconds(5)), $"seed {seed}: writer {w.Index} didn't stop within 5 s");
                    ctx.Check(w.Writer.Error is null, $"seed {seed}: writer {w.Index} failed: {w.Writer.Error}");
                    w.Stopped = true;
                }

                void AwaitLock(W w)
                {
                    ctx.Check(SpinWait.SpinUntil(() => w.Writer.HasLock && w.Writer.CurrentFile is not null, TimeSpan.FromSeconds(5)),
                        $"seed {seed}: writer {w.Index} never got the free lock");
                    if (cap)
                        CheckCap(ctx, o, w.Writer.CurrentFile!, $"seed {seed}, writer {w.Index} start");
                }

                holder = Start();
                AwaitLock(holder);
                for (var step = 0; step < 160; step++)
                {
                    var r = rng.Next(100);
                    if (r < 55 && holder is not null)
                        Send(holder, rng.Next(1, 12));
                    else if (r < 65 && waiter is not null)
                        Send(waiter, rng.Next(1, 6));
                    else if (r < 75 && holder is not null)
                    {
                        Stop(holder);
                        holder = null;
                        if (waiter is not null)
                        {
                            AwaitLock(waiter);
                            (holder, waiter) = (waiter, null);
                        }
                    }
                    else if (r < 85 && holder is null)
                    {
                        holder = Start();
                        AwaitLock(holder);
                    }
                    else if (r < 93 && waiter is null && holder is not null)
                        waiter = Start();
                    else if (waiter is not null && holder is not null)
                    {
                        // Never got the lock: by design it writes nothing.
                        ctx.Check(!waiter.Writer.HasLock, $"seed {seed}: writer {waiter.Index} holds the lock while writer {holder.Index} does");
                        Stop(waiter);
                        waiter.Dropped = true;
                        waiter = null;
                    }
                }
                if (holder is not null)
                    Stop(holder);
                if (waiter is not null)
                {
                    Stop(waiter);
                    waiter.Dropped = true;
                }

                // A last writer runs retention on start; stopping at once leaves an empty file.
                var final = Start();
                AwaitLock(final);
                Stop(final);
                var total = Retention.TotalBytes(o);
                if (cap)
                    ctx.Check(total <= capBytes, $"seed {seed}: {total} bytes in the log folders after retention, cap {capBytes}");

                return Verify(ctx, o, all, seed, cap);
            }
            finally
            {
                foreach (var w in all.Where(w => !w.Stopped))
                    w.Writer.Stop(TimeSpan.FromSeconds(5));
                try { Directory.Delete(root, true); }
                catch (IOException) { }
            }
        }

        private static string Filler(Random rng)
        {
            var kind = rng.Next(20);
            if (kind == 0)
                return new string('x', rng.Next(400, 1500)); // longer than a chunk and a roll
            if (kind == 1)
                return "multi\nline\r\ntext";
            const string chars = "abc XYZ 0123 -_=+.,;:\u00e9\u00df\u30a2\U0001F600";
            var n = rng.Next(0, 60);
            var sb = new StringBuilder();
            for (var i = 0; i < n; i++)
            {
                var c = rng.Next(chars.Length - 1);
                sb.Append(char.IsHighSurrogate(chars[c]) ? chars.Substring(c, 2) : chars[c].ToString());
            }
            return sb.ToString();
        }

        private static void CheckCap(TestContext ctx, LogWriterOptions o, string current, string when)
        {
            var others = Retention.Scan(o).Where(f => !string.Equals(f.Path, current, StringComparison.OrdinalIgnoreCase)).Sum(f => f.Bytes);
            ctx.Check(others <= o.CapBytes, $"{when}: {others} bytes besides the open file after retention, cap {o.CapBytes}");
        }

        private static string Tag(LogLevel l) => l switch
        {
            LogLevel.Diag => "DIAG",
            LogLevel.Warn => "WARN",
            LogLevel.Summary => "SUMM",
            _ => "INFO",
        };

        private static string Verify(TestContext ctx, LogWriterOptions o, List<W> all, int seed, bool capped)
        {
            var files = Directory.GetFiles(o.Folder).Where(f => Path.GetFileName(f) != LogWriter.LockName).ToList();
            foreach (var f in files)
                ctx.Check(LogNames.IsLog(Path.GetFileName(f)), $"seed {seed}: unexpected file {Path.GetFileName(f)}");

            var found = new Dictionary<string, (string Session, string File)>();
            var bySession = new Dictionary<string, List<string>>();
            foreach (var f in files.OrderBy(f => LogNames.Stamp(Path.GetFileName(f))).ThenBy(f => f, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(f);
                var session = name[^15..^7];
                var text = StrictGunzip(ctx, f, seed);
                ctx.Check(text.Length == 0 || text.EndsWith('\n'), $"seed {seed}: {name} ends mid-line");
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    ctx.Check(line.Length > 29 && line[23] == ' ' && line[28] == ' ', $"seed {seed}: malformed line in {name}: {line}");
                    var body = line[24..];
                    ctx.Check(!body.Contains('\uFFFD'), $"seed {seed}: a character was mangled into U+FFFD in {name} (a surrogate pair split between encoded pieces?): {Cut(body)}");
                    ctx.Check(!body.Contains("line(s) dropped", StringComparison.Ordinal),
                        $"seed {seed}: the writer dropped lines: {line}");
                    ctx.Check(found.TryAdd(body, (session, name)), $"seed {seed}: line written twice ({found.GetValueOrDefault(body).File} and {name}): {Cut(body)}");
                    if (!bySession.TryGetValue(session, out var list))
                        bySession[session] = list = new();
                    list.Add(body);
                }
            }

            var expectedLines = 0;
            foreach (var w in all)
            {
                var want = w.Sent.Select(s => $"{Tag(s.Level)} {s.Text.Replace('\r', ' ').Replace('\n', ' ')}").ToList();
                var got = bySession.GetValueOrDefault(w.Writer.Session) ?? new();
                if (w.Dropped)
                {
                    ctx.Check(got.Count == 0, $"seed {seed}: writer {w.Index} never had the lock but wrote {got.Count} line(s)");
                    continue;
                }
                expectedLines += want.Count;
                foreach (var g in got)
                    ctx.Check(want.Contains(g), $"seed {seed}: writer {w.Index} wrote a line it was never given: {Cut(g)}");
                if (!capped)
                {
                    ctx.Check(got.Count == want.Count, $"seed {seed}: writer {w.Index} wrote {got.Count} of {want.Count} lines; first missing: {Cut(want.FirstOrDefault(x => !got.Contains(x)) ?? "-")}");
                    for (var i = 0; i < want.Count; i++)
                        ctx.Check(got[i] == want[i], $"seed {seed}: writer {w.Index} line {i} out of order: expected {Cut(want[i])}, found {Cut(got[i])}");
                }
                else
                {
                    // Retention removes whole files, oldest first: what is left is the newest lines, contiguous.
                    var tail = want.Skip(want.Count - got.Count).ToList();
                    ctx.Check(got.SequenceEqual(tail), $"seed {seed}: writer {w.Index}'s {got.Count} surviving lines aren't its newest {got.Count} in order; first survivor {Cut(got.FirstOrDefault() ?? "-")}");
                }
            }
            return $"seed {seed}: {all.Count} writers, {files.Count} files, {found.Count}/{expectedLines} lines on disk";
        }

        private static string Cut(string s) => s.Length <= 120 ? s : s[..120] + "...";

        private static string StrictGunzip(TestContext ctx, string path, int seed)
        {
            var raw = File.ReadAllBytes(path);
            if (raw.Length == 0)
                return string.Empty;
            ctx.Check(raw.Length >= 18 && raw[0] == 0x1f && raw[1] == 0x8b, $"seed {seed}: {Path.GetFileName(path)} isn't gzip");
            try
            {
                using var gz = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                gz.CopyTo(ms);
                var text = new UTF8Encoding(false, true).GetString(ms.ToArray());
                ctx.Check(text == LogFiles.ReadGzipText(path), $"seed {seed}: the plugin's reader disagrees with a strict read of {Path.GetFileName(path)}");
                return text;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or DecoderFallbackException)
            {
                throw new TestFailedException($"seed {seed}: {Path.GetFileName(path)} doesn't decode: {ex.Message}");
            }
        }
    }
}
