using TempMonitor.Core.Export;
using TempMonitor.Core.Models;
using TempMonitor.Core.Parsing;
using TempMonitor.Core.Scpi;

namespace TempMonitor.Services;

public sealed record AcquisitionOutcome(
    TemperatureReading? Reading,
    string StatusMessage,
    bool IsError = false);

/// <summary>
/// Fully automatic coordinator for Fluke TiS55+ + CMW500 monitoring:
/// - Auto-discovers Fluke TiS55+ over USB MTP; if not attached via USB, monitors imageFolderPath directly.
/// - Asynchronously parses Temp_MAX / Temp_MIN / ΔT (preferring LCD screen thumbnail OCR for 1:1 display match,
///   with automatic fallback to .is2 radiometric decoding).
/// - Retains ONLY the single image with maximum ΔT in imageFolderPath (default D:\TempMonitor图), deleting all others.
/// </summary>
public sealed class TemperatureAcquisitionCoordinator
{
    private const int DefaultRexZeroOffsetCounts = -50;

    private readonly WpdMtpService _mtpService = new();
    private readonly ScreenOcrService _ocrService = new();
    private readonly Cmw500ScpiClient _cmwClient = new();
    private readonly PeakDeltaTImageManager _peakManager = new();
    private readonly HashSet<string> _processedKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _stagingDir = Path.Combine(Path.GetTempPath(), "TempMonitor_Staging");

    public async Task<(bool Ok, string Message, Cmw500RrcResult? Rrc)> ConnectCmw500Async(
        string visaAddress,
        int lteInstance,
        CancellationToken ct)
    {
        try
        {
            string idn = await _cmwClient.QueryIdnAsync(visaAddress, ct);
            var rrc = await _cmwClient.QueryRrcStateAsync(visaAddress, lteInstance, ct);
            return (true, $"CMW500 已连接: {idn} | RRC={rrc.RawRrcState} ({rrc.StatusLabel})", rrc);
        }
        catch (Exception ex)
        {
            return (false, $"CMW500 连接失败: {ex.Message}", null);
        }
    }

    public async Task<AcquisitionOutcome> AcquireOnceAsync(
        int nextIndex,
        string imageFolderPath,
        string? cmw500VisaAddress,
        int cmw500LteInstance,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Query CMW500 RRC state concurrently with thermal image acquisition
        var rrcTask = QueryCmw500RrcAsync(cmw500VisaAddress, cmw500LteInstance, ct);

        // 1) Try automatic USB MTP pull from Fluke TiS55+
        string? downloadedPath = null;
        MtpThermalFileInfo? mtpInfo = null;
        bool usbDeviceFound = false;
        string mtpMsg = string.Empty;

        await Task.Run(() =>
        {
            _mtpService.TryDownloadNewestFlukeFile(
                _processedKeys,
                _stagingDir,
                out downloadedPath,
                out mtpInfo,
                out usbDeviceFound,
                out mtpMsg);
        }, ct);

        TemperatureReading? reading = null;
        string? fileToClean = null;
        string statusMsg;

        if (!string.IsNullOrEmpty(downloadedPath) && mtpInfo is not null)
        {
            reading = await ParseThermalFileAsync(downloadedPath, mtpInfo.FileName, nextIndex, ct);
            fileToClean = downloadedPath;
            statusMsg = mtpMsg;
        }
        else
        {
            // 2) Also check imageFolderPath (supports Wi-Fi Shared Folder / auto-sync directory)
            var (folderReading, folderTempFile, folderMsg) = await TryAcquireFromFolderAsync(
                nextIndex, imageFolderPath, ct);

            reading = folderReading;
            fileToClean = folderTempFile;
            statusMsg = folderReading is not null
                ? folderMsg
                : (usbDeviceFound ? mtpMsg : folderMsg);
        }

        var rrc = await rrcTask;

        if (reading is null)
        {
            return new AcquisitionOutcome(null, statusMsg, IsError: false);
        }

        reading.Cmw500Connected = rrc.IsConnected;
        reading.Cmw500RrcRaw = rrc.RawRrcState;

        // Keep ONLY the single max-ΔT image in imageFolderPath; immediately delete all other images
        _peakManager.ProcessCandidate(
            imageFolderPath,
            reading.DeltaTempC,
            reading.ThumbnailJpegBytes,
            fileToClean,
            reading.SampledAt,
            out _);

        return new AcquisitionOutcome(reading, statusMsg, IsError: false);
    }

