namespace LumaCraft.Core.Ffmpeg;

/// <summary>FFmpeg 调用失败（参数非法、进程退出码非零、输出缺失等）。</summary>
public class FfmpegException : Exception
{
    public FfmpegException(string message) : base(message) { }

    public FfmpegException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>FFmpeg 进程超时。</summary>
public sealed class FfmpegTimeoutException : FfmpegException
{
    public FfmpegTimeoutException(string message) : base(message) { }

    public FfmpegTimeoutException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>找不到可用的 FFmpeg 可执行文件。</summary>
public sealed class FfmpegNotFoundException : FfmpegException
{
    public FfmpegNotFoundException(string message) : base(message) { }

    public FfmpegNotFoundException(string message, Exception innerException) : base(message, innerException) { }
}
