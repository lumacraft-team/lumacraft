using System.Security.Cryptography;
using LumaCraft.Core.Models;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>模型管理器离线测试：导入、SHA 校验、删除、路径安全与磁盘检查（不访问网络）。</summary>
public sealed class ModelManagerTests
{
    private static string ModelJson(
        string id,
        string fileName,
        string sha256 = "",
        string url = "",
        long sizeBytes = 0)
    {
        return $$"""{"id":"{{id}}","displayName":"测试模型","fileName":"{{fileName}}","url":"{{url}}","sha256":"{{sha256}}","sizeBytes":{{sizeBytes}},"license":"MIT","description":""}""";
    }

    private static ModelCatalog Catalog(params string[] models)
    {
        return ModelCatalog.LoadFromJson($$"""{"version":1,"models":[{{string.Join(",", models)}}]}""");
    }

    private static string Sha256Hex(byte[] data)
    {
        return Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    }

    [Fact]
    public async Task ImportLocal_ValidOnnx_CopiesAndCanBeDeleted()
    {
        using var temp = new TempDirectory();
        byte[] payload = [1, 2, 3, 4, 5, 6];
        string source = Path.Combine(temp.Path, "source.onnx");
        await File.WriteAllBytesAsync(source, payload);

        ModelCatalog catalog = Catalog(ModelJson("m1", "sub/m1.onnx"));
        using var manager = new ModelManager(catalog, Path.Combine(temp.Path, "models-root"));

        string imported = await manager.ImportLocalAsync("m1", source);

        Assert.True(File.Exists(imported));
        byte[] importedBytes = await File.ReadAllBytesAsync(imported);
        Assert.True(payload.SequenceEqual(importedBytes));
        Assert.True(manager.IsInstalled("m1"));
        Assert.NotNull(manager.TryGetInstalledPath("m1"));
        Assert.EndsWith(
            Path.Combine("sub", "m1.onnx"),
            manager.GetModelPath(catalog.Get("m1")),
            StringComparison.OrdinalIgnoreCase);

        Assert.True(manager.DeleteModel("m1"));
        Assert.False(File.Exists(imported));
        Assert.False(manager.IsInstalled("m1"));
    }

    [Fact]
    public async Task ImportLocal_CorrectSha256_Succeeds()
    {
        using var temp = new TempDirectory();
        byte[] payload = [10, 20, 30, 40];
        string source = Path.Combine(temp.Path, "model.onnx");
        await File.WriteAllBytesAsync(source, payload);

        string sha = Sha256Hex(payload);
        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx", sha256: sha));
        using var manager = new ModelManager(catalog, Path.Combine(temp.Path, "models-root"));

        await manager.ImportLocalAsync("m1", source);
        Assert.True(await manager.VerifySha256Async(catalog.Get("m1")));
        Assert.Equal(sha, await manager.ComputeSha256Async(catalog.Get("m1")));
    }

    [Fact]
    public async Task ImportLocal_ShaMismatch_ThrowsAndCleansTemporaryFiles()
    {
        using var temp = new TempDirectory();
        byte[] payload = [1, 2, 3];
        string source = Path.Combine(temp.Path, "model.onnx");
        await File.WriteAllBytesAsync(source, payload);

        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx", sha256: new string('a', 64)));
        string modelsRoot = Path.Combine(temp.Path, "models-root");
        using var manager = new ModelManager(catalog, modelsRoot);

        await Assert.ThrowsAsync<ModelIntegrityException>(() => manager.ImportLocalAsync("m1", source));

        Assert.False(File.Exists(Path.Combine(modelsRoot, "m1.onnx")));
        Assert.Empty(Directory.GetFiles(modelsRoot, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ImportLocal_NonOnnxOrMissing_Throws()
    {
        using var temp = new TempDirectory();
        string binSource = Path.Combine(temp.Path, "model.bin");
        await File.WriteAllBytesAsync(binSource, [1, 2, 3]);

        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx"));
        using var manager = new ModelManager(catalog, Path.Combine(temp.Path, "models-root"));

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(
            () => manager.ImportLocalAsync("m1", binSource));
        Assert.Contains(".onnx", ex.Message);

        await Assert.ThrowsAsync<ModelNotFoundException>(
            () => manager.ImportLocalAsync("m1", Path.Combine(temp.Path, "missing.onnx")));
    }

    [Fact]
    public async Task EnsureModel_InstalledWithMatchingSha_ReturnsWithoutNetwork()
    {
        using var temp = new TempDirectory();
        byte[] payload = [7, 7, 7, 7];
        string modelsRoot = Path.Combine(temp.Path, "models-root");
        Directory.CreateDirectory(modelsRoot);
        string target = Path.Combine(modelsRoot, "m1.onnx");
        await File.WriteAllBytesAsync(target, payload);

        string sha = Sha256Hex(payload);
        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx", sha256: sha, url: "https://example.invalid/m1.onnx"));
        using var manager = new ModelManager(catalog, modelsRoot);

        string path = await manager.EnsureModelAsync("m1");
        Assert.Equal(target, path);

        ModelInstallStatus status = manager.GetInstallStatus(catalog.Get("m1"));
        Assert.True(status.IsInstalled);
        Assert.Equal(payload.Length, status.SizeOnDisk);
    }

    [Fact]
    public async Task VerifySha256_Mismatch_ReturnsFalse()
    {
        using var temp = new TempDirectory();
        string modelsRoot = Path.Combine(temp.Path, "models-root");
        Directory.CreateDirectory(modelsRoot);
        await File.WriteAllBytesAsync(Path.Combine(modelsRoot, "m1.onnx"), [1, 2, 3]);

        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx", sha256: new string('b', 64)));
        using var manager = new ModelManager(catalog, modelsRoot);

        Assert.False(await manager.VerifySha256Async(catalog.Get("m1")));
    }

    [Fact]
    public async Task Download_WithoutUrl_ThrowsBeforeNetwork()
    {
        using var temp = new TempDirectory();
        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx"));
        using var manager = new ModelManager(catalog, Path.Combine(temp.Path, "models-root"));

        var ex = await Assert.ThrowsAsync<ModelDownloadException>(() => manager.DownloadAsync("m1"));
        Assert.Contains("没有下载地址", ex.Message);
    }

    [Fact]
    public async Task Download_InsufficientDiskSpace_ThrowsEarly()
    {
        using var temp = new TempDirectory();
        ModelCatalog catalog = Catalog(ModelJson(
            "m1", "m1.onnx", url: "https://example.invalid/m1.onnx", sizeBytes: 1_000_000));

        var options = new ModelManagerOptions { DiskSafetyMarginBytes = long.MaxValue };
        using var manager = new ModelManager(catalog, Path.Combine(temp.Path, "models-root"), options: options);

        await Assert.ThrowsAsync<ModelDiskSpaceException>(() => manager.DownloadAsync("m1"));
    }

    [Fact]
    public void GetInstallStatus_MissingModel_IsNotInstalled()
    {
        using var temp = new TempDirectory();
        ModelCatalog catalog = Catalog(ModelJson("m1", "m1.onnx"));
        using var manager = new ModelManager(catalog, Path.Combine(temp.Path, "models-root"));

        ModelInstallStatus status = manager.GetInstallStatus(catalog.Get("m1"));
        Assert.False(status.IsInstalled);
        Assert.Equal(0, status.SizeOnDisk);
        Assert.Null(manager.TryGetInstalledPath("m1"));
        Assert.False(manager.IsInstalled("unknown-model"));
    }
}
