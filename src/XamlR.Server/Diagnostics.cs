using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace XamlR.Server;

/// <summary>
/// OpenTelemetry names. Subscribe with <c>.AddSource(XamlRDiagnostics.ActivitySourceName)</c> and
/// <c>.AddMeter(XamlRDiagnostics.MeterName)</c>.
/// </summary>
public static class XamlRDiagnostics
{
    /// <summary>Name of the <see cref="System.Diagnostics.ActivitySource"/>: <c>XamlR</c>.</summary>
    public const string ActivitySourceName = "XamlR";

    /// <summary>Name of the <see cref="Meter"/>: <c>XamlR</c>.</summary>
    public const string MeterName = "XamlR";

    internal static ActivitySource ActivitySource { get; } = new(ActivitySourceName, typeof(XamlRDiagnostics).Assembly.GetName().Version?.ToString());
}

/// <summary>Instruments of the <c>XamlR</c> meter.</summary>
internal sealed class XamlRMetrics
{
    public XamlRMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create(XamlRDiagnostics.MeterName);
        Events = meter.CreateCounter<long>("xamlr.events", description: "Client events handled.");
        EventDuration = meter.CreateHistogram<double>("xamlr.event.duration", unit: "ms", description: "Event handling time.");
        Replays = meter.CreateCounter<long>("xamlr.events.replayed", description: "Events answered from the idempotency cache.");
        Renders = meter.CreateCounter<long>("xamlr.renders", description: "Screens rendered (ShowScreen sent).");
        Updates = meter.CreateCounter<long>("xamlr.updates", description: "UpdateValues messages produced.");
        Pushes = meter.CreateCounter<long>("xamlr.pushes", description: "Messages pushed over SignalR outside a request.");
        Errors = meter.CreateCounter<long>("xamlr.errors", description: "ErrorMessage responses by code.");
        SessionsCreated = meter.CreateCounter<long>("xamlr.sessions.created", description: "Sessions created by hello.");
        RateLimited = meter.CreateCounter<long>("xamlr.rate_limited", description: "Requests rejected by rate limiting.");
    }

    public Counter<long> Events { get; }

    public Histogram<double> EventDuration { get; }

    public Counter<long> Replays { get; }

    public Counter<long> Renders { get; }

    public Counter<long> Updates { get; }

    public Counter<long> Pushes { get; }

    public Counter<long> Errors { get; }

    public Counter<long> SessionsCreated { get; }

    public Counter<long> RateLimited { get; }
}

/// <summary>
/// Fixed-window limiters: all requests per remote address (always applied, because the session header is chosen by the client),
/// events per session, and hello/resume per remote address.
/// </summary>
internal sealed class XamlRRateLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string>? _events;
    private readonly PartitionedRateLimiter<string>? _hello;
    private readonly PartitionedRateLimiter<string>? _address;
    private readonly XamlRMetrics _metrics;

    public XamlRRateLimiter(IOptions<XamlROptions> options, XamlRMetrics metrics)
    {
        _metrics = metrics;
        var o = options.Value.RateLimit;
        if (!o.Enabled)
        {
            return;
        }

        _events = Create(o.EventPermitLimit, o.Window);
        _hello = Create(o.HelloPermitLimit, o.Window);
        _address = Create(o.RequestPermitLimitPerAddress, o.Window);
    }

    public bool TryAcquireEvent(string key) => TryAcquire(_events, key, "event");

    public bool TryAcquireHello(string key) => TryAcquire(_hello, key, "hello");

    /// <summary>The per-remote-address budget every XamlR request (HTTP and hub) draws from.</summary>
    public bool TryAcquireAddress(string remote) => TryAcquire(_address, remote, "address");

    /// <summary>
    /// Per-address limit first, then the per-session event limit keyed on <paramref name="sessionKey"/> (the remote address when
    /// empty). Used for events, data loads and uploads over HTTP and for hub events.
    /// </summary>
    public bool TryAcquireSessionRequest(string remote, string? sessionKey) =>
        TryAcquireAddress(remote) && TryAcquireEvent(string.IsNullOrEmpty(sessionKey) ? remote : sessionKey);

    /// <summary>Per-address limit, then the hello limit of that address. Used for hello and hub resume.</summary>
    public bool TryAcquireHelloRequest(string remote) => TryAcquireAddress(remote) && TryAcquireHello(remote);

    public void Dispose()
    {
        _events?.Dispose();
        _hello?.Dispose();
        _address?.Dispose();
    }

    private bool TryAcquire(PartitionedRateLimiter<string>? limiter, string key, string kind)
    {
        if (limiter is null)
        {
            return true;
        }

        using var lease = limiter.AttemptAcquire(key);
        if (!lease.IsAcquired)
        {
            _metrics.RateLimited.Add(1, new KeyValuePair<string, object?>("xamlr.kind", kind));
        }

        return lease.IsAcquired;
    }

    private static PartitionedRateLimiter<string> Create(int permits, TimeSpan window) =>
        PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, permits),
            Window = window,
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
}
