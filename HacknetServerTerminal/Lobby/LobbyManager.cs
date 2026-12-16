using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HNC.Lobby;
using LiteNetLib;

namespace HacknetServerTerminal;

/// <summary>
/// 准备大厅（终端持有权威状态）。
///
/// 流程：start → 大厅开放（服务端游戏弹出大厅界面）→ 客户端登录后加入大厅 → 全员准备
/// → 满员则直接开局；人数不足则询问服务端是否强制开始 → 终端发 LAUNCH_SERVER，服务端先进游戏
/// → 服务端准备完毕（LOBBY_GAME_READY）→ 通知客户端进入。之后进来的客户端（中途加入、掉线重连）直接可以开始。
///
/// 名额只算客户端，上限是 profile 的 PlayersCount（0 = 不限）。
/// 线程：LiteNetLib 轮询线程、Pipe 读线程、命令行线程都会调到这里，所有状态都在 _lock 里改。
/// </summary>
internal static class LobbyManager
{
    private static readonly object _lock = new();
    private static readonly LobbyState _state = new();

    /// <summary>peerId → 成员（和 _state.Members 里是同一批对象）</summary>
    private static readonly Dictionary<int, LobbyMember> _byPeer = new();

    /// <summary>peerId → 连接（用于给成员发消息）</summary>
    private static readonly Dictionary<int, NetPeer> _peers = new();

    /// <summary>全员准备后发给游戏进程的开局消息（start 时生成好）</summary>
    private static string _launchMsg = "";

    /// <summary>主机选的开局阶段带来的全局 flag（各角色预设 flag 的并集）</summary>
    private static List<string> _startFlags = new();
    private static Dictionary<string, int> _startRanks = new(StringComparer.Ordinal);

    /// <summary>大厅所属的服务器名（玩家数据按服务器分文件）</summary>
    private static string _serverName = "";

    /// <summary>当前开放的服务器名（存档按服务器分目录存）</summary>
    internal static string ServerName => _serverName;

    /// <summary>服务端进入游戏的时限：超时就撤回大厅（大扩展加载慢，留足时间）</summary>
    private const int LaunchTimeoutSeconds = 120;

    /// <summary>本次开局的编号（超时计时器用来判断是不是同一次开局）</summary>
    private static int _launchId;

    /// <summary>开局被撤回过：之后服务端如果还是进了游戏（只是慢），照样接受它的"准备完毕"</summary>
    private static bool _launchAborted;

    private static System.Threading.Timer? _launchTimer;

    /// <summary>正在询问"人数不足是否强制开始"时记下当时的人数；-1 = 没在询问</summary>
    private static int _promptCount = -1;

    /// <summary>服务端游戏最近报告的已开始阶段（HNC_PHASES:...），新成员加入时补发</summary>
    private static string _phasesMsg = HNC.Pause.PauseProtocol.Phases;

    /// <summary>最近的聊天（已编码的 LOBBY_CHAT_MSG），新成员加入时补发</summary>
    private static readonly List<string> _chatHistory = new();
    private const int ChatHistoryMax = 50;

    public static LobbyPhase Phase
    {
        get { lock (_lock) return _state.Phase; }
    }

    /// <summary>服务端主机的账户名（大厅名单上显示的；还没 start 时为空）</summary>
    public static string HostName
    {
        get { lock (_lock) return _state.HostName; }
    }

    // ═══════════════════════════════════════════════ 开放大厅

    /// <summary>start 命令调用：开放大厅（不立即开局）。已经开放过返回 false。</summary>
    public static bool Open(ServerProfile profile, string launchMsg)
    {
        lock (_lock)
        {
            if (_state.Phase != LobbyPhase.Closed) return false;

            _state.Phase = LobbyPhase.Lobby;
            _state.Capacity = Math.Max(0, profile.PlayersCount);
            _state.HostReady = false;
            _state.HostRole = "";
            _state.StartPhase = "";
            _startFlags = new List<string>();
            _startRanks.Clear();
            _state.Roles.Clear();
            _state.HostName = profile.HostAccountName;
            _state.Members.Clear();
            _byPeer.Clear();
            _peers.Clear();
            _launchMsg = launchMsg;
            _serverName = profile.ServerName;
            _promptCount = -1;
            _chatHistory.Clear();
            _phasesMsg = HNC.Pause.PauseProtocol.Phases;
            PauseManager.Reset();
            TeamManager.Open(profile.ServerName);
            LoadRoles();
            FlagRelay.Open(profile.ServerName);
            FactionRelay.Open(profile.ServerName);
            ExtIntegrity.Reset();
            SequencerRelay.Reset();

            NodeRelay.SendFirewallWaitToHost();
            NodeRelay.SendPortHackAdminSyncToHost();
            SendToMod($"{LobbyProtocol.Open}{_state.Capacity}:{LobbyProtocol.ToB64(profile.ServerName)}");
            SendToMod(_state.Encode());
            // 已经连上、停在"大厅未开放"界面的客户端收到后会自动重新加入
            NetworkManager.Broadcast(LobbyProtocol.Opened);

            Console.WriteLine($"[大厅] 已开放，客户端上限 {CapText()}。等待玩家加入并准备（服务端在游戏里的大厅界面操作）。");
            return true;
        }
    }

