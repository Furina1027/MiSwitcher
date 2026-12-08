using System.IO;
using System.Text;
using MiSwitcher.Services;

namespace MiSwitcher.Tests;

public sealed class IniFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("miswitcher-ini-").FullName;

    static IniFileTests() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* 清理失败不影响断言结果 */ }
    }

    private string Write(string name, string content, Encoding? enc = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, enc ?? new UTF8Encoding(false));
        return path;
    }

    [Fact]
    public void SameSectionTakesLastOccurrence()
    {
        // 米哈游启动器升级时在文件末尾追加 [General] 写新 game_version，旧值原样留在 [general]。
        // 取第一个匹配会读到升级前的版本号，界面误报「版本不一致」。
        var f = Write("config.ini", """
            [general]
            game_version=4.5.0
            cps=mihoyo

            [General]
            game_version=4.6.0
            """);

        Assert.Equal("4.6.0", IniFile.ReadValue(f, "general", "game_version"));
    }

    [Fact]
    public void SectionNameIsCaseInsensitive()
    {
        var f = Write("c.ini", "[GENERAL]\nchannel=1\n");
        Assert.Equal("1", IniFile.ReadValue(f, "general", "channel"));
    }

    [Fact]
    public void FallsBackToLooseKeyThenOtherSection()
    {
        var f = Write("c.ini", "loose=1\n\n[other]\nkey=2\n");
        Assert.Equal("1", IniFile.ReadValue(f, "general", "loose"));
        Assert.Equal("2", IniFile.ReadValue(f, "general", "key"));
    }

    [Fact]
    public void ReturnsNullWhenMissing()
    {
        var f = Write("c.ini", "[general]\nchannel=1\n");
        Assert.Null(IniFile.ReadValue(f, "general", "nope"));
        Assert.Null(IniFile.ReadValue(Path.Combine(_dir, "missing.ini"), "general", "channel"));
    }

    [Fact]
    public void CommentLinesAreSkipped()
    {
        var f = Write("c.ini", "[general]\n; cps=wrong\n# cps=wrong2\ncps=right\n");
        Assert.Equal("right", IniFile.ReadValue(f, "general", "cps"));
    }

    [Fact]
    public void QuotesAreTrimmed()
    {
        var f = Write("c.ini", "[general]\ncps=\"bilibili\"\n");
        Assert.Equal("bilibili", IniFile.ReadValue(f, "general", "cps"));
    }

    [Fact]
    public void ReadsLegacyGbkConfig()
    {
        var f = Write("gbk.ini", "[游戏配置]\n原神路径=E:\\原神\n", Encoding.GetEncoding("GBK"));
        Assert.Equal("E:\\原神", IniFile.ReadValue(f, "游戏配置", "原神路径"));
    }

    [Fact]
    public void WriteKeepsOtherKeys()
    {
        var f = Write("c.ini", "[general]\nchannel=1\nsub_channel=1\ncps=mihoyo\n\n[other]\nkeep=me\n");

        IniFile.WriteValues(f, "general", new Dictionary<string, string>
        {
            ["channel"] = "14",
            ["sub_channel"] = "0",
            ["cps"] = "bilibili",
        });

        Assert.Equal("14", IniFile.ReadValue(f, "general", "channel"));
        Assert.Equal("0", IniFile.ReadValue(f, "general", "sub_channel"));
        Assert.Equal("bilibili", IniFile.ReadValue(f, "general", "cps"));
        Assert.Equal("me", IniFile.ReadValue(f, "other", "keep"));
    }

    [Fact]
    public void MissingKeysAppendedToSection()
    {
        var f = Write("c.ini", "[general]\nchannel=1\n\n[other]\nx=1\n");

        IniFile.WriteValues(f, "general", new Dictionary<string, string> { ["cps"] = "bilibili" });

        Assert.Equal("bilibili", IniFile.ReadValue(f, "general", "cps"));
        Assert.Equal("1", IniFile.ReadValue(f, "general", "channel"));
        Assert.Equal("1", IniFile.ReadValue(f, "other", "x"));
    }

    [Fact]
    public void MissingSectionIsCreated()
    {
        var f = Write("c.ini", "[other]\nx=1\n");

        IniFile.WriteValues(f, "general", new Dictionary<string, string> { ["cps"] = "mihoyo" });

        Assert.Equal("mihoyo", IniFile.ReadValue(f, "general", "cps"));
        Assert.Equal("1", IniFile.ReadValue(f, "other", "x"));
    }

    [Fact]
    public void PreservesGbkEncoding()
    {
        var f = Write("gbk.ini", "[配置]\r\n替换包版本号=5.3.0\r\n", Encoding.GetEncoding("GBK"));

        IniFile.WriteValues(f, "配置", new Dictionary<string, string> { ["国际服版本号"] = "5.3.1" });

        var roundTrip = Encoding.GetEncoding("GBK").GetString(File.ReadAllBytes(f));
        Assert.Contains("替换包版本号=5.3.0", roundTrip);
        Assert.Contains("国际服版本号=5.3.1", roundTrip);
    }

    [Fact]
    public void RepeatedWritesStayClean()
    {
        var f = Write("c.ini", "[general]\nchannel=1\n");

        for (var i = 0; i < 3; i++)
            IniFile.WriteValues(f, "general", new Dictionary<string, string> { ["channel"] = "14" });

        var text = File.ReadAllText(f);
        Assert.DoesNotContain("\n\n", text);
        Assert.Equal(1, text.Split("channel=").Length - 1);
    }

    [Fact]
    public void NoTempFileLeftBehind()
    {
        var f = Write("c.ini", "[general]\nchannel=1\n");

        IniFile.WriteValues(f, "general", new Dictionary<string, string> { ["channel"] = "14" });

        Assert.False(File.Exists(f + ".tmp"));
    }

    [Fact]
    public void CanRewriteReadOnlyFile()
    {
        var f = Write("c.ini", "[general]\nchannel=1\n");
        File.SetAttributes(f, FileAttributes.ReadOnly);

        IniFile.WriteValues(f, "general", new Dictionary<string, string> { ["channel"] = "14" });

        Assert.Equal("14", IniFile.ReadValue(f, "general", "channel"));
        File.SetAttributes(f, FileAttributes.Normal);
    }

    [Fact]
    public void CreatesFileWhenMissing()
    {
        var f = Path.Combine(_dir, "fresh.ini");

        IniFile.WriteValues(f, "general", new Dictionary<string, string> { ["cps"] = "mihoyo" });

        Assert.Equal("mihoyo", IniFile.ReadValue(f, "general", "cps"));
    }
}
