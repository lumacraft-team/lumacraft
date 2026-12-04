using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LumaCraft.Core.Grading;
using LumaCraft.Core.Lut;

namespace LumaCraft.Studio.Services;

/// <summary>实时调色播放的一帧：原图与调色结果均为 BGRA32，尺寸相同。</summary>
public sealed record VideoLiveFrame(
    long Index,
    double Seconds,
    int Width,
    int Height,
    byte[] Before,
    byte[] After);

/// <summary>
/// 视频实时调色播放器：
/// - 用 ffmpeg 按原始帧率解码（限定到预览长边），rawvideo/RGBA 管道读取；
/// - 每帧用 <see cref="GradePreviewRenderer"/> 以“当前调色参数”渲染，原图与效果图成对输出；
/// - 暂停时保留最后一帧的原图，调参后只需重渲染这一帧，不需要重新解码视频。
///
/// 线程模型：解码/调色在后台任务；帧回调经 UI 同步上下文按“最新帧”合并投递，
/// 即使渲染偶尔落后也不会在 UI 队列里堆积旧帧。
/// </summary>
public sealed class VideoFramePlayer : IDisposable
{
    private readonly Action<VideoLiveFrame> _onFrame;
    private readonly Action _onCompleted;
    private readonly Func<(GradeState State, Lut3D? Lut)> _gradeProvider;
    private readonly SynchronizationContext? _syncContext;
    private readonly object _gate = new();

    private Process? _process;
    private CancellationTokenSource? _cts;
    private string _ffmpegPath = string.Empty;
    private string _inputPath = string.Empty;
    private int _width;
    private int _height;
    private int _fps = 30;
    private double _startSeconds;
    private volatile bool _paused;
    private volatile bool _disposed;
    private int _generation;
    private VideoLiveFrame? _pendingFrame;
    private int _postQueued;
    private byte[]? _lastBefore;
    private double _lastSeconds;

    public VideoFramePlayer(
        Func<(GradeState State, Lut3D? Lut)> gradeProvider,
        Action<VideoLiveFrame> onFrame,
        Action onCompleted)
    {
        _gradeProvider = gradeProvider ?? throw new ArgumentNullException(nameof(gradeProvider));
        _onFrame = onFrame ?? throw new ArgumentNullException(nameof(onFrame));
        _onCompleted = onCompleted ?? throw new ArgumentNullException(nameof(onCompleted));
        _syncContext = SynchronizationContext.Current;
    }

