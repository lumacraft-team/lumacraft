namespace LumaCraft.Core.Video;

/// <summary>
/// 视频超分策略：输入是视频时，upscale 节点自动改用 2x 视频专用模型，
/// 不再沿用用户为图片选择的 4x 模型，避免 1080p→8K 的逐帧超分成本。
///
/// 仅当模型目录中存在该模型且已安装时生效；否则保留工作流原来的选择。
/// </summary>
public static class VideoUpscalePolicy
{
    /// <summary>视频超分专用模型 id（models/catalog.json 中的条目）。</summary>
    public const string ModelId = "realesrgan-x2plus-fp32";

    /// <summary>视频输出倍率：1080p → 4K，像素量为 4x 方案的 1/4。</summary>
    public const int Scale = 2;

    /// <summary>视频超分分块边长；512 比 256 少约一半推理次数。</summary>
    public const int TileSize = 512;

    /// <summary>相邻分块重叠像素。</summary>
    public const int TileOverlap = 16;
}
