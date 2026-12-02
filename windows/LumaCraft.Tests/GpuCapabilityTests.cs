using LumaCraft.Core.Gpu;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>GPU 型号解析、档位/能力矩阵、超时与缓存（不依赖本机 nvidia-smi）。</summary>
public sealed class GpuCapabilityTests
{
    [Fact]
    public void ParseSmiOutput_Rtx5070Laptop_Is50TierAndCanInterpolate()
    {
        GpuCapabilityResult result = GpuCapability.ParseSmiOutput(
            "NVIDIA GeForce RTX 5070 Laptop GPU, 621.01, 12282 MiB\n");

        Assert.True(result.Detected);
        Assert.Null(result.Error);
        Assert.Equal(GpuTier.Rtx50, result.Tier);
        Assert.Equal("50 系", result.TierLabel);
        Assert.Equal("NVIDIA GeForce RTX 5070 Laptop GPU", result.GpuName);
        Assert.Equal("621.01", result.DriverVersion);
        Assert.Equal(12282, result.MemoryTotalMb);
        Assert.True(result.IsLaptop);
        Assert.True(result.CudaAvailable);
        Assert.True(result.CanUpscale);
        Assert.True(result.CanInterpolate);
        Assert.False(result.DlssAvailable);
        Assert.Contains("DLSS", result.DlssUnavailableReason);
        Assert.Contains("50 系", result.Summary);
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4090, 600.10, 24564 MiB", GpuTier.Rtx40, true)]
    [InlineData("NVIDIA GeForce RTX 3080, 552.22, 10240 MiB", GpuTier.Rtx30, false)]
    [InlineData("NVIDIA GeForce RTX 2060, 512.15, 6144 MiB", GpuTier.Below30, false)]
    [InlineData("NVIDIA GeForce GTX 1660 Ti, 512.15, 6144 MiB", GpuTier.Below30, false)]
    [InlineData("NVIDIA GeForce RTX 3050 Laptop GPU, 552.22, 4096 MiB", GpuTier.Rtx30, false)]
    public void ParseSmiOutput_TierDrivesInterpolationGate(
        string line,
        GpuTier expectedTier,
        bool canInterpolate)
    {
        GpuCapabilityResult result = GpuCapability.ParseSmiOutput(line);

        Assert.True(result.Detected);
        Assert.Equal(expectedTier, result.Tier);
        Assert.Equal(canInterpolate, result.CanInterpolate);
        Assert.True(result.CanUpscale);
        Assert.False(result.DlssAvailable);
    }

    [Fact]
    public void ParseSmiOutput_MultipleGpus_PicksHighestTierAndMemory()
    {
        const string output =
            "NVIDIA GeForce RTX 3060, 552.22, 12288 MiB\r\n" +
            "NVIDIA GeForce RTX 4090, 600.10, 24564 MiB\r\n";

        GpuCapabilityResult result = GpuCapability.ParseSmiOutput(output);

        Assert.True(result.Detected);
        Assert.Equal(2, result.Devices.Count);
        Assert.Equal("NVIDIA GeForce RTX 4090", result.GpuName);
        Assert.Equal(GpuTier.Rtx40, result.Tier);
        Assert.Contains("2 块", result.Summary);
    }

    [Fact]
    public void ParseSmiOutput_QuotedCsvAndUnknownMemory_AreTolerated()
    {
        const string output = "\"NVIDIA RTX 4090, 特供版\", 600.10, N/A\n";

        GpuCapabilityResult result = GpuCapability.ParseSmiOutput(output);

        Assert.True(result.Detected);
        Assert.Equal("NVIDIA RTX 4090, 特供版", result.GpuName);
        Assert.Null(result.MemoryTotalMb);
        Assert.Equal(GpuTier.Rtx40, result.Tier);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("garbage")]
    [InlineData("name, driver_version, memory.total")]
    public void ParseSmiOutput_InvalidOrEmpty_FallsBackToCpu(string output)
    {
        GpuCapabilityResult result = GpuCapability.ParseSmiOutput(output);

        Assert.False(result.Detected);
        Assert.False(result.CudaAvailable);
        Assert.False(result.CanInterpolate);
        Assert.True(result.CanUpscale);
        Assert.False(result.DlssAvailable);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 5090", GpuTier.Rtx50)]
    [InlineData("NVIDIA GeForce RTX 4080 SUPER", GpuTier.Rtx40)]
    [InlineData("NVIDIA GeForce RTX 3090 Ti", GpuTier.Rtx30)]
    [InlineData("NVIDIA GeForce RTX 2080 Ti", GpuTier.Below30)]
    [InlineData("NVIDIA RTX A4000", GpuTier.Below30)]
    [InlineData("", GpuTier.Unknown)]
    public void ParseTier_HandlesConsumerAndUnknownModels(string name, GpuTier expected)
    {
        Assert.Equal(expected, GpuCapability.ParseTier(name));
    }

    [Fact]
    public async Task DetectAsync_QueryOverride_ProducesParsedResult()
    {
        var options = new GpuCapabilityOptions
        {
            Timeout = TimeSpan.FromSeconds(1),
            QueryOverride = _ => Task.FromResult(new GpuSmiQueryResult(
                0, "NVIDIA GeForce RTX 4070, 555.99, 12288 MiB\n", string.Empty))
        };

        GpuCapabilityResult result = await GpuCapability.DetectAsync(options);

        Assert.True(result.Detected);
        Assert.Equal(GpuTier.Rtx40, result.Tier);
        Assert.True(result.CanInterpolate);
        Assert.True(result.Duration >= TimeSpan.Zero);
    }

    [Fact]
    public async Task DetectAsync_QueryOverrideThrows_ReturnsCpuFallbackWithoutThrowing()
    {
        var options = new GpuCapabilityOptions
        {
            Timeout = TimeSpan.FromSeconds(1),
            QueryOverride = _ => throw new InvalidOperationException("模拟驱动故障")
        };

        GpuCapabilityResult result = await GpuCapability.DetectAsync(options);

        Assert.False(result.Detected);
        Assert.Contains("模拟驱动故障", result.Error);
        Assert.False(result.CanInterpolate);
    }

    [Fact]
    public async Task DetectAsync_Timeout_ReturnsTimedOutFallback()
    {
        var options = new GpuCapabilityOptions
        {
            Timeout = TimeSpan.FromMilliseconds(100),
            QueryOverride = async cancellationToken =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new GpuSmiQueryResult(0, string.Empty, string.Empty);
            }
        };

        GpuCapabilityResult result = await GpuCapability.DetectAsync(options);

        Assert.False(result.Detected);
        Assert.True(result.TimedOut);
        Assert.Contains("超时", result.Error);
    }

    [Fact]
    public async Task DetectAsync_MissingExecutable_ReturnsCpuFallback()
    {
        var options = new GpuCapabilityOptions
        {
            ExecutablePath = "lumacraft-no-such-nvidia-smi-" + Guid.NewGuid().ToString("N"),
            Timeout = TimeSpan.FromSeconds(1)
        };

        GpuCapabilityResult result = await GpuCapability.DetectAsync(options);

        Assert.False(result.Detected);
        Assert.False(result.CudaAvailable);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    [Fact]
    public async Task Probe_CachesResultsUntilRefreshed()
    {
        int calls = 0;
        var options = new GpuCapabilityOptions
        {
            Timeout = TimeSpan.FromSeconds(1),
            QueryOverride = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(new GpuSmiQueryResult(
                    0, "NVIDIA GeForce RTX 4060, 555.99, 8192 MiB\n", string.Empty));
            }
        };
        var probe = new GpuCapabilityProbe(options, TimeSpan.FromMinutes(5));

        GpuCapabilityResult first = await probe.GetAsync();
        GpuCapabilityResult second = await probe.GetAsync();
        GpuCapabilityResult refreshed = await probe.GetAsync(refresh: true);

        Assert.Same(first, second);
        Assert.NotSame(first, refreshed);
        Assert.Equal(2, calls);
        Assert.Equal(GpuTier.Rtx40, refreshed.Tier);
        Assert.NotNull(probe.Cached);
    }

    [Fact]
    public void CpuFallback_HasExpectedCapabilityMatrix()
    {
        GpuCapabilityResult result = GpuCapability.CpuFallback("no gpu");

        Assert.False(result.Detected);
        Assert.Equal(GpuTier.Unknown, result.Tier);
        Assert.True(result.CanUpscale);
        Assert.False(result.CanInterpolate);
        Assert.False(result.DlssAvailable);
        Assert.Equal("no gpu", result.Error);
    }
}
