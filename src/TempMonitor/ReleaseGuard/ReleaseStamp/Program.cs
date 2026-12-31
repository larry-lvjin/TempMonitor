using System.Globalization;
using ProjectReleaseGuard;

const int ValidityDays = 360;
const int ValidityMinutes = ValidityDays * 24 * 60; // 518,400 minutes

NetworkUtcSample? sample;
try
{
    sample = PublicHttpsUtcClock.Shared.GetUtc();
}
catch
{
    sample = null;
}

if (sample is null)
{
    Console.Error.WriteLine("[ReleaseStamp] ERROR: public HTTPS UTC unavailable; formal publish aborted (no local-clock fallback).");
    return 1;
}

var releaseUtc = sample.Value.EarliestUtc.ToUniversalTime();
var expiresAtUtc = releaseUtc.AddMinutes(ValidityMinutes);

Console.Out.WriteLine(releaseUtc.ToString("O", CultureInfo.InvariantCulture));
Console.Out.WriteLine(expiresAtUtc.ToString("O", CultureInfo.InvariantCulture));
Console.Out.WriteLine($"[ReleaseStamp] Source={sample.Value.SourceName} FormalReleaseUtc={releaseUtc:O} ExpiresAtUtc={expiresAtUtc:O}");
return 0;
