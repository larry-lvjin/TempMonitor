#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ProjectReleaseGuard;

internal interface ITrustedUtcClock
{
    NetworkUtcSample? GetUtc(CancellationToken cancellationToken);
}

internal readonly record struct NetworkUtcSample(
    DateTimeOffset EarliestUtc,
    DateTimeOffset LatestUtc,
    string SourceName);

internal enum StructuredTimeFormat
{
    TaobaoMtopJson,
    SuningCtJson,
    TimeNowUtcJson,
    CloudflareTrace
}

internal sealed record StructuredTimeSource(
    string Name,
    Uri Endpoint,
    StructuredTimeFormat Format);

/// <summary>
/// Reads UTC time from verified public HTTPS structured time APIs:
/// Taobao mtop.common.getTimestamp, Suning ct.do, Cloudflare cdn-cgi/trace, time.now UTC.
/// Keeps default OS TLS certificate validation, disables auto-redirect, rejects Age > 0 cached
/// responses, enforces per-source and overall timeout budgets, and never falls back to local clock
/// or arbitrary HTTP Date headers. Shared by formal-publish stamping and runtime startup/resume checks.
/// </summary>
internal sealed class PublicHttpsUtcClock : ITrustedUtcClock, IDisposable
{
    internal static readonly TimeSpan OverallTimeout = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan PerSourceTimeout = TimeSpan.FromMilliseconds(2500);

    internal static readonly StructuredTimeSource[] DefaultSources =
    [
        new("Taobao", new Uri("https://acs.m.taobao.com/gw/mtop.common.getTimestamp/"), StructuredTimeFormat.TaobaoMtopJson),
        new("Suning", new Uri("https://f.m.suning.com/api/ct.do"), StructuredTimeFormat.SuningCtJson),
        new("Cloudflare", new Uri("https://www.cloudflare.com/cdn-cgi/trace"), StructuredTimeFormat.CloudflareTrace),
        new("TimeNow", new Uri("https://time.now/developer/api/timezone/Etc/UTC"), StructuredTimeFormat.TimeNowUtcJson),
    ];

    internal static PublicHttpsUtcClock Shared { get; } = new(
        new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ConnectTimeout = PerSourceTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        },
        DefaultSources,
        disposeHandler: true);

    private readonly HttpClient _http;
    private readonly StructuredTimeSource[] _sources;
    private readonly TimeSpan _overallTimeout;
    private readonly TimeSpan _perSourceTimeout;

    internal PublicHttpsUtcClock(
        HttpMessageHandler handler,
        StructuredTimeSource[] sources,
        bool disposeHandler,
        TimeSpan? overallTimeout = null,
        TimeSpan? perSourceTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (sources is null || sources.Length == 0 || sources.Any(s => s.Endpoint.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("At least one HTTPS structured time source is required.", nameof(sources));

        _sources = sources;
        _overallTimeout = overallTimeout ?? OverallTimeout;
        _perSourceTimeout = perSourceTimeout ?? PerSourceTimeout;
        if (_overallTimeout <= TimeSpan.Zero || _perSourceTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(overallTimeout));

        _http = new HttpClient(handler, disposeHandler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("TempMonitor-TimeSync/1.0");
    }

    public NetworkUtcSample? GetUtc(CancellationToken cancellationToken = default)
    {
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        overall.CancelAfter(_overallTimeout);

        foreach (var source in _sources)
        {
            if (overall.IsCancellationRequested)
                break;

            using var perSource = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
            perSource.CancelAfter(_perSourceTimeout);

            var sample = Query(source, perSource.Token);
            if (sample.HasValue)
                return sample;
        }

        return null;
    }

    private NetworkUtcSample? Query(StructuredTimeSource source, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source.Endpoint);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
            request.Headers.Pragma.ParseAdd("no-cache");

            long started = Stopwatch.GetTimestamp();
            using var response = _http.Send(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            if (response.Headers.Age is { } age && age > TimeSpan.Zero)
                return null;

            string body = response.Content.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            if (!TryParseBody(source.Format, body, out var parsedUtc) || !IsPlausibleUtc(parsedUtc))
                return null;

            var elapsed = Stopwatch.GetElapsedTime(started);
            return new NetworkUtcSample(parsedUtc, parsedUtc.Add(elapsed), source.Name);
        }
        catch
        {
            return null;
        }
    }

    internal static bool TryParseBody(StructuredTimeFormat format, string body, out DateTimeOffset utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(body))
            return false;

        try
        {
            return format switch
            {
                StructuredTimeFormat.TaobaoMtopJson => TryParseTaobao(body, out utc),
                StructuredTimeFormat.SuningCtJson => TryParseSuning(body, out utc),
                StructuredTimeFormat.TimeNowUtcJson => TryParseTimeNow(body, out utc),
                StructuredTimeFormat.CloudflareTrace => TryParseCloudflareTrace(body, out utc),
                _ => false
            };
        }
        catch
        {
            return false;
        }
    }

    private static bool TryParseTaobao(string body, out DateTimeOffset utc)
    {
        utc = default;
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("t", out var t) ||
            !TryReadInt64(t, out long ms))
            return false;
        utc = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    private static bool TryParseSuning(string body, out DateTimeOffset utc)
    {
        utc = default;
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("currentTime", out var ct) ||
            !TryReadInt64(ct, out long ms))
            return false;
        utc = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return true;
    }

    private static bool TryParseTimeNow(string body, out DateTimeOffset utc)
    {
        utc = default;
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("datetime", out var dt) && dt.ValueKind == JsonValueKind.String)
        {
            string? raw = dt.GetString();
            if (!string.IsNullOrWhiteSpace(raw) &&
                (raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || raw.EndsWith("+00:00", StringComparison.Ordinal)) &&
                DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) &&
                parsed.Offset == TimeSpan.Zero)
            {
                utc = parsed;
                return true;
            }
        }
        return false;
    }

    private static bool TryParseCloudflareTrace(string body, out DateTimeOffset utc)
    {
        utc = default;
        foreach (string line in body.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith("ts=", StringComparison.Ordinal))
                continue;
            if (!double.TryParse(line[3..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
                !double.IsFinite(seconds))
                return false;
            utc = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(seconds * 1000.0));
            return true;
        }
        return false;
    }

    private static bool TryReadInt64(JsonElement element, out long value)
    {
        value = 0;
        if (element.ValueKind == JsonValueKind.Number)
            return element.TryGetInt64(out value);
        if (element.ValueKind == JsonValueKind.String)
            return long.TryParse(element.GetString()?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        return false;
    }

    private static bool IsPlausibleUtc(DateTimeOffset utc) =>
        utc.Year >= 2020 && utc.Year <= 2100 && utc.Offset == TimeSpan.Zero;

    public void Dispose() => _http.Dispose();
}