    public bool IsRunning
    {
        get
        {
            Process? process = _process;
            try
            {
                return process is { HasExited: false };
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    /// <summary>开始/重新开始解码；paused 为 true 时先渲染一帧再停住。</summary>
    public bool Start(
        string ffmpegPath,
        string inputPath,
        double startSeconds,
        int width,
        int height,
        int fps = 30,
        bool paused = false)
    {
        ThrowIfDisposed();
        _ffmpegPath = ffmpegPath;
        _inputPath = inputPath;
        _width = Math.Max(2, width);
        _height = Math.Max(2, height);
        _fps = Math.Clamp(fps, 1, 120);
        _startSeconds = Math.Max(0, startSeconds);
        _paused = paused;
        return Restart();
    }

    /// <summary>从指定时间点重新解码（用于拖动进度条）。</summary>
    public void Seek(double seconds, bool paused)
    {
        if (_disposed || _ffmpegPath.Length == 0)
        {
            return;
        }

        _startSeconds = Math.Max(0, seconds);
        _paused = paused;
        Restart();
    }

    public void SetPaused(bool paused) => _paused = paused;

    /// <summary>暂停后调参：只重渲染最后一帧（使用缓存的原始 RGBA 对应 BGRA）。</summary>
    public void RefreshCurrentFrame()
    {
        if (_disposed)
        {
            return;
        }

        byte[]? before = _lastBefore;
        if (before is null || _width <= 0 || _height <= 0)
        {
            return;
        }

        int width = _width;
        int height = _height;
        double seconds = _lastSeconds;
        int generation = _generation;
        (GradeState state, Lut3D? lut) = _gradeProvider();
        _ = Task.Run(() =>
        {
            try
            {
                byte[] rgba = SwapRedBlue(before);
                byte[] graded = GradePreviewRenderer.Render(rgba, width, height, state, lut);
                byte[] after = SwapRedBlue(graded);
                if (generation == _generation && !_disposed)
                {
                    Publish(new VideoLiveFrame(0, seconds, width, height, before, after));
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"视频实时预览刷新失败：{ex.Message}");
            }
        });
    }

    /// <summary>停止解码；不会触发“播放完成”回调。</summary>
    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        CancellationTokenSource? cts = Interlocked.Exchange(ref _cts, null);
        Process? process = Interlocked.Exchange(ref _process, null);
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
                // 进程可能已退出
            }

            process.Dispose();
        }

        cts?.Dispose();
        lock (_gate)
        {
            _pendingFrame = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private bool Restart()
    {
        Stop();
        int generation = Interlocked.Increment(ref _generation);
        lock (_gate)
        {
            _lastBefore = null;
            _pendingFrame = null;
        }

        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-nostdin");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(_startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("-re");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(_inputPath);
        psi.ArgumentList.Add("-an");
        psi.ArgumentList.Add("-sn");
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add($"fps={_fps},scale={_width}:{_height}:flags=bilinear");
        psi.ArgumentList.Add("-pix_fmt");
        psi.ArgumentList.Add("rgba");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("rawvideo");
        psi.ArgumentList.Add("pipe:1");

        var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            process.Dispose();
            AppLog.Warn($"启动视频实时预览失败：{ex.Message}");
            return false;
        }

        _process = process;
        var cts = new CancellationTokenSource();
        _cts = cts;
        Task<string> errorDrain = process.StandardError.ReadToEndAsync();
        _ = Task.Run(() => PumpAsync(process, errorDrain, cts.Token, generation));
        return true;
    }

    private async Task PumpAsync(
        Process process,
        Task<string> errorDrain,
        CancellationToken token,
        int generation)
    {
        int width = _width;
        int height = _height;
        int frameSize = checked(width * height * 4);
        byte[] buffer = new byte[frameSize];
        Stream stdout = process.StandardOutput.BaseStream;
        long index = 0;
        bool naturalEnd = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!await ReadFrameAsync(stdout, buffer, token).ConfigureAwait(false))
                {
                    naturalEnd = true;
                    break;
                }

                // 暂停时保留已显示的帧：从下一帧开始等待（首帧仍渲染，便于暂停拖动进度后出图）。
                while (_paused && index > 0 && !token.IsCancellationRequested)
                {
                    await Task.Delay(20, token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                (GradeState state, Lut3D? lut) = _gradeProvider();
                byte[] before = SwapRedBlue(buffer);
                byte[] graded = GradePreviewRenderer.Render(buffer, width, height, state, lut, token);
                byte[] after = SwapRedBlue(graded);
                if (generation != _generation)
                {
                    return;
                }

                double seconds = _startSeconds + index / (double)_fps;
                lock (_gate)
                {
                    _lastBefore = before;
                    _lastSeconds = seconds;
                }

                Publish(new VideoLiveFrame(index, seconds, width, height, before, after));
                index++;
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止
        }
        catch (ObjectDisposedException)
        {
            // 进程/流已释放
        }
        catch (Exception ex)
        {
            if (generation == _generation)
            {
                AppLog.Warn($"视频实时预览解码失败：{ex.Message}");
            }
        }
        finally
        {
            if (naturalEnd && generation == _generation && !token.IsCancellationRequested)
            {
                string error = string.Empty;
                try
                {
                    error = (await errorDrain.ConfigureAwait(false)).Trim();
                }
                catch (Exception)
                {
                    // 忽略错误输出读取失败
                }

                if (error.Length > 0)
                {
                    AppLog.Warn($"视频实时预览结束：{error}");
                }

                PostCompleted();
            }
        }
    }

    private static async ValueTask<bool> ReadFrameAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset), token).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            offset += read;
        }

        return true;
    }

    private void Publish(VideoLiveFrame frame)
    {
        if (_disposed)
        {
            return;
        }

        if (_syncContext is null)
        {
            _onFrame(frame);
            return;
        }

        lock (_gate)
        {
            _pendingFrame = frame;
            if (_postQueued != 0)
            {
                return;
            }

            _postQueued = 1;
        }

        _syncContext.Post(static state => ((VideoFramePlayer)state!).Drain(), this);
    }

    private void Drain()
    {
        VideoLiveFrame? frame;
        lock (_gate)
        {
            frame = _pendingFrame;
            _pendingFrame = null;
            _postQueued = 0;
        }

        if (frame is not null && !_disposed)
        {
            _onFrame(frame);
        }
    }

    private void PostCompleted()
    {
        if (_syncContext is null)
        {
            _onCompleted();
            return;
        }

        _syncContext.Post(_ => _onCompleted(), null);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    /// <summary>RGBA ↔ BGRA：交换 R/B 通道（小端 Windows）。</summary>
    private static byte[] SwapRedBlue(ReadOnlySpan<byte> source)
    {
        byte[] destination = new byte[source.Length];
        ReadOnlySpan<uint> input = MemoryMarshal.Cast<byte, uint>(source);
        Span<uint> output = MemoryMarshal.Cast<byte, uint>(destination.AsSpan());
        for (int i = 0; i < input.Length; i++)
        {
            uint value = input[i];
            output[i] = (value & 0xFF00FF00u) |
                        ((value & 0x000000FFu) << 16) |
                        ((value >> 16) & 0x000000FFu);
        }

        return destination;
    }
}
