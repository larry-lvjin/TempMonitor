#nullable enable
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ProjectReleaseGuard;

/// <summary>
/// Validates the fixed 360-day release window against public HTTPS UTC before the main window
/// opens, and enforces the single-run 72-hour monotonic limit with safe shutdown hooks and
/// native Win32 power suspend/resume notifications (powrprof.dll).
/// </summary>
internal static class ReleaseStartupGate
{
    public const int ValidityDays = 360;
    public const int ValidityMinutes = ValidityDays * 24 * 60; // 518,400 minutes
    internal const string FormalReleaseUtcKey = "FormalReleaseUtc";
    internal const string ExpiresAtUtcKey = "ExpiresAtUtc";

    private static SessionRuntimeGuard? _guard;
    private static Action? _shutdownHandler;
    private static Func<CancellationToken, Task>? _asyncShutdownHandler;
    private static Action? _uiExitHandler;
    private static volatile bool _sessionExpired;
    private static PowerNotificationRegistration? _powerReg;
    internal static readonly TimeSpan SafeShutdownTimeout = TimeSpan.FromSeconds(30);

    public static bool IsSessionExpired => _sessionExpired || (_guard?.IsExpired ?? false);

    public static void AuthorizeOrExit(Assembly applicationAssembly)
    {
        try
        {
            if (TryAuthorizeStartup(applicationAssembly, PublicHttpsUtcClock.Shared, CancellationToken.None))
                return;
        }
        catch
        {
            // Silent failure: no UI or prompt on startup authorization failure.
        }

        Environment.Exit(0);
    }

