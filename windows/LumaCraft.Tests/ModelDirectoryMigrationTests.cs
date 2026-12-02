using LumaCraft.Core.Config;
using Xunit;

namespace LumaCraft.Tests;

/// <summary>模型目录迁移测试：复制/移动/冲突/取消/设置更新，不删除旧目录。</summary>
public sealed class ModelDirectoryMigrationTests
{
    private static void WriteModel(string root, string relative, int bytes)
    {
        string path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Repeat((byte)7, bytes).ToArray());
    }

    [Fact]
    public async Task CopyMode_CopiesFilesAndKeepsSource()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models-source");
        string target = Path.Combine(temp.Path, "models-target");
        WriteModel(source, "a.onnx", 10);
        WriteModel(source, Path.Combine("sub", "b.onnx"), 20);

        ModelMigrationResult result = await ModelDirectoryMigration.MigrateAsync(
            source, target, ModelMigrationMode.Copy);

        Assert.True(result.Success);
        Assert.Equal(2, result.CopiedCount);
        Assert.True(File.Exists(Path.Combine(source, "a.onnx")));
        Assert.True(File.Exists(Path.Combine(source, "sub", "b.onnx")));
        Assert.Equal(10, new FileInfo(Path.Combine(target, "a.onnx")).Length);
        Assert.Equal(20, new FileInfo(Path.Combine(target, "sub", "b.onnx")).Length);
        Assert.True(Directory.Exists(source));
        Assert.Empty(Directory.GetFiles(target, "*.migrating", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task MoveMode_MovesFilesButKeepsOldDirectory()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models-source");
        string target = Path.Combine(temp.Path, "models-target");
        WriteModel(source, "a.onnx", 10);

        ModelMigrationResult result = await ModelDirectoryMigration.MigrateAsync(
            source, target, ModelMigrationMode.Move);

        Assert.True(result.Success);
        Assert.Equal(1, result.MovedCount);
        Assert.False(File.Exists(Path.Combine(source, "a.onnx")));
        Assert.True(File.Exists(Path.Combine(target, "a.onnx")));
        Assert.True(Directory.Exists(source));
    }

    [Fact]
    public async Task ExistingTarget_SameSizeSkipped_DifferentSizeConflicts()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models-source");
        string target = Path.Combine(temp.Path, "models-target");
        WriteModel(source, "same.onnx", 10);
        WriteModel(source, "diff.onnx", 10);
        WriteModel(target, "same.onnx", 10);
        WriteModel(target, "diff.onnx", 99);

        ModelMigrationResult result = await ModelDirectoryMigration.MigrateAsync(
            source, target, ModelMigrationMode.Copy);

        Assert.False(result.Success);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(1, result.ConflictCount);
        Assert.True(File.Exists(Path.Combine(source, "diff.onnx")));
    }

    [Fact]
    public async Task OverwriteExisting_ReplacesTarget()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models-source");
        string target = Path.Combine(temp.Path, "models-target");
        WriteModel(source, "a.onnx", 10);
        WriteModel(target, "a.onnx", 3);

        ModelMigrationResult result = await ModelDirectoryMigration.MigrateAsync(
            source, target, ModelMigrationMode.Copy, overwriteExisting: true);

        Assert.True(result.Success);
        Assert.Equal(1, result.CopiedCount);
        Assert.Equal(10, new FileInfo(Path.Combine(target, "a.onnx")).Length);
    }

    [Fact]
    public async Task Cancellation_StopsAndKeepsSourceIntact()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models-source");
        string target = Path.Combine(temp.Path, "models-target");
        for (int i = 0; i < 30; i++)
        {
            WriteModel(source, $"m{i:00}.onnx", 1024);
        }

        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress<ModelMigrationProgress>(_ => cts.Cancel());

        ModelMigrationResult result = await ModelDirectoryMigration.MigrateAsync(
            source, target, ModelMigrationMode.Copy, progress: progress, cancellationToken: cts.Token);

        Assert.True(result.Cancelled);
        Assert.True(Directory.Exists(source));
        Assert.Equal(30, Directory.GetFiles(source, "*.onnx", SearchOption.AllDirectories).Length);
        Assert.Empty(Directory.GetFiles(target, "*.migrating", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task NestedDirectories_AreRejected()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models");
        string nested = Path.Combine(source, "nested");
        WriteModel(source, "a.onnx", 10);

        await Assert.ThrowsAsync<ModelMigrationException>(() => ModelDirectoryMigration.MigrateAsync(
            source, nested, ModelMigrationMode.Copy));
    }

    [Fact]
    public async Task ModelDirectoryManager_SwitchUpdatesSettingsAndKeepsOldFiles()
    {
        using var temp = new TempDirectory();
        string source = Path.Combine(temp.Path, "models-old");
        string target = Path.Combine(temp.Path, "models-new");
        string settingsPath = Path.Combine(temp.Path, "settings.json");
        WriteModel(source, "a.onnx", 10);

        var store = new SettingsStore(settingsPath);
        var settings = new AppSettings { ModelDirectory = source };
        store.Save(settings);

        var manager = new ModelDirectoryManager(settings, store);
        ModelMigrationResult result = await manager.SwitchAsync(target, ModelMigrationMode.Copy);

        Assert.True(result.Success);
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)), settings.ModelDirectory);
        Assert.True(File.Exists(Path.Combine(source, "a.onnx")));
        Assert.True(File.Exists(Path.Combine(target, "a.onnx")));

        AppSettings reloaded = new SettingsStore(settingsPath).Load().Settings;
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)), reloaded.ModelDirectory);
    }
}
