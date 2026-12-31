using System.Buffers.Binary;
using System.IO.Compression;
using TempMonitor.Core.Models;

namespace TempMonitor.Core.Parsing;

public sealed class Is2ParseOptions
{
    /// <summary>
    /// Empirical LUT zero offset for Fluke TiS55+/TiS75+ CalTempDataRex decoding (default -50 counts).
    /// Can be fine-tuned by comparing against SmartView Classic CSV export.
    /// </summary>
    public int RexZeroOffsetCounts { get; set; } = -50;
}

public sealed class Is2ParseResult
{
    public bool HasRadiometricData { get; init; }
    public string CameraManufacturer { get; init; } = "Fluke";
    public string CameraModel { get; init; } = "TiS55+";
    public string CameraSerial { get; init; } = string.Empty;
    public string FirmwareVersion { get; init; } = string.Empty;
    public int DetectorWidth { get; init; }
    public int DetectorHeight { get; init; }

    public DateTime? CaptureDateTime { get; init; }
    public double Emissivity { get; init; } = 0.95;
    public double BackgroundTempC { get; init; } = 22.0;
    public double Transmission { get; init; } = 1.0;

    public double? CenterTempC { get; init; }
    public double? MaxTempC { get; init; }
    public double? MinTempC { get; init; }
    public double? AvgTempC { get; init; }

    public string PayloadType { get; init; } = string.Empty;
    public string? DiagnosticMessage { get; init; }
    public byte[]? ThumbnailJpegBytes { get; init; }

    public TemperatureReading ToReading(int index, string sourceFile, DateTime sampledAt) => new()
    {
        Index = index,
        SampledAt = sampledAt,
        CameraCaptureTime = CaptureDateTime,
        CenterTempC = CenterTempC,
        MaxTempC = MaxTempC,
        MinTempC = MinTempC,
        AvgTempC = AvgTempC,
        Emissivity = Emissivity,
        BackgroundTempC = BackgroundTempC,
        TransmissionPercent = Math.Round(Transmission * 100.0, 1),
        SourceFile = sourceFile,
        ParseMethod = HasRadiometricData ? $"IS2 ({PayloadType})" : "IS2 (仅元数据/缩略图)",
        CameraModel = string.IsNullOrWhiteSpace(CameraModel) ? "Fluke TiS55+" : CameraModel,
        CameraSerial = CameraSerial,
        Notes = DiagnosticMessage ?? string.Empty,
        ThumbnailJpegBytes = ThumbnailJpegBytes
    };
}

/// <summary>
/// Native C# parser for Fluke .is2 radiometric thermal image files (ZIP + Protobuf).
/// Supports both:
/// 1) CalTempDataRex.gpbenc (Fluke TiS55+ / TiS75+ / PTi120)
/// 2) Images/Main/IR.data + CalibrationData.gpbenc (Fluke Ti300 / Ti480P and compatible)
/// </summary>
public static class FlukeIs2Parser
{
    private const string CameraInfoPath = "CameraInfo.gpbenc";
    private const string IrImageInfoPath = "Images/Main/IRImageInfo.gpbenc";
    private const string CalibrationDataPath = "CalibrationData.gpbenc";
    private const string IrDataPath = "Images/Main/IR.data";
    private const string RexPath = "CalTempDataRex.gpbenc";