    private async Task<Cmw500RrcResult> QueryCmw500RrcAsync(
        string? visaAddress,
        int lteInstance,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(visaAddress))
        {
            return new Cmw500RrcResult(false, "UNSET", false, "断开", "未配置 VISA 地址");
        }

        return await _cmwClient.QueryRrcStateAsync(visaAddress, lteInstance, ct);
    }

    private async Task<(TemperatureReading? Reading, string? TempFile, string Message)> TryAcquireFromFolderAsync(
        int nextIndex,
        string imageFolderPath,
        CancellationToken ct)
    {
        Directory.CreateDirectory(imageFolderPath);

        var files = Directory.EnumerateFiles(imageFolderPath, "*.*", SearchOption.AllDirectories)
            .Where(f =>
            {
                string name = Path.GetFileName(f);
                if (name.StartsWith("MaxDeltaT_", StringComparison.OrdinalIgnoreCase))
                    return false;

                string ext = Path.GetExtension(f);
                return ext.Equals(".is2", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
            })
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.LastWriteTimeUtc)
            .ThenByDescending(fi => fi.Extension.Equals(".is2", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (files.Count == 0)
        {
            return (null, null, $"等待 Fluke TiS55+ 图像（USB 或 {imageFolderPath}）…");
        }

        static string KeyOf(FileInfo fi) => $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";

        var chosen = files.FirstOrDefault(fi => !_processedKeys.Contains(KeyOf(fi)));
        if (chosen is null)
        {
            return (null, null, $"等待 Fluke TiS55+ 新图像…");
        }

        await WaitForFileReadyAsync(chosen.FullName, ct);
        _processedKeys.Add(KeyOf(chosen));

        var reading = await ParseThermalFileAsync(chosen.FullName, chosen.Name, nextIndex, ct);
        return (reading, chosen.FullName, $"已分析 {chosen.Name}");
    }

    private async Task<TemperatureReading> ParseThermalFileAsync(
        string filePath,
        string displayFileName,
        int index,
        CancellationToken ct)
    {
        var sampledAt = DateTime.Now;
        string ext = Path.GetExtension(filePath);

        if (ext.Equals(".is2", StringComparison.OrdinalIgnoreCase))
        {
            var is2 = await Task.Run(() => FlukeIs2Parser.ParseFile(filePath, new Is2ParseOptions
            {
                RexZeroOffsetCounts = DefaultRexZeroOffsetCounts
            }), ct);

            var reading = is2.ToReading(index, displayFileName, sampledAt);

            // Default optimal extraction: prefer LCD screen thumbnail OCR (1:1 with TiS55+ screen),
            // keeping .is2 radiometric values as automatic fallback for any unrecognized field.
            if (is2.ThumbnailJpegBytes is { Length: > 0 })
            {
                var ocr = await _ocrService.RecognizeFromJpegBytesAsync(is2.ThumbnailJpegBytes);
                if (ocr is { HasAnyTemperature: true })
                {
                    if (ocr.MaxTempC.HasValue) reading.MaxTempC = ocr.MaxTempC;
                    if (ocr.MinTempC.HasValue) reading.MinTempC = ocr.MinTempC;
                    if (ocr.CenterTempC.HasValue) reading.CenterTempC = ocr.CenterTempC;
                }
            }

            return reading;
        }
        else
        {
            byte[] imageBytes = await File.ReadAllBytesAsync(filePath, ct);
            var ocr = await _ocrService.RecognizeFromJpegBytesAsync(imageBytes);

            return new TemperatureReading
            {
                Index = index,
                SampledAt = sampledAt,
                CameraCaptureTime = File.GetLastWriteTime(filePath),
                CenterTempC = ocr?.CenterTempC,
                MaxTempC = ocr?.MaxTempC,
                MinTempC = ocr?.MinTempC,
                SourceFile = displayFileName,
                ParseMethod = "JPG OCR",
                CameraModel = "Fluke TiS55+",
                ThumbnailJpegBytes = imageBytes
            };
        }
    }

    private static async Task WaitForFileReadyAsync(string path, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length > 0) return;
            }
            catch (IOException)
            {
                // Still being written
            }
            await Task.Delay(250, ct);
        }
    }
}
