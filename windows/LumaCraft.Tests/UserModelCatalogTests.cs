using System.Security.Cryptography;
using LumaCraft.Core.Config;
using LumaCraft.Core.Models;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>用户 catalog.user.json：本地 ONNX 注册、路径逃逸/缺失/损坏校验、合并与删除。</summary>
public sealed class UserModelCatalogTests
{
    private static byte[] FakeOnnx(int length = 64)
    {
        var bytes = new byte[length];
        bytes[0] = 0x08; // protobuf field 1 (ir_version) + varint，足以通过轻量校验
        bytes[1] = 0x07;
        for (int i = 2; i < length; i++)
        {
            bytes[i] = (byte)(i * 31);
        }

        return bytes;
    }

    private static ModelDescriptor Descriptor(
        string id = "custom-model",
        string fileName = "custom/model.onnx",
        string license = "MIT",
        string sha256 = "")
    {
        return new ModelDescriptor
        {
            Id = id,
            DisplayName = "自定义模型",
            FileName = fileName,
            Url = string.Empty,
            Sha256 = sha256,
            SizeBytes = 0,
            License = license,
            Description = "单元测试模型"
        };
    }

    private static string BuiltInCatalog(TempDirectory temp)
    {
        return temp.WriteFile(
            "builtin-catalog.json",
            """{"version":1,"models":[{"id":"base","displayName":"内置","fileName":"base.onnx","url":"","sha256":"","sizeBytes":0,"license":"MIT","description":""}]}""");
    }

    [Fact]
    public async Task RegisterLocalModel_WritesUserCatalogWithShaAndSize()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        byte[] payload = FakeOnnx();
        string local = Path.Combine(temp.Path, "local-model.onnx");
        await File.WriteAllBytesAsync(local, payload);
        string userPath = AppPaths.GetUserCatalogPath(modelsDirectory);
        var store = new UserModelCatalogStore(userPath);

        ModelDescriptor stored = await store.RegisterLocalModelAsync(Descriptor(), local);

        Assert.True(File.Exists(userPath));
        Assert.Equal(payload.Length, stored.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), stored.Sha256);

        ModelCatalog merged = ModelCatalog.LoadWithUserCatalog(BuiltInCatalog(temp), modelsDirectory);
        Assert.Equal(2, merged.Models.Count);
        ModelDescriptor custom = merged.Get("custom-model");
        Assert.Equal("custom/model.onnx", custom.FileName);
        Assert.Equal(payload.Length, custom.SizeBytes);
        Assert.True(custom.HasSha256);
    }

    [Fact]
    public async Task RegisterLocalModel_MissingOrCorruptFile_Throws()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        var store = new UserModelCatalogStore(AppPaths.GetUserCatalogPath(modelsDirectory));

        await Assert.ThrowsAsync<UserCatalogException>(() =>
            store.RegisterLocalModelAsync(Descriptor(), Path.Combine(temp.Path, "missing.onnx")));

        string corrupt = Path.Combine(temp.Path, "corrupt.onnx");
        await File.WriteAllTextAsync(corrupt, "this is definitely not a protobuf model");
        await Assert.ThrowsAsync<UserCatalogException>(() =>
            store.RegisterLocalModelAsync(Descriptor(), corrupt));
    }

    [Fact]
    public async Task RegisterLocalModel_PathTraversalFileName_IsRejected()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        string local = Path.Combine(temp.Path, "local.onnx");
        await File.WriteAllBytesAsync(local, FakeOnnx());
        var store = new UserModelCatalogStore(AppPaths.GetUserCatalogPath(modelsDirectory));

        await Assert.ThrowsAsync<ModelCatalogException>(() =>
            store.RegisterLocalModelAsync(Descriptor(fileName: "../escape.onnx"), local));

        await Assert.ThrowsAsync<ModelCatalogException>(() =>
            store.RegisterLocalModelAsync(Descriptor(fileName: "C:/escape.onnx"), local));
    }

    [Fact]
    public async Task RegisterLocalModel_ShaMismatch_Throws()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        string local = Path.Combine(temp.Path, "local.onnx");
        await File.WriteAllBytesAsync(local, FakeOnnx());
        var store = new UserModelCatalogStore(AppPaths.GetUserCatalogPath(modelsDirectory));

        await Assert.ThrowsAsync<UserCatalogException>(() =>
            store.RegisterLocalModelAsync(Descriptor(sha256: new string('a', 64)), local));
    }

    [Fact]
    public async Task RegisterLocalModel_SameIdOverridesAndRemoveDeletes()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        string local = Path.Combine(temp.Path, "local.onnx");
        await File.WriteAllBytesAsync(local, FakeOnnx());
        var store = new UserModelCatalogStore(AppPaths.GetUserCatalogPath(modelsDirectory));

        await store.RegisterLocalModelAsync(Descriptor(), local);
        await store.RegisterLocalModelAsync(Descriptor(fileName: "custom/model2.onnx"), local);

        ModelCatalog afterOverride = store.Load();
        Assert.Single(afterOverride.Models);
        Assert.Equal("custom/model2.onnx", afterOverride.Get("custom-model").FileName);

        Assert.True(store.Remove("CUSTOM-MODEL"));
        Assert.Empty(store.Load().Models);
        Assert.False(store.Remove("custom-model"));
    }

    [Fact]
    public void CorruptUserCatalog_LoadThrowsAndLoadOrEmptyWarns()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        string userPath = temp.WriteFile("models/catalog.user.json", "{ broken");
        var store = new UserModelCatalogStore(userPath);

        Assert.Throws<UserCatalogException>(() => store.Load());

        ModelCatalog fallback = store.LoadOrEmpty(out string? warning);
        Assert.Empty(fallback.Models);
        Assert.Contains("解析失败", warning);
    }

    [Fact]
    public void LoadWithUserCatalog_MergesAndOverridesBuiltIn()
    {
        using var temp = new TempDirectory();
        string modelsDirectory = Path.Combine(temp.Path, "models");
        Directory.CreateDirectory(modelsDirectory);
        string userPath = temp.WriteFile(
            "models/catalog.user.json",
            """{"version":2,"models":[{"id":"base","displayName":"用户覆盖","fileName":"base.onnx","url":"","sha256":"","sizeBytes":5,"license":"MIT","description":""},{"id":"extra","displayName":"新增","fileName":"extra.onnx","url":"","sha256":"","sizeBytes":0,"license":"Apache-2.0","description":""}]}""");
        Assert.True(File.Exists(userPath));

        ModelCatalog merged = ModelCatalog.LoadWithUserCatalog(BuiltInCatalog(temp), modelsDirectory);

        Assert.Equal(2, merged.Models.Count);
        Assert.Equal("用户覆盖", merged.Get("base").DisplayName);
    }

    [Fact]
    public void ToJson_SerializesOnlyKnownFields()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(
            """{"version":1,"models":[{"id":"m","displayName":"M","fileName":"m.onnx","url":"","sha256":"","sizeBytes":0,"license":"MIT","description":""}]}""");

        string json = catalog.ToJson();

        Assert.Contains("\"id\": \"m\"", json);
        Assert.Contains("\"license\": \"MIT\"", json);
        Assert.DoesNotContain("normalizedSha256", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hasSha256", json, StringComparison.OrdinalIgnoreCase);

        ModelCatalog reparsed = ModelCatalog.LoadFromJson(json);
        Assert.Single(reparsed.Models);
        Assert.Equal("m", reparsed.Get("m").Id);
    }
}
