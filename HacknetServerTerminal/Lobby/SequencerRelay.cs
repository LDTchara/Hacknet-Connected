using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using HNC.Sequencer;
using LiteNetLib;

namespace HacknetServerTerminal;

/// <summary>
/// Sequencer 的终端这一侧（权威）：
/// - 效果广播：SEQ_FIRE 转给其他所有人（不回发起者）。
/// - 组等待：按 Sequencer 名字各一个会话（发起者、需要的角色、已就位的人、是否已开始），有变化就广播 SEQ_SESSION。
///   发起者点 START（人齐）后转发 SEQ_GO；参与者全部完成（SEQ_DONE）后结束会话。
/// - 快照：第一个人进入等待时全员暂停，所有游戏中的玩家（含主机）存档交快照；收齐或 30 秒后解除暂停。
///   快照存在 Storage/Snapshots/{服务器名}/：客户端的存档、全局 flag / 阵营值 / 组队状态。主机的存档存在主机本地。
/// - 回档：Sequencer 进行中有人掉线 → 问主机（F10）；主机确认或终端 seq restore →
///   存档和全局状态换成快照，所有人（含主机）退回准备大厅，重新开局后从快照继续。
/// 线程：LiteNetLib 轮询线程、Pipe 读线程、命令行线程、计时器，都在 _lock 里改。
/// </summary>
internal static class SequencerRelay
{
    private const int HostId = 0;
    private const int SnapshotTimeoutSeconds = 30;

    private sealed class Session
    {
        public string Seq = "";
        public int LeaderPid;
        public string LeaderName = "";
        public List<string> Required = new();
        public readonly Dictionary<string, (int Pid, string Name)> Present = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<int> Participants = new();
        public bool Started;

        public bool AllPresent => Required.All(r => Present.ContainsKey(r));

        public SeqSessionView View() => new()
        {
            Seq = Seq,
            LeaderPid = LeaderPid,
            LeaderName = LeaderName,
            Required = Required.ToList(),
            Present = Present.ToDictionary(kv => kv.Key, kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase),
            Started = Started
        };
    }

    private static readonly object _lock = new();
    private static readonly Dictionary<string, Session> _sessions = new(StringComparer.OrdinalIgnoreCase);

    // ── 快照 ──
    private static string? _snapId;
    private static readonly HashSet<int> _snapExpected = new();
    private static readonly Dictionary<int, SortedDictionary<int, string>> _snapChunks = new();
    private static Timer? _snapTimer;

