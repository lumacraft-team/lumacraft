using System.IO;
using System.Windows.Media;
using LumaCraft.Studio.MVVM;
using LumaCraft.Studio.Services;

namespace LumaCraft.Studio.ViewModels;

/// <summary>图片库中的一张图片。缩略图在后台生成，失败时显示占位符而不是抛错。</summary>
public sealed class ImageItemViewModel : ObservableObject
{
    private ImageSource? _thumbnail;
    private string _detailText;
    private bool _thumbnailFailed;

    public ImageItemViewModel(string path)
    {
        FilePath = Path.GetFullPath(path);
        FileName = Path.GetFileName(FilePath);
        SizeText = "大小未知";

        try
        {
            var info = new FileInfo(FilePath);
            SizeBytes = info.Exists ? info.Length : 0;
            SizeText = FormatUtil.FormatBytes(SizeBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SizeBytes = 0;
        }

        _detailText = $"{SizeText} · 读取中…";
    }

    public string FilePath { get; }

    public string FileName { get; }

    public long SizeBytes { get; }

    public string SizeText { get; }

    public int SourceWidth { get; private set; }

    public int SourceHeight { get; private set; }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        private set => SetProperty(ref _thumbnail, value);
    }

    public string DetailText
    {
        get => _detailText;
        private set => SetProperty(ref _detailText, value);
    }

    public bool ThumbnailFailed
    {
        get => _thumbnailFailed;
        private set => SetProperty(ref _thumbnailFailed, value);
    }

    public string ToolTipText => FilePath;

    public void ApplyPreview(DecodedPreview decoded)
    {
        SourceWidth = decoded.SourceWidth;
        SourceHeight = decoded.SourceHeight;
        try
        {
            Thumbnail = BitmapFactory.ToWriteableBitmap(decoded.Frame);
            ThumbnailFailed = false;
            DetailText = $"{decoded.SourceWidth}×{decoded.SourceHeight} · {SizeText}";
        }
        catch (Exception ex)
        {
            MarkThumbnailFailed($"缩略图失败：{ex.Message}");
        }
    }

    public void MarkThumbnailFailed(string reason)
    {
        ThumbnailFailed = true;
        Thumbnail = null;
        DetailText = $"{SizeText} · {reason}";
        AppLog.Warn($"缩略图生成失败（{FilePath}）：{reason}");
    }
}
