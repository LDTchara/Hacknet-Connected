using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Hacknet;
using Hacknet.Extensions;
using HNC.Lobby;

namespace ServerPlugin;

/// <summary>
/// 服务端游戏这一侧的准备大厅：接收终端发来的大厅状态、打开/关闭大厅界面，
/// 把主机的操作（准备 / 移出 / 强制开始）发给终端，开局后在准备完毕时通知终端放客户端进来。
/// 大厅的权威状态在终端（LobbyManager），这里只是显示和转发。
/// 所有方法都在游戏主线程调用（ProcessPendingMessages、GameUpdatePatch、界面）。
/// </summary>
internal static class ServerLobby
{
    /// <summary>终端发来的最新大厅状态；还没收到时为 null</summary>
    public static LobbyState? State;

    public static string ServerName = "";

    /// <summary>"人数不足，是否强制开始"的询问（人数, 上限）；没有询问时为 null</summary>
    public static (int Count, int Capacity)? ForcePrompt;

    /// <summary>大厅聊天记录</summary>
    public static readonly LobbyChatLog Chat = new();

    private static bool _wantScreen;
    private static ServerLobbyScreen? _screen;

    /// <summary>开局后等待"准备完毕"：OS 加载完成且世界种子已发出</summary>
    private static bool _awaitingGameReady;
    private static DateTime? _readySince;

    /// <summary>开局时间：超过 LaunchFailSeconds 还没有游戏界面（OS），就当作开局失败</summary>
    private static DateTime _launchAt;
    private const double LaunchFailSeconds = 20;

    /// <summary>OS 加载完、种子发出后再等这么久才放客户端进来（让 HNC.Sync 等首帧逻辑先跑完）</summary>
    private const double GameReadyDelaySeconds = 1.5;

    // ═══════════════════════════════════════════════ 终端 → 这里

    /// <summary>处理终端发来的 LOBBY_* 消息；不是大厅消息返回 false</summary>
    public static bool TryHandlePipeMessage(string msg)
    {
        if (!msg.StartsWith(LobbyProtocol.Prefix, StringComparison.Ordinal)) return false;

        if (msg.StartsWith(LobbyProtocol.Open, StringComparison.Ordinal))
        {
            var p = msg.Substring(LobbyProtocol.Open.Length).Split(new[] { ':' }, 2);
            ServerName = p.Length > 1 ? LobbyProtocol.FromB64(p[1]) : "";
            ForcePrompt = null;
            Chat.Clear();
            // 终端重开后重新 start、而本机还在上一局里：存档并退出那一局，再打开大厅
            if (HasGameScreen())
            {
                Console.WriteLine("[Lobby] 终端重新开放了大厅：存档并退出当前这一局");
                try { OS.currentInstance?.threadedSaveExecute(true); }
                catch (Exception ex) { Console.WriteLine($"[Lobby] 存档失败: {ex.Message}"); }
                CloseRunningGame(OS.currentInstance);
            }
            _wantScreen = true;
            Console.WriteLine($"[Lobby] 大厅已开放: {ServerName}");
            SendRoleOptions();
            StartManifest();
        }
        else if (msg.StartsWith(LobbyProtocol.State, StringComparison.Ordinal))
        {
            var s = LobbyState.Decode(msg);
            if (s != null)
            {
                State = s;
                PlayerDirectory.Update(s);
                // 万一 LOBBY_OPEN 晚于第一条状态到达，也照样打开界面（游戏界面还在时不打开：只是加载慢）
                if (s.Phase == LobbyPhase.Lobby && !HasGameScreen()) _wantScreen = true;
                // 撤回后游戏还是进去了：关掉大厅界面
                else if (s.Phase == LobbyPhase.InGame) { _wantScreen = false; CloseScreen(); }
            }
        }
        else if (msg.StartsWith(LobbyProtocol.ConfirmForce, StringComparison.Ordinal))
        {
            var p = msg.Substring(LobbyProtocol.ConfirmForce.Length).Split(':');
            if (p.Length == 2 && int.TryParse(p[0], out int n) && int.TryParse(p[1], out int cap))
                ForcePrompt = (n, cap);
        }
        else if (msg == LobbyProtocol.ConfirmCancel)
        {
            ForcePrompt = null;
        }
        else if (msg.StartsWith(LobbyProtocol.ChatMsg, StringComparison.Ordinal))
        {
            Chat.Add(msg);
        }
        else if (msg.StartsWith(LobbyProtocol.LaunchFailed, StringComparison.Ordinal))
        {
            // 终端撤回了开局（超时 / lobby reset）。游戏界面还在（只是加载慢）就继续等，进了游戏终端照样接受；
            // 已经没有游戏界面就重新打开大厅
            Console.WriteLine($"[Lobby] 终端撤回开局: {LobbyProtocol.FromB64(msg.Substring(LobbyProtocol.LaunchFailed.Length))}");
            if (!HasGameScreen())
            {
                _awaitingGameReady = false;
                _wantScreen = true;
            }
        }
        return true;
    }

