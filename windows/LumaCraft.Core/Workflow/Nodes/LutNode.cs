using LumaCraft.Core.Imaging;
using LumaCraft.Core.Lut;
using SkiaSharp;

namespace LumaCraft.Core.Workflow.Nodes;

/// <summary>
/// lut 节点：应用 3D LUT（内置预设或 .cube 文件）。
/// 参数：lut（必填，预设名或文件名）、strength（0..1，默认 1）。
/// 查找顺序：内置预设 → LutDirectories 中的 .cube → 当前目录（未配置搜索目录时）。
/// </summary>
public sealed class LutNode : IWorkflowNode
{
    private const int MaxPixels = 100_000_000;

    public string Type => "lut";

    public Task<SKBitmap> ExecuteAsync(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.Run(() => ExecuteCore(request, cancellationToken), cancellationToken);
    }

    private static SKBitmap ExecuteCore(NodeExecutionRequest request, CancellationToken cancellationToken)
    {
        request.Parameters.EnsureNoUnknown("lut", "strength");

        SKBitmap input = request.Input
            ?? throw new NodeExecutionException("lut 节点需要上游图像输入。");

        string lutName = request.Parameters.GetRequiredString("lut", 4096);
        double strength = request.Parameters.GetDouble("strength", 1.0, 0.0, 1.0);

        int width = input.Width;
        int height = input.Height;
        long pixels = (long)width * height;
        if (pixels > MaxPixels)
        {
            throw new NodeExecutionException(
                $"图像像素过多，无法应用 LUT（{width}×{height}，上限 {MaxPixels:N0}）。");
        }

        Lut3D lut = ResolveLut(lutName, request.Services.LutDirectories);
        request.ReportProgress(0.05);
        cancellationToken.ThrowIfCancellationRequested();

        byte[] rgba = SkiaImageCodec.ToRgbaBytes(input);
        lut.ApplyToRgbaBytes(rgba, width, height, (float)strength, cancellationToken);
        request.ReportProgress(0.9);

        SKBitmap result = SkiaImageCodec.FromRgbaBytes(rgba, width, height);
        request.ReportProgress(1);
        request.LogInfo($"已应用 LUT“{lutName}”，强度 {strength:F2}。");
        return result;
    }

    private static Lut3D ResolveLut(string name, IReadOnlyList<string> lutDirectories)
    {
        // 1) 内置预设（允许用户写成 “film.cube” 也能命中 film）
        if (LutPresets.TryCreate(name, out Lut3D? preset) && preset is not null)
        {
            return preset;
        }

        string stem = name.EndsWith(".cube", StringComparison.OrdinalIgnoreCase) ||
                      name.EndsWith(".look", StringComparison.OrdinalIgnoreCase)
            ? name[..^5]
            : name;
        if (LutPresets.TryCreate(stem, out preset) && preset is not null)
        {
            return preset;
        }

        // 2) 文件：绝对路径或按搜索目录解析；无扩展名时依次尝试 .cube / .look
        string[] fileNames = Lut3D.IsSupportedExtension(name)
            ? [name]
            : [name + ".cube", name + ".look"];
        var candidates = new List<string>();
        if (Path.IsPathRooted(name))
        {
            candidates.Add(name);
        }
        else if (lutDirectories.Count == 0)
        {
            candidates.AddRange(fileNames);
        }
        else
        {
            foreach (string directory in lutDirectories)
            {
                if (string.IsNullOrWhiteSpace(directory))
                {
                    continue;
                }

                foreach (string fileName in fileNames)
                {
                    candidates.Add(Path.Combine(directory, fileName));
                }
            }
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in candidates)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!visited.Add(fullPath) || !File.Exists(fullPath))
            {
                continue;
            }

            try
            {
                return Lut3D.LoadFile(fullPath);
            }
            catch (LutFormatException ex)
            {
                throw new NodeExecutionException($"LUT 文件“{fullPath}”解析失败：{ex.Message}", ex);
            }
        }

        string searched = candidates.Count == 0 ? "（未配置 LUT 搜索目录）" : string.Join('、', candidates);
        throw new NodeExecutionException(
            $"找不到 LUT“{name}”。内置预设：{string.Join('、', LutPresets.Names)}；已搜索：{searched}");
    }
}
