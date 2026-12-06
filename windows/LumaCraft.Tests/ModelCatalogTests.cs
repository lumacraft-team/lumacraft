using LumaCraft.Core.Models;
using Xunit;

namespace LumaCraft.Tests;

public sealed class ModelCatalogTests
{
    private static string ModelJson(
        string id = "m1",
        string displayName = "模型 1",
        string fileName = "m1.onnx",
        string url = "https://example.com/m1.onnx",
        string sha256 = "",
        long sizeBytes = 0,
        string license = "MIT",
        string description = "测试模型")
    {
        return $$"""{"id":"{{id}}","displayName":"{{displayName}}","fileName":"{{fileName}}","url":"{{url}}","sha256":"{{sha256}}","sizeBytes":{{sizeBytes}},"license":"{{license}}","description":"{{description}}"}""";
    }

    private static string CatalogJson(params string[] models)
    {
        return $$"""{"version":1,"models":[{{string.Join(",", models)}}]}""";
    }

    [Fact]
    public void Load_BundledCatalog_MatchesVerifiedSotaShortlist()
    {
        Assert.True(File.Exists(TestData.CatalogPath), $"缺少测试输入：{TestData.CatalogPath}");

        ModelCatalog catalog = ModelCatalog.Load(TestData.CatalogPath);

        Assert.Equal(1, catalog.Version);
        Assert.Equal(12, catalog.Models.Count);

        ModelDescriptor heart = catalog.Get("heart-4x-otf-gan-fp32");
        Assert.Equal("heart-4x-otf-gan/heart_4x_otf_gan_fp32_op17.onnx", heart.FileName);
        Assert.Equal("Apache-2.0", heart.License);
        Assert.Equal(74981175, heart.SizeBytes);
        Assert.Equal(
            "19e8700ce947bca61e5c6f1bbb7f12a3e8b2ca7ed13af7e5c801937df12084a7",
            heart.NormalizedSha256);
        Assert.Contains("Phips/HEART", heart.Url);

        ModelDescriptor fp16 = catalog.Get("realesrgan-x4plus-fp16");
        Assert.Equal("fp16/model.onnx", fp16.FileName);
        Assert.StartsWith("https://huggingface.co/", fp16.Url);
        Assert.Equal("BSD-3-Clause", fp16.License);
        Assert.Equal(33748905, fp16.SizeBytes);
        Assert.Equal(
            "50eedabe29b4ce798e663359e86678dac07fe75323829eaf9bcb19c3e435e7be",
            fp16.NormalizedSha256);

        ModelDescriptor int8 = catalog.Get("REALESRGAN-X4PLUS-INT8");
        Assert.Equal("int8/model.onnx", int8.FileName);
        Assert.Equal("BSD-3-Clause", int8.License);
        Assert.Equal(17166237, int8.SizeBytes);
        Assert.Equal(
            "f2c1fb815ce1a3b6a2ba66aca1d56c2dfa96464ee95da0264c49137003ce5c5b",
            int8.NormalizedSha256);

        ModelDescriptor denoise = catalog.Get("nafnet-denoise-sidd-w64");
        Assert.Equal("MIT", denoise.License);
        Assert.Contains("hugglyberry/upscale-and-refine-models", denoise.Url);
        Assert.Equal(467748365, denoise.SizeBytes);
        Assert.Equal(
            "9b8d0cf8a9563b04213e0253c6d7bf595beb49d77824bfed8facee7c59ba4d40",
            denoise.NormalizedSha256);

        // 量化去模糊模型只在 512×512 输入下可靠；目录必须说明节点会补边/分块。
        ModelDescriptor deblur = catalog.Get("nafnet-deblur");
        Assert.Equal("MIT", deblur.License);
        Assert.Contains("SachaDee/nafnetImageDebluring", deblur.Url);
        Assert.Equal(91736251, deblur.SizeBytes);
        Assert.Equal(
            "07263f416febecce10193dd648e950b22e397cf521eedab1a114ef77b2bc9587",
            deblur.NormalizedSha256);
        Assert.Contains("512×512", deblur.Description);
        Assert.Contains("256", deblur.Description);

        // RestoreFormer++：Apache-2.0 代码/权重 + FFHQ CC BY-NC-SA 数据集合规提示。
        ModelDescriptor face = catalog.Get("restoreformerpp-512");
        Assert.StartsWith("Apache-2.0", face.License);
        Assert.Contains("FFHQ", face.License);
        Assert.Contains("CC BY-NC-SA", face.License);
        Assert.Contains("dnnagy/RestoreFormerPlusPlus", face.Url);
        Assert.Equal(298068930, face.SizeBytes);
        Assert.Equal(
            "d589614d059c0fdc43083690c7eeb67b229c0452abf78e084e12c03214fda8bd",
            face.NormalizedSha256);
        Assert.Contains("不做人脸检测", face.Description);
        Assert.Contains("整图", face.Description);

        ModelDescriptor birefnetFp16 = catalog.Get("birefnet-lite-fp16");
        Assert.Equal("MIT", birefnetFp16.License);
        Assert.Contains("moonbox-dev/BiRefNet_lite-ONNX", birefnetFp16.Url);
        Assert.Equal(114538787, birefnetFp16.SizeBytes);
        Assert.Equal(
            "311cfd8088ee71224ba0687b00dfad1ed28fc05aae0ce64e87965cc3d4b29d6a",
            birefnetFp16.NormalizedSha256);
        Assert.Contains("logits", birefnetFp16.Description);
        Assert.Contains("1024", birefnetFp16.Description);

        ModelDescriptor birefnetInt8 = catalog.Get("birefnet-lite-int8");
        Assert.Equal("MIT", birefnetInt8.License);
        Assert.Equal(91738399, birefnetInt8.SizeBytes);
        Assert.Equal(
            "97dd832a68fe8e637ce679bf2e66f6e0e04e66338da62b2894659a18c1040d9d",
            birefnetInt8.NormalizedSha256);

        // 视频补帧模型保持不变。
        ModelDescriptor rife = catalog.Get("rife-v425-lite");
        Assert.Equal("MIT", rife.License);
        Assert.Contains("t9749/rife-4.25-lite-onnx", rife.Url);
        Assert.Equal(22677513, rife.SizeBytes);
        Assert.Equal(
            "702802d0862ab78f2d72133c6bc3768e7e89b81756f7cd51d1055a2fe3d06577",
            rife.NormalizedSha256);
        Assert.Equal("rife-v425-lite/rife_v425lite.onnx", rife.FileName);

        ModelDescriptor lama = catalog.Get("lama-inpaint-fp16");
        Assert.Equal("Apache-2.0", lama.License);
        Assert.Equal(110513159, lama.SizeBytes);
        Assert.Equal(
            "11ba60a0e23344f7d42d2aba31cf9a599e9d1b3bb265b41b68595e2a2d72df16",
            lama.NormalizedSha256);
        Assert.Equal("lama-inpaint-fp16/lama_fp16.onnx", lama.FileName);

        // 视频专用 2x 超分模型：2x 输出 4K，避免逐帧 4x 到 8K。
        ModelDescriptor x2 = catalog.Get("realesrgan-x2plus-fp32");
        Assert.Equal("x2plus/model.onnx", x2.FileName);
        Assert.Equal("BSD-3-Clause", x2.License);
        Assert.Equal(67116767, x2.SizeBytes);
        Assert.Equal(
            "4b650e0f8cc10057635e24ac411902a54307401fb6c9f265bf6e1eaf9ae7c949",
            x2.NormalizedSha256);
        Assert.Contains("JoPmt/Real_Esrgan_x2_Onnx_Tflite_Tfjs", x2.Url);

        Assert.All(catalog.Models, static m =>
        {
            Assert.EndsWith(".onnx", m.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.True(m.SizeBytes > 0);
            Assert.True(m.HasSha256);
            // 主站被部分网络拦截时允许使用 hf-mirror 镜像；两者都是 Hugging Face 内容。
            Assert.True(
                m.Url.StartsWith("https://huggingface.co/", StringComparison.Ordinal) ||
                m.Url.StartsWith("https://hf-mirror.com/", StringComparison.Ordinal),
                $"模型 {m.Id} 的下载地址不是 Hugging Face/镜像：{m.Url}");
        });

        // 已移除来源/许可证不清晰的模型，禁止重新引入这些镜像。
        Assert.Null(catalog.Find("gfpgan-v1.4"));
        Assert.Null(catalog.Find("gpen-bfr-512"));
        Assert.Null(catalog.Find("u2net"));
    }

    [Fact]
    public void LoadFromJson_EmptyModels_IsAllowed()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson("""{"version":2,"models":[]}""");
        Assert.Equal(2, catalog.Version);
        Assert.Empty(catalog.Models);
    }

