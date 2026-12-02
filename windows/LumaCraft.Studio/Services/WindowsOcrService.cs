using LumaCraft.Core.Imaging;
using LumaCraft.Core.Ocr;
using SkiaSharp;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;

namespace LumaCraft.Studio.Services;

/// <summary>
/// Windows 系统 OCR（Windows.Media.Ocr）实现。
///
/// 优点：无需下载模型、离线、支持系统已安装的中文/英文等语言包；
/// 限制：识别质量取决于系统语言包，复杂版式不如 PaddleOCR 等专用模型。
/// 大图会先按 MaxImageDimension 与 4096px 上限缩放，识别后把坐标换算回原图。
/// </summary>
public sealed class WindowsOcrService : IOcrService
{
    private readonly Lazy<IReadOnlyList<string>> _languages = new(LoadLanguages);

    public IReadOnlyList<string> AvailableLanguages => _languages.Value;

    public async Task<OcrPageResult> RecognizeAsync(
        SKBitmap image,
        string? language,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        cancellationToken.ThrowIfCancellationRequested();

        OcrEngine engine = CreateEngine(language);
        int maxDimension = (int)OcrEngine.MaxImageDimension;
        double scale = 1.0;
        if (image.Width > 0 && image.Height > 0)
        {
            scale = Math.Min(1.0, Math.Min(4096.0 / image.Width, 4096.0 / image.Height));
            scale = Math.Min(scale, Math.Min((double)maxDimension / image.Width, (double)maxDimension / image.Height));
        }

        SKBitmap working = image;
        bool ownsWorking = false;
        if (scale < 0.999)
        {
            int targetWidth = Math.Max(1, (int)Math.Round(image.Width * scale));
            int targetHeight = Math.Max(1, (int)Math.Round(image.Height * scale));
            working = SkiaImageCodec.Resize(image, targetWidth, targetHeight, 64_000_000, cancellationToken);
            ownsWorking = true;
            scale = (double)targetWidth / image.Width;
        }

        try
        {
            byte[] png = EncodePng(working);
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }

            stream.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            using SoftwareBitmap software = await decoder.GetSoftwareBitmapAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied);
            OcrResult result = await engine.RecognizeAsync(software);
            cancellationToken.ThrowIfCancellationRequested();

            var lines = new List<OcrTextLine>(result.Lines.Count);
            foreach (OcrLine line in result.Lines)
            {
                if (line.Words.Count == 0)
                {
                    continue;
                }

                double left = double.MaxValue;
                double top = double.MaxValue;
                double right = 0;
                double bottom = 0;
                foreach (OcrWord word in line.Words)
                {
                    Windows.Foundation.Rect box = word.BoundingRect;
                    left = Math.Min(left, box.Left);
                    top = Math.Min(top, box.Top);
                    right = Math.Max(right, box.Right);
                    bottom = Math.Max(bottom, box.Bottom);
                }

                if (right <= left || bottom <= top)
                {
                    continue;
                }

                int x = (int)Math.Round(left / scale);
                int y = (int)Math.Round(top / scale);
                int width = Math.Max(1, (int)Math.Round((right - left) / scale));
                int height = Math.Max(1, (int)Math.Round((bottom - top) / scale));
                lines.Add(new OcrTextLine(line.Text ?? string.Empty, x, y, width, height));
            }

            return new OcrPageResult(image.Width, image.Height, lines);
        }
        finally
        {
            if (ownsWorking)
            {
                working.Dispose();
            }
        }
    }

    private static OcrEngine CreateEngine(string? language)
    {
        OcrEngine? engine = null;
        if (!string.IsNullOrWhiteSpace(language))
        {
            try
            {
                engine = OcrEngine.TryCreateFromLanguage(new Language(language.Trim()));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                // 非法语言标签，回退系统默认。
            }
        }

        engine ??= OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null)
        {
            string installed = string.Join(", ", OcrEngine.AvailableRecognizerLanguages.Select(static l => l.LanguageTag));
            throw new InvalidOperationException(
                "系统 OCR 不可用。请在 Windows 设置 → 时间和语言 → 语言中安装至少一个 OCR 语言包" +
                (installed.Length == 0 ? "。" : $"（已安装：{installed}）。"));
        }

        return engine;
    }

    private static IReadOnlyList<string> LoadLanguages()
    {
        try
        {
            return OcrEngine.AvailableRecognizerLanguages
                .Select(static language => language.LanguageTag)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static byte[] EncodePng(SKBitmap bitmap)
    {
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
