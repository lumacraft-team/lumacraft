using SkiaSharp;

namespace LumaCraft.Core.Ocr;

/// <summary>OCR 识别出的一行文本及其在原图中的边界框（像素）。</summary>
public readonly record struct OcrTextLine(string Text, int X, int Y, int Width, int Height);

/// <summary>一页图片的 OCR 结果；坐标已换算回传入图片的像素坐标。</summary>
public sealed record OcrPageResult(int Width, int Height, IReadOnlyList<OcrTextLine> Lines)
{
    public string PlainText => string.Join(
        Environment.NewLine,
        Lines.Select(static line => line.Text).Where(static text => text.Length > 0));
}

/// <summary>
/// 平台无关的 OCR 服务接口。Core 只依赖该接口；Windows 桌面版用系统 OCR 实现，
/// 其他宿主可以注入 PaddleOCR/云端实现而不改工作流节点。
/// </summary>
public interface IOcrService
{
    /// <summary>可用语言标签（BCP-47，例如 zh-Hans、en-US）。</summary>
    IReadOnlyList<string> AvailableLanguages { get; }

    /// <summary>
    /// 识别图片文字。<paramref name="language"/> 为空时使用系统默认语言。
    /// 取消令牌只保证尽快返回，底层 WinRT OCR 调用可能无法立即中断。
    /// </summary>
    Task<OcrPageResult> RecognizeAsync(
        SKBitmap image,
        string? language,
        CancellationToken cancellationToken = default);
}