    /// <summary>收到 LAUNCH_SERVER、即将进入游戏时调用（ServerManager.HandleLaunchServer）</summary>
    public static void OnLaunch()
    {
        // 主线角色：按大厅的分配生成"Config.tmp 内容"，CreateAccountPatch / ServerPtrPatch 随后读它
        try
        {
            string ext = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
            RoleConfig.Override = State != null && ext.Length > 0
                ? RoleConfig.Build(State, State.HostRole, Path.Combine(ext, "Config.tmp"))
                : null;
            if (RoleConfig.Override != null)
                Console.WriteLine($"[Lobby] 按大厅分配的主线角色开局（主机: {(State!.HostRole.Length > 0 ? State.HostRole : "沿用 Config.tmp")}）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 生成角色配置失败（沿用 Config.tmp）: {ex.Message}");
            RoleConfig.Override = null;
        }

        CloseScreen();
        _wantScreen = false;
        ForcePrompt = null;
        _awaitingGameReady = true;
        _readySince = null;
        _launchAt = DateTime.UtcNow;
        ServerPhases.Reset();
        ServerNodeSync.Reset();
    }

    // ═══════════════════════════════════════════════ 每帧（GameUpdatePatch）

    public static void Update()
    {
        if (_manifestMsg is { } manifestMsg)
        {
            _manifestMsg = null;
            ServerManager.SendToConsole(manifestMsg);
        }

        if (_wantScreen && _screen == null)
        {
            var sman = Game1.getSingleton()?.sman;
            if (sman != null)
            {
                _screen = new ServerLobbyScreen();
                sman.AddScreen(_screen);
            }
        }

        // 开局后迟迟没有游戏界面（扩展加载出错、退回了主菜单）：报告失败，重新打开大厅
        if (_awaitingGameReady && (DateTime.UtcNow - _launchAt).TotalSeconds > LaunchFailSeconds && !HasGameScreen())
        {
            ReportLaunchFailed($"no game screen after {LaunchFailSeconds:0} seconds");
            return;
        }

        if (_awaitingGameReady)
        {
            var os = OS.currentInstance;
            if (os != null && os.isLoaded && WorldSeedSync.SeedSent && ServerManager.IsConnected)
            {
                _readySince ??= DateTime.UtcNow;
                if ((DateTime.UtcNow - _readySince.Value).TotalSeconds >= GameReadyDelaySeconds)
                {
                    _awaitingGameReady = false;
                    ServerManager.SendToConsole(LobbyProtocol.GameReady);
                    Console.WriteLine("[Lobby] 服务端已准备完毕，通知终端放客户端进入");
                }
            }
        }
    }

    // ═══════════════════════════════════════════════ Sequencer 快照（主机存在本地）

