using SysMgr.Core.Config;
using SysMgr.Core.Tests.Fakes;
using Xunit;

namespace SysMgr.Core.Tests;

public sealed class JsonConfigStoreTests
{
    private sealed record CleanupSettings(bool KeepLogin, int Threshold);

    [Fact]
    public async Task BatchSavePersistsEverySectionAndPreservesUnrelatedSettings()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        var store = new JsonConfigStore(path);
        await store.UpdateAsync("unrelated", new CleanupSettings(true, 7), CancellationToken.None);
        await store.UpdateSectionsAsync(new Dictionary<string, object?>
        { ["a"] = new CleanupSettings(false, 1), ["b"] = new CleanupSettings(true, 2) }, CancellationToken.None);
        foreach (var reader in new[] { store, new JsonConfigStore(path) })
        {
            Assert.Equal(new CleanupSettings(false, 1), await reader.GetAsync<CleanupSettings>("a", CancellationToken.None));
            Assert.Equal(new CleanupSettings(true, 2), await reader.GetAsync<CleanupSettings>("b", CancellationToken.None));
            Assert.Equal(new CleanupSettings(true, 7), await reader.GetAsync<CleanupSettings>("unrelated", CancellationToken.None));
        }
        Assert.Empty(Directory.GetFiles(ws.Root, "*.tmp"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedBatchSaveKeepsAllOriginalSectionsInMemoryAndOnDisk(bool readOnly)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        var store = new JsonConfigStore(path);
        var original = new CleanupSettings(true, 7);
        await store.UpdateSectionsAsync(new Dictionary<string, object?> { ["a"] = original, ["b"] = original }, CancellationToken.None);
        var bytes = await File.ReadAllBytesAsync(path);
        var cycle = new List<object>();
        cycle.Add(cycle);
        if (readOnly) File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var error = await Record.ExceptionAsync(() => store.UpdateSectionsAsync(new Dictionary<string, object?>
            { ["a"] = new CleanupSettings(false, 99), ["b"] = readOnly ? new CleanupSettings(false, 88) : cycle }, CancellationToken.None));
            Assert.NotNull(error);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
            foreach (var reader in new[] { store, new JsonConfigStore(path) })
                foreach (var key in new[] { "a", "b" }) Assert.Equal(original, await reader.GetAsync<CleanupSettings>(key, CancellationToken.None));
            Assert.Empty(Directory.GetFiles(ws.Root, "*.tmp"));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }

    [Fact]
    public async Task PreCanceledOrInvalidBatchDoesNotCreateConfiguration()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        var store = new JsonConfigStore(path);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.UpdateSectionsAsync(
            new Dictionary<string, object?> { ["a"] = new CleanupSettings(true, 1) }, cancellation.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpdateSectionsAsync(
            new Dictionary<string, object?> { ["a"] = new CleanupSettings(true, 1), [""] = 1 }, CancellationToken.None));
        Assert.False(File.Exists(path));
        Assert.Null(await store.GetAsync<CleanupSettings>("a", CancellationToken.None));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{broken")]
    public async Task InvalidRootIsNotOverwrittenBySave(string text)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        await File.WriteAllTextAsync(path, text);
        var store = new JsonConfigStore(path);
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => store.GetAsync<CleanupSettings>("cleanup", CancellationToken.None));
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => store.UpdateAsync("cleanup", new CleanupSettings(true, 1), CancellationToken.None));
        Assert.Equal(text, await File.ReadAllTextAsync(path));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPersistenceRestoresInMemoryState(bool reset)
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        var store = new JsonConfigStore(path);
        var original = new CleanupSettings(true, 42);
        await store.UpdateAsync("cleanup", original, CancellationToken.None);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            var error = await Record.ExceptionAsync(() => reset
                ? store.ResetAsync("cleanup", CancellationToken.None)
                : store.UpdateAsync("cleanup", new CleanupSettings(false, 99), CancellationToken.None));
            Assert.NotNull(error);
            Assert.Equal(original, await store.GetAsync<CleanupSettings>("cleanup", CancellationToken.None));
            var reopened = new JsonConfigStore(path);
            Assert.Equal(original, await reopened.GetAsync<CleanupSettings>("cleanup", CancellationToken.None));
            Assert.Empty(Directory.GetFiles(ws.Root, "*.tmp"));
        }
        finally { File.SetAttributes(path, FileAttributes.Normal); }
    }
    [Fact]
    public async Task 不存在的配置节返回默认值()
    {
        using var ws = new TempWorkspace();
        var store = new JsonConfigStore(Path.Combine(ws.Root, "config.json"));

        var value = await store.GetAsync<CleanupSettings>("cleanup", CancellationToken.None);

        Assert.Null(value);
    }

    [Fact]
    public async Task 写入后可按节读回()
    {
        using var ws = new TempWorkspace();
        var configPath = Path.Combine(ws.Root, "config.json");
        var store = new JsonConfigStore(configPath);

        var settings = new CleanupSettings(true, 100);
        await store.UpdateAsync("cleanup", settings, CancellationToken.None);

        var read = await store.GetAsync<CleanupSettings>("cleanup", CancellationToken.None);
        Assert.Equal(settings, read);
        Assert.True(File.Exists(configPath));
    }

    [Fact]
    public async Task 多配置节共存于同一文件()
    {
        using var ws = new TempWorkspace();
        var store = new JsonConfigStore(Path.Combine(ws.Root, "config.json"));

        await store.UpdateAsync("a", new CleanupSettings(true, 1), CancellationToken.None);
        await store.UpdateAsync("b", new CleanupSettings(false, 2), CancellationToken.None);

        Assert.Equal(1, (await store.GetAsync<CleanupSettings>("a", CancellationToken.None))!.Threshold);
        Assert.Equal(2, (await store.GetAsync<CleanupSettings>("b", CancellationToken.None))!.Threshold);
    }

    [Fact]
    public async Task Reset删除配置节()
    {
        using var ws = new TempWorkspace();
        var store = new JsonConfigStore(Path.Combine(ws.Root, "config.json"));
        await store.UpdateAsync("cleanup", new CleanupSettings(true, 1), CancellationToken.None);

        await store.ResetAsync("cleanup", CancellationToken.None);

        Assert.Null(await store.GetAsync<CleanupSettings>("cleanup", CancellationToken.None));
    }

    [Fact]
    public async Task 实例重启后配置仍可加载()
    {
        using var ws = new TempWorkspace();
        var path = Path.Combine(ws.Root, "config.json");
        var first = new JsonConfigStore(path);
        await first.UpdateAsync("cleanup", new CleanupSettings(true, 42), CancellationToken.None);

        var second = new JsonConfigStore(path);
        var read = await second.GetAsync<CleanupSettings>("cleanup", CancellationToken.None);

        Assert.Equal(42, read!.Threshold);
    }
}