    // ═══════════════════════════════════════════════ 客户端消息

    /// <summary>LiteNetLib 线程调用：处理客户端发来的 LOBBY_* 消息</summary>
    public static void OnClientMessage(NetPeer peer, string msg)
    {
        if (msg.StartsWith(LobbyProtocol.Join, StringComparison.Ordinal))
        {
            // LOBBY_JOIN:{b64 账户名}:[resume]:[扩展文件摘要]:[b64 游戏内名字]——resume = 游戏中掉线后原地重连，不需要存档，也不做扩展校验
            var p = msg.Substring(LobbyProtocol.Join.Length).Split(':');
            string name = LobbyProtocol.FromB64(p[0]).Trim();
            bool resume = p.Length > 1 && p[1] == "resume";
            string digest = p.Length > 2 ? p[2] : "";
            // 扩展文件和服务端不一致：已发差异，不让加入
            if (!resume && !string.IsNullOrWhiteSpace(name) && !ExtIntegrity.Verify(peer, name, digest)) return;
            string gameName = p.Length > 3 ? LobbyProtocol.FromB64(p[3]).Trim() : "";
            HandleJoin(peer, name, resume, gameName);
        }
        else if (msg == LobbyProtocol.Leave)
        {
            lock (_lock)
            {
                var m = RemoveMember(peer.Id);
                if (m == null) return;
                Console.WriteLine($"[大厅] {m.Name}(P{m.PlayerId}) 离开大厅 ({_state.Count}/{CapText()})");
                BroadcastState();
                Evaluate();
            }
        }
        else if (msg.StartsWith(LobbyProtocol.Chat, StringComparison.Ordinal))
        {
            lock (_lock)
            {
                if (!_byPeer.TryGetValue(peer.Id, out var m)) return;
                AddChat(m.PlayerId, m.Name, msg);
            }
        }
        else if (msg.StartsWith(LobbyProtocol.Role, StringComparison.Ordinal))
        {
            string role = LobbyProtocol.FromB64(msg.Substring(LobbyProtocol.Role.Length)).Trim();
            lock (_lock)
            {
                if (!_byPeer.TryGetValue(peer.Id, out var m)) return;
                if (SetRole(m.PlayerId, m.Name, role, r => m.Role = r, m.Role, out string? why))
                {
                    m.Ready = false;   // 换角色后需要重新准备
                    BroadcastState();
                    Evaluate();
                }
                else if (why != null)
                {
                    NetworkManager.SendTo(peer, LobbyProtocol.EncodeChat(0, "Lobby", why));
                }
            }
        }
        else if (msg.StartsWith(LobbyProtocol.Ready, StringComparison.Ordinal))
        {
            bool ready = msg.Substring(LobbyProtocol.Ready.Length) == "1";
            lock (_lock)
            {
                if (_state.Phase != LobbyPhase.Lobby) return;
                if (!_byPeer.TryGetValue(peer.Id, out var m) || m.Ready == ready) return;
                if (ready && _state.Roles.Count > 0 && m.Role.Length == 0) return;   // 先选角色才能准备
                m.Ready = ready;
                Console.WriteLine($"[大厅] {m.Name}(P{m.PlayerId}) {(ready ? "已准备" : "取消准备")}");
                BroadcastState();
                Evaluate();
            }
        }
    }

