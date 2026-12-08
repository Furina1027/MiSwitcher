using System.IO;
using MiSwitcher.Models;

namespace MiSwitcher.Tests;

/// <summary>
/// 目录表是整个切换逻辑的唯一数据源：Detect 靠 cps 别名判服、切换后靠它写回 config.ini。
/// 表本身配错不会编译报错，只会在用户机器上切坏，所以这里逐项兜底。
/// </summary>
public sealed class GameCatalogTests
{
    private static readonly ServerKind[] AllKinds =
        { ServerKind.Official, ServerKind.Bilibili, ServerKind.International };

    [Fact]
    public void EveryGameHasAllThreeServers()
    {
        foreach (var g in GameCatalog.Games)
            foreach (var kind in AllKinds)
                Assert.NotNull(g.Server(kind));
    }

    [Fact]
    public void GameIdsAreUnique()
    {
        var ids = GameCatalog.Games.Select(g => g.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Theory]
    [InlineData("genshin")]
    [InlineData("starrail")]
    [InlineData("zzz")]
    [InlineData("petitplanet")]
    public void GetReturnsKnownGame(string id) => Assert.Equal(id, GameCatalog.Get(id).Id);

    [Fact]
    public void CpsAliasesDoNotOverlap()
    {
        // 重叠时 Detect 遍历字典的顺序决定返回哪一服，结果不确定
        foreach (var g in GameCatalog.Games)
        {
            var owner = new Dictionary<string, ServerKind>();
            foreach (var kv in g.Servers)
                foreach (var alias in kv.Value.CpsAliases)
                {
                    Assert.False(owner.TryGetValue(alias, out var other),
                        $"{g.Id}: 别名 {alias} 同时属于 {other} 与 {kv.Key}");
                    owner[alias] = kv.Key;
                }
        }
    }

    [Fact]
    public void WrittenCpsIsRecognizable()
    {
        // 否则第 7 步写完 config.ini、第 8 步复检必然失败
        foreach (var g in GameCatalog.Games)
            foreach (var kv in g.Servers)
                Assert.Contains(kv.Value.Cps.ToLowerInvariant(), kv.Value.CpsAliases);
    }

    [Fact]
    public void CpsAliasesAreLowercase()
    {
        // Detect 会把读到的 cps 转小写再比对，别名带大写就永远匹配不上
        foreach (var g in GameCatalog.Games)
            foreach (var alias in g.Servers.Values.SelectMany(s => s.CpsAliases))
                Assert.Equal(alias.ToLowerInvariant(), alias);
    }

    [Fact]
    public void BilibiliSharesOfficialMirror()
    {
        foreach (var g in GameCatalog.Games)
            Assert.Equal(g.PackServerFolder(ServerKind.Official), g.PackServerFolder(ServerKind.Bilibili));
    }

    [Fact]
    public void InternationalMirrorIsSeparate()
    {
        foreach (var g in GameCatalog.Games)
            Assert.NotEqual(g.PackServerFolderOfficial, g.PackServerFolderInternational);
    }

    [Fact]
    public void OnlyGenshinRenamesDataFolder()
    {
        Assert.True(GameCatalog.Get("genshin").RenameDataFolder);
        foreach (var g in GameCatalog.Games.Where(g => g.Id != "genshin"))
            Assert.False(g.RenameDataFolder);
    }

    [Fact]
    public void RenamingGameHasDistinctDataFolderNames()
    {
        foreach (var g in GameCatalog.Games.Where(g => g.RenameDataFolder))
            Assert.NotEqual(g.DataFolderOfficial, g.DataFolderInternational);
    }

    [Fact]
    public void AccentsAndPackFoldersAreUnique()
    {
        var accents = GameCatalog.Games.Select(g => g.Accent).ToList();
        Assert.Equal(accents.Count, accents.Distinct().Count());

        var packs = GameCatalog.Games.Select(g => g.PackFolderName).ToList();
        Assert.Equal(packs.Count, packs.Distinct().Count());
    }

    [Fact]
    public void ExtraDeletesUseDataPlaceholder()
    {
        foreach (var g in GameCatalog.Games)
            foreach (var rel in g.ExtraDeletes.Values.SelectMany(v => v))
                Assert.Contains("{DATA}", rel);
    }

    [Fact]
    public void SdkTargetDirsUseDataPlaceholder()
    {
        foreach (var g in GameCatalog.Games)
            Assert.Contains("{DATA}", g.SdkTargetRelativeDir);
    }

    [Fact]
    public void ProcessNamesMatchLaunchExes()
    {
        // GameExeNames 用于枚举进程，缺了进程名就杀不掉正在运行的游戏
        foreach (var g in GameCatalog.Games)
            foreach (var exe in new[] { g.ExeOfficial, g.ExeInternational })
            {
                var name = Path.GetFileNameWithoutExtension(exe);
                Assert.Contains(name, g.GameExeNames);
            }
    }

    [Fact]
    public void LoginDescriptionsAreDistinct()
    {
        foreach (var g in GameCatalog.Games)
        {
            var descs = g.Servers.Values.Select(s => s.LoginDesc).ToList();
            Assert.Equal(3, descs.Distinct().Count());
        }
    }
}
