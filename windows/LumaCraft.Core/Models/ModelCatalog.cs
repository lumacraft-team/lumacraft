using System.Text;
using System.Text.Json;
using LumaCraft.Core.Config;

namespace LumaCraft.Core.Models;

/// <summary>模型目录 / 模型元数据不合法时抛出。</summary>
public sealed class ModelCatalogException : Exception
{
    public ModelCatalogException(string message) : base(message) { }

    public ModelCatalogException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// 模型目录：读取 models/catalog.json（内置）并与用户目录（可选）按 id 合并。
///
/// 校验策略：
/// - 结构错误、必填字段缺失、id / 文件名重复、非法路径 / URL / SHA256 一律抛出精确异常；
/// - 未知字段与未知根属性忽略，方便后续扩展而不破坏旧版本；
/// - 合并时用户条目覆盖内置条目（同 id），其余保持声明顺序。
/// </summary>
public sealed class ModelCatalog
{
    /// <summary>目录 JSON 最大字符数（2 MiB）。</summary>
    public const int MaxCatalogBytes = 2 * 1024 * 1024;

    /// <summary>单目录最多模型数，防止异常文件打爆内存。</summary>
    public const int MaxModels = 1000;

    private readonly IReadOnlyList<ModelDescriptor> _models;
    private readonly IReadOnlyDictionary<string, ModelDescriptor> _byId;

    internal ModelCatalog(int version, IReadOnlyList<ModelDescriptor> models)
    {
        Version = version;
        _models = models;
        _byId = models.ToDictionary(static m => m.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>目录版本号（正整数）。</summary>
    public int Version { get; }

    /// <summary>全部模型（按声明顺序）。</summary>
    public IReadOnlyList<ModelDescriptor> Models => _models;

    /// <summary>按 id 索引（大小写不敏感）。</summary>
    public IReadOnlyDictionary<string, ModelDescriptor> ById => _byId;

    /// <summary>创建空目录（用户 catalog 不存在时使用）。</summary>
    public static ModelCatalog CreateEmpty(int version = 1) => new(version, []);

    /// <summary>
    /// 加载内置目录并合并模型目录下的 <c>catalog.user.json</c>。
    /// 用户目录不存在时仅返回内置目录；存在但损坏时抛出带路径的精确异常。
    /// </summary>
    public static ModelCatalog LoadWithUserCatalog(string builtInCatalogPath, string modelsDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelsDirectory))
        {
            return Load(builtInCatalogPath);
        }

        return Load(builtInCatalogPath, AppPaths.GetUserCatalogPath(modelsDirectory));
    }

