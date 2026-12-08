using System.Diagnostics;
using System.IO;
using MiSwitcher.Models;

namespace MiSwitcher.Services;

public sealed class SwitchProgress
{
    public string Stage { get; init; } = "";
    public double Percent { get; init; }
    public string Detail { get; init; } = "";

    /// <summary>
    /// Detail 是「复制进度百分比」而不是一条日志。界面据此只更新进度条、不往日志里塞
    /// —— 早先是靠 Detail 以 '%' 结尾来猜，日志文案一改就会串。
    /// </summary>
    public bool IsCopyProgress { get; init; }
}

public sealed class SwitchResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = "";
    public List<string> Log { get; init; } = new();
    public ServerKind? Detected { get; init; }
}

/// <summary>
/// 多游戏通用切换引擎。机制逆向自原三服切换器：
/// (原神)Data 文件夹改名 → 清理其他服残留 → 从资源替换包镜像覆盖 →
/// B服写入 PCGameSDK.dll + BLPlatform64 登录框 → 改写 config.ini 渠道字段。
/// 不做切换前备份：替换包可随时通过 chunk 脚本重新生成，两服镜像即互为恢复源。
/// </summary>
public sealed class SwitchEngine
{
    /// <summary>切换开始写入游戏目录时创建，成功后删除；启动游戏前据此阻止半成品启动。</summary>
    public const string IncompleteMarker = "switch.incomplete";

    private readonly GameDefinition _game;
    private readonly string _gameDir;
    private readonly string _packDir;
    private readonly bool _cleanPersistentOnRegionSwitch;

    public SwitchEngine(GameDefinition game, string gameDir, string packDir,
        bool cleanPersistentOnRegionSwitch = false)
    {
        _game = game;
        _gameDir = Path.TrimEndingDirectorySeparator(gameDir);
        _packDir = Path.TrimEndingDirectorySeparator(packDir);
        _cleanPersistentOnRegionSwitch = cleanPersistentOnRegionSwitch;

        // 盘符根目录做游戏目录时，BelongsToGame 的前缀判断会把整个盘的同名进程都当成
        // 游戏进程，KillGame 随之误杀别的安装。游戏本体必然在某个子文件夹里，直接拒绝。
        if (IsVolumeRoot(_gameDir))
            throw new ArgumentException(
                "游戏目录不能是盘符根目录，请指向游戏本体所在文件夹（如 …\\Genshin Impact Game）。",
                nameof(gameDir));
    }

    // ============ 检测 ============

    public ServerKind Detect(out string detail)
    {
        detail = "";
        var config = Path.Combine(_gameDir, "config.ini");
        var cps = IniFile.ReadValue(config, "general", "cps")?.Trim().ToLowerInvariant();

        if (!string.IsNullOrEmpty(cps))
        {
            foreach (var kv in _game.Servers)
            {
                if (kv.Value.CpsAliases.Contains(cps))
                {
                    detail = $"config.ini cps={kv.Value.Cps}";
                    return kv.Key;
                }
            }
            detail = $"config.ini cps={cps}（未识别，按文件特征判断）";
        }
        else
        {
            detail = "未读取到 config.ini 的 cps，按文件特征判断";
        }

        // 文件特征兜底
        var curData = ExistingDataFolder();
        var sdk = Path.Combine(_gameDir, SdkTargetDir(curData == "" ? _game.DataFolderOfficial : curData), "PCGameSDK.dll");
        if (File.Exists(sdk)) return ServerKind.Bilibili;

        if (_game.RenameDataFolder && Directory.Exists(Path.Combine(_gameDir, _game.DataFolderInternational)))
            return ServerKind.International;
        // 兜底：cps 没命中本游戏的别名表（版本新增渠道时会发生），但确实是国际服别名
        if (!_game.RenameDataFolder && !string.IsNullOrEmpty(cps) &&
            File.Exists(Path.Combine(_gameDir, _game.ExeInternational)) &&
            _game.Server(ServerKind.International).CpsAliases.Contains(cps))
            return ServerKind.International;

        return ServerKind.Official;
    }