    public static Is2ParseResult ParseFile(string filePath, Is2ParseOptions? options = null)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ParseStream(fs, options);
    }

    public static Is2ParseResult ParseStream(Stream stream, Is2ParseOptions? options = null)
    {
        options ??= new Is2ParseOptions();

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);

        byte[] ReadEntry(string exactPath)
        {
            var entry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, exactPath, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return Array.Empty<byte>();
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        byte[]? ReadThumbnail()
        {
            var thumb = archive.Entries
                .Where(e => e.FullName.StartsWith("Thumbnails/", StringComparison.OrdinalIgnoreCase)
                            && e.FullName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Length)
                .FirstOrDefault();

            thumb ??= archive.Entries
                .Where(e => e.FullName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(e => e.Length)
                .FirstOrDefault();

            if (thumb is null) return null;
            using var s = thumb.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        var cameraRaw = ReadEntry(CameraInfoPath);
        var (manufacturer, model, serial, firmware, detWidth, detHeight) = DecodeCameraInfo(cameraRaw);

        var irInfoRaw = ReadEntry(IrImageInfoPath);
        var irInfoMsg = ProtobufLiteReader.Parse(irInfoRaw);
        var captureTime = DecodeClock(irInfoMsg.Child(3));
        var (emissivity, bgTemp, transmission) = DecodeMeasurementParameters(irInfoMsg);

        var thumbnail = ReadThumbnail();

        var rexRaw = ReadEntry(RexPath);
        if (rexRaw.Length > 0)
        {
            if (TryDecodeRex(rexRaw, detWidth, detHeight, model, options.RexZeroOffsetCounts,
                    out var temps, out int w, out int h, out var diag))
            {
                ComputeStats(temps, w, h, centerUseHalf: true, out var center, out var max, out var min, out var avg);
                return new Is2ParseResult
                {
                    HasRadiometricData = true,
                    CameraManufacturer = manufacturer,
                    CameraModel = model,
                    CameraSerial = serial,
                    FirmwareVersion = firmware,
                    DetectorWidth = w,
                    DetectorHeight = h,
                    CaptureDateTime = captureTime,
                    Emissivity = emissivity,
                    BackgroundTempC = bgTemp,
                    Transmission = transmission,
                    CenterTempC = center,
                    MaxTempC = max,
                    MinTempC = min,
                    AvgTempC = avg,
                    PayloadType = "CalTempDataRex",
                    DiagnosticMessage = diag,
                    ThumbnailJpegBytes = thumbnail
                };
            }

            return new Is2ParseResult
            {
                HasRadiometricData = false,
                CameraManufacturer = manufacturer,
                CameraModel = model,
                CameraSerial = serial,
                FirmwareVersion = firmware,
                DetectorWidth = detWidth,
                DetectorHeight = detHeight,
                CaptureDateTime = captureTime,
                Emissivity = emissivity,
                BackgroundTempC = bgTemp,
                Transmission = transmission,
                PayloadType = "CalTempDataRex-Fallback",
                DiagnosticMessage = diag,
                ThumbnailJpegBytes = thumbnail
            };
        }

        var irDataRaw = ReadEntry(IrDataPath);
        if (irDataRaw.Length > 0)
        {
            var calRaw = ReadEntry(CalibrationDataPath);
            if (TryDecodeIrData(irDataRaw, calRaw, irInfoMsg, detWidth, detHeight,
                    emissivity * transmission, bgTemp,
                    out var temps, out int w, out int h, out var frameTime, out var diag))
            {
                ComputeStats(temps, w, h, centerUseHalf: false, out var center, out var max, out var min, out var avg);
                return new Is2ParseResult
                {
                    HasRadiometricData = true,
                    CameraManufacturer = manufacturer,
                    CameraModel = model,
                    CameraSerial = serial,
                    FirmwareVersion = firmware,
                    DetectorWidth = w,
                    DetectorHeight = h,
                    CaptureDateTime = frameTime ?? captureTime,
                    Emissivity = emissivity,
                    BackgroundTempC = bgTemp,
                    Transmission = transmission,
                    CenterTempC = center,
                    MaxTempC = max,
                    MinTempC = min,
                    AvgTempC = avg,
                    PayloadType = "IR.data",
                    DiagnosticMessage = diag,
                    ThumbnailJpegBytes = thumbnail
                };
            }
        }

        return new Is2ParseResult
        {
            HasRadiometricData = false,
            CameraManufacturer = manufacturer,
            CameraModel = model,
            CameraSerial = serial,
            FirmwareVersion = firmware,
            DetectorWidth = detWidth,
            DetectorHeight = detHeight,
            CaptureDateTime = captureTime,
            Emissivity = emissivity,
            BackgroundTempC = bgTemp,
            Transmission = transmission,
            PayloadType = "Unknown",
            DiagnosticMessage = "未找到可识别的辐射温度数据，可启用缩略图 OCR 提取屏幕读数。",
            ThumbnailJpegBytes = thumbnail
        };
    }

    private static (string Manufacturer, string Model, string Serial, string Firmware, int Width, int Height)
        DecodeCameraInfo(byte[] raw)
    {
        if (raw.Length == 0)
            return ("Fluke", "TiS55+", string.Empty, string.Empty, 256, 192);

        var msg = ProtobufLiteReader.Parse(raw);
        string manufacturer = msg.FirstString(22) ?? "Fluke";
        string serial = msg.FirstString(23) ?? string.Empty;
        string? model = msg.FirstString(26);
        if (string.IsNullOrWhiteSpace(model) && serial.Contains('-'))
        {
            model = serial[..serial.LastIndexOf('-')];
        }
        model ??= "TiS55+";

        int width = (int)ProtobufLiteReader.ZigZag(msg.FirstVarint(10) ?? 0);
        int height = (int)ProtobufLiteReader.ZigZag(msg.FirstVarint(11) ?? 0);

        var fwMsg = msg.Child(21);
        long f1 = ProtobufLiteReader.ZigZag(fwMsg.FirstVarint(1) ?? 1);
        long f2 = ProtobufLiteReader.ZigZag(fwMsg.FirstVarint(2) ?? 1);
        long f3 = ProtobufLiteReader.ZigZag(fwMsg.FirstVarint(3) ?? 1);
        string fw = (f1 >= 0 && f2 >= 0 && f3 >= 0) ? $"{f1}.{f2}.{f3}" : string.Empty;

        return (manufacturer, model, serial, fw, width, height);
    }

    private static DateTime? DecodeClock(ProtobufMessage clockMsg)
    {
        long ms = ProtobufLiteReader.ZigZag(clockMsg.FirstVarint(1) ?? 0);
        int day = (int)ProtobufLiteReader.ZigZag(clockMsg.FirstVarint(2) ?? 0);
        int month = (int)ProtobufLiteReader.ZigZag(clockMsg.FirstVarint(3) ?? 0);
        int year = (int)ProtobufLiteReader.ZigZag(clockMsg.FirstVarint(4) ?? 0);

        if (year < 2000 || year > 2100 || month < 1 || month > 12 || day < 1 || day > 31)
            return null;
        if (ms < 0 || ms >= 86_400_000)
            return null;

        try
        {
            return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Local).AddMilliseconds(ms);
        }
        catch
        {
            return null;
        }
    }

    private static (double Emissivity, double BackgroundTempC, double Transmission)
        DecodeMeasurementParameters(ProtobufMessage imageInfo)
    {
        static double ToFraction(double val)
        {
            double f = val > 1.0 ? val / 100.0 : val;
            return Math.Round(Math.Clamp(f, 0.01, 1.0), 4);
        }

        double e = ToFraction(imageInfo.FirstNumber(10) ?? 0.95);
        double bg = Math.Round(imageInfo.FirstNumber(11) ?? 22.0, 2);
        double t = ToFraction(imageInfo.FirstNumber(12) ?? 1.0);
        return (e, bg, t);
    }

    private static bool TryDecodeRex(
        byte[] raw,
        int sensorWidth,
        int sensorHeight,
        string model,
        int zeroOffsetCounts,
        out double[] temps,
        out int width,
        out int height,
        out string? diag)
    {
        temps = Array.Empty<double>();
        width = sensorWidth;
        height = sensorHeight;
        diag = null;

        var rex = ProtobufLiteReader.Parse(raw);
        var frameBytes = rex.FirstBytes(4);
        if (frameBytes is null || frameBytes.Length == 0)
        {
            diag = "CalTempDataRex 缺少第 4 字段帧数据";
            return false;
        }

        var frameFields = ProtobufLiteReader.ParseVarintFields(frameBytes);
        if (!frameFields.TryGetValue(11, out var counts) || counts.Length == 0)
        {
            diag = "CalTempDataRex 缺少第 4.11 字段像素计数";
            return false;
        }

        if (!ResolveShape(sensorWidth, sensorHeight, counts.Length, headerRows: 0, out width, out height))
        {
            diag = $"无法确定像素尺寸 (总点数 {counts.Length})";
            return false;
        }

        // TiS55+ / TiS75+ family: field 4.4 LUT (tenths of °C) + field 7.27 reference temp (hundredths of °C)
        if (frameFields.TryGetValue(4, out var lut) && lut.Length >= 256)
        {
            var refRaw = rex.Child(7).FirstVarint(27);
            if (refRaw.HasValue)
            {
                double refTenths = ProtobufLiteReader.Signed(refRaw.Value) / 10.0;
                int searchIdx = LowerBound(lut, refTenths);
                int zero = searchIdx + zeroOffsetCounts;

                temps = new double[counts.Length];
                for (int i = 0; i < counts.Length; i++)
                {
                    long idx = counts[i] + zero;
                    if (idx < 0) idx = 0;
                    if (idx >= lut.Length) idx = lut.Length - 1;
                    temps[i] = lut[idx] / 10.0;
                }
                diag = $"Rex LUT 解码 (offset={zeroOffsetCounts})";
                return true;
            }
        }

        // PTi120 linear fallback: field 6.18 reference temp in hundredths of °C
        var ptiRef = rex.Child(6).FirstVarint(18);
        if (ptiRef.HasValue)
        {
            double refC = ProtobufLiteReader.Signed(ptiRef.Value) / 100.0;
            temps = new double[counts.Length];
            for (int i = 0; i < counts.Length; i++)
            {
                temps[i] = refC + 0.02534 * counts[i];
            }
            diag = "Rex 线性参考解码";
            return true;
        }

        diag = $"型号 {model} 的 CalTempDataRex 缺少已知温度查表字段";
        return false;
    }

    private sealed record CalSegment(double TLow, double C, double B, double A);
    private sealed record CalRange(int Number, double Low, double High, List<CalSegment> Segments)
    {
        public double ToCounts(double celsius)
        {
            var seg = Segments[0];
            for (int i = Segments.Count - 1; i >= 0; i--)
            {
                if (celsius >= Segments[i].TLow)
                {
                    seg = Segments[i];
                    break;
                }
            }
            return seg.A * celsius * celsius + seg.B * celsius + seg.C;
        }

        public double ToCelsius(double count)
        {
            double result = Low;
            foreach (var seg in Segments)
            {
                double minCount = seg.A * seg.TLow * seg.TLow + seg.B * seg.TLow + seg.C;
                if (count >= minCount)
                {
                    if (Math.Abs(seg.A) > 1e-18)
                    {
                        double disc = Math.Max(seg.B * seg.B - 4.0 * seg.A * (seg.C - count), 0.0);
                        result = (Math.Sqrt(disc) - seg.B) / (2.0 * seg.A);
                    }
                    else if (Math.Abs(seg.B) > 1e-18)
                    {
                        result = (count - seg.C) / seg.B;
                    }
                }
            }
            return Math.Clamp(result, Low, High);
        }
    }

    private static bool TryDecodeIrData(
        byte[] irDataRaw,
        byte[] calRaw,
        ProtobufMessage imageInfo,
        int sensorWidth,
        int sensorHeight,
        double effectiveEmissivity,
        double bgTemp,
        out double[] temps,
        out int width,
        out int height,
        out DateTime? frameTime,
        out string? diag)
    {
        temps = Array.Empty<double>();
        width = sensorWidth;
        height = sensorHeight;
        frameTime = null;
        diag = null;

        int sampleCount = irDataRaw.Length / 2;
        if (!ResolveShape(sensorWidth, sensorHeight, sampleCount, headerRows: 1, out width, out height))
        {
            diag = $"IR.data 尺寸不匹配 ({sampleCount} 采样点)";
            return false;
        }

        var ranges = ParseCalibrationRanges(calRaw);
        if (ranges.Count == 0)
        {
            diag = "CalibrationData.gpbenc 中无有效标定曲线";
            return false;
        }

        var headerBytes = irDataRaw.AsSpan(0, width * 2);
        var headerMsg = ProtobufLiteReader.Parse(headerBytes).Child(1);
        frameTime = DecodeClock(headerMsg.Child(3));

        CalRange? selected = ranges.Count == 1 ? ranges[0] : null;
        if (selected is null)
        {
            var flags = headerMsg.FirstVarint(2);
            if (flags.HasValue)
            {
                int rangeNo = 511 - (int)flags.Value;
                selected = ranges.FirstOrDefault(r => r.Number == rangeNo);
            }
            selected ??= ranges[0];
        }

        double effE = Math.Clamp(effectiveEmissivity, 1e-6, 1.0);
        double reflected = (1.0 - effE) * Math.Round(selected.ToCounts(bgTemp));

        int pixelCount = width * height;
        temps = new double[pixelCount];
        for (int i = 0; i < pixelCount; i++)
        {
            ushort rawCount = BinaryPrimitives.ReadUInt16LittleEndian(irDataRaw.AsSpan((width + i) * 2, 2));
            double objCount = Math.Round((rawCount - reflected) / effE);
            temps[i] = selected.ToCelsius(objCount);
        }

        diag = "IR.data 精确标定曲线解码";
        return true;
    }

    private static List<CalRange> ParseCalibrationRanges(byte[] calRaw)
    {
        var result = new List<CalRange>();
        if (calRaw.Length == 0) return result;

        var calMsg = ProtobufLiteReader.Parse(calRaw);
        foreach (var rangeBytes in calMsg.RepeatedBytes(3))
        {
            var table = ProtobufLiteReader.Parse(rangeBytes);
            var segs = new List<CalSegment>();
            foreach (var segBytes in table.RepeatedBytes(9))
            {
                var s = ProtobufLiteReader.Parse(segBytes);
                double tLow = s.FirstNumber(1) ?? 0.0;
                double tHigh = s.FirstNumber(2) ?? 0.0;
                double c = s.FirstNumber(3) ?? 0.0;
                double b = s.FirstNumber(4) ?? 0.0;
                double a = s.FirstNumber(5) ?? 0.0;
                double span = (a * tHigh * tHigh + b * tHigh + c) - (a * tLow * tLow + b * tLow + c);
                if (span >= 1.0)
                {
                    segs.Add(new CalSegment(tLow, c, b, a));
                }
            }
            if (segs.Count > 0)
            {
                segs.Sort((x, y) => x.TLow.CompareTo(y.TLow));
                int num = (int)(table.FirstVarint(1) ?? 0);
                double low = table.FirstNumber(5) ?? -273.15;
                double high = table.FirstNumber(6) ?? 1500.0;
                result.Add(new CalRange(num, low, high, segs));
            }
        }
        return result;
    }

    private static bool ResolveShape(int sensorW, int sensorH, int samples, int headerRows, out int width, out int height)
    {
        if (sensorW > 0 && sensorH > 0 && sensorW * (sensorH + headerRows) == samples)
        {
            width = sensorW;
            height = sensorH;
            return true;
        }

        // Standard 4:3 detector fallback (e.g., 256x192, 320x240, 384x288, 640x480)
        double wEst = (Math.Sqrt(headerRows * headerRows + 3.0 * samples) - headerRows) / 1.5;
        int w = (int)Math.Round(wEst);
        int h = w * 3 / 4;
        if (w > 0 && w % 4 == 0 && w * (h + headerRows) == samples)
        {
            width = w;
            height = h;
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    private static void ComputeStats(
        double[] temps,
        int width,
        int height,
        bool centerUseHalf,
        out double center,
        out double max,
        out double min,
        out double avg)
    {
        double minV = double.PositiveInfinity;
        double maxV = double.NegativeInfinity;
        double sum = 0.0;
        for (int i = 0; i < temps.Length; i++)
        {
            double v = temps[i];
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
            sum += v;
        }

        int cx = centerUseHalf ? width / 2 : (width - 1) / 2;
        int cy = centerUseHalf ? height / 2 : (height - 1) / 2;
        cx = Math.Clamp(cx, 0, Math.Max(0, width - 1));
        cy = Math.Clamp(cy, 0, Math.Max(0, height - 1));

        center = Math.Round(temps[cy * width + cx], 1);
        max = Math.Round(maxV, 1);
        min = Math.Round(minV, 1);
        avg = Math.Round(sum / Math.Max(1, temps.Length), 1);
    }

    private static int LowerBound(long[] sorted, double target)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sorted[mid] < target)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }
}
