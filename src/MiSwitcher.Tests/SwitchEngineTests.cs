using System.IO;
using MiSwitcher.Models;
using MiSwitcher.Services;

namespace MiSwitcher.Tests;

/// <summary>
/// 切换引擎的端到端测试：真的建临时游戏目录 + 替换包，跑完整的 SwitchAsync。
/// 这里覆盖的全是不可逆操作（改名、删除、覆盖），所以重点验证「失败/取消时游戏目录没被动过」
/// 与「该删的删了、不该删的没删」两类断言。
/// </summary>
public sealed class SwitchEngineTests : IDisposable
{
    private static readonly GameDefinition Genshin = GameCatalog.Get("genshin");

    private readonly string _root = Directory.CreateTempSubdirectory("miswitcher-engine-").FullName;
    private readonly string _gameDir;
    private readonly string _packDir;

    public SwitchEngineTests()
    {
        _gameDir = Path.Combine(_root, "game");
        _packDir = Path.Combine(_root, "pack");
        Directory.CreateDirectory(_gameDir);
        Directory.CreateDirectory(_packDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* 清理失败不影响断言结果 */ }
    }

    // ================= 夹具 =================

    private static void Put(string baseDir, string rel, string content)
    {
        var path = Path.Combine(baseDir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private void Game(string rel, string content = "x") => Put(_gameDir, rel, content);

    private void Pack(string rel, string content = "x") => Put(_packDir, rel, content);

    private void Config(string cps, string? version = "5.3.0")
    {
        var lines = new List<string> { "[general]", "channel=1", "sub_channel=1", $"cps={cps}" };
        if (version != null) lines.Add($"game_version={version}");
        File.WriteAllText(Path.Combine(_gameDir, "config.ini"), string.Join("\n", lines) + "\n");
    }

    private string Cps => IniFile.ReadValue(Path.Combine(_gameDir, "config.ini"), "general", "cps") ?? "";

    private string GameFile(string rel) => Path.Combine(_gameDir, rel);

    /// <summary>官服态的原神目录：含国服独有的 hdiffz.dll 与一份 Persistent 热更。</summary>
    private void GivenOfficialGenshin()
    {
        Game("YuanShen.exe");
        Game("YuanShen_Data/Plugins/shared.dll", "official");
        Game("YuanShen_Data/Plugins/hdiffz.dll", "cn-only");
        Game("YuanShen_Data/Persistent/hot.bin", "hot");
        Config("mihoyo");
    }

    /// <summary>
    /// 原神替换包：官服镜像（B服共用）、国际服镜像（按 5.3 起不含 hdiffz.dll）、B 服组件。
    /// 两个镜像都带启动 exe 与数据文件夹，否则完整性校验会先拦住。
    /// </summary>
    private void GivenGenshinPack()
    {
        Pack("原神米哈游官服/YuanShen.exe");
        Pack("原神米哈游官服/YuanShen_Data/Plugins/shared.dll", "official");
        Pack("原神米哈游官服/YuanShen_Data/Plugins/hdiffz.dll", "cn-only");

        Pack("原神国际服/GenshinImpact.exe");
        Pack("原神国际服/GenshinImpact_Data/Plugins/shared.dll", "intl");

        Pack("PCGameSDK.dll", "sdk");
        Pack("原神B服新登录框窗口/BLPlatform64/login.dll", "login");

        File.WriteAllText(Path.Combine(_packDir, "版本号.ini"),
            "[配置]\n替换包版本号=5.3.0\n国际服版本号=5.3.1\n");
    }

    private SwitchEngine NewEngine(bool cleanPersistent = false)
        => new(Genshin, _gameDir, _packDir, cleanPersistent);

    private static Task<SwitchResult> Run(SwitchEngine eng, ServerKind target, CancellationToken ct = default)
        => eng.SwitchAsync(target, new Recorder(), ct);

    private sealed class Recorder(Action<SwitchProgress>? onReport = null) : IProgress<SwitchProgress>
    {
        public List<SwitchProgress> Reports { get; } = new();

        public void Report(SwitchProgress value)
        {
            Reports.Add(value);
            onReport?.Invoke(value);
        }
    }

    // ================= Detect =================

    [Theory]
    [InlineData("mihoyo", ServerKind.Official)]
    [InlineData("bilibili", ServerKind.Bilibili)]
    [InlineData("hoyoverse_PC", ServerKind.International)]
    [InlineData("HOYOVERSE_pc", ServerKind.International)]
    public void Detect_RecognizesServerByCps(string cps, ServerKind expected)
    {
        GivenOfficialGenshin();
        Config(cps);
        Assert.Equal(expected, NewEngine().Detect(out _));
    }

    [Fact]
    public void Detect_FallsBackToSdkDllForBilibili()
    {
        GivenOfficialGenshin();
        Config("some-new-channel-2027");
        Game("YuanShen_Data/Plugins/PCGameSDK.dll", "sdk");

        Assert.Equal(ServerKind.Bilibili, NewEngine().Detect(out _));
    }

    [Fact]
    public void Detect_FallsBackToIntlDataFolder()
    {
        GivenOfficialGenshin();
        Config("some-new-channel-2027");
        Directory.Move(GameFile("YuanShen_Data"), GameFile("GenshinImpact_Data"));

        Assert.Equal(ServerKind.International, NewEngine().Detect(out _));
    }

    [Fact]
    public void Detect_DefaultsToOfficialWithoutConfig()
    {
        GivenOfficialGenshin();
        File.Delete(GameFile("config.ini"));

        Assert.Equal(ServerKind.Official, NewEngine().Detect(out _));
    }

    [Fact]
    public void Detect_ReportsReasoning()
    {
        GivenOfficialGenshin();
        NewEngine().Detect(out var detail);
        Assert.Contains("cps=mihoyo", detail);
    }

    // ================= 版本号 =================

    [Fact]
    public void PackVersion_OfficialAndBilibiliReadOfficialKey()
    {
        GivenGenshinPack();
        Assert.Equal("5.3.0", NewEngine().PackVersion(ServerKind.Official));
        Assert.Equal("5.3.0", NewEngine().PackVersion(ServerKind.Bilibili));
    }

    [Fact]
    public void PackVersion_InternationalReadsIntlKey()
    {
        GivenGenshinPack();
        Assert.Equal("5.3.1", NewEngine().PackVersion(ServerKind.International));
    }

    [Fact]
    public void PackVersion_FallsBackWhenIntlKeyMissing()
    {
        GivenGenshinPack();
        File.WriteAllText(Path.Combine(_packDir, "版本号.ini"), "[配置]\n替换包版本号=4.6.0\n");

        Assert.Equal("4.6.0", NewEngine().PackVersion(ServerKind.International));
    }

    [Fact]
    public void PackVersion_ReturnsNullWithoutIni()
    {
        GivenGenshinPack();
        File.Delete(Path.Combine(_packDir, "版本号.ini"));

        Assert.Null(NewEngine().PackVersion(ServerKind.Official));
    }

    [Fact]
    public void GameVersion_ReadsFromConfig()
    {
        GivenOfficialGenshin();
        Assert.Equal("5.3.0", NewEngine().GameVersion());
    }

    // ================= 切换主流程 =================

    [Fact]
    public async Task OfficialToBilibili_InstallsBiliComponents()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        var result = await Run(NewEngine(), ServerKind.Bilibili);

        Assert.True(result.Success, result.Message);
        Assert.Equal(ServerKind.Bilibili, result.Detected);
        Assert.Equal("bilibili", Cps);
        Assert.Equal("14", IniFile.ReadValue(GameFile("config.ini"), "general", "channel"));
        Assert.Equal("0", IniFile.ReadValue(GameFile("config.ini"), "general", "sub_channel"));

        Assert.True(File.Exists(GameFile("YuanShen_Data/Plugins/PCGameSDK.dll")));
        Assert.True(File.Exists(GameFile("YuanShen_Data/Plugins/BLPlatform64/login.dll")));

        // 官服/B服 共用二进制，数据文件夹不该被改名
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
        Assert.False(File.Exists(GameFile(SwitchEngine.IncompleteMarker)));
    }

    [Fact]
    public async Task BilibiliToOfficial_RemovesBiliComponents()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        await Run(NewEngine(), ServerKind.Bilibili);

        var result = await Run(NewEngine(), ServerKind.Official);

        Assert.True(result.Success, result.Message);
        Assert.Equal("mihoyo", Cps);
        Assert.False(File.Exists(GameFile("YuanShen_Data/Plugins/PCGameSDK.dll")));
        Assert.False(Directory.Exists(GameFile("YuanShen_Data/Plugins/BLPlatform64")));
    }