    public string? GameVersion()
    {
        var v = IniFile.ReadValue(Path.Combine(_gameDir, "config.ini"), "general", "game_version");
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    /// <summary>
    /// 替换包记录的对应服区版本号。官服与国际服版本号通常不同步，一律读官服值的话，
    /// 人在国际服时会拿官服版本号去比 game_version，误报「版本不一致」。
    /// </summary>
    public string? PackVersion(ServerKind kind)
    {
        var ini = Path.Combine(_packDir, "版本号.ini");
        var v = IniFile.ReadValue(ini, "配置",
            kind == ServerKind.International ? "国际服版本号" : "替换包版本号");
        if (string.IsNullOrWhiteSpace(v) && kind == ServerKind.International)
            // 只跑过 --side cn 的包没有国际服键，回退到官服值，避免整片显示「未找到」
            v = IniFile.ReadValue(ini, "配置", "替换包版本号");
        return string.IsNullOrWhiteSpace(v) ? null : v;
    }

    public bool HasIncompleteMarker => File.Exists(Path.Combine(_gameDir, IncompleteMarker));

    public bool IsGameRunning()
    {
        foreach (var name in _game.GameExeNames)
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    if (BelongsToGame(p)) return true;
        return false;
    }

    public void KillGame()
    {
        foreach (var name in _game.GameExeNames)
            foreach (var p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    if (!BelongsToGame(p)) continue;
                    try { p.Kill(true); p.WaitForExit(5000); } catch { /* 已退出或无权限 */ }
                }
            }
    }

    /// <summary>
    /// 进程名可能和其他安装目录的同名游戏撞车。能读到 MainModule 时只处理本游戏目录内的进程；
    /// 读不到（受保护进程）时沿用旧行为，避免漏杀导致文件被占用。
    /// </summary>
    private bool BelongsToGame(Process p)
    {
        try
        {
            var path = p.MainModule?.FileName;
            return string.IsNullOrEmpty(path) || IsUnder(path, _gameDir);
        }
        catch
        {
            return true;
        }
    }