    private static string HostSnapshotPath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HNC_Snapshots",
            string.Concat((ServerName.Length > 0 ? ServerName : "server").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".xml");

    /// <summary>读主机当前存档（后台线程调用）</summary>
    public static byte[]? ReadHostSave(OS os)
    {
        try
        {
            using var stream = SaveFileHelper.GetReadStream(os.SaveGameUserName);
            if (stream == null) return null;
            var mem = new MemoryStream();
            stream.CopyTo(mem);
            return mem.ToArray();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 读取主机存档失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>快照：主机存档存到本地，回 DONE（主线程）</summary>
    public static void StoreHostSnapshot(string id, byte[] data)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(HostSnapshotPath)!);
            File.WriteAllBytes(HostSnapshotPath, data);
            _hostSaveFile = OS.currentInstance?.SaveGameUserName ?? _hostSaveFile;
            // 主机重开后内存里的路径就没了：存档名和 HHBS 目录记在旁边，回档时用
            File.WriteAllLines(HostSnapshotPath + ".target", new[] { _hostSaveFile ?? "", HostileHackerBreakinSequence.GetBaseDirectory() });
            Console.WriteLine($"[Lobby] 主机快照已保存：{HostSnapshotPath}（{data.Length} 字节）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 保存主机快照失败: {ex.Message}");
        }
        ServerManager.SendToConsole(HNC.Sequencer.SequencerProtocol.SnapDone + id);
    }

    private static string? _hostSaveFile;

    /// <summary>
    /// 回档（主线程）：主机存档换成快照，退出游戏回到大厅界面。之后照常准备开局，服务端读的就是快照存档。
    /// 任何一步失败都只记日志，不抛出（最坏情况：主机手动重开）。
    /// </summary>
    public static void RestoreHostSnapshot()
    {
        Console.WriteLine("[Lobby] 从快照回档：主机存档换成快照，回到大厅");
        var os = OS.currentInstance;
        string? saveFile = os?.SaveGameUserName ?? _hostSaveFile;
        string? savedHhbs = null;
        try
        {
            if (File.Exists(HostSnapshotPath + ".target"))
            {
                var target = File.ReadAllLines(HostSnapshotPath + ".target");
                if (string.IsNullOrEmpty(saveFile) && target.Length > 0 && target[0].Length > 0) saveFile = target[0];
                if (target.Length > 1 && target[1].Length > 0) savedHhbs = target[1];
            }
            if (saveFile != null && File.Exists(HostSnapshotPath))
            {
                byte[] data = File.ReadAllBytes(HostSnapshotPath);
                bool ok = SaveFileHelper.WriteToAllStorages(saveFile, data);
                // Pathfinder 的 SaveLoader 读账户根目录，OS.saveGame 写 HHBS：和客户端 GameLauncher 一样两处都写
                string hhbs = savedHhbs ?? HostileHackerBreakinSequence.GetBaseDirectory();
                string fileName = Path.GetFileName(saveFile);
                Directory.CreateDirectory(hhbs);
                File.WriteAllBytes(Path.Combine(hhbs, fileName), data);
                string? rootDir = Path.GetDirectoryName(hhbs.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(rootDir)) File.WriteAllBytes(Path.Combine(rootDir, fileName), data);
                Console.WriteLine($"[Lobby] 主机存档已换成快照（{data.Length} 字节，写入{(ok ? "成功" : "失败")}）");
            }
            else
            {
                Console.WriteLine("[Lobby] 没有主机快照，主机存档保持不变");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 还原主机存档失败: {ex.Message}");
        }

        CloseRunningGame(os);
        _wantScreen = true;
    }

    /// <summary>退出当前这一局（不存档），清掉内存里属于这一局的同步状态（准备完毕后终端会补发）</summary>
    private static void CloseRunningGame(OS? os)
    {
        HNC.Pause.HncPause.ClearAll();
        HNC.Pause.HncPause.HostHint = "";
        HNC.Flags.FlagSync.Reset();
        HNC.Factions.FactionSync.Reset();
        HNC.Teams.TeamPlayer.ResetIdentities();
        ServerNodeSync.Reset();
        try
        {
            var sman = Game1.getSingleton()?.sman;
            if (os != null && sman != null && Array.IndexOf(sman.GetScreens(), os) >= 0)
            {
                OS.currentInstance = null;
                sman.RemoveScreen(os);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 关闭游戏界面失败: {ex.Message}");
        }
        _awaitingGameReady = false;
        _readySince = null;
    }

    /// <summary>开局失败：告诉终端撤回大厅，本机重新打开大厅界面</summary>
    public static void ReportLaunchFailed(string why)
    {
        if (!_awaitingGameReady) return;
        _awaitingGameReady = false;
        _readySince = null;
        _wantScreen = true;
        Console.WriteLine($"[Lobby] 开局失败（{why}），通知终端撤回大厅");
        ServerManager.SendToConsole(LobbyProtocol.LaunchFailed + LobbyProtocol.ToB64(why));
    }

    /// <summary>屏幕上有没有游戏界面（OS）</summary>
    private static bool HasGameScreen()
    {
        var sman = Game1.getSingleton()?.sman;
        return sman != null && sman.GetScreens().Any(s => s is OS && !s.IsExiting);
    }

    // ═══════════════════════════════════════════════ 扩展文件清单（客户端加入时比对）

    /// <summary>后台线程算好的清单消息（EXT_MANIFEST:…），Update 里在主线程发给终端</summary>
    private static volatile string? _manifestMsg;

    /// <summary>开放大厅时：后台算扩展目录的全量清单（排除 .ign），客户端加入时终端拿它比对</summary>
    private static void StartManifest()
    {
        _manifestMsg = null;
        string ext = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        if (ext.Length == 0 || !Directory.Exists(ext)) return;
        System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string ign = HNC.Integrity.ExtManifest.ReadIgn(ext);
                string manifest = HNC.Integrity.ExtManifest.Build(ext, ign);
                int files = manifest.Length == 0 ? 0 : manifest.Split('\n').Length;
                _manifestMsg = HNC.Integrity.IntegrityProtocol.Manifest +
                               HNC.Integrity.IntegrityProtocol.ToB64(ign) + ":" + HNC.Integrity.IntegrityProtocol.ToB64(manifest);
                Console.WriteLine($"[Lobby] 扩展文件清单：{files} 个文件，用时 {sw.ElapsedMilliseconds} ms，摘要 {HNC.Integrity.ExtManifest.Digest(manifest)}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Lobby] 计算扩展文件清单失败（不检查）: {ex.Message}");
            }
        });
    }

    // ═══════════════════════════════════════════════ 主机操作（界面调用）

    // ═══════════════════════════════════════════════ 开局阶段

    private static List<HNC.Phases.PhaseDef>? _phaseDefs;
    private static string _phaseFolder = "";

    /// <summary>扩展的阶段定义（按扩展目录缓存）；没有 HNC_Phases.xml 时为空</summary>
    public static List<HNC.Phases.PhaseDef> PhaseDefs
    {
        get
        {
            string folder = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
            if (_phaseDefs == null || folder != _phaseFolder)
            {
                _phaseFolder = folder;
                _phaseDefs = folder.Length > 0 ? HNC.Phases.PhaseConfig.Load(folder) : new List<HNC.Phases.PhaseDef>();
            }
            return _phaseDefs;
        }
    }

    /// <summary>
    /// 主机选开局阶段（null = 不选，照常开局）。带上各角色预设 flag 的并集：开局时终端把全局 flag 设成它们。
    /// </summary>
    public static void SetStartPhase(HNC.Phases.PhaseDef? p)
    {
        var flags = new List<string>();
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        string folder = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        if (p != null && folder.Length > 0)
            foreach (var path in p.Sets.Values)
            {
                var set = HNC.Phases.PhaseSet.Load(folder, path);
                if (set == null) continue;
                foreach (var f in set.Flags)
                    if (!flags.Contains(f)) flags.Add(f);
                foreach (var rank in set.FactionRanks)
                    if (!ranks.TryGetValue(rank.Key, out int value) || value < rank.Value)
                        ranks[rank.Key] = rank.Value;
            }
        ServerManager.SendToConsole(LobbyProtocol.PhasePick + LobbyProtocol.ToB64(p?.Id ?? "") + ":" +
                                    LobbyProtocol.ToB64(p?.Title ?? "") + ":" + LobbyProtocol.ToB64(string.Join(",", flags)) + ":" +
                                    LobbyProtocol.ToB64(HNC.Factions.FactionProtocol.EncodeAll(ranks)));
    }

    /// <summary>主机选主线角色（空 = 不选，沿用 Config.tmp 第一行）</summary>
    public static void SetRole(string role) =>
        ServerManager.SendToConsole(LobbyProtocol.Role + LobbyProtocol.ToB64(role));

    /// <summary>
    /// 把扩展的主线角色列表发给终端：Players-Ser.xml（没有再找 Players.xml / Players-Cli.xml）里
    /// &lt;Globle&gt; 下各 PlayerReplacementsGroup 的 name（p1 / p2 …）。
    /// </summary>
    private static void SendRoleOptions()
    {
        var roles = new System.Collections.Generic.List<string>();
        try
        {
            string ext = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
            string? file = new[] { "Players-Ser.xml", "Players.xml", "Players-Cli.xml" }
                .SelectMany(n => new[] { Path.Combine(ext, n), Path.Combine(ext, "Content", n) })
                .FirstOrDefault(File.Exists);
            if (file != null)
            {
                var globle = XDocument.Load(file).Root?.Element("PlayerToReplacements")?.Element("Globle");
                if (globle != null)
                    roles = globle.Elements("PlayerReplacementsGroup")
                        .Select(g => ((string?)g.Attribute("name") ?? "").Trim())
                        .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 读取主线角色失败: {ex.Message}");
        }
        ServerManager.SendToConsole(LobbyProtocol.Roles + LobbyProtocol.ToB64(string.Join(",", roles)));
    }

    public static void SetReady(bool ready) =>
        ServerManager.SendToConsole($"{LobbyProtocol.Ready}{(ready ? 1 : 0)}");

    public static void Kick(int playerId) =>
        ServerManager.SendToConsole($"{LobbyProtocol.Kick}{playerId}");

    /// <summary>主机发聊天（终端盖上发送者后再发回来，所以这里不直接加进记录）</summary>
    public static void SendChat(string text) =>
        ServerManager.SendToConsole(LobbyProtocol.Chat + LobbyProtocol.ToB64(text));

    public static void ForceStart()
    {
        ForcePrompt = null;
        ServerManager.SendToConsole(LobbyProtocol.ForceStart);
    }

    /// <summary>不强制开始：主机取消准备（终端随即撤回询问；之后再点准备会重新询问）</summary>
    public static void DeclineForceStart()
    {
        ForcePrompt = null;
        SetReady(false);
    }

    /// <summary>退出扩展页 / 与终端断开后关闭界面</summary>
    public static void Reset()
    {
        CloseScreen();
        State = null;
        ForcePrompt = null;
        Chat.Clear();
        RoleConfig.Override = null;
        ServerName = "";
        _wantScreen = false;
        _awaitingGameReady = false;
        _readySince = null;
    }

    internal static void OnScreenUnloaded(ServerLobbyScreen screen)
    {
        if (_screen == screen) _screen = null;
    }

    private static void CloseScreen()
    {
        var s = _screen;
        _screen = null;
        if (s != null && !s.IsExiting) s.ExitScreen();
    }
}
