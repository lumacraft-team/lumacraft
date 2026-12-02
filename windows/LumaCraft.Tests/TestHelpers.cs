using System.Globalization;
using System.Text;
using SkiaSharp;

namespace LumaCraft.Tests;

/// <summary>测试共享工具：路径、临时目录、同步进度收集、.cube 生成。</summary>
internal static class TestData
{
    /// <summary>测试输出目录中的模型目录路径（csproj 将仓库 models/catalog.json 复制到此处）。</summary>
    public static string CatalogPath => Path.Combine(AppContext.BaseDirectory, "models", "catalog.json");

    /// <summary>测试输出目录中的预设工作流目录。</summary>
    public static string WorkflowsDirectory => Path.Combine(AppContext.BaseDirectory, "workflows");

    /// <summary>创建仅用于链路测试的小位图（像素内容不参与断言）。</summary>
    public static SKBitmap CreateTinyBitmap(int width = 2, int height = 2)
    {
        return new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
    }
}

/// <summary>唯一临时目录，测试结束递归删除（删除失败不影响测试结果）。</summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "lumacraft-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string WriteFile(string relativeName, string content)
    {
        string fullPath = System.IO.Path.Combine(Path, relativeName);
        string? directory = System.IO.Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return fullPath;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 测试清理失败不应制造假失败
        }
    }
}

/// <summary>同步执行回调的 IProgress，避免 Progress&lt;T&gt; 在线程池上异步投递造成断言竞态。</summary>
internal sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T>? _callback;

    public InlineProgress(Action<T>? callback = null)
    {
        _callback = callback;
    }

    public List<T> Values { get; } = [];

    public void Report(T value)
    {
        Values.Add(value);
        _callback?.Invoke(value);
    }
}

/// <summary>按 .cube 数据顺序（红最快、蓝最慢）生成测试 LUT 文本。</summary>
internal static class CubeFactory
{
    /// <summary>
    /// 生成 3D LUT 文本。<paramref name="valueAt"/> 接收网格索引 (r,g,b)，
    /// 返回该格点颜色（0..1）。
    /// </summary>
    public static string Build(
        int size,
        Func<int, int, int, (float R, float G, float B)> valueAt,
        string? header = null)
    {
        if (size < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(size));
        }

        var builder = new StringBuilder();
        builder.AppendLine("TITLE \"unit-test\"");
        if (!string.IsNullOrEmpty(header))
        {
            builder.AppendLine(header);
        }

        builder.AppendLine(string.Create(CultureInfo.InvariantCulture, $"LUT_3D_SIZE {size}"));

        float scale = size - 1;
        for (int b = 0; b < size; b++)
        {
            for (int g = 0; g < size; g++)
            {
                for (int r = 0; r < size; r++)
                {
                    var (rr, gg, bb) = valueAt(r, g, b);
                    builder.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{rr:F6} {gg:F6} {bb:F6}"));
                }
            }
        }

        return builder.ToString();
    }

    /// <summary>单位 LUT：颜色不变化。</summary>
    public static string Identity(int size)
    {
        float scale = size - 1;
        return Build(size, (r, g, b) => (r / scale, g / scale, b / scale));
    }

    /// <summary>常量 LUT：所有格点映射到同一颜色。</summary>
    public static string Constant(int size, float r, float g, float b)
    {
        return Build(size, (_, _, _) => (r, g, b));
    }
}
