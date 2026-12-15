using System;
using System.Collections.Generic;
using Dalamud.Game.Chat;

namespace Emptor.GameData;

/// <summary>
/// The game's "World is experiencing congestion" refusals. A congested world turns visitors away, and Lifestream
/// retries the visit forever, so a world that refused is avoided for a while.
/// </summary>
public static class WorldCongestion
{
    /// <summary>LogMessage rows: visitors refused (9419, 9420), movement restricted / limited (9426, 9427).</summary>
    public static readonly IReadOnlySet<uint> MessageIds = new HashSet<uint> { 9419, 9420, 9426, 9427 };

    /// <summary>How long a world that refused stays out of plans. Congestion lasts hours, not minutes.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromHours(1);

    private static readonly object Gate = new();
    private static readonly Dictionary<uint, DateTime> refusedUtc = new();
    private static DateTime lastSeenUtc;

    /// <summary>When the game last showed a congestion refusal (default: never).</summary>
    public static DateTime LastSeenUtc { get { lock (Gate) return lastSeenUtc; } }

    public static void Hook() => Plugin.ChatGui.LogMessage += OnLogMessage;

    public static void Unhook() => Plugin.ChatGui.LogMessage -= OnLogMessage;

    private static void OnLogMessage(ILogMessage message)
    {
        if (MessageIds.Contains(message.LogMessageId))
            Seen(DateTime.UtcNow);
    }

    public static void Seen(DateTime utc)
    {
        lock (Gate)
            lastSeenUtc = utc;
    }

    /// <summary>The world turned a visit away.</summary>
    public static void Refused(uint worldId, DateTime utc)
    {
        lock (Gate)
            refusedUtc[worldId] = utc;
    }

    public static bool IsAvoided(uint worldId, DateTime utc)
    {
        lock (Gate)
            return refusedUtc.TryGetValue(worldId, out var at) && utc - at < Remember;
    }

    /// <summary>When a world that refused within <see cref="Remember"/> stops being avoided; null when it isn't avoided.</summary>
    public static DateTime? RefusedUntil(uint worldId, DateTime utc)
    {
        lock (Gate)
            return refusedUtc.TryGetValue(worldId, out var at) && utc - at < Remember ? at + Remember : null;
    }

    /// <summary>Worlds that refused within <see cref="Remember"/>.</summary>
    public static List<uint> Avoided(DateTime utc)
    {
        lock (Gate)
        {
            var list = new List<uint>();
            foreach (var (id, at) in refusedUtc)
                if (utc - at < Remember)
                    list.Add(id);
            return list;
        }
    }

    /// <summary>Drop one world's refusal (the congestion self-test, so its visit really asks the game).</summary>
    public static void Forget(uint worldId)
    {
        lock (Gate)
            refusedUtc.Remove(worldId);
    }

    public static void Clear()
    {
        lock (Gate)
        {
            refusedUtc.Clear();
            lastSeenUtc = default;
        }
    }
}
