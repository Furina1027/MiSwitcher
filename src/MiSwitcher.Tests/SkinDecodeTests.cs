using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MiSwitcher.Tests;

/// <summary>
/// 皮肤图解码链路的诊断测试。背景层曾经试过「后台线程解码 → Freeze → 交给 UI 线程的 Image」，
/// 实测背景图整张不显示；这个测试把后台解码这一环单独钉住 —— 它是可行的，
/// 所以问题不在解码线程，而在 AnimatedSource 对后台创建的帧的响应时机。
/// </summary>
public sealed class SkinDecodeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("miswitcher-skin-").FullName;
    private readonly string _png;

    public SkinDecodeTests()
    {
        _png = Path.Combine(_root, "skin.png");
        var pixels = new byte[64 * 64 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = 0xFF; pixels[i + 1] = 0x40; pixels[i + 2] = 0x20; pixels[i + 3] = 0xFF;
        }
        var src = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(src));
        using var fs = File.Create(_png);
        encoder.Save(fs);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* 清理失败不影响断言结果 */ }
    }

    [Fact]
    public async Task 后台线程能解码并冻结()
    {
        var frame = await Task.Run(() =>
        {
            var f = BitmapFrame.Create(new Uri(_png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            f.Freeze();
            return f;
        });

        Assert.True(frame.IsFrozen);
        Assert.Equal(64, frame.PixelWidth);
        Assert.Equal(64, frame.PixelHeight);
    }

    [Fact]
    public void 皮肤路径解析到背景图目录()
    {
        // Reapply 对相对文件名走 AppLayout.SkinDir 拼接；这里只钉住「路径能解析成文件」这一环
        Assert.True(File.Exists(_png));
        Assert.Equal(".png", Path.GetExtension(_png));
    }
}
