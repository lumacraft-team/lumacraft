using LumaCraft.Core.Config;
using LumaCraft.Core.Models;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>Core 设置 / 路径 / 模型目录解析测试（不触碰真实 %LOCALAPPDATA%）。</summary>
public sealed class ConfigTests
{
    [Fact]
    public void Settings_RoundTrip_PersistsAllFields()
    {
        using var temp = new TempDirectory();
        string path = Path.Combine(temp.Path, "settings.json");
        var store = new SettingsStore(path);
        var settings = new AppSettings
        {
            ModelDirectory = @"D:\Models 空间",
            FfmpegPath = @"D:\Tools\ffmpeg.exe",
            ExportDirectory = @"D:\导出 目录",
            WorkflowDirectory = @"D:\workflows",
            LogDirectory = @"D:\logs",
            TempDirectory = @"D:\temp",
            Theme = "teal-orange",
            PreferCuda = false,
            TileSize = 512,
            TileOverlap = 64
        };

        store.Save(settings);

        SettingsLoadResult loaded = new SettingsStore(path).Load();
        Assert.False(loaded.HasWarnings);
        Assert.True(loaded.LoadedFromFile);
        Assert.Equal(@"D:\Models 空间", loaded.Settings.ModelDirectory);
        Assert.Equal(@"D:\Tools\ffmpeg.exe", loaded.Settings.FfmpegPath);
        Assert.Equal(@"D:\导出 目录", loaded.Settings.ExportDirectory);
        Assert.Equal("teal-orange", loaded.Settings.Theme);
        Assert.False(loaded.Settings.PreferCuda);
        Assert.Equal(512, loaded.Settings.TileSize);
        Assert.Equal(64, loaded.Settings.TileOverlap);
    }

    [Fact]
    public void Load_MissingFile_ReturnsDefaultsWithoutWarning()
    {
        using var temp = new TempDirectory();
        var store = new SettingsStore(Path.Combine(temp.Path, "missing", "settings.json"));

        SettingsLoadResult result = store.Load();

        Assert.False(result.LoadedFromFile);
        Assert.False(result.HasWarnings);
        Assert.Equal(AppSettings.CurrentVersion, result.Settings.Version);
        Assert.Equal(AppSettings.DefaultTheme, result.Settings.Theme);
        Assert.Equal(256, result.Settings.TileSize);
    }

    [Fact]
    public void Load_InvalidJson_FallsBackToDefaultsWithWarning()
    {
        using var temp = new TempDirectory();
        string path = temp.WriteFile("settings.json", "{ this is not json");
        var store = new SettingsStore(path);

        SettingsLoadResult result = store.Load();

        Assert.True(result.HasWarnings);
        Assert.Contains("默认设置", result.Warnings[0]);
        Assert.Equal(256, result.Settings.TileSize);
    }

    [Fact]
    public void Load_FutureVersion_FallsBackToDefaults()
    {
        using var temp = new TempDirectory();
        string path = temp.WriteFile(
            "settings.json",
            $$"""{"version":{{AppSettings.CurrentVersion + 1}},"theme":"light","idle":true}""");

        SettingsLoadResult result = new SettingsStore(path).Load();

        Assert.True(result.HasWarnings);
        Assert.Contains("高于当前支持", string.Join(";", result.Warnings));
        Assert.Equal(AppSettings.DefaultTheme, result.Settings.Theme);
    }

    [Fact]
    public void Load_OutOfRangeValues_AreNormalized()
    {
        using var temp = new TempDirectory();
        string path = temp.WriteFile(
            "settings.json",
            """{"version":1,"theme":"不存在","tileSize":99999,"tileOverlap":99999,"preferCuda":false}""");

        SettingsLoadResult result = new SettingsStore(path).Load();

        Assert.True(result.HasWarnings);
        Assert.Equal(AppSettings.DefaultTheme, result.Settings.Theme);
        Assert.Equal(256, result.Settings.TileSize);
        Assert.True(result.Settings.TileOverlap < result.Settings.TileSize);
        Assert.False(result.Settings.PreferCuda);
    }

    [Fact]
    public void Normalize_ClampsTileOverlapAndTheme()
    {
        var settings = new AppSettings { Theme = "CYBER", TileSize = 100, TileOverlap = 80 };

        Assert.True(settings.Normalize());
        Assert.Equal("cyber", settings.Theme);
        Assert.Equal(100, settings.TileSize);
        Assert.InRange(settings.TileOverlap, 0, 49);
    }