    private static string Server => LobbyManager.ServerName;
    private static string SnapDir => Path.Combine("Storage", "Snapshots", Clean(Server));
    private static string Clean(string s) => string.Concat((s ?? "").Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    /// <summary>有 Sequencer 在等待或运行中</summary>
    public static bool InProgress { get { lock (_lock) return _sessions.Count > 0; } }

    // ═══════════════════════════════════════════════ 入口

    public static void OnClientMessage(NetPeer peer, string msg)
    {
        var c = NetworkManager.GetClient(peer.Id);
        if (c is { Joined: true }) Handle(c.PlayerId, c.PlayerName, msg);
    }

    public static void OnModMessage(string msg) => Handle(HostId, LobbyManager.HostName, msg);

    /// <summary>玩家断开（NetworkManager，在移除之前调用）</summary>
    public static void OnClientGone(int peerId)
    {
        var c = NetworkManager.GetClient(peerId);
        if (c == null || !c.Joined) return;
        bool ask;
        lock (_lock)
        {
            // 先判断再移除：发起者在等待中掉线会解散会话，但同样要问主机
            ask = _sessions.Count > 0 && Directory.Exists(SnapDir);
            foreach (var s in _sessions.Values.ToList())
                if (!s.Started) LeaveLocked(s, c.PlayerId);
            // 正在拍快照：不再等他
            if (_snapId != null && _snapExpected.Remove(c.PlayerId) && _snapExpected.Count == 0) FinishSnapshotLocked("有人掉线，其余收齐");
        }
        if (ask)
        {
            Console.WriteLine($"[sequencer] {c.PlayerName} 在 Sequencer 进行中断开。服务端按 F10 或输入 seq restore 可以从快照回档。");
            if (Program.IsModConnected) _ = Program.SendToModFireForget(SequencerProtocol.AskRestore + SequencerProtocol.ToB64(c.PlayerName));
        }
    }

    /// <summary>加入大厅的客户端：补发现在的会话</summary>
    public static void SendAllTo(NetPeer peer)
    {
        List<string> msgs;
        lock (_lock) msgs = _sessions.Values.Select(s => SequencerProtocol.EncodeSession(s.View())).ToList();
        foreach (var m in msgs) NetworkManager.SendTo(peer, m);
    }

    /// <summary>start 开放大厅时清空</summary>
    public static void Reset()
    {
        lock (_lock)
        {
            _sessions.Clear();
            _snapId = null;
            _snapExpected.Clear();
            _snapChunks.Clear();
            _snapTimer?.Dispose();
            _snapTimer = null;
        }
    }

    private static void Handle(int pid, string name, string msg)
    {
        if (SequencerProtocol.TryDecodeFire(msg, out string file, out string who, out string fireSeq))
        {
            ForwardExcept(pid, msg);
            Console.WriteLine($"[sequencer] {(pid == HostId ? "服务端" : $"P{pid}")}（{who}）启动了 Sequencer {Label(fireSeq)}，广播启动动作 {file}");
            return;
        }

        if (msg == SequencerProtocol.RestoreReq)
        {
            if (pid == HostId) Restore();   // 锁外执行：要调 LobbyManager / FlagRelay 等（它们可能反过来调这里）
            return;
        }

        lock (_lock)
        {
            if (msg.StartsWith(SequencerProtocol.Join, StringComparison.Ordinal))
            {
                var p = msg.Substring(SequencerProtocol.Join.Length).Split(':');
                if (p.Length < 3) return;
                string seq = SequencerProtocol.FromB64(p[0]);
                string role = SequencerProtocol.FromB64(p[1]).Trim();
                var required = SequencerProtocol.SplitRoles(SequencerProtocol.FromB64(p[2]));

                bool created = false;
                if (!_sessions.TryGetValue(seq, out var s))
                {
                    s = new Session { Seq = seq, LeaderPid = pid, LeaderName = name, Required = required };
                    _sessions[seq] = s;
                    created = true;
                }
                else if (s.Started)
                {
                    return;
                }
                bool needed = s.Required.Contains(role, StringComparer.OrdinalIgnoreCase);
                if (!needed && pid != s.LeaderPid) return;   // 不在名单里的人（客户端那边是 LOCKED）
                if (needed) s.Present[role] = (pid, name);
                s.Participants.Add(pid);
                Console.WriteLine($"[sequencer] {name}（{role}）{(created ? "发起" : "加入")} Sequencer {Label(seq)} 的等待（{s.Present.Count}/{s.Required.Count}）");
                BroadcastLocked(SequencerProtocol.EncodeSession(s.View()));
                if (created)
                {
                    // 别的 Sequencer 已经在进行、有快照：保留那份更早的（回档要回到所有 Sequencer 开始之前）
                    if (_snapId == null && _sessions.Count > 1 && Directory.Exists(SnapDir))
                    {
                        Console.WriteLine("[sequencer] 已有 Sequencer 在进行，沿用之前的快照");
                        AutoStartLocked();
                    }
                    else StartSnapshotLocked(seq);
                }
            }
            else if (msg.StartsWith(SequencerProtocol.Leave, StringComparison.Ordinal))
            {
                string seq = SequencerProtocol.DecodeSeq(msg, SequencerProtocol.Leave);
                if (_sessions.TryGetValue(seq, out var s) && !s.Started) LeaveLocked(s, pid);
            }
            else if (msg.StartsWith(SequencerProtocol.Go, StringComparison.Ordinal))
            {
                string seq = SequencerProtocol.DecodeSeq(msg, SequencerProtocol.Go);
                if (!_sessions.TryGetValue(seq, out var s) || s.Started || s.LeaderPid != pid || !s.AllPresent) return;
                if (_snapId != null)
                {
                    Console.WriteLine("[sequencer] 快照还没拍完，暂不启动");
                    return;
                }
                StartLocked(s);
            }
            else if (msg.StartsWith(SequencerProtocol.Done, StringComparison.Ordinal))
            {
                string seq = SequencerProtocol.DecodeSeq(msg, SequencerProtocol.Done);
                if (!_sessions.TryGetValue(seq, out var s)) return;
                s.Participants.Remove(pid);
                // 已经不在线的参与者（主机选了不等、继续）不再等他完成
                var online = NetworkManager.GetAllClients().Where(c => c.Joined).Select(c => c.PlayerId).ToHashSet();
                s.Participants.RemoveWhere(p => p != HostId && !online.Contains(p));
                Console.WriteLine($"[sequencer] {name} 完成了 Sequencer {Label(seq)}（还剩 {s.Participants.Count} 人）");
                if (s.Participants.Count == 0) EndLocked(s);
            }
            else if (msg.StartsWith(SequencerProtocol.SnapChunk, StringComparison.Ordinal))
            {
                var p = msg.Substring(SequencerProtocol.SnapChunk.Length).Split(new[] { ':' }, 4);
                if (p.Length < 4 || p[0] != _snapId || !int.TryParse(p[1], out int i)) return;
                if (!_snapChunks.TryGetValue(pid, out var chunks)) _snapChunks[pid] = chunks = new SortedDictionary<int, string>();
                chunks[i] = p[3];
            }
            else if (msg.StartsWith(SequencerProtocol.SnapDone, StringComparison.Ordinal))
            {
                string id = msg.Substring(SequencerProtocol.SnapDone.Length);
                if (id != _snapId) return;
                if (pid != HostId && _snapChunks.TryGetValue(pid, out var chunks))
                {
                    try
                    {
                        byte[] data = Convert.FromBase64String(string.Concat(chunks.Values));
                        Directory.CreateDirectory(SnapDir);
                        File.WriteAllBytes(Path.Combine(SnapDir, Clean(name) + ".xml"), data);
                        Console.WriteLine($"[sequencer] 收到 {name} 的快照存档（{data.Length} 字节）");
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[sequencer] 保存 {name} 的快照失败: {ex.Message}");
                    }
                    _snapChunks.Remove(pid);
                }
                else if (pid == HostId)
                {
                    Console.WriteLine("[sequencer] 服务端主机的快照已存在主机本地");
                }
                _snapExpected.Remove(pid);
                if (_snapExpected.Count == 0) FinishSnapshotLocked("全部收齐");
            }
        }
    }

    /// <summary>启动：通知参与者同时开始</summary>
    private static void StartLocked(Session s)
    {
        s.Started = true;
        Console.WriteLine($"[sequencer] {s.LeaderName} 启动了 Sequencer {Label(s.Seq)}（{string.Join(", ", s.Present.Select(kv => $"{kv.Key}={kv.Value.Name}"))}）");
        BroadcastLocked(SequencerProtocol.EncodeSeq(SequencerProtocol.Go, s.Seq));
        BroadcastLocked(SequencerProtocol.EncodeSession(s.View()));
    }

    /// <summary>没有 Group 的 Sequencer（单人）：快照拍完就自动启动</summary>
    private static void AutoStartLocked()
    {
        if (_snapId != null) return;
        foreach (var s in _sessions.Values.Where(x => !x.Started && x.Required.Count == 0).ToList()) StartLocked(s);
    }

    /// <summary>服务端游戏断开：正在拍快照就不再等主机</summary>
    public static void OnModGone()
    {
        lock (_lock)
            if (_snapId != null && _snapExpected.Remove(HostId) && _snapExpected.Count == 0) FinishSnapshotLocked("服务端游戏断开，其余收齐");
    }

    /// <summary>服务端游戏重开过、所有人要退回大厅：结束所有会话。返回之前有没有 Sequencer 在进行且有快照</summary>
    public static bool OnHostRestarted()
    {
        lock (_lock)
        {
            bool had = _sessions.Count > 0 && Directory.Exists(SnapDir);
            foreach (var s in _sessions.Values.ToList()) EndLocked(s);
            return had;
        }
    }

    /// <summary>服务端游戏重新连上：补发现在的会话</summary>
    public static void SendAllToHost()
    {
        lock (_lock)
            foreach (var s in _sessions.Values) _ = Program.SendToModFireForget(SequencerProtocol.EncodeSession(s.View()));
    }

    /// <summary>显示用的名字：单人会话的标识是 "名字#玩家id"</summary>
    private static string Label(string seq)
    {
        int i = seq.LastIndexOf('#');
        string name = i >= 0 && int.TryParse(seq[(i + 1)..], out _) ? seq[..i] : seq;
        return name.Length > 0 ? name : "(默认)";
    }

    private static void LeaveLocked(Session s, int pid)
    {
        if (pid == s.LeaderPid)
        {
            Console.WriteLine($"[sequencer] 发起者离开，Sequencer {Label(s.Seq)} 的等待解散");
            EndLocked(s);
            return;
        }
        foreach (var k in s.Present.Where(kv => kv.Value.Pid == pid).Select(kv => kv.Key).ToList()) s.Present.Remove(k);
        s.Participants.Remove(pid);
        BroadcastLocked(SequencerProtocol.EncodeSession(s.View()));
    }

    private static void EndLocked(Session s)
    {
        _sessions.Remove(s.Seq);
        BroadcastLocked(SequencerProtocol.EncodeSeq(SequencerProtocol.End, s.Seq));
        Console.WriteLine($"[sequencer] Sequencer {Label(s.Seq)} 结束");
    }

    // ═══════════════════════════════════════════════ 快照

    private static void StartSnapshotLocked(string seq)
    {
        if (_snapId != null) return;
        _snapId = Guid.NewGuid().ToString("N").Substring(0, 8);
        _snapExpected.Clear();
        _snapChunks.Clear();

        try
        {
            if (Directory.Exists(SnapDir)) Directory.Delete(SnapDir, true);   // 只保留最近一次
            Directory.CreateDirectory(SnapDir);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[sequencer] 清理旧快照失败: {ex.Message}");
        }

        PauseManager.SetHold("snapshot", "Saving a snapshot before the sequencer starts...");
        string take = SequencerProtocol.SnapTake + _snapId;
        foreach (var c in NetworkManager.GetAllClients())
        {
            if (!c.Joined || !c.InGame || c.Peer == null) continue;
            _snapExpected.Add(c.PlayerId);
            NetworkManager.SendTo(c.Peer, take);
        }
        if (Program.IsModConnected)
        {
            _snapExpected.Add(HostId);
            _ = Program.SendToModFireForget(take);
        }
        Console.WriteLine($"[sequencer] Sequencer {Label(seq)} 进入等待：全员暂停，拍快照（{_snapExpected.Count} 人）");

        string id = _snapId;
        _snapTimer?.Dispose();
        _snapTimer = new Timer(_ =>
        {
            lock (_lock)
                if (_snapId == id) FinishSnapshotLocked($"{SnapshotTimeoutSeconds} 秒超时，{_snapExpected.Count} 人没交");
        }, null, SnapshotTimeoutSeconds * 1000, Timeout.Infinite);
        if (_snapExpected.Count == 0) FinishSnapshotLocked("没有在游戏中的玩家");
    }

    private static void FinishSnapshotLocked(string why)
    {
        _snapId = null;
        _snapTimer?.Dispose();
        _snapTimer = null;
        _snapChunks.Clear();

        // 全局状态：全局 flag、阵营值（含去重记录）、组队状态
        try
        {
            string state = Path.Combine(SnapDir, "_state");
            Directory.CreateDirectory(state);
            foreach (var (src, dst) in StateFiles(state))
                if (File.Exists(src)) File.Copy(src, dst, true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[sequencer] 保存全局状态快照失败: {ex.Message}");
        }

        PauseManager.SetHold("snapshot", null);
        Console.WriteLine($"[sequencer] 快照完成（{why}），解除暂停");
        AutoStartLocked();
    }

    private static IEnumerable<(string Live, string Snap)> StateFiles(string stateDir)
    {
        string s = Server;
        foreach (var (dir, file) in new[]
                 {
                     ("Flags", $"{s}.txt"), ("Factions", $"{s}.txt"), ("Factions", $"{s}.events.txt"), ("Teams", $"{s}.txt")
                 })
            yield return (Path.Combine("Storage", dir, file), Path.Combine(stateDir, $"{dir}_{file}"));
    }

    // ═══════════════════════════════════════════════ 回档

    /// <summary>
    /// 从快照回档（主机 F10 / 终端命令 seq restore）。不要在 _lock 里调用：
    /// 这里会调 LobbyManager / FlagRelay / FactionRelay / TeamManager，它们持锁时也会调过来。
    /// </summary>
    public static void Restore()
    {
        lock (_lock)
        {
            if (_snapId != null)
            {
                Console.WriteLine("[sequencer] 快照还没拍完，不能回档");
                return;
            }
        }
        if (!Directory.Exists(SnapDir))
        {
            Console.WriteLine("[sequencer] 没有快照，无法回档");
            return;
        }
        Console.WriteLine("[sequencer] 从快照回档：存档和全局状态换成快照，所有人退回准备大厅");

        // 玩家存档
        foreach (var f in Directory.GetFiles(SnapDir, "*.xml"))
        {
            try { SaveStore.RestoreFromSnapshot(Path.GetFileNameWithoutExtension(f), Server, File.ReadAllBytes(f)); }
            catch (Exception ex) { Console.WriteLine($"[sequencer] 还原 {Path.GetFileName(f)} 失败: {ex.Message}"); }
        }

        // 全局状态：文件换回去，再让各模块重新读
        try
        {
            foreach (var (live, snap) in StateFiles(Path.Combine(SnapDir, "_state")))
            {
                if (File.Exists(snap))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(live)!);
                    File.Copy(snap, live, true);
                }
                else if (File.Exists(live))
                {
                    File.Delete(live);   // 快照时还没有这个文件
                }
            }
            FlagRelay.Open(Server);
            FactionRelay.Open(Server);
            TeamManager.Open(Server);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[sequencer] 还原全局状态失败: {ex.Message}");
        }

        lock (_lock)
        {
            _sessions.Clear();
            BroadcastLocked(SequencerProtocol.Restore);
        }
        LobbyManager.ReturnToLobby("The game was restored to the snapshot taken before the sequencer. Press Ready to start again.");
    }

