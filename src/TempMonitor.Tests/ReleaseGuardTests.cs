using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using ProjectReleaseGuard;
using Xunit;

namespace TempMonitor.Tests;

public sealed class ReleaseGuardTests : IDisposable
{
    private static readonly DateTimeOffset BaseReleaseUtc = new(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset BaseExpiresUtc = BaseReleaseUtc.AddDays(360);

    public void Dispose()
    {
        ReleaseStartupGate.ResetForTests();
    }

    // ── 1. 360-day boundary tests ─────────────────────────────────────────

    [Fact]
    public void ReleaseWindow_360DayBoundaries_EnforcedStrictly()
    {
        Assert.Equal(360, ReleaseStartupGate.ValidityDays);
        Assert.Equal(518_400, ReleaseStartupGate.ValidityMinutes);

        bool parsed = ReleaseWindow.TryParse(
            BaseReleaseUtc.ToString("O"),
            BaseExpiresUtc.ToString("O"),
            out var window);

        Assert.True(parsed);
        Assert.False(window.Contains(BaseReleaseUtc.AddSeconds(-1)));         // Before release
        Assert.True(window.Contains(BaseReleaseUtc));                         // Exact release start
        Assert.True(window.Contains(BaseExpiresUtc.AddMilliseconds(-1)));     // Just before 360d expiry
        Assert.False(window.Contains(BaseExpiresUtc));                        // Exact 360d expiry (half-open)
        Assert.False(window.Contains(BaseExpiresUtc.AddSeconds(1)));          // After 360d expiry
    }

    [Fact]
    public void ReleaseWindow_RejectsTamperedOrNon360DayExpiry()
    {
        // 361 days instead of 360 days must be rejected
        Assert.False(ReleaseWindow.TryParse(
            BaseReleaseUtc.ToString("O"),
            BaseReleaseUtc.AddDays(361).ToString("O"),
            out _));

        // Missing UTC marker must be rejected
        Assert.False(ReleaseWindow.TryParse(
            "2026-12-30T08:00:00",
            "2027-12-25T08:00:00",
            out _));
    }

    // ── 2. 72-hour monotonic single-run limit (immune to system date) ────

    [Fact]
    public void SessionRuntimeGuard_Enforces72HourMonotonicLimit_WithoutSystemClock()
    {
        var window = new ReleaseWindow(BaseReleaseUtc, BaseExpiresUtc);
        var startSample = new NetworkUtcSample(BaseReleaseUtc.AddDays(1), BaseReleaseUtc.AddDays(1), "Test");
        var fakeClock = new FakeUtcClock(startSample);
        var mono = new FakeMonotonicClock();
        bool expiredFired = false;

        using var guard = new SessionRuntimeGuard(window, startSample, fakeClock, () => expiredFired = true, mono);

        Assert.Equal(TimeSpan.FromHours(72), guard.AllowedRunDuration);
        Assert.False(guard.IsExpired);

        // Advance monotonic clock to 71h 59m 59s -> still valid
        mono.Advance(TimeSpan.FromHours(72) - TimeSpan.FromSeconds(1));
        Assert.True(guard.CheckMonotonicLimit());
        Assert.False(expiredFired);
        Assert.Equal(TimeSpan.FromSeconds(1), guard.GetRemaining());

        // Advance 1 more second -> reaches 72h -> expires immediately (no system date consulted)
        mono.Advance(TimeSpan.FromSeconds(1));
        Assert.False(guard.CheckMonotonicLimit());
        Assert.True(guard.IsExpired);
        Assert.True(expiredFired);
        Assert.Equal(TimeSpan.Zero, guard.GetRemaining());
    }

    // ── 3. Convergence when approaching 360-day deadline ──────────────────

    [Fact]
    public void SessionRuntimeGuard_ConvergesToRemainingTime_WhenNear360DayExpiry()
    {
        var window = new ReleaseWindow(BaseReleaseUtc, BaseExpiresUtc);
        var tenHoursBeforeExpiry = BaseExpiresUtc.AddHours(-10);
        var startSample = new NetworkUtcSample(tenHoursBeforeExpiry, tenHoursBeforeExpiry, "Test");
        var fakeClock = new FakeUtcClock(startSample);
        var mono = new FakeMonotonicClock();
        bool expiredFired = false;

        using var guard = new SessionRuntimeGuard(window, startSample, fakeClock, () => expiredFired = true, mono);

        Assert.Equal(TimeSpan.FromHours(10), guard.AllowedRunDuration);

        mono.Advance(TimeSpan.FromHours(9));
        Assert.True(guard.CheckMonotonicLimit());
        Assert.Equal(TimeSpan.FromHours(1), guard.GetRemaining());

        mono.Advance(TimeSpan.FromHours(1));
        Assert.False(guard.CheckMonotonicLimit());
        Assert.True(guard.IsExpired);
        Assert.True(expiredFired);
    }

    // ── 4. System sleep/hibernate & wake does NOT reset 72 hours ──────────

    [Fact]
    public void SessionRuntimeGuard_SleepTimeCountsToward72Hours_DoesNotResetOnResume()
    {
        var window = new ReleaseWindow(BaseReleaseUtc, BaseExpiresUtc);
        var t0 = BaseReleaseUtc.AddDays(5);
        var fakeClock = new FakeUtcClock(new NetworkUtcSample(t0, t0, "Test"));
        var mono = new FakeMonotonicClock();
        bool expiredFired = false;

        using var guard = new SessionRuntimeGuard(window, new NetworkUtcSample(t0, t0, "Test"), fakeClock, () => expiredFired = true, mono);

        // Run 10 hours before sleeping
        mono.Advance(TimeSpan.FromHours(10));
        guard.OnSystemSuspend();

        // System sleeps 60 real hours (even if monotonic clock froze during hibernation!)
        var tAfterWake = t0.AddHours(70);
        fakeClock.NextSample = new NetworkUtcSample(tAfterWake, tAfterWake, "Test");

        Assert.True(guard.OnSystemResume());
        Assert.False(expiredFired);
        // Must have only 2 hours remaining, NEVER reset to 72 hours
        Assert.Equal(TimeSpan.FromHours(2), guard.GetRemaining());

        // Advance 2 more hours -> expires
        mono.Advance(TimeSpan.FromHours(2));
        Assert.False(guard.CheckMonotonicLimit());
        Assert.True(guard.IsExpired);
        Assert.True(expiredFired);
    }

    [Fact]
    public void SessionRuntimeGuard_SleepExceeding72Hours_OrOfflineResume_ExpiresImmediately()
    {
        var window = new ReleaseWindow(BaseReleaseUtc, BaseExpiresUtc);
        var t0 = BaseReleaseUtc.AddDays(5);

        // Case A: Sleep pushes total elapsed past 72h
        var clockA = new FakeUtcClock(new NetworkUtcSample(t0, t0, "Test"));
        var monoA = new FakeMonotonicClock();
        bool firedA = false;
        using var guardA = new SessionRuntimeGuard(window, new NetworkUtcSample(t0, t0, "Test"), clockA, () => firedA = true, monoA);
        monoA.Advance(TimeSpan.FromHours(5));
        guardA.OnSystemSuspend();
        clockA.NextSample = new NetworkUtcSample(t0.AddHours(73), t0.AddHours(73), "Test");
        Assert.False(guardA.OnSystemResume());
        Assert.True(guardA.IsExpired);
        Assert.True(firedA);

        // Case B: Offline on resume (cannot confirm sleep duration) -> must expire
        var clockB = new FakeUtcClock(null);
        var monoB = new FakeMonotonicClock();
        bool firedB = false;
        using var guardB = new SessionRuntimeGuard(window, new NetworkUtcSample(t0, t0, "Test"), clockB, () => firedB = true, monoB);
        guardB.OnSystemSuspend();
        Assert.False(guardB.OnSystemResume());
        Assert.True(guardB.IsExpired);
        Assert.True(firedB);

        // Case C: Clock rollback detected on resume -> must expire
        var clockC = new FakeUtcClock(new NetworkUtcSample(t0.AddMinutes(-2), t0.AddMinutes(-2), "Test"));
        var monoC = new FakeMonotonicClock();
        bool firedC = false;
        using var guardC = new SessionRuntimeGuard(window, new NetworkUtcSample(t0, t0, "Test"), clockC, () => firedC = true, monoC);
        guardC.OnSystemSuspend();
        Assert.False(guardC.OnSystemResume());
        Assert.True(guardC.IsExpired);
        Assert.True(firedC);
    }

    // ── 5. Offline silent failure & startup gate with safe shutdown hook ──

    [Fact]
    public void ReleaseStartupGate_OfflineOrExpired_ReturnsFalseSilently()
    {
        var asm = CreateDynamicStampedAssembly(BaseReleaseUtc, BaseExpiresUtc);

        // Offline clock returns null -> denied silently (no exception)
        bool offlineOk = ReleaseStartupGate.TryAuthorizeStartup(
            asm, new FakeUtcClock(null), CancellationToken.None, exitOnExpiry: false);
        Assert.False(offlineOk);

        // Expired clock -> denied silently
        var afterExpiry = BaseExpiresUtc.AddMinutes(1);
        bool expiredOk = ReleaseStartupGate.TryAuthorizeStartup(
            asm,
            new FakeUtcClock(new NetworkUtcSample(afterExpiry, afterExpiry, "Test")),
            CancellationToken.None,
            exitOnExpiry: false);
        Assert.False(expiredOk);
    }

    [Fact]
    public void ReleaseStartupGate_ValidStartup_RunsAsyncSafeCleanupOnExpiry()
    {
        var asm = CreateDynamicStampedAssembly(BaseReleaseUtc, BaseExpiresUtc);
        var t0 = BaseReleaseUtc.AddDays(10);
        var mono = new FakeMonotonicClock();
        bool cleanupFinished = false;

        bool ok = ReleaseStartupGate.TryAuthorizeStartup(
            asm,
            new FakeUtcClock(new NetworkUtcSample(t0, t0, "Test")),
            CancellationToken.None,
            exitOnExpiry: false,
            monotonic: mono);

        Assert.True(ok);
        Assert.False(ReleaseStartupGate.IsSessionExpired);

        ReleaseStartupGate.RegisterAsyncSessionExpiredHandler(async ct =>
        {
            await Task.Delay(30, ct);
            cleanupFinished = true;
        });

        mono.Advance(TimeSpan.FromHours(72));
        Assert.False(ReleaseStartupGate.TriggerMonotonicCheckForTests());
        Assert.True(ReleaseStartupGate.IsSessionExpired);
        Assert.True(cleanupFinished);
    }

    // ── 6. Public HTTPS structured time parsing & cache/redirect rejection ─

    [Fact]
    public void PublicHttpsUtcClock_ParsesAllFourStructuredFormats()
    {
        Assert.True(PublicHttpsUtcClock.TryParseBody(
            StructuredTimeFormat.TaobaoMtopJson,
            """{"api":"mtop.common.getTimestamp","data":{"t":"1798617600000"}}""",
            out var t1));
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), t1);