    private static void HandleJoin(NetPeer peer, string name, bool resume, string gameName)
    {
        if (string.IsNullOrWhiteSpace(name)) return;

        lock (_lock)
        {
            if (_state.Phase == LobbyPhase.Closed)
            {
                NetworkManager.SendTo(peer, LobbyProtocol.Closed);
                return;
            }

            // 同一个连接重复发 JOIN（客户端重试）：同名就只补发一次状态
            if (_byPeer.TryGetValue(peer.Id, out var self))
            {
                if (self.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    NetworkManager.SendTo(peer, $"{LobbyProtocol.Joined}{self.PlayerId}");
                    NetworkManager.SendTo(peer, _state.Encode());
                    return;
                }
                RemoveMember(peer.Id);
            }

            // 同名账户已在大厅里（多半是掉线后旧连接还没超时）：踢掉旧连接，让新连接接替
            int? oldPeerId = FindPeerId(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (oldPeerId is int oldId)
            {
                _peers.TryGetValue(oldId, out var oldPeer);
                RemoveMember(oldId);
                NetworkManager.RemoveClient(oldId);
                try { oldPeer?.Disconnect(); } catch { }
                Console.WriteLine($"[大厅] {name} 从新连接重新加入，已断开旧连接 (Peer={oldId})");
            }

            if (_state.Capacity > 0 && _state.Count >= _state.Capacity)
            {
                NetworkManager.SendTo(peer, $"{LobbyProtocol.Full}{_state.Count}:{_state.Capacity}");
                Console.WriteLine($"[大厅] 已满员 ({_state.Count}/{_state.Capacity})，拒绝 {name} 加入");
                return;
            }

            // 确定玩家身份：PlayerId、存档（HAS_SAVE/NO_SAVE + 存档传输）、WELCOME、玩家列表
            var info = ServerNetListener.CompleteIdentity(peer, name, _serverName, sendSave: !resume);

            var member = new LobbyMember { PlayerId = info.PlayerId, Name = name, Ready = false, GameName = gameName };
            // 之前选过的角色自动拿回（世界和存档是按它生成的），前提是没被别人占着
            if (_reservedRoles.TryGetValue(name, out var reserved) && _state.RoleTakenBy(reserved) == null)
                member.Role = reserved;
            _state.Members.Add(member);
            _byPeer[peer.Id] = member;
            _peers[peer.Id] = peer;

            NetworkManager.SendTo(peer, $"{LobbyProtocol.Joined}{member.PlayerId}");
            Console.WriteLine($"[大厅] {name}(P{member.PlayerId}) 加入 ({_state.Count}/{CapText()})" +
                (_state.Phase == LobbyPhase.InGame ? " — 游戏已开始，可直接进入" : ""));
            BroadcastState();
            foreach (var line in _chatHistory)
                NetworkManager.SendTo(peer, line);
            // 当前的全员暂停状态和已开始的阶段（中途加入的人据此选预设、进游戏后照此暂停）
            PauseManager.SendStateTo(peer);
            NetworkManager.SendTo(peer, _phasesMsg);
            // 已开始的组队任务：补发支线身份分配；他是成员但还没接任务的补发 TEAM_START
            TeamManager.OnPlayerJoined(peer, member.PlayerId);
            FlagRelay.SendAllTo(peer);
            FactionRelay.SendAllTo(peer);
            SequencerRelay.SendAllTo(peer);
            Evaluate();
        }
    }

    /// <summary>LiteNetLib 线程调用：连接断开（在 NetworkManager.RemoveClient 之前）</summary>
    public static void OnPeerDisconnected(int peerId)
    {
        lock (_lock)
        {
            var m = RemoveMember(peerId);
            if (m == null) return;
            Console.WriteLine($"[大厅] {m.Name}(P{m.PlayerId}) 断开连接，空出名额 ({_state.Count}/{CapText()})");
            BroadcastState();
            Evaluate();
        }
    }

    // ═══════════════════════════════════════════════ 服务端游戏消息

    /// <summary>Pipe 读线程调用：处理服务端游戏发来的 LOBBY_* 消息</summary>
    public static void OnModMessage(string msg)
    {
        if (msg.StartsWith(LobbyProtocol.Roles, StringComparison.Ordinal))
        {
            var roles = LobbyProtocol.FromB64(msg.Substring(LobbyProtocol.Roles.Length))
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(r => r.Trim()).Where(r => r.Length > 0).ToList();
            lock (_lock)
            {
                _state.Roles = roles;
                // 主机之前选过的角色自动拿回
                if (_state.HostRole.Length == 0 && _reservedRoles.TryGetValue(_state.HostName, out var hr) && _state.RoleTakenBy(hr) == null)
                    _state.HostRole = hr;
                Console.WriteLine(roles.Count > 0 ? $"[大厅] 主线角色: {string.Join(", ", roles)}" : "[大厅] 扩展没有定义主线角色");
                BroadcastState();
            }
            return;
        }
        if (msg.StartsWith(LobbyProtocol.Role, StringComparison.Ordinal))
        {
            string role = LobbyProtocol.FromB64(msg.Substring(LobbyProtocol.Role.Length)).Trim();
            lock (_lock)
            {
                if (SetRole(0, _state.HostName, role, r => _state.HostRole = r, _state.HostRole, out string? why))
                {
                    _state.HostReady = false;
                    BroadcastState();
                    Evaluate();
                }
                else if (why != null)
                {
                    SendToMod(LobbyProtocol.EncodeChat(0, "Lobby", why));
                }
            }
            return;
        }
        if (msg.StartsWith(LobbyProtocol.PhasePick, StringComparison.Ordinal))
        {
            var p = msg.Substring(LobbyProtocol.PhasePick.Length).Split(':');
            string id = p.Length > 0 ? LobbyProtocol.FromB64(p[0]).Trim() : "";
            string title = p.Length > 1 ? LobbyProtocol.FromB64(p[1]).Trim() : "";
            var flags = (p.Length > 2 ? LobbyProtocol.FromB64(p[2]) : "")
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).Select(f => f.Trim()).Where(f => f.Length > 0).Distinct().ToList();
            lock (_lock)
            {
                if (_state.Phase != LobbyPhase.Lobby || _state.StartPhase == id) return;
                _state.StartPhase = id;
                _startFlags = id.Length > 0 ? flags : new List<string>();
                string ranks = p.Length > 3 ? LobbyProtocol.FromB64(p[3]) : "";
                _startRanks = id.Length > 0 && ranks.StartsWith(HNC.Factions.FactionProtocol.All, StringComparison.Ordinal)
                    ? HNC.Factions.FactionProtocol.DecodeAll(ranks)
                    : new Dictionary<string, int>(StringComparer.Ordinal);
                // 开局方式变了：所有人取消准备，确认一下
                _state.HostReady = false;
                foreach (var m in _state.Members) m.Ready = false;
                AddSystemChat(id.Length > 0
                    ? $"The server will restart the world from phase: {(title.Length > 0 ? title : id)}. Everyone starts a new game from it (old saves are backed up)."
                    : "The server will start normally (no phase).");
                Console.WriteLine(id.Length > 0
                    ? $"[大厅] 开局阶段：{id}（{title}），预设 flag {_startFlags.Count} 个。开局时会备份并清空这个服务器的存档和全局状态"
                    : "[大厅] 不选开局阶段，照常开局");
                BroadcastState();
                Evaluate();
            }
            return;
        }
        if (msg.StartsWith(LobbyProtocol.Ready, StringComparison.Ordinal))
        {
            bool ready = msg.Substring(LobbyProtocol.Ready.Length) == "1";
            lock (_lock)
            {
                if (_state.Phase != LobbyPhase.Lobby || _state.HostReady == ready) return;
                _state.HostReady = ready;
                Console.WriteLine($"[大厅] 服务端 {(ready ? "已准备" : "取消准备")}");
                BroadcastState();
                Evaluate();
            }
        }
        else if (msg.StartsWith(LobbyProtocol.Kick, StringComparison.Ordinal))
        {
            if (int.TryParse(msg.Substring(LobbyProtocol.Kick.Length), out int pid))
                Kick(pid);
        }
        else if (msg.StartsWith(LobbyProtocol.Chat, StringComparison.Ordinal))
        {
            lock (_lock)
            {
                if (_state.Phase == LobbyPhase.Closed) return;
                AddChat(0, _state.HostName, msg);
            }
        }
        else if (msg == LobbyProtocol.ForceStart)
        {
            lock (_lock)
            {
                if (_state.Phase == LobbyPhase.Lobby && _state.AllReady)
                {
                    Launch($"服务端确认强制开始（人数 {_state.Count}/{CapText()}）");
                }
                else
                {
                    // 确认到达前状态已经变了（有人取消准备、加入或离开）
                    CancelPrompt();
                }
            }
        }
        else if (msg.StartsWith(LobbyProtocol.LaunchFailed, StringComparison.Ordinal))
        {
            string why = LobbyProtocol.FromB64(msg.Substring(LobbyProtocol.LaunchFailed.Length));
            lock (_lock) AbortLaunch($"服务端报告开局失败：{why}", notifyHost: false);
        }
        else if (msg == LobbyProtocol.GameReady)
        {
            bool ready = false;
            lock (_lock)
            {
                // 撤回之后服务端还是进了游戏（只是加载慢）：照样接受
                bool late = _state.Phase == LobbyPhase.Lobby && _launchAborted;
                if (_state.Phase != LobbyPhase.Launching && !late) return;
                if (late) Console.WriteLine("[大厅] 服务端在撤回后仍然进入了游戏，按开局处理");
                ready = true;
                _launchAborted = false;
                _launchTimer?.Dispose();
                _launchTimer = null;
                CancelPrompt();
                _state.Phase = LobbyPhase.InGame;
                _state.StartPhase = "";
                _startFlags = new List<string>();
                _startRanks.Clear();
                Console.WriteLine($"[大厅] 服务端已准备完毕，通知 {_state.Count} 个客户端进入游戏");
                BroadcastState();
                foreach (var peer in _peers.Values)
                    NetworkManager.SendTo(peer, LobbyProtocol.Start);
            }
            // 主机也是玩家：补发它在已开始组队任务里的分配（在大厅锁外调用）
            if (ready)
            {
                TeamManager.OnHostReady();
                FlagRelay.SendAllToHost();
                FactionRelay.SendAllToHost();
            }
        }
    }