    [Fact]
    public void LoadFromJson_DuplicateId_Throws()
    {
        string json = CatalogJson(
            ModelJson(id: "a", fileName: "a.onnx"),
            ModelJson(id: "A", fileName: "b.onnx"));

        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(json));
        Assert.Contains("id 重复", ex.Message);
    }

    [Fact]
    public void LoadFromJson_DuplicateFileName_Throws()
    {
        string json = CatalogJson(
            ModelJson(id: "a", fileName: "shared.onnx"),
            ModelJson(id: "b", fileName: "shared.onnx"));

        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(json));
        Assert.Contains("文件名重复", ex.Message);
    }

    [Fact]
    public void LoadFromJson_MissingRequiredFields_Throws()
    {
        string missingDisplay = ModelJson().Replace("\"displayName\":\"模型 1\",", string.Empty);
        Assert.Contains("displayName",
            Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(CatalogJson(missingDisplay))).Message);

        string missingSha = ModelJson().Replace("\"sha256\":\"\",", string.Empty);
        Assert.Contains("sha256",
            Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(CatalogJson(missingSha))).Message);

        string missingSize = ModelJson().Replace("\"sizeBytes\":0,", string.Empty);
        Assert.Contains("sizeBytes",
            Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(CatalogJson(missingSize))).Message);

        string missingLicense = ModelJson().Replace("\"license\":\"MIT\",", string.Empty);
        Assert.Contains("license",
            Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(CatalogJson(missingLicense))).Message);
    }

    [Fact]
    public void LoadFromJson_InvalidSha256_Throws()
    {
        string shortSha = CatalogJson(ModelJson(sha256: new string('a', 63)));
        Assert.Contains("sha256",
            Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(shortSha)).Message);

        string nonHex = CatalogJson(ModelJson(sha256: new string('z', 64)));
        Assert.Contains("sha256",
            Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(nonHex)).Message);
    }

    [Fact]
    public void LoadFromJson_ValidSha256_IsNormalized()
    {
        string upper = new string('A', 64);
        ModelCatalog catalog = ModelCatalog.LoadFromJson(CatalogJson(ModelJson(sha256: upper)));
        ModelDescriptor model = catalog.Get("m1");
        Assert.True(model.HasSha256);
        Assert.Equal(new string('a', 64), model.NormalizedSha256);
    }

    [Theory]
    [InlineData("ftp://example.com/model.onnx")]
    [InlineData("model.onnx")]
    [InlineData("javascript:alert(1)")]
    public void LoadFromJson_InvalidUrl_Throws(string url)
    {
        string json = CatalogJson(ModelJson(url: url));
        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(json));
        Assert.Contains("url", ex.Message);
    }

    [Theory]
    [InlineData("../evil.onnx")]
    [InlineData("sub/../../evil.onnx")]
    [InlineData("C:/evil.onnx")]
    [InlineData("/absolute/evil.onnx")]
    public void LoadFromJson_PathTraversalFileName_Throws(string fileName)
    {
        string json = CatalogJson(ModelJson(fileName: fileName));
        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(json));
        Assert.Contains("fileName", ex.Message);
    }

    [Fact]
    public void LoadFromJson_NonOnnxFile_Throws()
    {
        string json = CatalogJson(ModelJson(fileName: "model.bin"));
        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(json));
        Assert.Contains(".onnx", ex.Message);
    }

    [Fact]
    public void LoadFromJson_InvalidVersion_Throws()
    {
        var ex = Assert.Throws<ModelCatalogException>(
            () => ModelCatalog.LoadFromJson("""{"version":0,"models":[]}"""));
        Assert.Contains("version", ex.Message);

        var stringVersion = Assert.Throws<ModelCatalogException>(
            () => ModelCatalog.LoadFromJson("""{"version":"1","models":[]}"""));
        Assert.Contains("version", stringVersion.Message);
    }

    [Fact]
    public void LoadFromJson_NegativeSize_Throws()
    {
        string json = CatalogJson(ModelJson(sizeBytes: -1));
        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson(json));
        Assert.Contains("sizeBytes", ex.Message);
    }

    [Fact]
    public void LoadFromJson_RootArray_IsAccepted()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(
            $$"""[{{ModelJson(id: "solo", fileName: "solo.onnx")}}]""");

        Assert.Equal(1, catalog.Version);
        Assert.Single(catalog.Models);
    }

    [Fact]
    public void LoadFromJson_UnknownFields_AreIgnored()
    {
        string model = ModelJson();
        model = model.Insert(model.Length - 1, ",\"extra\":123");
        string json = CatalogJson(model).Replace("\"version\":1,", "\"version\":1,\"unknownRoot\":\"x\",");

        ModelCatalog catalog = ModelCatalog.LoadFromJson(json);
        Assert.Single(catalog.Models);
    }

    [Fact]
    public void LoadFromJson_InvalidJson_Throws()
    {
        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson("{not json"));
        Assert.Contains("不是合法 JSON", ex.Message);

        var rootEx = Assert.Throws<ModelCatalogException>(() => ModelCatalog.LoadFromJson("42"));
        Assert.Contains("根节点", rootEx.Message);
    }

    [Fact]
    public void Merge_UserCatalog_OverridesByIdAndAppendsNewEntries()
    {
        ModelCatalog baseCatalog = ModelCatalog.LoadFromJson(CatalogJson(
            ModelJson(id: "m1", displayName: "基础", fileName: "m1.onnx"),
            ModelJson(id: "base-only", fileName: "base.onnx")));

        ModelCatalog overrides = ModelCatalog.LoadFromJson(CatalogJson(
            ModelJson(id: "m1", displayName: "覆盖", fileName: "m1.onnx", url: "https://example.com/override.onnx"),
            ModelJson(id: "m2", fileName: "m2.onnx")));

        ModelCatalog merged = baseCatalog.Merge(overrides);

        Assert.Equal(3, merged.Models.Count);
        Assert.Equal("覆盖", merged.Get("m1").DisplayName);
        Assert.Equal("https://example.com/override.onnx", merged.Get("m1").Url);
        Assert.NotNull(merged.Find("base-only"));
        Assert.NotNull(merged.Find("m2"));
        Assert.Equal(new[] { "m1", "base-only", "m2" }, merged.Models.Select(static m => m.Id).ToArray());
    }

    [Fact]
    public void Merge_FileNameCollisionBetweenDifferentIds_Throws()
    {
        ModelCatalog baseCatalog = ModelCatalog.LoadFromJson(
            CatalogJson(ModelJson(id: "m1", fileName: "m1.onnx")));
        ModelCatalog overrides = ModelCatalog.LoadFromJson(
            CatalogJson(ModelJson(id: "m2", fileName: "m1.onnx")));

        var ex = Assert.Throws<ModelCatalogException>(() => baseCatalog.Merge(overrides));
        Assert.Contains("占用", ex.Message);
    }

    [Fact]
    public void Load_UserCatalogMissing_IsIgnored()
    {
        using var temp = new TempDirectory();
        string basePath = temp.WriteFile("catalog.json", CatalogJson(ModelJson()));

        ModelCatalog catalog = ModelCatalog.Load(basePath, Path.Combine(temp.Path, "user-missing.json"));
        Assert.Single(catalog.Models);
    }

    [Fact]
    public void Load_UserCatalogInvalid_ThrowsWithUserPath()
    {
        using var temp = new TempDirectory();
        string basePath = temp.WriteFile("catalog.json", CatalogJson(ModelJson()));
        string userPath = temp.WriteFile("user.json", "{ broken json");

        var ex = Assert.Throws<ModelCatalogException>(() => ModelCatalog.Load(basePath, userPath));
        Assert.Contains("用户模型目录", ex.Message);
    }

    [Fact]
    public void Load_BaseCatalogMissing_Throws()
    {
        using var temp = new TempDirectory();
        var ex = Assert.Throws<ModelCatalogException>(
            () => ModelCatalog.Load(Path.Combine(temp.Path, "missing.json")));
        Assert.Contains("不存在", ex.Message);
    }

    [Fact]
    public void Get_UnknownId_ThrowsWithAvailableModels()
    {
        ModelCatalog catalog = ModelCatalog.LoadFromJson(CatalogJson(ModelJson(id: "known")));
        var ex = Assert.Throws<ModelCatalogException>(() => catalog.Get("unknown"));
        Assert.Contains("known", ex.Message);
        Assert.Null(catalog.Find("unknown"));
    }
}
