using System.Diagnostics;
using System.IO;

namespace MiSwitcher.Services;

public readonly record struct CopyItem(string Source, string Destination, long Size, string Label);

/// <summary>
/// 带进度的原子文件复制：先写 .part，完整写入并校验大小后替换目标。
/// 取消/异常只会留下原文件，不会把目标截断。
/// </summary>
public static class FileCopier
{
    public const int Parallelism = 4;
    private const long ReportThrottleMs = 200;

    public static async Task CopyAsync(
        IReadOnlyList<CopyItem> items,
        Action<double>? onProgress,
        Action<string>? onLargeFile,
        CancellationToken ct)
    {
        if (items.Count == 0)
        {
            onProgress?.Invoke(100);
            return;
        }

        long total = 0;
        foreach (var item in items) total += item.Size;

        long done = 0;
        long lastReportMs = -ReportThrottleMs;
        var reportGate = new object();
        var sw = Stopwatch.StartNew();

        void ReportProgress()
        {
            var now = sw.ElapsedMilliseconds;
            if (now - Volatile.Read(ref lastReportMs) < ReportThrottleMs) return;
            lock (reportGate)
            {
                if (now - lastReportMs < ReportThrottleMs) return;
                lastReportMs = now;
                // 回调放在锁内，保证并发线程按完成字节数的顺序回报，进度不会倒退
                onProgress?.Invoke(total == 0 ? 100 : Volatile.Read(ref done) * 100.0 / total);
            }
        }

        await Parallel.ForEachAsync(items,
            new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct },
            async (item, token) =>
            {
                var dir = Path.GetDirectoryName(item.Destination);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var tmp = item.Destination + ".part";
                EnsureWritable(item.Destination);
                EnsureWritable(tmp);

                if (item.Size > 48L * 1024 * 1024)
                    onLargeFile?.Invoke($"复制 {item.Label}（{item.Size / 1024.0 / 1024.0:0} MB）");

                try
                {
                    long written = 0;
                    var buffer = new byte[1024 * 1024];
                    await using (var src = new FileStream(item.Source, FileMode.Open, FileAccess.Read,
                        FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                        FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    {
                        int read;
                        while ((read = await src.ReadAsync(buffer, token)) > 0)
                        {
                            await dst.WriteAsync(buffer.AsMemory(0, read), token);
                            written += read;
                            Interlocked.Add(ref done, read);
                            ReportProgress();
                        }
                    }

                    if (written != item.Size)
                        throw new IOException($"文件大小不一致：{item.Label}（期望 {item.Size}，实际 {written}）");
                    token.ThrowIfCancellationRequested();
                    File.Move(tmp, item.Destination, overwrite: true);
                }
                catch
                {
                    TryDelete(tmp);
                    throw;
                }
            });

        onProgress?.Invoke(100);
    }

    /// <summary>单文件原子复制，用于 B 服 SDK 这类零散文件。</summary>
    public static async Task CopySingleAsync(string source, string destination, string label,
        CancellationToken ct)
    {
        var size = new FileInfo(source).Length;
        await CopyAsync(new[] { new CopyItem(source, destination, size, label) }, null, null, ct);
    }

    /// <summary>
    /// 覆盖前检查磁盘。原子复制会同时保留旧文件和新 .part，按「新增量 + 并发峰值」
    /// 估算所需空间，避免换服换到一半磁盘写满。
    /// </summary>
    public static void EnsureFreeSpace(IReadOnlyList<CopyItem> items, string destinationRoot)
    {
        long growth = 0;
        long largest = 0;
        long total = 0;
        foreach (var item in items)
        {
            total += item.Size;
            if (item.Size > largest) largest = item.Size;
            var fi = new FileInfo(item.Destination);
            var oldSize = fi.Exists ? fi.Length : 0;
            if (item.Size > oldSize) growth += item.Size - oldSize;
        }

        var root = Path.GetPathRoot(Path.GetFullPath(destinationRoot));
        if (string.IsNullOrEmpty(root)) return;
        DriveInfo drive;
        try { drive = new DriveInfo(root); }
        catch { return; }   // UNC/虚拟盘拿不到容量时跳过预检，让实际写入报错
        if (!drive.IsReady) return;

        // 并发复制时同时存在多个 .part，峰值按最大的 4 个文件估算
        var peak = Math.Min(total, largest * Parallelism);
        var need = growth + peak + 128L * 1024 * 1024;
        long free;
        try { free = drive.AvailableFreeSpace; }
        catch { return; }
        if (free < need)
            throw new IOException(
                $"目标磁盘空间不足：预计需要约 {need / 1048576} MB，当前可用 {free / 1048576} MB。" +
                $"\n请清理磁盘后重试。");
    }

    /// <summary>游戏会给部分文件加只读属性，覆盖前先清掉。</summary>
    public static void EnsureWritable(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // 清不掉时让后续操作抛出原始错误
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