    /// <summary>Pipe 读线程：服务端游戏报告已开始的阶段（HNC_PHASES:...），记下并转给所有成员</summary>
    public static void OnPhases(string msg)
    {
        lock (_lock)
        {
            if (msg == _phasesMsg) return;
            _phasesMsg = msg;
            foreach (var peer in _peers.Values)
                NetworkManager.SendTo(peer, msg);
            var ids = msg.Substring(HNC.Pause.PauseProtocol.Phases.Length)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(LobbyProtocol.FromB64);
            Console.WriteLine($"[阶段] 已开始: {string.Join(", ", ids)}");
        }
    }

    /// <summary>把客户端移出大厅（服务端界面或终端 lobby kick 命令）。只在开局前可用。</summary>
    public static bool Kick(int playerId)
    {
        lock (_lock)
        {
            if (_state.Phase != LobbyPhase.Lobby) return false;
            if (FindPeerId(m => m.PlayerId == playerId) is not int peerId) return false;

            if (_peers.TryGetValue(peerId, out var peer))
                NetworkManager.SendTo(peer, LobbyProtocol.Kicked);
            var m = RemoveMember(peerId);
            Console.WriteLine($"[大厅] 已将 {m?.Name}(P{playerId}) 移出大厅 ({_state.Count}/{CapText()})");
            BroadcastState();
            Evaluate();
            return true;
        }
    }

