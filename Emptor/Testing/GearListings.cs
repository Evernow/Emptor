using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emptor.Pricing;

namespace Emptor.Testing;

/// <summary>
/// The gear pre-check's Universalis requests, kept light: 10 listings per item and no sale history, one request
/// at a time at least 2 s apart, at most 6 a minute, answers reused for 2 minutes, and no new request for
/// 10 s after a failure (5xx, 429, timeout). Separate from the shared listing cache on purpose: that one
/// keeps 60 listings per item for orders and the old IPC calls.
/// </summary>
public static class GearListings
{
    public const int ListingsPerItem = 10;
    public const int PerMinute = 6;
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Reuse = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan BackOff = TimeSpan.FromSeconds(10);

    private static readonly SemaphoreSlim OneAtATime = new(1, 1);
    private static readonly Dictionary<string, (DateTime At, Dictionary<uint, ItemListings> Data)> Answers = new();
    private static readonly List<DateTime> Sent = new();
    private static DateTime? failedAt;

    // Test seams: the clock and the wait between requests.
    internal static Func<DateTime> Now = () => DateTime.UtcNow;
    internal static Func<TimeSpan, CancellationToken, Task> Delay = Task.Delay;

    /// <summary>Why no request may go out now, or null when one may.</summary>
    public static string? Refuse(DateTime now, IReadOnlyCollection<DateTime> sent, DateTime? lastFailure)
    {
        if (lastFailure is { } f && now - f < BackOff)
            return $"Universalis failed {(now - f).TotalSeconds:0} s ago; the gear check waits {(BackOff - (now - f)).TotalSeconds:0} s before asking again";
        if (sent.Count(t => now - t < TimeSpan.FromMinutes(1)) >= PerMinute)
            return $"the gear check already asked Universalis {PerMinute} times this minute; try again shortly";
        return null;
    }

    /// <summary>Listings for these items at a world or data centre, or null with the reason.</summary>
    public static async Task<(Dictionary<uint, ItemListings>? Data, string? Why)> Get(string where, IReadOnlyCollection<uint> ids, CancellationToken token)
    {
        await OneAtATime.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var key = $"{where}|{string.Join(',', ids.OrderBy(i => i))}";
            if (Answers.TryGetValue(key, out var hit) && Now() - hit.At < Reuse)
                return (hit.Data, null);
            if (Refuse(Now(), Sent, failedAt) is { } why)
                return (null, why);
            if (Sent.Count > 0 && Now() - Sent[^1] < Gap)
                await Delay(Gap - (Now() - Sent[^1]), token).ConfigureAwait(false);
            Sent.RemoveAll(t => Now() - t > TimeSpan.FromMinutes(1));
            Sent.Add(Now());
            using var client = new UniversalisClient();
            var data = await client.FetchListings(where, ids, ListingsPerItem, token).ConfigureAwait(false);
            if (data is null)
            {
                failedAt = Now();
                var cause = UniversalisClient.LastOutage is { } o && Now() - o.Utc < TimeSpan.FromMinutes(1) ? o.Cause : $"no answer for {where}";
                return (null, $"Universalis is down ({cause})");
            }
            Answers[key] = (Now(), data);
            return (data, null);
        }
        finally
        {
            OneAtATime.Release();
        }
    }
}