        Assert.True(PublicHttpsUtcClock.TryParseBody(
            StructuredTimeFormat.SuningCtJson,
            """{"sysTime2":"2026-12-30 16:00:00","currentTime":1798617600000}""",
            out var t2));
        Assert.Equal(t1, t2);

        Assert.True(PublicHttpsUtcClock.TryParseBody(
            StructuredTimeFormat.CloudflareTrace,
            "fl=123\nh=www.cloudflare.com\nts=1798617600.456\n",
            out var t3));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1798617600456), t3);

        Assert.True(PublicHttpsUtcClock.TryParseBody(
            StructuredTimeFormat.TimeNowUtcJson,
            """{"datetime":"2026-12-30T08:00:00Z"}""",
            out var t4));
        Assert.Equal(t1, t4);
    }

    [Fact]
    public void PublicHttpsUtcClock_RejectsCachedAgeAndRedirects_FallsBackToNextValidSource()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            if (req.RequestUri!.Host.Contains("taobao"))
            {
                // Cached response with Age > 0 must be rejected
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"data":{"t":"1798617600000"}}""", Encoding.UTF8, "application/json")
                };
                resp.Headers.Age = TimeSpan.FromSeconds(5);
                return resp;
            }
            if (req.RequestUri!.Host.Contains("suning"))
            {
                // Redirect 302 must be rejected
                return new HttpResponseMessage(HttpStatusCode.Found);
            }
            // Third source (Cloudflare) succeeds cleanly
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("ts=1798617600.000\n", Encoding.UTF8, "text/plain")
            };
        });

        using var clock = new PublicHttpsUtcClock(
            handler,
            PublicHttpsUtcClock.DefaultSources,
            disposeHandler: true,
            overallTimeout: TimeSpan.FromSeconds(4),
            perSourceTimeout: TimeSpan.FromSeconds(1));

        var sample = clock.GetUtc();
        Assert.NotNull(sample);
        Assert.Equal("Cloudflare", sample.Value.SourceName);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), sample.Value.EarliestUtc);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private sealed class FakeUtcClock(NetworkUtcSample? sample) : ITrustedUtcClock
    {
        public NetworkUtcSample? NextSample { get; set; } = sample;
        public NetworkUtcSample? GetUtc(CancellationToken cancellationToken) => NextSample;
    }

    private sealed class FakeMonotonicClock : IMonotonicClock
    {
        private TimeSpan _elapsed = TimeSpan.Zero;
        public TimeSpan GetElapsed() => _elapsed;
        public void Advance(TimeSpan delta) => _elapsed += delta;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static Assembly CreateDynamicStampedAssembly(DateTimeOffset releaseUtc, DateTimeOffset expiresUtc)
    {
        var name = new AssemblyName($"ReleaseGuardTestAsm_{Guid.NewGuid():N}");
        var ctor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        var attrs = new[]
        {
            new CustomAttributeBuilder(ctor, [ReleaseStartupGate.FormalReleaseUtcKey, releaseUtc.ToString("O")]),
            new CustomAttributeBuilder(ctor, [ReleaseStartupGate.ExpiresAtUtcKey, expiresUtc.ToString("O")])
        };
        return AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run, attrs);
    }
}
