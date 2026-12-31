using System.Globalization;

namespace TempMonitor.Core.Export;

/// <summary>
/// Manages the output image directory (default D:\TempMonitor图):
/// Keeps ONLY the single thermal image corresponding to the maximum ΔT observed in the session,
/// and deletes every other image file immediately.
/// </summary>
public sealed class PeakDeltaTImageManager
{
    private readonly object _sync = new();
    private double _bestDeltaT = double.NegativeInfinity;
    private string? _bestSavedImagePath;

    public double? BestDeltaT
    {
        get
        {
            lock (_sync) return double.IsNegativeInfinity(_bestDeltaT) ? null : _bestDeltaT;
        }
    }

    public string? BestSavedImagePath
    {
        get
        {
            lock (_sync) return _bestSavedImagePath;
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _bestDeltaT = double.NegativeInfinity;
            _bestSavedImagePath = null;
        }
    }

    /// <summary>
    /// Evaluates a newly analyzed thermal capture:
    /// - If deltaT exceeds the current session peak, removes the previous peak image in <paramref name="outputDirectory"/>
    ///   and writes the new peak image there.
    /// - Always deletes <paramref name="sourceTempFilePath"/> (when provided and different from the saved peak file)
    ///   so non-peak images are never retained.
    /// </summary>
    public bool ProcessCandidate(
        string outputDirectory,
        double? deltaT,
        byte[]? imageBytes,
        string? sourceTempFilePath,
        DateTime capturedAt,
        out string? keptFilePath)
    {
        lock (_sync)
        {
            Directory.CreateDirectory(outputDirectory);
            bool isNewPeak = deltaT.HasValue && deltaT.Value > _bestDeltaT;

            if (isNewPeak)
            {
                // Remove previous peak image(s) so ONLY the max-ΔT image exists in outputDirectory
                DeletePreviousPeakLocked(outputDirectory);

                string ext = DetectImageExtension(imageBytes, sourceTempFilePath);
                string fileName = $"MaxDeltaT_{deltaT!.Value.ToString("F1", CultureInfo.InvariantCulture)}C_{capturedAt:yyyyMMdd_HHmmss}{ext}";
                string destPath = Path.Combine(outputDirectory, fileName);

                if (imageBytes is { Length: > 0 })
                {
                    File.WriteAllBytes(destPath, imageBytes);
                    _bestDeltaT = deltaT.Value;
                    _bestSavedImagePath = destPath;
                }
                else if (!string.IsNullOrWhiteSpace(sourceTempFilePath) && File.Exists(sourceTempFilePath))
                {
                    File.Copy(sourceTempFilePath, destPath, overwrite: true);
                    _bestDeltaT = deltaT.Value;
                    _bestSavedImagePath = destPath;
                }
            }

            // Delete the non-peak / staging source image file immediately
            if (!string.IsNullOrWhiteSpace(sourceTempFilePath) &&
                File.Exists(sourceTempFilePath) &&
                !PathsEqual(sourceTempFilePath, _bestSavedImagePath))
            {
                TryDeleteFile(sourceTempFilePath);
            }

            keptFilePath = _bestSavedImagePath;
            return isNewPeak;
        }
    }

    private void DeletePreviousPeakLocked(string outputDirectory)
    {
        if (!string.IsNullOrWhiteSpace(_bestSavedImagePath) && File.Exists(_bestSavedImagePath))
        {
            TryDeleteFile(_bestSavedImagePath);
        }

        // Also clean any older MaxDeltaT_* image files left in outputDirectory
        try
        {
            foreach (string existing in Directory.EnumerateFiles(outputDirectory, "MaxDeltaT_*.*"))
            {
                string ext = Path.GetExtension(existing);
                if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".is2", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(existing);
                }
            }
        }
        catch
        {
            // ignore cleanup errors
        }
    }

    private static string DetectImageExtension(byte[]? bytes, string? fallbackPath)
    {
        if (bytes is { Length: > 4 })
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xD8) return ".jpg";
            if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return ".png";
            if (bytes[0] == 0x42 && bytes[1] == 0x4D) return ".bmp";
        }
        string ext = string.IsNullOrWhiteSpace(fallbackPath) ? ".jpg" : Path.GetExtension(fallbackPath);
        return string.IsNullOrWhiteSpace(ext) ? ".jpg" : ext;
    }

    private static bool PathsEqual(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) &&
        !string.IsNullOrWhiteSpace(b) &&
        string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { }
    }
}
