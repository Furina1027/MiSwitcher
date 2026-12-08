using MiSwitcher.Models;

namespace MiSwitcher.Tests;

public sealed class LogLineTests
{
    [Theory]
    [InlineData("✔ 已切换到 官服", LogLevel.Success)]
    [InlineData("✓ ok", LogLevel.Success)]
    [InlineData("✗ 下载失败", LogLevel.Error)]
    [InlineData("⚠ 版本不一致", LogLevel.Warning)]
    [InlineData("切换失败：xxx", LogLevel.Error)]
    [InlineData("发生错误", LogLevel.Error)]
    [InlineData("跳过 SDK 写入", LogLevel.Warning)]
    [InlineData("警告：xxx", LogLevel.Warning)]
    [InlineData("删除：YuanShen_Data/Plugins/hdiffz.dll", LogLevel.Info)]
    [InlineData("config.ini：channel=14", LogLevel.Info)]
    public void ClassifiesByPrefixAndKeyword(string text, LogLevel expected)
        => Assert.Equal(expected, LogLine.Create(text).Level);

    [Fact]
    public void LeadingWhitespaceIgnored()
        => Assert.Equal(LogLevel.Warning, LogLine.Create("   ⚠ 版本不一致").Level);

    [Fact]
    public void CarriesTimestampAndOriginalText()
    {
        var line = LogLine.Create("hello");
        Assert.Equal("hello", line.Text);
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}$", line.Time);
    }
}