    // ═══════════════════════════════════════════════ 内部

    /// <summary>检查是否全员准备；满员直接开局，人数不足则询问服务端（必须在 _lock 内调用）</summary>
    private static void Evaluate()
    {
        if (_state.Phase != LobbyPhase.Lobby) return;

        if (!_state.AllReady || !_state.RolesComplete)
        {
            CancelPrompt();
            return;
        }

        if (_state.IsFull)
        {
            Launch(_state.Capacity > 0 ? "全员已准备且满员" : "全员已准备（不限人数）");
            return;
        }

        if (_promptCount != _state.Count)
        {
            _promptCount = _state.Count;
            SendToMod($"{LobbyProtocol.ConfirmForce}{_state.Count}:{_state.Capacity}");
            Console.WriteLine($"[大厅] 全员已准备，但人数不足 ({_state.Count}/{_state.Capacity})，等待服务端确认是否强制开始");
        }
    }

    private static void CancelPrompt()
    {
        if (_promptCount < 0) return;
        _promptCount = -1;
        SendToMod(LobbyProtocol.ConfirmCancel);
    }

    /// <summary>开局：服务端先进游戏，等它回 LOBBY_GAME_READY 再放客户端（必须在 _lock 内调用）</summary>
    private static void Launch(string reason)
    {
        _state.Phase = LobbyPhase.Launching;
        _promptCount = -1;
        _launchAborted = false;
        Console.WriteLine($"[大厅] {reason}，服务端开始进入游戏...（{LaunchTimeoutSeconds} 秒内没进入就撤回大厅，也可以用 lobby reset）");
        BroadcastState();
        if (_state.StartPhase.Length == 0)
        {
            SendToMod(_launchMsg);
        }
        else
        {
            // 从选定阶段重开世界：清空在大厅锁外做（各项全局状态的服务约定不在大厅锁里调用），
            // 做完再让服务端进游戏；LAUNCH_SERVER 末尾带上阶段 id
            string phase = _state.StartPhase;
            var flags = _startFlags.ToList();
            var ranks = new Dictionary<string, int>(_startRanks, StringComparer.Ordinal);
            string launch = $"{_launchMsg}:{LobbyProtocol.ToB64(phase)}";
            System.Threading.Tasks.Task.Run(() =>
            {
                try { StartFresh(phase, flags, ranks); }
                catch (Exception ex) { Console.WriteLine($"[大厅] 清空全局状态失败: {ex}"); }
                SendToMod(launch);
            });
        }

        int id = ++_launchId;
        _launchTimer?.Dispose();
        _launchTimer = new System.Threading.Timer(_ =>
        {
            lock (_lock)
            {
                if (id == _launchId && _state.Phase == LobbyPhase.Launching)
                    AbortLaunch($"服务端 {LaunchTimeoutSeconds} 秒内没有进入游戏", notifyHost: true);
            }
        }, null, LaunchTimeoutSeconds * 1000, System.Threading.Timeout.Infinite);
    }

    /// <summary>
    /// 开局失败 / 超时 / 手动撤回：回到大厅，所有人取消准备，聊天里说明原因（必须在 _lock 内调用）。
    /// notifyHost = 告诉服务端游戏（它自己报告的失败就不用再告诉它）。
    /// </summary>
    private static bool AbortLaunch(string reason, bool notifyHost)
    {
        if (_state.Phase != LobbyPhase.Launching) return false;

        _state.Phase = LobbyPhase.Lobby;
        _state.HostReady = false;
        foreach (var m in _state.Members) m.Ready = false;
        _promptCount = -1;
        _launchAborted = true;
        _launchTimer?.Dispose();
        _launchTimer = null;

        Console.WriteLine($"[大厅] 开局撤回：{reason}。回到大厅，所有人需要重新准备。");
        if (notifyHost) SendToMod(LobbyProtocol.LaunchFailed + LobbyProtocol.ToB64(reason));
        AddSystemChat("The server failed to start the game. Everyone is back in the lobby; press Ready again.");
        BroadcastState();
        return true;
    }

    /// <summary>
    /// 从快照回档、或服务端游戏重开过：游戏中 → 回到大厅，所有人取消准备（服务端游戏和客户端各自退出游戏、回到大厅界面），
    /// 全员暂停清空，聊天里说明。之后照常准备开局，服务端读的是快照存档。
    /// </summary>
    public static void ReturnToLobby(string chatText)
    {
        lock (_lock)
        {
            if (_state.Phase == LobbyPhase.Closed) return;
            _state.Phase = LobbyPhase.Lobby;
            _state.HostReady = false;
            foreach (var m in _state.Members) m.Ready = false;
            _promptCount = -1;
            _launchAborted = false;
            _launchTimer?.Dispose();
            _launchTimer = null;
            _phasesMsg = HNC.Pause.PauseProtocol.Phases;   // 阶段进度由服务端重新开局后按快照里的 flag 重报
            PauseManager.Reset();
            Console.WriteLine("[大厅] 回到大厅，所有人需要重新准备");
            AddSystemChat(chatText);
            BroadcastState();
        }
    }