    /// <summary>
    /// 从磁盘加载内置目录；<paramref name="userCatalogPath"/> 存在时加载并覆盖合并。
    /// 用户目录不存在则跳过；存在但损坏则抛出（调用方可自行降级为仅内置目录）。
    /// </summary>
    public static ModelCatalog Load(string catalogPath, string? userCatalogPath = null)
    {
        if (string.IsNullOrWhiteSpace(catalogPath))
        {
            throw new ModelCatalogException("模型目录路径不能为空。");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(catalogPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ModelCatalogException($"模型目录路径非法：{catalogPath}（{ex.Message}）", ex);
        }

        string text = ReadCatalogText(fullPath);
        ModelCatalog baseCatalog = LoadFromJson(text, fullPath);

        if (string.IsNullOrWhiteSpace(userCatalogPath))
        {
            return baseCatalog;
        }

        string userFullPath;
        try
        {
            userFullPath = Path.GetFullPath(userCatalogPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ModelCatalogException($"用户模型目录路径非法：{userCatalogPath}（{ex.Message}）", ex);
        }

        if (!File.Exists(userFullPath))
        {
            // 用户目录尚未创建属于正常情况，静默跳过
            return baseCatalog;
        }

        try
        {
            string userText = ReadCatalogText(userFullPath);
            ModelCatalog userCatalog = LoadFromJson(userText, userFullPath);
            return baseCatalog.Merge(userCatalog);
        }
        catch (ModelCatalogException ex)
        {
            throw new ModelCatalogException($"用户模型目录“{userFullPath}”解析失败：{ex.Message}", ex);
        }
    }

    /// <summary>从 JSON 文本解析目录。支持根对象（version + models）或根数组两种形态。</summary>
    public static ModelCatalog LoadFromJson(string json, string sourceName = "模型目录")
    {
        if (json is null)
        {
            throw new ArgumentNullException(nameof(json));
        }

        if (json.Length > MaxCatalogBytes)
        {
            throw new ModelCatalogException(
                $"{sourceName} 过大（{json.Length:N0} 字符，上限 {MaxCatalogBytes:N0}）。");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 32
            });
        }
        catch (JsonException ex)
        {
            throw new ModelCatalogException($"{sourceName} 不是合法 JSON：{ex.Message}", ex);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            int version = 1;
            JsonElement modelsElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                modelsElement = root;
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (TryGetPropertyIgnoreCase(root, "version", out JsonElement versionElement) &&
                    versionElement.ValueKind != JsonValueKind.Null)
                {
                    if (versionElement.ValueKind != JsonValueKind.Number ||
                        !versionElement.TryGetInt32(out version) ||
                        version < 1 || version > 10000)
                    {
                        throw new ModelCatalogException($"{sourceName} 的 version 必须是 1..10000 的整数。");
                    }
                }

                if (!TryGetPropertyIgnoreCase(root, "models", out modelsElement))
                {
                    throw new ModelCatalogException($"{sourceName} 缺少 models 数组。");
                }
            }
            else
            {
                throw new ModelCatalogException($"{sourceName} 根节点必须是对象或数组。");
            }

            if (modelsElement.ValueKind != JsonValueKind.Array)
            {
                throw new ModelCatalogException($"{sourceName} 的 models 必须是数组。");
            }

            int count = modelsElement.GetArrayLength();
            if (count > MaxModels)
            {
                throw new ModelCatalogException(
                    $"{sourceName} 模型数量过多（{count}，上限 {MaxModels}）。");
            }

            var models = new List<ModelDescriptor>(count);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            int index = 0;
            foreach (JsonElement item in modelsElement.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ModelCatalogException($"{sourceName} 第 {index} 个模型必须是对象。");
                }

                try
                {
                    ModelDescriptor descriptor = ParseDescriptor(item);
                    descriptor.Validate();

                    if (!ids.Add(descriptor.Id))
                    {
                        throw new ModelCatalogException($"模型 id 重复：{descriptor.Id}");
                    }

                    string storageKey = descriptor.NormalizedFileName;
                    if (!fileNames.Add(storageKey))
                    {
                        throw new ModelCatalogException($"模型文件名重复：{storageKey}");
                    }

                    models.Add(descriptor);
                }
                catch (ModelCatalogException ex)
                {
                    throw new ModelCatalogException(
                        $"{sourceName} 第 {index} 个模型无效：{ex.Message}", ex);
                }
            }

