#nullable enable
using System.Runtime.CompilerServices;

namespace ProjectReleaseGuard;

internal static class ReleaseStartupModuleInitializer
{
    /// <summary>
    /// Runs before WinUI 3 Program.Main / App initialization:
    /// 1) Sets MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY required by WinUI 3 PublishSingleFile self-extract.
    /// 2) Validates the 360-day fixed release window via public HTTPS UTC before any window is created;
    ///    exits silently (exit code 0, zero UI) on offline, timeout, or expiry.
    /// </summary>
    [ModuleInitializer]
    internal static void Initialize()
    {
        Environment.SetEnvironmentVariable("MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY", AppContext.BaseDirectory);
        ReleaseStartupGate.AuthorizeOrExit(typeof(ReleaseStartupModuleInitializer).Assembly);
    }
}