    [Fact]
    public async Task OfficialToInternational_RenamesAndOverwrites()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.True(result.Success, result.Message);
        Assert.False(Directory.Exists(GameFile("YuanShen_Data")));
        Assert.True(Directory.Exists(GameFile("GenshinImpact_Data")));
        Assert.True(File.Exists(GameFile("GenshinImpact.exe")));
        Assert.Equal("intl", await File.ReadAllTextAsync(GameFile("GenshinImpact_Data/Plugins/shared.dll")));
        Assert.Equal("hoyoverse_PC", Cps);
    }

    [Fact]
    public async Task OfficialToInternational_DeletesFilesAbsentFromTarget()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        await Run(NewEngine(), ServerKind.International);

        // hdiffz.dll 只存在于官服镜像，切到国际服必须删掉（含 ExtraDeletes 兜底）
        Assert.False(File.Exists(GameFile("GenshinImpact_Data/Plugins/hdiffz.dll")));
    }

    [Fact]
    public async Task InternationalToOfficial_RenamesBack()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        await Run(NewEngine(), ServerKind.International);

        var result = await Run(NewEngine(), ServerKind.Official);

        Assert.True(result.Success, result.Message);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
        Assert.False(Directory.Exists(GameFile("GenshinImpact_Data")));
        Assert.Equal("mihoyo", Cps);
    }

    [Fact]
    public async Task NoOpWhenAlreadyOnTarget()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        var result = await Run(NewEngine(), ServerKind.Official);

        Assert.True(result.Success);
        Assert.Equal("已经是该服务器，无需切换。", result.Message);
        Assert.True(File.Exists(GameFile("YuanShen_Data/Persistent/hot.bin")));
        Assert.False(File.Exists(GameFile(SwitchEngine.IncompleteMarker)));
    }

    [Fact]
    public async Task ProgressEndsAtFull()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        var rec = new Recorder();

        await NewEngine().SwitchAsync(ServerKind.International, rec, CancellationToken.None);

        Assert.NotEmpty(rec.Reports);
        Assert.Equal(100, rec.Reports[^1].Percent);
    }

    // ================= Persistent =================

    [Fact]
    public async Task PersistentSurvivesByDefault()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        await Run(NewEngine(), ServerKind.International);

        var hot = GameFile("GenshinImpact_Data/Persistent/hot.bin");
        Assert.True(File.Exists(hot));
        Assert.Equal("hot", await File.ReadAllTextAsync(hot));
    }

    [Fact]
    public async Task RegionCleanupDeletesPersistentWhenMirrorLacksIt()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        await Run(NewEngine(cleanPersistent: true), ServerKind.International);

        Assert.False(Directory.Exists(GameFile("GenshinImpact_Data/Persistent")));
    }

    [Fact]
    public async Task RegionCleanupKeepsPersistentFromMirror()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Pack("原神国际服/GenshinImpact_Data/Persistent/from-pack.bin", "packed");

        await Run(NewEngine(cleanPersistent: true), ServerKind.International);

        var pers = GameFile("GenshinImpact_Data/Persistent");
        Assert.True(File.Exists(Path.Combine(pers, "from-pack.bin")));
        Assert.True(File.Exists(Path.Combine(pers, "hot.bin")));
    }

    [Fact]
    public async Task OfficialBilibiliSwitchIgnoresRegionCleanup()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        await Run(NewEngine(cleanPersistent: true), ServerKind.Bilibili);

        Assert.True(File.Exists(GameFile("YuanShen_Data/Persistent/hot.bin")));
    }

    // ================= 失败与取消：游戏目录必须原封不动 =================

    [Fact]
    public async Task MissingMirrorFailsWithoutTouchingGameDir()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Directory.Delete(Path.Combine(_packDir, "原神国际服"), true);

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("原神国际服", result.Message);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
        Assert.False(Directory.Exists(GameFile("GenshinImpact_Data")));
        Assert.Equal("mihoyo", Cps);
        Assert.False(File.Exists(GameFile(SwitchEngine.IncompleteMarker)));
    }

    [Fact]
    public async Task MissingExeFailsWithoutTouchingGameDir()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        File.Delete(Path.Combine(_packDir, "原神国际服/GenshinImpact.exe"));

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("不完整", result.Message);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
        Assert.Equal("mihoyo", Cps);
    }

    [Fact]
    public async Task MissingDataFolderFailsWithoutTouchingGameDir()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Directory.Delete(Path.Combine(_packDir, "原神国际服/GenshinImpact_Data"), true);

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("不完整", result.Message);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
    }

    [Fact]
    public async Task EmptyMirrorFailsWithoutTouchingGameDir()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Directory.Delete(Path.Combine(_packDir, "原神国际服"), true);
        Directory.CreateDirectory(Path.Combine(_packDir, "原神国际服"));

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("为空", result.Message);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
    }

    [Fact]
    public async Task RefusesRenameWhenBothDataFoldersExist()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Directory.CreateDirectory(GameFile("GenshinImpact_Data"));

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("两个数据文件夹", result.Message);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
    }

    [Fact]
    public async Task RejectsPackInsideGameDir()
    {
        GivenOfficialGenshin();
        var inner = GameFile("pack");
        Directory.CreateDirectory(inner);
        var eng = new SwitchEngine(Genshin, _gameDir, inner);

        var result = await Run(eng, ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("不能放在游戏目录内", result.Message);
    }

    [Fact]
    public async Task MissingGameDirFails()
    {
        GivenGenshinPack();
        var eng = new SwitchEngine(Genshin, Path.Combine(_root, "nope"), _packDir);

        var result = await Run(eng, ServerKind.International);

        Assert.False(result.Success);
        Assert.Contains("游戏目录不存在", result.Message);
    }

    [Fact]
    public async Task CancelBeforeTouchingGameDirLeavesNoMarker()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        using var cts = new CancellationTokenSource();
        var rec = new Recorder(p => { if (p.Stage == "扫描资源替换包") cts.Cancel(); });

        var result = await NewEngine().SwitchAsync(ServerKind.International, rec, cts.Token);

        Assert.False(result.Success);
        Assert.False(NewEngine().HasIncompleteMarker);
        Assert.True(Directory.Exists(GameFile("YuanShen_Data")));
        Assert.Equal("mihoyo", Cps);
    }

    [Fact]
    public async Task CancelMidwayKeepsMarkerAndBlocksLaunch()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        using var cts = new CancellationTokenSource();
        var rec = new Recorder(p => { if (p.Stage == "清理其他服残留文件") cts.Cancel(); });

        var result = await NewEngine().SwitchAsync(ServerKind.International, rec, cts.Token);

        Assert.False(result.Success);
        Assert.StartsWith("已取消", result.Message);
        Assert.Contains(result.Log, l => l.Contains("切换已中断"));
        Assert.True(NewEngine().HasIncompleteMarker);
        Assert.Throws<InvalidOperationException>(() => NewEngine().Launch(ServerKind.International));
    }

    [Fact]
    public async Task StaleMarkerIsRepairedByReswitch()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        await File.WriteAllTextAsync(GameFile(SwitchEngine.IncompleteMarker), "target=International\n");

        var result = await Run(NewEngine(), ServerKind.Official);

        // 当前服已是官服，但标记还在 → 不能走「无需切换」短路
        Assert.True(result.Success, result.Message);
        Assert.False(NewEngine().HasIncompleteMarker);
    }

    [Fact]
    public async Task SuccessfulSwitchRemovesMarker()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();

        await Run(NewEngine(), ServerKind.International);

        Assert.False(NewEngine().HasIncompleteMarker);
    }

    // ================= 其它 =================

    [Fact]
    public async Task CleansUpStalePartFiles()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Game("YuanShen_Data/Plugins/junk.dll.part", "partial");

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.True(result.Success, result.Message);
        Assert.False(File.Exists(GameFile("GenshinImpact_Data/Plugins/junk.dll.part")));
        Assert.Contains(result.Log, l => l.Contains("残留临时文件"));
    }

    [Fact]
    public async Task VersionMismatchOnlyLogs()
    {
        GivenOfficialGenshin();
        GivenGenshinPack();
        Config("mihoyo", version: "5.2.0");

        var result = await Run(NewEngine(), ServerKind.International);

        Assert.True(result.Success, result.Message);
        Assert.Contains(result.Log, l => l.Contains("版本不一致"));
    }

    [Fact]
    public async Task OfficialBilibiliSwitchDoesNotRequireMirror()
    {
        GivenOfficialGenshin();
        // 只有 B 服组件，没有官服镜像
        Pack("PCGameSDK.dll", "sdk");
        Pack("原神B服新登录框窗口/BLPlatform64/login.dll", "login");

        var result = await Run(NewEngine(), ServerKind.Bilibili);

        Assert.True(result.Success, result.Message);
        Assert.Equal("bilibili", Cps);
    }

    [Fact]
    public void ConstructorRejectsVolumeRoot()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        // `_ =` 让 lambda 变成语句体（Action），否则会落到已废弃的 Func<Task> 重载上
        var ex = Assert.Throws<ArgumentException>(() => _ = new SwitchEngine(Genshin, root, _packDir));
        Assert.Contains("盘符根目录", ex.Message);
    }

    [Fact]
    public void ConstructorAcceptsSubdirectory()
    {
        GivenOfficialGenshin();
        Assert.NotNull(NewEngine());
    }

    [Fact]
    public void GameIsNotRunning()
    {
        GivenOfficialGenshin();
        Assert.False(NewEngine().IsGameRunning());
    }
}
