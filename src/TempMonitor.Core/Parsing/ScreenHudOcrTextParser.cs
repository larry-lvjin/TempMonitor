using System.Globalization;
using System.Text.RegularExpressions;

namespace TempMonitor.Core.Parsing;

public sealed class ScreenHudTemperatures
{
    public double? CenterTempC { get; init; }
    public double? MaxTempC { get; init; }
    public double? MinTempC { get; init; }
    public double? Emissivity { get; init; }
    public double? BackgroundTempC { get; init; }
    public double? TransmissionPercent { get; init; }
    public string RawOcrText { get; init; } = string.Empty;

    public bool HasAnyTemperature => CenterTempC.HasValue || MaxTempC.HasValue || MinTempC.HasValue;
}

/// <summary>
/// Parses Fluke TiS55+ LCD screen HUD text recognized by OCR (supports Chinese and English UI).
/// Example TiS55+ screen text: "27.6 °C", "最大 29.4", "最小 23.4", "E: 0.95", "BG: 22°C", "T: 100%".
/// </summary>
public static partial class ScreenHudOcrTextParser
{
    [GeneratedRegex(@"(?<!\d)(-?\d{1,3}(?:[.,]\d)?)\s*°\s*[CF]?", RegexOptions.IgnoreCase)]
    private static partial Regex DegreeTempRegex();

    [GeneratedRegex(@"(?:最大|最高|MAX)\s*[:：]?\s*(-?\d{1,3}(?:[.,]\d)?)", RegexOptions.IgnoreCase)]
    private static partial Regex MaxTempRegex();

    [GeneratedRegex(@"(?:最小|最低|MIN)\s*[:：]?\s*(-?\d{1,3}(?:[.,]\d)?)", RegexOptions.IgnoreCase)]
    private static partial Regex MinTempRegex();

    [GeneratedRegex(@"(?:E|发射率)\s*[:：]?\s*(0[.,]\d{1,2}|1[.,]0{1,2})", RegexOptions.IgnoreCase)]
    private static partial Regex EmissivityRegex();

    [GeneratedRegex(@"(?:BG|背景)\s*[:：]?\s*(-?\d{1,3}(?:[.,]\d)?)", RegexOptions.IgnoreCase)]
    private static partial Regex BgTempRegex();

    [GeneratedRegex(@"(?:T|透过率)\s*[:：]?\s*(\d{1,3}(?:[.,]\d)?)\s*%", RegexOptions.IgnoreCase)]
    private static partial Regex TransRegex();

    public static ScreenHudTemperatures Parse(string ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText))
        {
            return new ScreenHudTemperatures { RawOcrText = string.Empty };
        }

        // Normalize common OCR quirks on LCD displays
        string normalized = ocrText
            .Replace('℃', '°')
            .Replace("。C", "°C", StringComparison.OrdinalIgnoreCase)
            .Replace("oC", "°C", StringComparison.OrdinalIgnoreCase)
            .Replace('\r', '\n');

        double? maxTemp = TryMatchDouble(MaxTempRegex(), normalized);
        double? minTemp = TryMatchDouble(MinTempRegex(), normalized);
        double? emissivity = TryMatchDouble(EmissivityRegex(), normalized);
        double? bgTemp = TryMatchDouble(BgTempRegex(), normalized);
        double? trans = TryMatchDouble(TransRegex(), normalized);

        // Center spot temperature is typically shown at the top banner with °C (exclude BG: xx°C)
        double? centerTemp = null;
        string withoutBg = BgTempRegex().Replace(normalized, " ");
        foreach (Match m in DegreeTempRegex().Matches(withoutBg))
        {
            if (TryParseInvariant(m.Groups[1].Value, out double val) && val is >= -40.0 and <= 650.0)
            {
                centerTemp = val;
                break;
            }
        }

        return new ScreenHudTemperatures
        {
            CenterTempC = centerTemp,
            MaxTempC = maxTemp,
            MinTempC = minTemp,
            Emissivity = emissivity,
            BackgroundTempC = bgTemp,
            TransmissionPercent = trans,
            RawOcrText = ocrText.Trim()
        };
    }

    private static double? TryMatchDouble(Regex regex, string input)
    {
        var m = regex.Match(input);
        if (!m.Success) return null;
        return TryParseInvariant(m.Groups[1].Value, out double val) ? val : null;
    }

    private static bool TryParseInvariant(string raw, out double value)
    {
        return double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
