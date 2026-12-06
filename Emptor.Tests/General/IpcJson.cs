using System.Globalization;
using System.Text.Json;

namespace Emptor.Tests.General;

/// <summary>Thrown when a reply lacks what a test reads: names the call, the path and the keys that were there.</summary>
internal sealed class IpcReplyException(string message) : Exception(message);

/// <summary>
/// The one way tests read an IPC reply. A missing key or a wrong JSON type fails with the call, the full path
/// and the keys that were present, never a bare KeyNotFoundException.
/// </summary>
internal sealed class IpcJson
{
    private readonly JsonElement root;

    public string Call { get; }

    private IpcJson(string call, JsonElement root)
    {
        Call = call;
        this.root = root;
    }

    public static IpcJson Parse(string call, string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            return new IpcJson(call, doc.RootElement.Clone());
        }
        catch (JsonException ex)
        {
            throw new IpcReplyException($"{call} did not reply with JSON ({ex.Message}): {Clip(reply)}");
        }
    }

    public JsonElement Root => root;

    /// <summary>The element at a path like "datacenters[0].worlds" ("" = the root).</summary>
    public JsonElement At(string path)
    {
        var e = root;
        var walked = "$";
        foreach (var part in Parts(path))
        {
            if (part.Index is { } i)
            {
                if (e.ValueKind != JsonValueKind.Array)
                    throw new IpcReplyException($"{Call}: {walked} is {e.ValueKind}, not an array (wanted [{i}])");
                if (i >= e.GetArrayLength())
                    throw new IpcReplyException($"{Call}: {walked} has {e.GetArrayLength()} entries, wanted [{i}]");
                e = e[i];
                walked += $"[{i}]";
                continue;
            }
            if (e.ValueKind != JsonValueKind.Object)
                throw new IpcReplyException($"{Call}: {walked} is {e.ValueKind}, not an object (wanted key '{part.Key}')");
            if (!e.TryGetProperty(part.Key!, out var next))
                throw new IpcReplyException($"{Call}: reply has no key '{part.Key}' at {walked}; keys present: {Keys(e)}");
            e = next;
            walked += "." + part.Key;
        }
        return e;
    }

    public bool Has(string path)
    {
        try
        {
            At(path);
            return true;
        }
        catch (IpcReplyException)
        {
            return false;
        }
    }

    public string Str(string path) => Kind(path, JsonValueKind.String).GetString()!;

    public long Long(string path) => Kind(path, JsonValueKind.Number).GetInt64();

    public bool Bool(string path)
    {
        var e = At(path);
        return e.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new IpcReplyException($"{Call}: {path} is {e.ValueKind}, not a boolean"),
        };
    }

    public List<JsonElement> Array(string path) => Kind(path, JsonValueKind.Array).EnumerateArray().ToList();

    /// <summary>A sub-reply rooted at <paramref name="path"/>, keeping the call name for messages.</summary>
    public IpcJson Sub(string path) => new($"{Call} {path}", At(path));

    private JsonElement Kind(string path, JsonValueKind want)
    {
        var e = At(path);
        if (e.ValueKind != want)
            throw new IpcReplyException($"{Call}: {path} is {e.ValueKind} ({Clip(e.GetRawText())}), not {want}");
        return e;
    }

    public static string Keys(JsonElement e)
        => e.ValueKind == JsonValueKind.Object
            ? (e.EnumerateObject().Any() ? string.Join(", ", e.EnumerateObject().Select(p => p.Name)) : "none")
            : $"({e.ValueKind})";

    private static IEnumerable<(string? Key, int? Index)> Parts(string path)
    {
        foreach (var seg in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bracket = seg.IndexOf('[', StringComparison.Ordinal);
            var key = bracket < 0 ? seg : seg[..bracket];
            if (key.Length > 0)
                yield return (key, null);
            while (bracket >= 0)
            {
                var close = seg.IndexOf(']', bracket);
                yield return (null, int.Parse(seg[(bracket + 1)..close], CultureInfo.InvariantCulture));
                bracket = seg.IndexOf('[', close);
            }
        }
    }

    private static string Clip(string s) => s.Length <= 200 ? s : s[..200] + "...";
}