    /// <summary>终端命令 lobby reset：开局卡住时手动撤回大厅</summary>
    public static bool ResetLaunch()
    {
        lock (_lock) return AbortLaunch("终端手动撤回（lobby reset）", notifyHost: true);
    }

    /// <summary>服务端游戏和终端的管道断开：正在开局就撤回（游戏多半已经关了或崩了）</summary>
    public static void OnModGone()
    {
        bool inGame;
        lock (_lock)
        {
            AbortLaunch("服务端游戏和终端断开了连接", notifyHost: false);
            inGame = _state.Phase == LobbyPhase.InGame;
            if (_state.Phase == LobbyPhase.Lobby && _state.HostReady)
            {
                _state.HostReady = false;
                BroadcastState();
            }
        }
        SequencerRelay.OnModGone();
        if (inGame)
        {
            // 游戏中：全员暂停等它回来（不想等可以 resume）
            PauseManager.SetHold(PauseManager.HostHold, "The server game disconnected. Waiting for it to come back...");
            Console.WriteLine("[大厅] 游戏中与服务端游戏断开：全员暂停，等待它重新连接。");
        }
    }

    /// <summary>服务端游戏的进程标识（区分"管道断了一下"和"游戏重开过"）</summary>
    private static string _hostSession = "";

    /// <summary>
    /// 管道（重新）连上：HOST_STATE:{进程标识}:{0|1 在游戏中}。
    /// 游戏中、同一个进程、还在这一局 → 原地继续，补发它可能错过的状态；
    /// 游戏中但服务端游戏重开过 → 所有人存档后退回大厅，重新准备；在大厅 → 重新打开它的大厅界面。
    /// </summary>
    public static void OnHostState(string msg)
    {
        var p = msg.Substring(LobbyProtocol.HostState.Length).Split(':');
        if (p.Length < 2) return;
        bool inGame = p[1] == "1", same, resume = false, back = false;
        lock (_lock)
        {
            same = p[0] == _hostSession;
            _hostSession = p[0];
            if (_state.Phase == LobbyPhase.InGame)
            {
                resume = same && inGame;
                back = !resume;
            }
            else if (_state.Phase == LobbyPhase.Lobby)
            {
                // 撤回开局后游戏其实还在加载 / 已经进了游戏：只补发状态，不打断它
                if (!(same && inGame)) SendToMod($"{LobbyProtocol.Open}{_state.Capacity}:{LobbyProtocol.ToB64(_serverName)}");
                SendToMod(_state.Encode());
            }
        }

        if (resume)
        {
            PauseManager.SetHold(PauseManager.HostHold, null);
            lock (_lock) SendToMod(_state.Encode());
            PauseManager.SendStateToMod();
            NodeRelay.SendPortHackAdminSyncToHost();
            TeamManager.OnHostReady();
            FlagRelay.SendAllToHost();
            FactionRelay.SendAllToHost();
            SequencerRelay.SendAllToHost();
            // HNC.Sync 全量、共享节点状态：和玩家刚加入时一样重发
            foreach (var c in NetworkManager.GetAllClients())
                if (c.Joined) SendToMod($"SYNC_JOIN:{c.PlayerId}");
            Console.WriteLine("[大厅] 服务端游戏重新连上，原地继续");
        }
        else if (back)
        {
            bool hadSequencer = SequencerRelay.OnHostRestarted();
            lock (_lock) SendToMod($"{LobbyProtocol.Open}{_state.Capacity}:{LobbyProtocol.ToB64(_serverName)}");
            ReturnToLobby("The server game was restarted. Everyone is back in the lobby; press Ready to continue." +
                          (hadSequencer ? " A sequencer was running: the server can type 'seq restore' in the terminal to go back to the snapshot." : ""));
            foreach (var c in NetworkManager.GetAllClients())
                if (c.Joined && c.Peer != null) NetworkManager.SendTo(c.Peer, LobbyProtocol.Return);
            Console.WriteLine("[大厅] 服务端游戏重开过：所有人退回大厅" + (hadSequencer ? "。Sequencer 进行中，可以 seq restore 从快照回档" : ""));
        }
    }

    // ═══════════════════════════════════════════════ 主线角色

    /// <summary>玩家名 → 之前选过的角色（按服务器保存，重连 / 终端重开后自动拿回）</summary>
    private static readonly Dictionary<string, string> _reservedRoles = new(StringComparer.OrdinalIgnoreCase);

    // ═══════════════════════════════════════════════ 从选定阶段重开世界

