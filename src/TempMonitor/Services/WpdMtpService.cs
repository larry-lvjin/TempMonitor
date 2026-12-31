using MediaDevices;

namespace TempMonitor.Services;

public sealed record MtpThermalFileInfo(
    string FullPath,
    string FileName,
    DateTime LastWriteTime,
    ulong Length);

/// <summary>
/// Automatically discovers a connected Fluke TiS55+ over USB MTP (Windows Portable Devices)
/// and downloads the newest unseen .is2 / .jpg thermal capture.
/// </summary>
public sealed class WpdMtpService
{
    private static readonly string[] SupportedExtensions = [".is2", ".jpg", ".jpeg"];

    public bool TryDownloadNewestFlukeFile(
        HashSet<string> processedFileKeys,
        string localStagingDirectory,
        out string? localFilePath,
        out MtpThermalFileInfo? downloadedInfo,
        out bool deviceFound,
        out string statusMessage)
    {
        localFilePath = null;
        downloadedInfo = null;
        deviceFound = false;

        var devices = (MediaDeviceManager.Instance.GetDevices() ?? Enumerable.Empty<MediaDevice>()).ToList();
        var target = devices.FirstOrDefault(IsLikelyFluke);
        if (target is null && devices.Count == 1)
        {
            target = devices[0];
        }

        if (target is null)
        {
            statusMessage = "未检测到 USB MTP 设备";
            return false;
        }

        deviceFound = true;
        Directory.CreateDirectory(localStagingDirectory);

        try
        {
            target.Connect();
            var candidates = new List<MtpThermalFileInfo>();
            ScanDirectoryRecursive(target, "\\", candidates, maxDepth: 6);

            if (candidates.Count == 0)
            {
                statusMessage = $"已连接 {SafeGet(() => target.FriendlyName, "Fluke TiS55+")}，等待新图像…";
                return false;
            }

            var ordered = candidates
                .OrderByDescending(f => f.LastWriteTime)
                .ThenByDescending(f => f.FileName.EndsWith(".is2", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(f => f.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var chosen = ordered.FirstOrDefault(f => !processedFileKeys.Contains(BuildKey(f)));
            if (chosen is null)
            {
                statusMessage = $"等待 {SafeGet(() => target.FriendlyName, "Fluke TiS55+")} 拍摄新图…";
                return false;
            }

            string safeName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Path.GetFileName(chosen.FileName)}";
            string destPath = Path.Combine(localStagingDirectory, safeName);
            using (var fs = File.Create(destPath))
            {
                target.DownloadFile(chosen.FullPath, fs);
            }

            processedFileKeys.Add(BuildKey(chosen));
            localFilePath = destPath;
            downloadedInfo = chosen;
            statusMessage = $"USB 读取 {chosen.FileName}";
            return true;
        }
        catch (Exception ex)
        {
            statusMessage = $"USB MTP 读取失败: {ex.Message}";
            return false;
        }
        finally
        {
            try
            {
                if (target.IsConnected) target.Disconnect();
            }
            catch
            {
                // ignore disconnect cleanup error
            }
        }
    }

    private static bool IsLikelyFluke(MediaDevice d)
    {
        string text = $"{SafeGet(() => d.FriendlyName, "")} {SafeGet(() => d.Manufacturer, "")} {SafeGet(() => d.Description, "")} {SafeGet(() => d.DeviceId, "")}";
        return text.Contains("fluke", StringComparison.OrdinalIgnoreCase)
            || text.Contains("tis55", StringComparison.OrdinalIgnoreCase)
            || text.Contains("tis75", StringComparison.OrdinalIgnoreCase)
            || text.Contains("VID_0F7E", StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanDirectoryRecursive(
        MediaDevice device,
        string path,
        List<MtpThermalFileInfo> results,
        int maxDepth)
    {
        if (maxDepth <= 0) return;

        try
        {
            foreach (string file in device.EnumerateFiles(path))
            {
                string ext = Path.GetExtension(file);
                if (!SupportedExtensions.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
                    continue;

                try
                {
                    var info = device.GetFileInfo(file);
                    DateTime ts = info.LastWriteTime ?? info.CreationTime ?? DateTime.MinValue;
                    results.Add(new MtpThermalFileInfo(file, info.Name, ts, info.Length));
                }
                catch
                {
                    results.Add(new MtpThermalFileInfo(file, Path.GetFileName(file), DateTime.MinValue, 0));
                }
            }

            foreach (string subDir in device.EnumerateDirectories(path))
            {
                ScanDirectoryRecursive(device, subDir, results, maxDepth - 1);
            }
        }
        catch
        {
            // Skip inaccessible folders on MTP storage
        }
    }

    private static string BuildKey(MtpThermalFileInfo f) =>
        $"{f.FullPath}|{f.Length}|{f.LastWriteTime.Ticks}";

    private static string SafeGet(Func<string?> getter, string fallback)
    {
        try
        {
            string? val = getter();
            return string.IsNullOrWhiteSpace(val) ? fallback : val;
        }
        catch
        {
            return fallback;
        }
    }
}