            return new ModelCatalog(version, models);
        }
    }

    /// <summary>按 id 查找；找不到返回 null。</summary>
    public ModelDescriptor? Find(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return _byId.TryGetValue(id.Trim(), out ModelDescriptor? model) ? model : null;
    }

    /// <summary>按 id 获取；找不到抛出 <see cref="ModelCatalogException"/>。</summary>
    public ModelDescriptor Get(string id)
    {
        ModelDescriptor? model = Find(id);
        if (model is not null)
        {
            return model;
        }

        string available = _models.Count == 0
            ? "（目录为空）"
            : string.Join('、', _models.Take(10).Select(static m => m.Id));

        throw new ModelCatalogException($"未知模型 id“{id}”。可用模型：{available}");
    }

    /// <summary>
    /// 合并另一个目录：同 id 使用 <paramref name="overrides"/> 的条目，其余保持顺序追加。
    /// 不同 id 不允许指向同一文件，避免下载器互相覆盖。
    /// </summary>
    public ModelCatalog Merge(ModelCatalog overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);

        var merged = new List<ModelDescriptor>(_models);
        var idPositions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var fileOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < merged.Count; i++)
        {
            idPositions[merged[i].Id] = i;
            fileOwners[merged[i].NormalizedFileName] = merged[i].Id;
        }

        foreach (ModelDescriptor model in overrides._models)
        {
            if (idPositions.TryGetValue(model.Id, out int position))
            {
                ModelDescriptor previous = merged[position];
                if (fileOwners.TryGetValue(model.NormalizedFileName, out string? owner) &&
                    !string.Equals(owner, model.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ModelCatalogException(
                        $"模型“{model.Id}”覆盖后的文件名“{model.NormalizedFileName}”已被“{owner}”占用。");
                }

                fileOwners.Remove(previous.NormalizedFileName);
                fileOwners[model.NormalizedFileName] = model.Id;
                merged[position] = model;
            }
            else
            {
                if (fileOwners.TryGetValue(model.NormalizedFileName, out string? owner))
                {
                    throw new ModelCatalogException(
                        $"模型“{model.Id}”的文件名“{model.NormalizedFileName}”已被“{owner}”占用。");
                }

                idPositions[model.Id] = merged.Count;
                fileOwners[model.NormalizedFileName] = model.Id;
                merged.Add(model);
            }
        }

        return new ModelCatalog(Math.Max(Version, overrides.Version), merged);
    }

    /// <summary>
    /// 序列化为 catalog JSON（只输出字段白名单，避免持久化计算属性）。
    /// 用于写回用户 catalog.user.json。
    /// </summary>
    public string ToJson(bool indented = true)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", Version);
            writer.WriteStartArray("models");
            foreach (ModelDescriptor model in _models)
            {
                writer.WriteStartObject();
                writer.WriteString("id", model.Id);
                writer.WriteString("displayName", model.DisplayName);
                writer.WriteString("fileName", model.FileName);
                writer.WriteString("url", model.Url ?? string.Empty);
                writer.WriteString("sha256", model.Sha256 ?? string.Empty);
                writer.WriteNumber("sizeBytes", model.SizeBytes);
                writer.WriteString("license", model.License);
                writer.WriteString("description", model.Description ?? string.Empty);
                if (model.HasCompanion)
                {
                    writer.WriteString("companionUrl", model.CompanionUrl);
                    writer.WriteString("companionSha256", model.CompanionSha256 ?? string.Empty);
                    writer.WriteNumber("companionSizeBytes", model.CompanionSizeBytes);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static ModelDescriptor ParseDescriptor(JsonElement item)
    {
        string id = ReadRequiredString(item, "id");
        string displayName = ReadRequiredString(item, "displayName");
        string fileName = ReadRequiredString(item, "fileName");

        string url = string.Empty;
        if (TryGetPropertyIgnoreCase(item, "url", out JsonElement urlElement) &&
            urlElement.ValueKind != JsonValueKind.Null)
        {
            if (urlElement.ValueKind != JsonValueKind.String)
            {
                throw new ModelCatalogException("字段 url 必须是字符串。");
            }

            url = urlElement.GetString()?.Trim() ?? string.Empty;
        }

        // 字段必须存在，但允许为空字符串表示跳过校验
        if (!TryGetPropertyIgnoreCase(item, "sha256", out JsonElement shaElement))
        {
            throw new ModelCatalogException("缺少字段 sha256（可为空字符串）。");
        }

        if (shaElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
        {
            throw new ModelCatalogException("字段 sha256 必须是字符串。");
        }

        string sha256 = shaElement.ValueKind == JsonValueKind.Null
            ? string.Empty
            : shaElement.GetString()?.Trim() ?? string.Empty;

        if (!TryGetPropertyIgnoreCase(item, "sizeBytes", out JsonElement sizeElement))
        {
            throw new ModelCatalogException("缺少字段 sizeBytes（未知可填 0）。");
        }

        if (sizeElement.ValueKind != JsonValueKind.Number || !sizeElement.TryGetInt64(out long sizeBytes))
        {
            throw new ModelCatalogException("字段 sizeBytes 必须是整数。");
        }

        string license = ReadRequiredString(item, "license");

        string description = string.Empty;
        if (TryGetPropertyIgnoreCase(item, "description", out JsonElement descElement) &&
            descElement.ValueKind != JsonValueKind.Null)
        {
            if (descElement.ValueKind != JsonValueKind.String)
            {
                throw new ModelCatalogException("字段 description 必须是字符串。");
            }

            description = descElement.GetString()?.Trim() ?? string.Empty;
        }

        string companionUrl = ReadOptionalString(item, "companionUrl");
        string companionSha256 = ReadOptionalString(item, "companionSha256");
        long companionSizeBytes = 0;
        if (TryGetPropertyIgnoreCase(item, "companionSizeBytes", out JsonElement companionSizeElement) &&
            companionSizeElement.ValueKind != JsonValueKind.Null)
        {
            if (companionSizeElement.ValueKind != JsonValueKind.Number ||
                !companionSizeElement.TryGetInt64(out companionSizeBytes))
            {
                throw new ModelCatalogException("字段 companionSizeBytes 必须是整数。");
            }
        }

        return new ModelDescriptor
        {
            Id = id,
            DisplayName = displayName,
            FileName = fileName,
            Url = url,
            Sha256 = sha256,
            SizeBytes = sizeBytes,
            License = license,
            Description = description,
            CompanionUrl = companionUrl,
            CompanionSha256 = companionSha256,
            CompanionSizeBytes = companionSizeBytes
        };
    }

    private static string ReadOptionalString(JsonElement item, string name)
    {
        if (!TryGetPropertyIgnoreCase(item, name, out JsonElement element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return string.Empty;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ModelCatalogException($"字段 {name} 必须是字符串。");
        }

        return element.GetString()?.Trim() ?? string.Empty;
    }

    private static string ReadRequiredString(JsonElement item, string name)
    {
        if (!TryGetPropertyIgnoreCase(item, name, out JsonElement element))
        {
            throw new ModelCatalogException($"缺少字段 {name}。");
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            throw new ModelCatalogException($"字段 {name} 必须是字符串。");
        }

        string value = element.GetString()?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            throw new ModelCatalogException($"字段 {name} 不能为空。");
        }

        return value;
    }

    /// <summary>大小写不敏感地读取属性，容忍用户手写目录使用 PascalCase。</summary>
    private static bool TryGetPropertyIgnoreCase(JsonElement element, string name, out JsonElement value)
    {
        foreach (JsonProperty property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string ReadCatalogText(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists)
            {
                throw new ModelCatalogException($"模型目录文件不存在：{fullPath}");
            }

            if (info.Length <= 0)
            {
                throw new ModelCatalogException($"模型目录文件为空：{fullPath}");
            }

            if (info.Length > MaxCatalogBytes)
            {
                throw new ModelCatalogException(
                    $"模型目录文件过大（{info.Length:N0} 字节，上限 {MaxCatalogBytes:N0}）：{fullPath}");
            }

            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string text = reader.ReadToEnd();
            if (text.Length > MaxCatalogBytes)
            {
                throw new ModelCatalogException(
                    $"模型目录内容过大（{text.Length:N0} 字符，上限 {MaxCatalogBytes:N0}）：{fullPath}");
            }

            return text;
        }
        catch (ModelCatalogException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ModelCatalogException($"无法读取模型目录“{fullPath}”：{ex.Message}", ex);
        }
    }
}
