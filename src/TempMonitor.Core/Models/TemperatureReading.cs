namespace TempMonitor.Core.Models;

public sealed class TemperatureReading
{
    public int Index { get; set; }
    public DateTime SampledAt { get; set; }
    public DateTime? CameraCaptureTime { get; set; }

    public double? CenterTempC { get; set; }
    public double? MaxTempC { get; set; }
    public double? MinTempC { get; set; }
    public double? AvgTempC { get; set; }

    public double Emissivity { get; set; } = 0.95;
    public double BackgroundTempC { get; set; } = 22.0;
    public double TransmissionPercent { get; set; } = 100.0;

    // CMW500 LTE RRC connection state
    public string Cmw500RrcRaw { get; set; } = "IDLE";
    public bool Cmw500Connected { get; set; }
    public string Cmw500StatusText => Cmw500Connected ? "连接" : "断开";

    public string SourceFile { get; set; } = string.Empty;
    public string ParseMethod { get; set; } = string.Empty;
    public string CameraModel { get; set; } = "Fluke TiS55+";
    public string CameraSerial { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;

    public byte[]? ThumbnailJpegBytes { get; set; }

    public string MaxTempText => MaxTempC.HasValue ? $"{MaxTempC.Value:F1}" : "--";
    public string MinTempText => MinTempC.HasValue ? $"{MinTempC.Value:F1}" : "--";
    public double? DeltaTempC => MaxTempC.HasValue && MinTempC.HasValue
        ? Math.Round(MaxTempC.Value - MinTempC.Value, 1)
        : null;
    public string DeltaTempText => DeltaTempC.HasValue ? $"{DeltaTempC.Value:F1}" : "--";
}
