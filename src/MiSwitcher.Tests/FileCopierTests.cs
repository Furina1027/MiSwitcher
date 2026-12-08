using System.IO;
using System.Text;
using MiSwitcher.Services;

namespace MiSwitcher.Tests;

public sealed class FileCopierTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("miswitcher-copy-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* 清理失败不影响断言结果 */ }
    }

    private static string Flatten(Exception ex)
    {
        var sb = new StringBuilder();
        for (var e = ex; e != null; e = e.InnerException) sb.AppendLine(e.Message);
        if (ex is AggregateException agg)
            foreach (var inner in agg.Flatten().InnerExceptions) sb.AppendLine(inner.Message);
        return sb.ToString();
    }

    [Fact]
    public async Task OverwritesTargetWithoutTempFile()
    {
        var src = Path.Combine(_root, "src.bin");
        var dst = Path.Combine(_root, "dst.bin");
        await File.WriteAllTextAsync(src, "new-content");
        await File.WriteAllTextAsync(dst, "old");

        await FileCopier.CopyAsync([new CopyItem(src, dst, 11, "dst.bin")], null, null, CancellationToken.None);

        Assert.Equal("new-content", await File.ReadAllTextAsync(dst));
        Assert.False(File.Exists(dst + ".part"));
    }

    [Fact]
    public async Task CreatesMissingDirectories()
    {
        var src = Path.Combine(_root, "src.bin");
        var dst = Path.Combine(_root, "deep", "nested", "dst.bin");
        await File.WriteAllTextAsync(src, "payload");

        await FileCopier.CopyAsync([new CopyItem(src, dst, 7, "dst.bin")], null, null, CancellationToken.None);

        Assert.Equal("payload", await File.ReadAllTextAsync(dst));
    }

    [Fact]
    public async Task CancelLeavesTargetIntact()
    {
        var src = Path.Combine(_root, "src.bin");
        var dst = Path.Combine(_root, "dst.bin");
        await File.WriteAllTextAsync(src, new string('x', 4096));
        await File.WriteAllTextAsync(dst, "original");

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<Exception>(
            () => FileCopier.CopyAsync([new CopyItem(src, dst, 4096, "dst.bin")], null, null, cts.Token));

        Assert.Equal("original", await File.ReadAllTextAsync(dst));
        Assert.False(File.Exists(dst + ".part"));
    }

    [Fact]
    public async Task SizeMismatchThrowsWithoutOverwriting()
    {
        var src = Path.Combine(_root, "src.bin");
        var dst = Path.Combine(_root, "dst.bin");
        await File.WriteAllTextAsync(src, "12345");
        await File.WriteAllTextAsync(dst, "original");

        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => FileCopier.CopyAsync([new CopyItem(src, dst, 999, "dst.bin")], null, null, CancellationToken.None));

        Assert.Contains("大小不一致", Flatten(ex));
        Assert.Equal("original", await File.ReadAllTextAsync(dst));
        Assert.False(File.Exists(dst + ".part"));
    }

    [Fact]
    public async Task OverwritesReadOnlyTarget()
    {
        var src = Path.Combine(_root, "src.bin");
        var dst = Path.Combine(_root, "dst.bin");
        await File.WriteAllTextAsync(src, "new");
        await File.WriteAllTextAsync(dst, "old");
        File.SetAttributes(dst, FileAttributes.ReadOnly);

        try
        {
            await FileCopier.CopyAsync([new CopyItem(src, dst, 3, "dst.bin")], null, null, CancellationToken.None);
            Assert.Equal("new", await File.ReadAllTextAsync(dst));
        }
        finally
        {
            File.SetAttributes(dst, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task ProgressIsMonotonicAndEndsFull()
    {
        var items = new List<CopyItem>();
        for (var i = 0; i < 4; i++)
        {
            var src = Path.Combine(_root, $"src{i}.bin");
            await File.WriteAllTextAsync(src, new string('x', 1024));
            items.Add(new CopyItem(src, Path.Combine(_root, $"dst{i}.bin"), 1024, $"dst{i}.bin"));
        }

        var reports = new List<double>();
        await FileCopier.CopyAsync(items, p => { lock (reports) reports.Add(p); }, null, CancellationToken.None);

        Assert.NotEmpty(reports);
        Assert.Equal(100, reports[^1]);
        for (var i = 1; i < reports.Count; i++)
            Assert.True(reports[i] >= reports[i - 1], $"进度倒退：{reports[i - 1]} -> {reports[i]}");
    }

    [Fact]
    public async Task EmptyListReportsFull()
    {
        var progress = 0.0;
        await FileCopier.CopyAsync([], p => progress = p, null, CancellationToken.None);
        Assert.Equal(100, progress);
    }

    [Fact]
    public async Task LargeFileTriggersNotice()
    {
        var src = Path.Combine(_root, "big.bin");
        var dst = Path.Combine(_root, "big.out");
        // 不用真写 48MB：清单里的大小才是阈值判定依据，写入字节数不符会抛，这里只验证回调被调用
        await File.WriteAllTextAsync(src, new string('x', 8));

        var big = new CopyItem(src, dst, 64L * 1024 * 1024, "big.bin");
        var noted = new List<string>();
        var ex = await Assert.ThrowsAnyAsync<Exception>(
            () => FileCopier.CopyAsync([big], null, s => { lock (noted) noted.Add(s); }, CancellationToken.None));

        Assert.Contains("大小不一致", Flatten(ex));
        Assert.Contains(noted, s => s.Contains("big.bin"));
    }

    [Fact]
    public void InsufficientSpaceThrows()
    {
        // 用一个不可能满足的清单：单个文件标成 1 EB
        var item = new CopyItem(Path.Combine(_root, "x"), Path.Combine(_root, "y"), long.MaxValue / 2, "x");
        var ex = Assert.Throws<IOException>(() => FileCopier.EnsureFreeSpace([item], _root));
        Assert.Contains("磁盘空间不足", ex.Message);
    }

    [Fact]
    public void SufficientSpacePasses()
    {
        var item = new CopyItem(Path.Combine(_root, "x"), Path.Combine(_root, "y"), 1024, "x");
        FileCopier.EnsureFreeSpace([item], _root);
    }

    [Fact]
    public void UnknownDriveSkipsPrecheck()
    {
        // UNC 路径拿不到 DriveInfo 时应跳过预检，把错误留给实际写入，而不是提前拦住用户
        var item = new CopyItem("x", @"\\nonexistent-server\share\y", long.MaxValue / 2, "x");
        FileCopier.EnsureFreeSpace([item], @"\\nonexistent-server\share");
    }
}