    private static string CleanName(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    /// <summary>
    /// 开局阶段：备份并清空这个服务器的存档、全局 flag、阵营值和剧情去重记录、组队、Sequencer 快照，
    /// 全局 flag 设为预设的 flag；通知已加入的客户端丢掉加入时收到的旧状态。在大厅锁外调用。
    /// </summary>
    private static void StartFresh(string phase, List<string> flags, Dictionary<string, int> ranks)
    {
        string server = _serverName;
        string backup = Path.Combine("Storage", "Backups", $"{CleanName(server)}_{DateTime.Now:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(backup);
        int moved = 0;

        void MoveDir(string src, string name)
        {
            if (!Directory.Exists(src)) return;
            Directory.Move(src, Path.Combine(backup, name));
            moved++;
        }
        void MoveFile(string src, string name)
        {
            if (!File.Exists(src)) return;
            File.Move(src, Path.Combine(backup, name));
            moved++;
        }

        MoveDir(Path.Combine("Storage", "Saves", CleanName(server)), "Saves");
        MoveDir(Path.Combine("Storage", "Snapshots", CleanName(server)), "Snapshots");
        MoveFile(Path.Combine("Storage", "Flags", $"{server}.txt"), "Flags.txt");
        MoveFile(Path.Combine("Storage", "Factions", $"{server}.txt"), "Factions.txt");
        MoveFile(Path.Combine("Storage", "Factions", $"{server}.events.txt"), "Factions.events.txt");
        MoveFile(Path.Combine("Storage", "Teams", $"{server}.txt"), "Teams.txt");
        // 旧格式的存档放在 Storage/Saves 根目录、不分服务器，SaveStore 找不到时会用它：这个服务器以后不再用
        Directory.CreateDirectory(Path.Combine("Storage", "Saves", CleanName(server)));
        File.WriteAllText(Path.Combine("Storage", "Saves", CleanName(server), SaveStore.NoLegacyMarker), phase);

        FlagRelay.Open(server);
        FlagRelay.Seed(flags);
        FactionRelay.Open(server);
        FactionRelay.Seed(ranks);
        TeamManager.Open(server);
        SequencerRelay.Reset();
        Console.WriteLine($"[大厅] 从阶段 {phase} 重开世界：已备份 {moved} 项到 {backup}，全局 flag 设为 {flags.Count} 个");

        List<(NetPeer Peer, int Pid)> members;
        lock (_lock)
            members = _byPeer.Where(kv => _peers.ContainsKey(kv.Key)).Select(kv => (_peers[kv.Key], kv.Value.PlayerId)).ToList();
        foreach (var (peer, pid) in members)
        {
            NetworkManager.SendTo(peer, LobbyProtocol.Fresh);
            FlagRelay.SendAllTo(peer);
            FactionRelay.SendAllTo(peer);
            TeamManager.OnPlayerJoined(peer, pid);
        }
    }

    private static string RolesFile => Path.Combine("Storage", "Roles", $"{_serverName}.txt");

    /// <summary>
    /// 选 / 放弃角色（必须在 _lock 内调用）。成功返回 true；不允许时 why 为原因（不用提示时为 null）。
    /// 规则：角色必须在可选列表里、不能和别人重复；开局后只有还没角色的人能选（中途加入），已有的不能换。
    /// 开局前可以选别人之前保留的角色（那个人这次没来）；开局后保留的角色只留给原来的人。
    /// </summary>
    private static bool SetRole(int pid, string name, string role, Action<string> assign, string current, out string? why)
    {
        why = null;
        if (string.Equals(role, current, StringComparison.OrdinalIgnoreCase)) return false;

        if (_state.Phase != LobbyPhase.Lobby && current.Length > 0)
        {
            why = "The game has started; roles can no longer be changed.";
            return false;
        }
        if (role.Length > 0)
        {
            string? match = _state.Roles.FirstOrDefault(r => r.Equals(role, StringComparison.OrdinalIgnoreCase));
            if (match == null) { why = $"Unknown role: {role}"; return false; }
            role = match;
            int? taker = _state.RoleTakenBy(role);
            if (taker != null && taker != pid) { why = $"Role {role} is already taken."; return false; }
            if (_state.Phase != LobbyPhase.Lobby &&
                _reservedRoles.Any(kv => kv.Value.Equals(role, StringComparison.OrdinalIgnoreCase) &&
                                         !kv.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                why = $"Role {role} belongs to another player in this world.";
                return false;
            }
        }

        assign(role);
        if (role.Length > 0)
        {
            // 同一个角色只保留给一个人
            foreach (var k in _reservedRoles.Where(kv => kv.Value.Equals(role, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).ToList())
                _reservedRoles.Remove(k);
            _reservedRoles[name] = role;
        }
        else
        {
            _reservedRoles.Remove(name);
        }
        SaveRoles();
        Console.WriteLine($"[大厅] {(pid == 0 ? "服务端 " : "")}{name}{(pid == 0 ? "" : $"(P{pid})")} " +
                          (role.Length > 0 ? $"选择角色 {role}" : "放弃角色"));
        return true;
    }

    private static void LoadRoles()
    {
        _reservedRoles.Clear();
        try
        {
            if (!File.Exists(RolesFile)) return;
            foreach (var line in File.ReadAllLines(RolesFile))
            {
                var p = line.Split(':');
                if (p.Length != 2) continue;
                string n = LobbyProtocol.FromB64(p[0]), r = LobbyProtocol.FromB64(p[1]);
                if (n.Length > 0 && r.Length > 0) _reservedRoles[n] = r;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[大厅] 读取角色分配失败: {ex.Message}");
        }
    }

    private static void SaveRoles()
    {
        if (string.IsNullOrEmpty(_serverName)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(RolesFile)!);
            File.WriteAllLines(RolesFile, _reservedRoles.Select(kv => $"{LobbyProtocol.ToB64(kv.Key)}:{LobbyProtocol.ToB64(kv.Value)}"));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[大厅] 保存角色分配失败: {ex.Message}");
        }
    }

    /// <summary>按条件找成员所在的连接号；找不到返回 null（必须在 _lock 内调用）</summary>
    private static int? FindPeerId(Func<LobbyMember, bool> match)
    {
        foreach (var kv in _byPeer)
            if (match(kv.Value)) return kv.Key;
        return null;
    }

    /// <summary>移出成员并撤销其玩家身份（必须在 _lock 内调用）</summary>
    private static LobbyMember? RemoveMember(int peerId)
    {
        if (!_byPeer.TryGetValue(peerId, out var m)) return null;
        _byPeer.Remove(peerId);
        _peers.Remove(peerId);
        _state.Members.Remove(m);
        NetworkManager.MarkLeft(peerId);
        return m;
    }

    /// <summary>
    /// 收到一条聊天（LOBBY_CHAT:{b64}）：盖上发送者，转给所有成员和服务端游戏，记入历史（必须在 _lock 内调用）。
    /// 发送者由终端按连接身份决定，客户端无法冒充别人。
    /// </summary>
    private static void AddChat(int playerId, string name, string rawMsg)
    {
        string text = LobbyProtocol.CleanChat(LobbyProtocol.FromB64(rawMsg.Substring(LobbyProtocol.Chat.Length)));
        if (text.Length == 0) return;

        string line = LobbyProtocol.EncodeChat(playerId, name, text);
        _chatHistory.Add(line);
        if (_chatHistory.Count > ChatHistoryMax) _chatHistory.RemoveAt(0);

        SendToMod(line);
        foreach (var peer in _peers.Values)
            NetworkManager.SendTo(peer, line);
        Console.WriteLine($"[大厅聊天] {(playerId == 0 ? "[服务端] " : "")}{name}: {text}");
    }

    /// <summary>以 "Lobby" 名义发一条提示到大厅聊天（所有人都能看到，记入历史；必须在 _lock 内调用）</summary>
    private static void AddSystemChat(string text)
    {
        string line = LobbyProtocol.EncodeChat(0, "Lobby", text);
        _chatHistory.Add(line);
        if (_chatHistory.Count > ChatHistoryMax) _chatHistory.RemoveAt(0);
        SendToMod(line);
        foreach (var peer in _peers.Values)
            NetworkManager.SendTo(peer, line);
    }

    private static void BroadcastState()
    {
        string s = _state.Encode();
        SendToMod(s);
        foreach (var peer in _peers.Values)
            NetworkManager.SendTo(peer, s);
    }

    private static void SendToMod(string msg) => _ = Program.SendToModFireForget(msg);

    private static string CapText() => _state.Capacity > 0 ? _state.Capacity.ToString() : "不限";

    /// <summary>lobby 命令：打印大厅状态</summary>
    public static void PrintStatus()
    {
        lock (_lock)
        {
            string phase = _state.Phase switch
            {
                LobbyPhase.Closed => "未开放（使用 start 开放大厅）",
                LobbyPhase.Lobby => "等待准备",
                LobbyPhase.Launching => "服务端正在进入游戏",
                LobbyPhase.InGame => "游戏中（客户端可直接进入）",
                _ => _state.Phase.ToString()
            };
            Console.WriteLine($"大厅: {phase}");
            if (_state.Phase == LobbyPhase.Closed) return;
            Console.WriteLine($"  客户端: {_state.Count}/{CapText()}");
            if (_state.Roles.Count > 0) Console.WriteLine($"  主线角色: {string.Join(", ", _state.Roles)}");
            Console.WriteLine($"  [服务端] {_state.HostName}  {(_state.HostReady ? "已准备" : "未准备")}" +
                              (_state.HostRole.Length > 0 ? $"  角色 {_state.HostRole}" : ""));
            foreach (var m in _state.Members)
                Console.WriteLine($"  [P{m.PlayerId}] {m.Name}  {(m.Ready ? "已准备" : "未准备")}" +
                                  (m.Role.Length > 0 ? $"  角色 {m.Role}" : (_state.Roles.Count > 0 ? "  未选角色" : "")));
        }
    }
}