    public void Launch(ServerKind kind)
    {
        if (HasIncompleteMarker)
            throw new InvalidOperationException(
                "上次切换没有完成（游戏目录中存在 " + IncompleteMarker + "）。\n" +
                "请重新执行一次切换，确认完成后再启动游戏，避免以不完整的文件启动。");

        var exe = Path.Combine(_gameDir, _game.GameExe(kind));
        if (!File.Exists(exe))
            throw new FileNotFoundException("未找到游戏可执行文件：" + exe);
        Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = _gameDir, UseShellExecute = true });
    }

    // ============ 切换主流程 ============

    public async Task<SwitchResult> SwitchAsync(ServerKind target,
        IProgress<SwitchProgress> progress, CancellationToken ct)
    {
        var log = new List<string>();
        var marker = Path.Combine(_gameDir, IncompleteMarker);
        var markerWritten = false;
        try
        {
            var lastPercent = 0.0;
            void ReportStage(string stage, double percent, string detail = "", bool isCopyProgress = false)
            {
                lastPercent = percent;
                progress.Report(new SwitchProgress
                {
                    Stage = stage,
                    Percent = percent,
                    Detail = detail,
                    IsCopyProgress = isCopyProgress,
                });
            }
            // 普通日志不能把进度打回 0：沿用当前阶段的百分比
            void Log(string msg)
            {
                log.Add(msg);
                progress.Report(new SwitchProgress { Stage = msg, Detail = msg, Percent = lastPercent });
            }

            SwitchResult FailNow(string msg)
            {
                if (markerWritten)
                    log.Add("⚠ 切换未完成，已保留 " + IncompleteMarker + "；请重新切换后再启动游戏。");
                return Fail(log, msg);
            }

            var current = Detect(out var det);
            Log($"当前状态：{_game.Server(current).Name}（{det}）");
            if (current == target && !HasIncompleteMarker)
            {
                AppLog.WriteLines(log);
                return new SwitchResult { Success = true, Message = "已经是该服务器，无需切换。", Log = log, Detected = current };
            }
            if (HasIncompleteMarker)
                Log("⚠ 检测到上次切换未完成（" + IncompleteMarker + "），本次将重新覆盖修复。");

            ReportStage("校验目录", 2);
            if (!Directory.Exists(_gameDir)) return FailNow("游戏目录不存在：" + _gameDir);
            if (!Directory.Exists(_packDir)) return FailNow("资源替换包目录不存在：" + _packDir);
            if (IsUnder(_packDir, _gameDir) || string.Equals(
                    Path.TrimEndingDirectorySeparator(_packDir),
                    Path.TrimEndingDirectorySeparator(_gameDir),
                    StringComparison.OrdinalIgnoreCase))
                return FailNow("资源替换包目录不能放在游戏目录内，否则复制会覆盖源文件。请把替换包放到独立目录。");

            var packServer = Path.Combine(_packDir, _game.PackServerFolder(target));
            // 官服/B服 共用同一套二进制，互切时既不复制文件、也不需要镜像目录存在 ——
            // 强制要求会让「只想在官服和 B 服之间倒腾、镜像已被清掉」的场景无谓失败
            var sameBinary = (current == ServerKind.Official && target == ServerKind.Bilibili) ||
                             (current == ServerKind.Bilibili && target == ServerKind.Official);
            if (!sameBinary && !Directory.Exists(packServer))
                return FailNow($"替换包内缺少 {_game.PackServerFolder(target)} 文件夹");

            // 版本校验提示信息（UI 层决定是否阻断，这里记录）
            var gv = GameVersion(); var pv = PackVersion(current);
            if (gv != null && pv != null && gv != pv)
                Log($"⚠ 版本不一致：游戏 {gv} / 替换包 {pv}，继续切换可能需要更新资源替换包");

            // ---------- 1. 校验数据文件夹 ----------
            ReportStage("校验游戏目录", 5);
            var curData = ExistingDataFolder();
            if (curData == "") return FailNow("未在游戏目录找到 YuanShen_Data / GenshinImpact_Data 等数据文件夹，请确认游戏路径正确");

            // 进程被强杀或断电会留下 FileCopier 的 .part 临时文件：它们不属于任何镜像，
            // 既不会被覆盖也进不了删除清单，只会一直占着空间。趁还没动游戏目录先清掉。
            ReportStage("清理残留临时文件", 7);
            var staleParts = await Task.Run(() => DeleteStaleParts(ct), ct);
            if (staleParts > 0) Log($"清理残留临时文件 {staleParts} 个（上次切换被中断所致）");

            // 镜像目录动辄数千个文件，递归扫描放后台线程，否则 UI 会冻结数秒
            ReportStage("扫描资源替换包", 10);
            var officialTask = Task.Run(
                () => MirrorFiles(Path.Combine(_packDir, _game.PackServerFolderOfficial)), ct);
            var intlTask = Task.Run(
                () => MirrorFiles(Path.Combine(_packDir, _game.PackServerFolderInternational)), ct);
            var scans = await Task.WhenAll(officialTask, intlTask);
            var officialRels = scans[0];
            var intlRels = scans[1];
            var targetRels = target == ServerKind.International ? intlRels : officialRels;
            // 官服/B服 互切不复制文件，镜像为空也照样能完成（只需要 B 服组件）
            if (!sameBinary && targetRels.Count == 0)
                return FailNow($"替换包内 {_game.PackServerFolder(target)} 文件夹为空，请重新生成或检查路径。");
            // 目标镜像做成 HashSet：后面「残留是否属于目标服」的查询是热路径，
            // 用 List.Contains 会退化成 O(n²)（数千项 × 数千次字符串比较）
            var targetSet = new HashSet<string>(targetRels, StringComparer.OrdinalIgnoreCase);

            // 先把「要复制什么、包是否完整」查清楚，再动游戏目录：
            // 替换包缺文件时直接失败，不能先删掉旧服文件再发现包不完整。
            List<CopyItem>? copyPlan = null;
            if (!sameBinary)
            {
                ReportStage("检查替换包完整性", 12);

                // 目标文件清单来自枚举，本身不会“缺文件”；真正要防的是替换包被删空/没下全：
                // 启动 exe 或 Data 目录缺失时，一旦覆盖就会把游戏变成不可启动状态。
                var packIssues = new List<string>();
                var requiredExe = _game.GameExe(target);
                var requiredData = _game.DataFolder(target);
                if (!targetSet.Contains(requiredExe)) packIssues.Add(requiredExe);
                if (!targetRels.Any(r => r.StartsWith(requiredData + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase)))
                    packIssues.Add(requiredData + " 文件夹");
                if (packIssues.Count > 0)
                    return FailNow($"资源替换包不完整（{_game.PackServerFolder(target)}）：缺少 " +
                                   string.Join("、", packIssues) + "。\n请重新生成替换包或检查路径，游戏目录未被改动。");

                var scan = await Task.Run(() =>
                {
                    var list = new List<CopyItem>(targetRels.Count);
                    var missing = new List<string>();
                    foreach (var rel in targetRels)
                    {
                        var src = Path.Combine(packServer, rel);
                        var fi = new FileInfo(src);
                        if (!fi.Exists) { missing.Add(rel); continue; }
                        list.Add(new CopyItem(src, Path.Combine(_gameDir, rel), fi.Length, rel));
                    }
                    return (List: list, Missing: missing);
                }, ct);

                if (scan.Missing.Count > 0)
                {
                    var sample = string.Join("\n", scan.Missing.Take(5).Select(m => "  · " + m));
                    return FailNow($"资源替换包缺少 {scan.Missing.Count} 个文件（可能被杀软隔离或未完整下载）：\n{sample}" +
                                   (scan.Missing.Count > 5 ? "\n  …" : ""));
                }
                copyPlan = scan.List;
            }

            // ---------- 2. 结束游戏进程 ----------
            if (IsGameRunning())
            {
                Log("检测到游戏正在运行，已自动结束进程");
                KillGame();
                // 给文件系统与反作弊驱动释放句柄的时间（星铁/绝区零对文件占用敏感）
                await Task.Delay(800, ct);
            }

            // ---------- 3. Data 文件夹改名（仅原神） ----------
            var targetData = _game.DataFolder(target);
            var curDataFull = Path.Combine(_gameDir, curData);
            var targetDataFull = Path.Combine(_gameDir, targetData);
            if (curData != targetData)
            {
                if (Directory.Exists(targetDataFull))
                {
                    return FailNow($"同时存在 {curData} 与 {targetData} 两个数据文件夹（上次切换可能未完成）。\n" +
                                   "请先手动删除容量较小的那个（通常 <2GB 的为残留），只保留约完整容量的文件夹后重试。");
                }
                markerWritten = TryWriteMarker(marker, target, log);
                Log($"重命名数据文件夹：{curData} → {targetData}");
                Directory.Move(curDataFull, targetDataFull);
            }
            else
            {
                markerWritten = TryWriteMarker(marker, target, log);
            }

            // ---------- 4. 清理其他服残留 ----------
            ReportStage("清理其他服残留文件", 30);
            // BiliSdkRels 内部还会遍历登录框目录，整段判定都放后台，别在 UI 线程展开
            var deleteList = await Task.Run(() =>
            {
                IEnumerable<string> union = officialRels.Concat(intlRels);
                if (target != ServerKind.Bilibili)
                    union = union.Concat(BiliSdkRels(targetData));
                return union.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }, ct);

            await Task.Run(() =>
            {
                foreach (var rel in deleteList)
                {
                    ct.ThrowIfCancellationRequested();

                    // 原神换区会把 YuanShen_Data ↔ GenshinImpact_Data 整个改名。
                    // 删除清单里的旧路径必须映射到改名后的目录，否则「其他服独有文件」永远删不到。
                    var effectiveRel = rel;
                    if (_game.RenameDataFolder && curData != targetData &&
                        rel.StartsWith(curData + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        effectiveRel = targetData + rel[curData.Length..];

                    if (targetSet.Contains(effectiveRel)) continue;
                    // Persistent 热更一律不删：目标镜像提供的 Persistent 由第 5 步覆盖即可，
                    // 镜像没有的保留在本机（删除会导致客户端跨服时重新下载全部热更）
                    var relNorm = effectiveRel.ToLowerInvariant();
                    if (relNorm.Contains("\\persistent\\") || relNorm.EndsWith("\\persistent")) continue;
                    var full = Path.Combine(_gameDir, effectiveRel);
                    if (File.Exists(full))
                    {
                        FileCopier.EnsureWritable(full);
                        File.Delete(full);
                        lock (log) log.Add("删除：" + effectiveRel);
                    }
                }
                if (_game.ExtraDeletes.TryGetValue(target, out var extras))
                    foreach (var rel in extras)
                    {
                        ct.ThrowIfCancellationRequested();
                        var expanded = Expand(rel, targetData);
                        var full = Path.Combine(_gameDir, expanded);
                        if (File.Exists(full))
                        {
                            FileCopier.EnsureWritable(full);
                            File.Delete(full);
                            lock (log) log.Add("删除：" + expanded);
                        }
                    }

                // 切离 B 服时登录框文件已逐个删掉，但 BLPlatform64 这层目录本身会留下来。
                // 它是我们自己复制进去的，空了就一并清掉；非空或被占用则保留，不影响游戏启动。
                if (target != ServerKind.Bilibili)
                    TryRemoveEmptyBiliLoginDir(targetData, log);
            }, ct);

            // Persistent 清理开关（设置页可开，默认关）：跨区（国服↔国际）切换且目标镜像
            // 未提供 Persistent 时清掉残留（ChannelName 决定客户端身份，残留会导致 4214）；
            // 官服/B服 互切不处理，镜像提供 Persistent 时始终由第 5 步照常覆盖。
            if (_cleanPersistentOnRegionSwitch
                && (current == ServerKind.International) != (target == ServerKind.International)
                && !Directory.Exists(Path.Combine(packServer, targetData, "Persistent")))
            {
                var persDir = Path.Combine(targetDataFull, "Persistent");
                if (Directory.Exists(persDir))
                {
                    ReportStage("清理 Persistent", 32);
                    // 12GB 的星铁 Persistent 删起来要几分钟，必须离开 UI 线程
                    await Task.Run(() => DeleteReadOnlyTree(persDir, ct), ct);
                    Log("删除：Persistent（跨区切换且目标镜像未提供，客户端将自动重新下载热更）");
                }
            }

            // ---------- 5. 从替换包镜像覆盖（官服↔B服 二进制相同则跳过） ----------
            if (sameBinary)
            {
                Log("官服/B服 使用同一套游戏文件，跳过文件替换");
            }
            else
            {
                // 改名/删除完成后再查空间：此时目标目录已是最终形态，估算更准
                await Task.Run(() => FileCopier.EnsureFreeSpace(copyPlan!, _gameDir), ct);
                await FileCopier.CopyAsync(copyPlan!, p =>
                        ReportStage("替换目标服文件", 35 + p * 0.45,
                            p.ToString("0") + "%", isCopyProgress: true),
                    msg => { lock (log) log.Add(msg); }, ct);
            }

            // ---------- 6. B服 SDK 与登录框 ----------
            if (target == ServerKind.Bilibili)
            {
                ReportStage("写入 B 服 SDK 与登录框", 82);
                await InstallBiliSdkAsync(targetData, log, p =>
                    ReportStage("写入 B 服 SDK 与登录框", 82 + p * 0.08,
                        p.ToString("0") + "%", isCopyProgress: true), ct);
            }

            // ---------- 7. 写 config.ini 渠道 ----------
            ReportStage("写入 config.ini 渠道配置", 92);
            var srv = _game.Server(target);
            IniFile.WriteValues(Path.Combine(_gameDir, "config.ini"), "general", new Dictionary<string, string>
            {
                ["channel"] = srv.Channel,
                ["sub_channel"] = srv.SubChannel,
                ["cps"] = srv.Cps,
            });
            log.Add($"config.ini：channel={srv.Channel} sub_channel={srv.SubChannel} cps={srv.Cps}");

            // ---------- 8. 校验 ----------
            ReportStage("校验切换结果", 96);
            var after = Detect(out var det2);
            if (after != target) return FailNow("切换后校验未通过（" + det2 + "），请查看日志。");

            // 标记删不掉就等于“切换未完成”，启动会被一直拦住，所以这里重试几次；
            // 仍失败时明确告诉用户手动删，而不是假装成功。
            for (var attempt = 0; attempt < 3 && File.Exists(marker); attempt++)
            {
                try { File.Delete(marker); }
                catch (Exception ex)
                {
                    Log("⚠ 无法删除 " + IncompleteMarker + "：" + ex.Message);
                    await Task.Delay(200, CancellationToken.None);
                }
            }
            if (File.Exists(marker))
            {
                log.Add("⚠ 切换已完成，但 " + IncompleteMarker + " 仍然存在，启动游戏会被阻止。");
                AppLog.WriteLines(log);
                return new SwitchResult
                {
                    Success = false,
                    Message = "切换已完成，但无法删除 " + IncompleteMarker + "（可能被杀毒软件占用）。\n" +
                              "请手动删除游戏目录中的该文件后再启动游戏。",
                    Log = log,
                    Detected = target,
                };
            }

            ReportStage("完成", 100);
            log.Add($"✔ 已切换到 {_game.Server(target).Name}");
            AppLog.WriteLines(log);
            return new SwitchResult { Success = true, Message = $"已切换到{_game.Server(target).Name}", Log = log, Detected = target };
        }
        catch (OperationCanceledException)
        {
            if (markerWritten)
                log.Add("⚠ 切换已中断，游戏目录可能不完整（已保留 " + IncompleteMarker + "），请重新切换后再启动游戏");
            log.Add("已取消");
            AppLog.WriteLines(log);
            return new SwitchResult { Success = false, Message = "已取消。", Log = log };
        }
        catch (UnauthorizedAccessException ex)
        {
            if (markerWritten)
                log.Add("⚠ 切换未完成，已保留 " + IncompleteMarker + "；请重新切换后再启动游戏。");
            return Fail(log, "没有权限：" + ex.Message + "\n请关闭程序后以管理员身份运行再试。");
        }
        catch (IOException ex)
        {
            if (markerWritten)
                log.Add("⚠ 切换未完成，已保留 " + IncompleteMarker + "；请重新切换后再启动游戏。");
            return Fail(log, "文件被占用或 IO 错误：" + ex.Message + "\n请彻底关闭游戏/杀软扫描后重试。");
        }
    }

    // ============ 子步骤 ============

    private static bool TryWriteMarker(string marker, ServerKind target, List<string> log)
    {
        try
        {
            File.WriteAllText(marker,
                $"target={target}\ntime={DateTime.Now:O}\n");
            return true;
        }
        catch (Exception ex)
        {
            log.Add("⚠ 无法写入 " + IncompleteMarker + " 标记：" + ex.Message);
            return false;
        }
    }

    /// <summary>删除目录（游戏会把缓存文件和缓存目录都设成只读，先统一清属性再删）。可在后台线程调用。</summary>
    private static void DeleteReadOnlyTree(string dir, CancellationToken ct)
    {
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try { File.SetAttributes(f, FileAttributes.Normal); } catch { /* 单个失败不阻断 */ }
        }
        // 目录自身带只读位时 Directory.Delete 同样抛 UnauthorizedAccessException，
        // 而游戏正是连目录一起设只读的 —— 只清文件属性不够。
        foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try { File.SetAttributes(d, FileAttributes.Normal); } catch { /* 单个失败不阻断 */ }
        }
        try { File.SetAttributes(dir, FileAttributes.Normal); } catch { /* 同上 */ }
        ct.ThrowIfCancellationRequested();
        Directory.Delete(dir, true);
    }

    /// <summary>删除 FileCopier 遗留的 *.part 临时文件，返回删除数量。可在后台线程调用。</summary>
    private int DeleteStaleParts(CancellationToken ct)
    {
        var count = 0;
        foreach (var f in Directory.EnumerateFiles(_gameDir, "*.part", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            try { File.Delete(f); count++; }
            catch { /* 被占用则留着，下次切换再清 */ }
        }
        return count;
    }

    /// <summary>登录框文件删完后清掉空的 BLPlatform64 目录。可在后台线程调用。</summary>
    private void TryRemoveEmptyBiliLoginDir(string dataFolder, List<string> log)
    {
        try
        {
            var baseDir = SdkTargetDir(dataFolder);
            var dir = Path.Combine(_gameDir, baseDir, "BLPlatform64");
            if (!Directory.Exists(dir)) return;
            if (Directory.GetFileSystemEntries(dir).Length > 0) return;
            Directory.Delete(dir);
            lock (log) log.Add($"删除：{baseDir}\\BLPlatform64（空目录）");
        }
        catch
        {
            // 非空、被占用或无权限时保留：空目录留在游戏里无害，不值得为此让整次切换失败
        }
    }

    private static bool IsVolumeRoot(string dir)
    {
        try
        {
            var full = Path.GetFullPath(dir);
            var root = Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) &&
                   string.Equals(Path.TrimEndingDirectorySeparator(full),
                                 Path.TrimEndingDirectorySeparator(root),
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;   // 路径不合法时交给后续的目录存在性校验去报错
        }
    }

    private async Task InstallBiliSdkAsync(string targetData, List<string> log,
        Action<double> progress, CancellationToken ct)
    {
        var sdkDir = Path.Combine(_gameDir, SdkTargetDir(targetData));
        Directory.CreateDirectory(sdkDir);

        // PCGameSDK.dll：替换包根 → 旧切换器目录
        var dll = Path.Combine(sdkDir, _game.PackSdkDllName);
        var sdkSrc = Candidates()
            .Select(c => Path.Combine(c, _game.PackSdkDllName))
            .FirstOrDefault(File.Exists);
        if (_game.PackSdkDllName != "" && sdkSrc != null)
        {
            await FileCopier.CopySingleAsync(sdkSrc, dll, _game.PackSdkDllName, ct);
            lock (log) log.Add("写入 B 服 SDK：" + Path.GetFileName(sdkSrc));
        }
        else if (_game.PackSdkDllName != "")
        {
            lock (log) log.Add("⚠ 未找到 PCGameSDK.dll 源文件（替换包/旧目录均无），跳过 SDK 写入");
        }

        // BLPlatform64 登录框：替换包内按游戏命名的目录 → 安装包内置的那份公用目录
        // → 旧切换器顶层文件夹。三个游戏的登录框内容通用，安装包只在
        // 资源替换包根放了一份，所以第二个候选是全新安装时真正能命中的路径。
        var blTarget = Path.Combine(sdkDir, "BLPlatform64");
        var blSrc = new[]
        {
            string.IsNullOrEmpty(_game.PackBiliLoginFolder) ? null : Path.Combine(_packDir, _game.PackBiliLoginFolder, "BLPlatform64"),
            Path.Combine(AppLayout.PacksRoot, "BLPlatform64"),
            Path.Combine(LegacyDir(), _game.LegacyBiliLoginDir, "BLPlatform64"),
        }.FirstOrDefault(Directory.Exists);

        if (blSrc != null)
        {
            // 181MB 登录框的枚举 + stat 也别放 UI 线程
            var (ops, total) = await Task.Run(() =>
            {
                var list = new List<CopyItem>();
                long sum = 0;
                foreach (var f in Directory.EnumerateFiles(blSrc, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(blSrc, f);
                    var size = new FileInfo(f).Length;    // 只 stat 一次，别在循环里开两次 FileInfo
                    list.Add(new CopyItem(f, Path.Combine(blTarget, rel), size, "BLPlatform64\\" + rel));
                    sum += size;
                }
                return (list, sum);
            }, ct);

            if (total > 0) await Task.Run(() => FileCopier.EnsureFreeSpace(ops, _gameDir), ct);
            lock (log) log.Add($"复制 B 服登录框 {ops.Count} 个文件 ← {blSrc}");
            await FileCopier.CopyAsync(ops, progress, msg => { lock (log) log.Add(msg); }, ct);
            progress(100);
        }
        else
        {
            lock (log) log.Add("⚠ 未找到 BLPlatform64 登录框源文件夹，B 服登录框可能不完整");
            progress(100);
        }

        string[] Candidates()
        {
            var c = new List<string> { _packDir, LegacyDir() };
            return c.ToArray();
        }
    }

    private string LegacyDir()
    {
        // 旧切换器所在目录：<上级>\原神三服切换器 等
        return Path.Combine(AppLayout.GamesRoot, _game.DefaultPackDir);
    }

    // ============ 工具 ============

    private static bool IsUnder(string path, string dir)
    {
        var d = Path.TrimEndingDirectorySeparator(dir);
        if (d.EndsWith(Path.DirectorySeparatorChar) || d.EndsWith(Path.AltDirectorySeparatorChar))
            return path.StartsWith(d, StringComparison.OrdinalIgnoreCase);
        return path.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private List<string> MirrorFiles(string dir)
    {
        var list = new List<string>();
        if (!Directory.Exists(dir)) return list;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            list.Add(Path.GetRelativePath(dir, f));
        return list;
    }

    private IEnumerable<string> BiliSdkRels(string dataFolder)
    {
        if (string.IsNullOrEmpty(_game.PackSdkDllName) && string.IsNullOrEmpty(_game.PackBiliLoginFolder))
            yield break;
        var baseDir = SdkTargetDir(dataFolder);
        if (_game.PackSdkDllName != "")
            yield return Path.Combine(baseDir, _game.PackSdkDllName);
        // 登录框为整个文件夹：按存在与否展开（删除用）
        var blFull = Path.Combine(_gameDir, baseDir, "BLPlatform64");
        if (Directory.Exists(blFull))
            foreach (var f in Directory.EnumerateFiles(blFull, "*", SearchOption.AllDirectories))
                yield return Path.Combine(baseDir, "BLPlatform64", Path.GetRelativePath(blFull, f));
    }

    private string SdkTargetDir(string dataFolder) => _game.SdkTargetRelativeDir.Replace("{DATA}", dataFolder);

    private string Expand(string rel, string dataFolder) => rel.Replace("{DATA}", dataFolder);

    private string ExistingDataFolder()
    {
        foreach (var d in new[] { _game.DataFolderOfficial, _game.DataFolderInternational })
            if (Directory.Exists(Path.Combine(_gameDir, d))) return d;
        return "";
    }

    private static SwitchResult Fail(List<string> log, string msg)
    {
        AppLog.WriteLines(log);
        AppLog.Write("切换失败：" + msg);
        return new() { Success = false, Message = msg, Log = log };
    }
}