    // ═══════════════════════════════════════════════ 发送

    /// <summary>发给所有已加入的客户端和服务端游戏</summary>
    private static void BroadcastLocked(string msg)
    {
        foreach (var c in NetworkManager.GetAllClients())
            if (c.Joined && c.Peer != null) NetworkManager.SendTo(c.Peer, msg);
        if (Program.IsModConnected) _ = Program.SendToModFireForget(msg);
    }

    private static void ForwardExcept(int fromPid, string msg)
    {
        foreach (var c in NetworkManager.GetAllClients())
            if (c.Joined && c.Peer != null && c.PlayerId != fromPid) NetworkManager.SendTo(c.Peer, msg);
        if (fromPid != HostId && Program.IsModConnected) _ = Program.SendToModFireForget(msg);
    }

    public static void PrintStatus()
    {
        lock (_lock)
        {
            if (_sessions.Count == 0) Console.WriteLine("没有进行中的 Sequencer。");
            foreach (var s in _sessions.Values)
                Console.WriteLine($"  Sequencer {Label(s.Seq)}：发起者 {s.LeaderName}，{(s.Started ? "运行中" : "等待中")}，" +
                                  $"就位 {s.Present.Count}/{s.Required.Count}（{string.Join(", ", s.Required.Select(r => s.Present.TryGetValue(r, out var v) ? $"{r}={v.Name}" : $"{r}=未就位"))}），参与 {s.Participants.Count} 人");
            Console.WriteLine(Directory.Exists(SnapDir) ? $"快照：{SnapDir}" : "快照：无");
        }
    }
}
