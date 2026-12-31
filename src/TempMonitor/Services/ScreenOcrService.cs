using System.Runtime.InteropServices.WindowsRuntime;
using TempMonitor.Core.Parsing;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace TempMonitor.Services;

/// <summary>
/// Uses Windows built-in WinRT OCR engine to extract HUD temperatures
/// (Center °C, 最大/Max, 最小/Min, E, BG, T) from Fluke TiS55+ screen thumbnails or JPG captures.
/// </summary>
public sealed class ScreenOcrService
{
    private readonly Lazy<OcrEngine?> _engine = new(CreateBestEngine);

    public bool IsAvailable => _engine.Value is not null;

    public async Task<ScreenHudTemperatures?> RecognizeFromJpegBytesAsync(byte[] jpegBytes)
    {
        if (jpegBytes is null || jpegBytes.Length == 0)
            return null;

        var engine = _engine.Value;
        if (engine is null)
            return null;

        try
        {
            using var ras = new InMemoryRandomAccessStream();
            await ras.WriteAsync(jpegBytes.AsBuffer());
            ras.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(ras);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied);

            var ocrResult = await engine.RecognizeAsync(softwareBitmap);
            if (string.IsNullOrWhiteSpace(ocrResult?.Text))
                return null;

            string fullText = string.Join('\n', ocrResult.Lines.Select(l => l.Text));
            return ScreenHudOcrTextParser.Parse(fullText);
        }
        catch
        {
            return null;
        }
    }

    private static OcrEngine? CreateBestEngine()
    {
        try
        {
            // Prefer Simplified Chinese (matches TiS55+ Chinese LCD labels: 最大/最小), then User Profile, then English
            var zhHans = new Language("zh-Hans-CN");
            if (OcrEngine.IsLanguageSupported(zhHans))
            {
                return OcrEngine.TryCreateFromLanguage(zhHans);
            }

            var userEngine = OcrEngine.TryCreateFromUserProfileLanguages();
            if (userEngine is not null)
                return userEngine;

            var enUs = new Language("en-US");
            if (OcrEngine.IsLanguageSupported(enUs))
            {
                return OcrEngine.TryCreateFromLanguage(enUs);
            }
        }
        catch
        {
            // OCR language pack unavailable
        }
        return null;
    }
}
