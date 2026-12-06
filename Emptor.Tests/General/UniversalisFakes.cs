using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Emptor.Logging;
using Emptor.Pricing;
using Emptor.Testing;

namespace Emptor.Tests.General;

/// <summary>One request the fake Universalis saw.</summary>
internal sealed record SeenRequest(Uri Uri, HttpMethod Method, string UserAgent, long StartTicks, DateTime Virtual)
{
    public string Location => Uri.Segments[^2].TrimEnd('/');
    public uint[] Ids => Uri.Segments[^1].Split(',').Select(uint.Parse).ToArray();
    public Dictionary<string, string> Query => Uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "");
}

/// <summary>A scripted Universalis: every UniversalisClient built while it is installed talks to it, never the network.</summary>
internal sealed class FakeUniversalis
{
    public Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; }
        = (_, _) => Task.FromResult(Json("{}"));

    public Func<DateTime> VirtualNow { get; set; } = () => default;
    public ConcurrentQueue<SeenRequest> Seen { get; } = new();
    private int inFlight;
    public int MaxInFlight;

    public static HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK)
        => new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    public async Task<HttpResponseMessage> Handle(HttpRequestMessage req, CancellationToken ct)
    {
        Seen.Enqueue(new SeenRequest(req.RequestUri!, req.Method, req.Headers.UserAgent.ToString(), Stopwatch.GetTimestamp(), VirtualNow()));
        var now = Interlocked.Increment(ref inFlight);
        int seen;
        while ((seen = Volatile.Read(ref MaxInFlight)) < now && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen)
        {
        }
        try
        {
            return await Respond(req, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref inFlight);
        }
    }

    private sealed class Handler(FakeUniversalis server) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => server.Handle(request, ct);
    }

    public HttpMessageHandler NewHandler() => new Handler(this);
}

/// <summary>
/// Installs a fake Universalis, a silent Dalamud log and a private capture of the plugin log for one test; restores
/// everything on Dispose. Lines the code logs land in <see cref="StopAndReadLog"/>, never in the run's plugin log.
/// </summary>
internal sealed class UniversalisEnv : IDisposable
{
    private const BindingFlags S = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static;
    private static readonly FieldInfo HandlerField = typeof(UniversalisClient).GetField("HandlerFactory", S)!;
    private static readonly FieldInfo WriterField = typeof(EmptorLog).GetField("writer", S)!;
    private static readonly PropertyInfo PluginLog = typeof(Plugin).GetProperty("Log", S)!;
    private static readonly PropertyInfo OutageProp = typeof(UniversalisClient).GetProperty(nameof(UniversalisClient.LastOutage), S)!;

    public FakeUniversalis Server { get; } = new();
    private readonly object? oldWriter = WriterField.GetValue(null);
    private readonly object? oldLog = PluginLog.GetValue(null);
    private readonly object? oldOutage = OutageProp.GetValue(null);
    private readonly string dir = Path.Combine(Path.GetTempPath(), "emptor-univ-" + Guid.NewGuid().ToString("N")[..8]);
    private LogWriter? capture;

    public UniversalisEnv()
    {
        HandlerField.SetValue(null, (Func<HttpMessageHandler>)Server.NewHandler);
        PluginLog.SetValue(null, Fake.Of<Dalamud.Plugin.Services.IPluginLog>());
        Directory.CreateDirectory(dir);
        capture = new LogWriter(new LogWriterOptions { Folder = dir });
        WriterField.SetValue(null, capture);
        ResetOutage();
    }

    public static void ResetOutage() => OutageProp.SetValue(null, null);

    /// <summary>Every line logged since the start (the capture stops; later lines are dropped).</summary>
    public List<string> StopAndReadLog()
    {
        if (capture is null)
            return new();
        WriterField.SetValue(null, null);
        capture.Stop(TimeSpan.FromSeconds(5));
        capture = null;
        return Directory.GetFiles(dir, "*.log.gz")
            .SelectMany(f => LogFiles.ReadGzipText(f).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .Select(l => l.TrimEnd('\r'))
            .ToList();
    }

    public void Dispose()
    {
        if (capture is not null)
            StopAndReadLog();
        WriterField.SetValue(null, oldWriter);
        HandlerField.SetValue(null, null);
        PluginLog.SetValue(null, oldLog);
        OutageProp.SetValue(null, oldOutage);
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Interface fakes: getters answer from a property bag, everything else does nothing.</summary>
public class Fake : DispatchProxy
{
    public Dictionary<string, object?> Props { get; set; } = new();

    public static T Of<T>(Dictionary<string, object?>? props = null) where T : class
    {
        var p = Create<T, Fake>();
        ((Fake)(object)p).Props = props ?? new();
        return p;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? args)
    {
        object? v = null;
        if (m!.Name.StartsWith("get_", StringComparison.Ordinal))
            Props.TryGetValue(m.Name[4..], out v);
        if (v is null && m.ReturnType.IsValueType && m.ReturnType != typeof(void))
            v = Activator.CreateInstance(m.ReturnType);
        return v;
    }
}