    [Fact]
    public void ResolveDirectory_EmptyOrRelative_FallsBack()
    {
        string fallback = Path.Combine(Path.GetTempPath(), "lumacraft-fallback");

        Assert.Equal(fallback, AppPaths.ResolveDirectory(null, fallback));
        Assert.Equal(fallback, AppPaths.ResolveDirectory("   ", fallback));
        Assert.Equal(fallback, AppPaths.ResolveDirectory("relative\\dir", fallback));

        string absolute = Path.Combine(Path.GetTempPath(), "lumacraft-absolute");
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(absolute)),
            AppPaths.ResolveDirectory(absolute + Path.DirectorySeparatorChar, fallback));
    }

    [Fact]
    public void TryNormalizeDirectory_RejectsRelativeAndInvalid()
    {
        Assert.False(AppPaths.TryNormalizeDirectory("relative", out _, out string? error));
        Assert.Contains("绝对路径", error);

        Assert.False(AppPaths.TryNormalizeDirectory("", out _, out _));

        using var temp = new TempDirectory();
        Assert.True(AppPaths.TryNormalizeDirectory(temp.Path, out string? normalized, out _));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(temp.Path)), normalized);
    }

    [Fact]
    public void CheckDirectory_DetectsMissingAndCreatesWhenRequested()
    {
        using var temp = new TempDirectory();
        string missing = Path.Combine(temp.Path, "new-dir");

        DirectoryCheckResult notCreated = AppPaths.CheckDirectory(missing);
        Assert.False(notCreated.IsUsable);
        Assert.False(Directory.Exists(missing));

        DirectoryCheckResult created = AppPaths.CheckDirectory(missing, createIfMissing: true);
        Assert.True(created.IsUsable);
        Assert.True(Directory.Exists(missing));
        Assert.True(created.Writable);
    }

    [Fact]
    public void CheckDirectory_FlagsInsufficientSpace()
    {
        using var temp = new TempDirectory();

        DirectoryCheckResult result = AppPaths.CheckDirectory(
            temp.Path, requiredFreeBytes: long.MaxValue);

        Assert.False(result.IsUsable);
        Assert.Contains("磁盘剩余空间不足", result.Error);
    }

    [Fact]
    public void CheckDirectory_FileAsDirectory_IsRejected()
    {
        using var temp = new TempDirectory();
        string file = temp.WriteFile("not-a-dir.txt", "x");

        DirectoryCheckResult result = AppPaths.CheckDirectory(file, createIfMissing: true);

        Assert.False(result.IsUsable);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void PathHelpers_CompareCaseAndContainment()
    {
        using var temp = new TempDirectory();
        string child = Path.Combine(temp.Path, "sub", "model.onnx");

        Assert.True(AppPaths.IsPathWithin(child, temp.Path));
        Assert.True(AppPaths.IsPathWithin(temp.Path, temp.Path));
        Assert.False(AppPaths.IsPathWithin(Path.Combine(temp.Path, "..", "escape.onnx"), temp.Path));

        string upper = temp.Path.ToUpperInvariant();
        if (OperatingSystem.IsWindows())
        {
            Assert.True(AppPaths.PathsEqual(temp.Path, upper));
        }
    }

    [Fact]
    public void ModelManager_ResolveModelsDirectory_UsesConfiguredAndFallsBack()
    {
        using var temp = new TempDirectory();
        string configured = Path.Combine(temp.Path, "models-config");
        string fallback = Path.Combine(temp.Path, "models-default");
        Directory.CreateDirectory(fallback);

        var settings = new AppSettings { ModelDirectory = configured };
        string resolved = ModelManager.ResolveModelsDirectory(settings, fallback, out string? warning);
        Assert.Null(warning);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)), resolved);

        settings.ModelDirectory = "relative-models";
        string fallbackResolved = ModelManager.ResolveModelsDirectory(settings, fallback, out string? warning2);
        Assert.Equal(fallback, fallbackResolved);
        Assert.Contains("回退默认目录", warning2);

        string file = temp.WriteFile("blocker.txt", "x");
        settings.ModelDirectory = file;
        string fileFallback = ModelManager.ResolveModelsDirectory(settings, fallback, out string? warning3);
        Assert.Equal(fallback, fileFallback);
        Assert.NotNull(warning3);
    }

    [Fact]
    public void ModelManager_FromSettings_UsesConfiguredDirectory()
    {
        using var temp = new TempDirectory();
        string models = Path.Combine(temp.Path, "models-from-settings");
        var settings = new AppSettings { ModelDirectory = models };
        ModelCatalog catalog = ModelCatalog.LoadFromJson(
            """{"version":1,"models":[]}""");

        using var manager = new ModelManager(catalog, settings);

        Assert.Null(manager.DirectoryFallbackWarning);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(models)), manager.ModelsDirectory);
    }
}