    internal static bool TryAuthorizeStartup(
        Assembly applicationAssembly,
        ITrustedUtcClock clock,
        CancellationToken cancellationToken = default,
        Action? onSessionExpired = null,
        bool exitOnExpiry = true,
        IMonotonicClock? monotonic = null)
    {
        ArgumentNullException.ThrowIfNull(applicationAssembly);
        ArgumentNullException.ThrowIfNull(clock);

        try
        {
            if (!ReleaseWindow.TryRead(applicationAssembly, out var window))
                return false;

            var nowUtc = clock.GetUtc(cancellationToken);
            if (nowUtc is null || !window.Contains(nowUtc.Value))
                return false;

            StartRuntimeGuard(window, nowUtc.Value, clock, onSessionExpired, exitOnExpiry, monotonic);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void RegisterUiGracefulExitHandler(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        _uiExitHandler = handler;
    }

    public static void RegisterSessionExpiredHandler(Action handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        while (true)
        {
            var current = _shutdownHandler;
            Action combined = current is null ? handler : () => { current(); handler(); };
            if (ReferenceEquals(Interlocked.CompareExchange(ref _shutdownHandler, combined, current), current))
                break;
        }

        if (_sessionExpired)
        {
            try { handler(); } catch { }
        }
    }

    public static void RegisterAsyncSessionExpiredHandler(Func<CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        while (true)
        {
            var current = _asyncShutdownHandler;
            Func<CancellationToken, Task> combined = current is null
                ? handler
                : async ct =>
                {
                    try { await current(ct).ConfigureAwait(false); } catch { }
                    await handler(ct).ConfigureAwait(false);
                };
            if (ReferenceEquals(Interlocked.CompareExchange(ref _asyncShutdownHandler, combined, current), current))
                break;
        }

        if (_sessionExpired)
        {
            _ = Task.Run(async () =>
            {
                using var cts = new CancellationTokenSource(SafeShutdownTimeout);
                try { await handler(cts.Token).ConfigureAwait(false); } catch { }
            });
        }
    }

    internal static void ResetForTests()
    {
        _powerReg?.Dispose();
        _powerReg = null;
        _guard?.Dispose();
        _guard = null;
        _shutdownHandler = null;
        _asyncShutdownHandler = null;
        _uiExitHandler = null;
        _sessionExpired = false;
    }

    internal static void TriggerSuspendForTests() => _guard?.OnSystemSuspend();

    internal static bool TriggerResumeForTests() => _guard?.OnSystemResume() ?? false;

    internal static bool TriggerMonotonicCheckForTests() => _guard?.CheckMonotonicLimit() ?? false;

    public static TimeSpan? GetRemainingSessionTime() => _guard?.GetRemaining();

    private static void StartRuntimeGuard(
        ReleaseWindow window,
        NetworkUtcSample sample,
        ITrustedUtcClock clock,
        Action? onSessionExpired,
        bool exitOnExpiry,
        IMonotonicClock? monotonic)
    {
        _sessionExpired = false;

        void Shutdown()
        {
            _sessionExpired = true;
            try { onSessionExpired?.Invoke(); } catch { }
            try { _shutdownHandler?.Invoke(); } catch { }

            var asyncHandler = _asyncShutdownHandler;
            if (asyncHandler is not null)
            {
                try
                {
                    using var cleanupCts = new CancellationTokenSource(SafeShutdownTimeout);
                    asyncHandler(cleanupCts.Token).Wait(SafeShutdownTimeout);
                }
                catch
                {
                    // Bound cleanup wait so stuck I/O cannot block silent shutdown indefinitely.
                }
            }

            if (!exitOnExpiry)
                return;

            try { _uiExitHandler?.Invoke(); } catch { }
            Environment.Exit(0);
        }

        var guard = new SessionRuntimeGuard(window, sample, clock, Shutdown, monotonic);
        _powerReg?.Dispose();
        _powerReg = null;
        _guard?.Dispose();
        _guard = guard;

        if (OperatingSystem.IsWindows())
        {
            _powerReg = PowerNotificationRegistration.TryRegister(
                onSuspend: () => guard.OnSystemSuspend(),
                onResume: () => _ = Task.Run(() => guard.OnSystemResume()));
        }

        guard.StartMonitoring();
    }

    /// <summary>
    /// Native Win32 suspend/resume listener using PowerRegisterSuspendResumeNotification (powrprof.dll).
    /// Works reliably in WinUI 3 unpackaged single-file apps without WinForms/WPF message pump dependencies.
    /// </summary>
    private sealed class PowerNotificationRegistration : IDisposable
    {
        private const uint DEVICE_NOTIFY_CALLBACK = 2;
        private const uint PBT_APMSUSPEND = 0x0004;
        private const uint PBT_APMRESUMESUSPEND = 0x0007;
        private const uint PBT_APMRESUMEAUTOMATIC = 0x0012;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
        {
            public DeviceNotifyCallbackRoutine Callback;
            public IntPtr Context;
        }

        [DllImport("powrprof.dll", SetLastError = false)]
        private static extern uint PowerRegisterSuspendResumeNotification(
            uint flags,
            ref DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS recipient,
            out IntPtr registrationHandle);

        [DllImport("powrprof.dll", SetLastError = false)]
        private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

        private readonly DeviceNotifyCallbackRoutine _pinnedCallback;
        private IntPtr _handle;

        private PowerNotificationRegistration(DeviceNotifyCallbackRoutine callback, IntPtr handle)
        {
            _pinnedCallback = callback;
            _handle = handle;
        }

        public static PowerNotificationRegistration? TryRegister(Action onSuspend, Action onResume)
        {
            try
            {
                DeviceNotifyCallbackRoutine cb = (_, type, _) =>
                {
                    if (type == PBT_APMSUSPEND)
                    {
                        try { onSuspend(); } catch { }
                    }
                    else if (type is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
                    {
                        try { onResume(); } catch { }
                    }
                    return 0;
                };

                var param = new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
                {
                    Callback = cb,
                    Context = IntPtr.Zero
                };

                uint status = PowerRegisterSuspendResumeNotification(DEVICE_NOTIFY_CALLBACK, ref param, out IntPtr handle);
                if (status == 0 && handle != IntPtr.Zero)
                    return new PowerNotificationRegistration(cb, handle);
            }
            catch
            {
                // Monotonic timer still enforces the limit if power notifications are unavailable.
            }
            return null;
        }

        public void Dispose()
        {
            var h = Interlocked.Exchange(ref _handle, IntPtr.Zero);
            if (h != IntPtr.Zero)
            {
                try { PowerUnregisterSuspendResumeNotification(h); } catch { }
            }
            GC.KeepAlive(_pinnedCallback);
        }
    }
}

internal readonly record struct ReleaseWindow(DateTimeOffset FormalReleaseUtc, DateTimeOffset ExpiresAtUtc)
{
    internal bool IsValidWindow =>
        ExpiresAtUtc == FormalReleaseUtc.AddMinutes(ReleaseStartupGate.ValidityMinutes);

    internal bool Contains(DateTimeOffset nowUtc) =>
        IsValidWindow &&
        nowUtc >= FormalReleaseUtc &&
        nowUtc < ExpiresAtUtc;

    internal bool Contains(NetworkUtcSample sample) =>
        IsValidWindow &&
        sample.LatestUtc >= FormalReleaseUtc &&
        sample.EarliestUtc < ExpiresAtUtc &&
        sample.LatestUtc < ExpiresAtUtc;

    internal static bool TryRead(Assembly applicationAssembly, out ReleaseWindow window)
    {
        window = default;
        try
        {
            var metadata = applicationAssembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
            string? releaseRaw = metadata.SingleOrDefault(x => x.Key == ReleaseStartupGate.FormalReleaseUtcKey)?.Value;
            string? expiresRaw = metadata.SingleOrDefault(x => x.Key == ReleaseStartupGate.ExpiresAtUtcKey)?.Value;
            return TryParse(releaseRaw, expiresRaw, out window);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryParse(string? releaseRaw, string? expiresRaw, out ReleaseWindow window)
    {
        window = default;
        if (!TryParseUtc(releaseRaw, out var releaseUtc) ||
            !TryParseUtc(expiresRaw, out var expiresUtc))
            return false;

        try
        {
            if (expiresUtc != releaseUtc.AddMinutes(ReleaseStartupGate.ValidityMinutes))
                return false;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        window = new ReleaseWindow(releaseUtc, expiresUtc);
        return true;
    }

    private static bool TryParseUtc(string? raw, out DateTimeOffset utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(raw) ||
            !(raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
              raw.EndsWith("+00:00", StringComparison.Ordinal)))
            return false;

        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out utc) &&
            utc.Offset == TimeSpan.Zero;
    }
}
