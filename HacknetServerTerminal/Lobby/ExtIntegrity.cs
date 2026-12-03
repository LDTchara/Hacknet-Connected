using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using HNC.Integrity;
using HNC.Lobby;
using LiteNetLib;

namespace HacknetServerTerminal;

/// <summary>
/// 扩展文件一致性检查（终端这一侧）：
/// - 服务端游戏开放大厅后算好扩展目录的全量清单（排除 .ign），经管道发来 EXT_MANIFEST，这里保存清单、.ign 和摘要；
/// - 客户端连上后发 EXT_HELLO，这里回服务端的 .ign（客户端按它排除路径、算自己的摘要）；清单还没到就回 EXT_WAIT；
/// - 客户端加入大厅（LOBBY_JOIN 带摘要）时比对：不一致就发服务端清单（分段）和 EXT_MISMATCH，不让加入。
/// 服务端没提供清单（旧版服务端插件）时不检查。每次 start 开放大厅时清空，等服务端重新发。
/// </summary>
internal static class ExtIntegrity
{
    private static readonly object _lock = new();
    private static string? _ign;
    private static string? _manifest;
    private static string? _digest;

    /// <summary>LobbyManager.Open：新的一次开放，等服务端重新发清单</summary>
    public static void Reset()
    {
        lock (_lock) _ign = _manifest = _digest = null;
    }

    /// <summary>Pipe 读线程：服务端游戏发来的清单，或拉取文件的数据（转给对应的客户端）</summary>
    public static void OnModMessage(string msg)
    {
        if (msg.StartsWith(IntegrityProtocol.PullBegin, StringComparison.Ordinal)) { ForwardToPeer(msg, IntegrityProtocol.PullBegin); return; }
        if (msg.StartsWith(IntegrityProtocol.File, StringComparison.Ordinal)) { ForwardToPeer(msg, IntegrityProtocol.File); return; }
        if (msg.StartsWith(IntegrityProtocol.PullEnd, StringComparison.Ordinal)) { ForwardToPeer(msg, IntegrityProtocol.PullEnd); return; }
        if (!msg.StartsWith(IntegrityProtocol.Manifest, StringComparison.Ordinal)) return;
        var p = msg.Substring(IntegrityProtocol.Manifest.Length).Split(':');
        if (p.Length < 2) return;
        string ign = IntegrityProtocol.FromB64(p[0]);
        string manifest = IntegrityProtocol.FromB64(p[1]);
        using var md5 = MD5.Create();
        string digest = string.Concat(md5.ComputeHash(Encoding.UTF8.GetBytes(manifest)).Select(b => b.ToString("x2")));
        lock (_lock)
        {
            _ign = ign;
            _manifest = manifest;
            _digest = digest;
        }
        int files = manifest.Length == 0 ? 0 : manifest.Split('\n').Length;
        Console.WriteLine($"[扩展校验] 已收到服务端扩展文件清单：{files} 个文件，摘要 {digest}");
    }

    /// <summary>LiteNetLib 线程：客户端发来的 EXT_HELLO / EXT_PULL</summary>
    public static void OnClientMessage(NetPeer peer, string msg)
    {
        if (msg.StartsWith(IntegrityProtocol.Pull, StringComparison.Ordinal)) { HandlePull(peer, msg); return; }
        if (msg != IntegrityProtocol.Hello) return;
        string? ign;
        lock (_lock) ign = _ign;

        if (ign != null) NetworkManager.SendTo(peer, IntegrityProtocol.Ign + IntegrityProtocol.ToB64(ign));
        else if (LobbyManager.Phase == LobbyPhase.Closed) NetworkManager.SendTo(peer, LobbyProtocol.Closed);
        else if (!Program.IsModConnected) NetworkManager.SendTo(peer, IntegrityProtocol.Off);
        else NetworkManager.SendTo(peer, IntegrityProtocol.Wait);
    }

    /// <summary>
    /// 加入大厅时比对（LobbyManager.HandleJoin 调用，在大厅锁外）。一致或不检查返回 true；
    /// 不一致时已经给客户端发了服务端清单和 EXT_MISMATCH，返回 false。
    /// </summary>
    public static bool Verify(NetPeer peer, string name, string clientDigest)
    {
        string? manifest, digest;
        lock (_lock)
        {
            manifest = _manifest;
            digest = _digest;
        }
        if (digest == null || manifest == null) return true;   // 服务端没提供清单：不检查
        if (string.Equals(digest, clientDigest, StringComparison.OrdinalIgnoreCase)) return true;

        Console.WriteLine($"[扩展校验] {name} 的扩展文件和服务端不一致（客户端摘要 {(clientDigest.Length > 0 ? clientDigest : "无")}），拒绝加入");
        foreach (var part in IntegrityProtocol.EncodeServerParts(manifest))
            NetworkManager.SendTo(peer, part);
        NetworkManager.SendTo(peer, IntegrityProtocol.Mismatch);
        return false;
    }

    // ═══════════════════════════════════════════════ 从服务端拉取文件

    /// <summary>客户端请求拉取：只转发服务端清单里有的路径（防止借此读服务端的其它文件）</summary>
    private static void HandlePull(NetPeer peer, string msg)
    {
        string? manifest;
        lock (_lock) manifest = _manifest;
        void Fail(string why)
        {
            Console.WriteLine($"[扩展校验] Peer{peer.Id} 拉取文件失败：{why}");
            NetworkManager.SendTo(peer, $"{IntegrityProtocol.PullEnd}0:{IntegrityProtocol.ToB64(why)}");
        }
        if (manifest == null) { Fail("The server has not provided its file list."); return; }
        if (!Program.IsModConnected) { Fail("The server game is not connected."); return; }

        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in manifest.Split('\n'))
            if (line.Length > 33) known.Add(line.Substring(33));

        var want = IntegrityProtocol.FromB64(msg.Substring(IntegrityProtocol.Pull.Length))
            .Split('\n').Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var ok = want.Where(p => known.Contains(p) && IntegrityProtocol.IsSafeRelative(p)).ToList();
        if (ok.Count == 0) { Fail("None of the requested files are on the server's list."); return; }

        Console.WriteLine($"[扩展校验] Peer{peer.Id} 从服务端拉取 {ok.Count} 个文件" + (ok.Count < want.Count ? $"（忽略 {want.Count - ok.Count} 个不在清单里的路径）" : ""));
        _ = Program.SendToModFireForget($"{IntegrityProtocol.Pull}{peer.Id}:{IntegrityProtocol.ToB64(string.Join("\n", ok))}");
    }

    /// <summary>服务端游戏发来的 {前缀}{peerId}:{其余}：去掉 peerId 转给那个客户端</summary>
    private static void ForwardToPeer(string msg, string prefix)
    {
        string rest = msg.Substring(prefix.Length);
        int colon = rest.IndexOf(':');
        if (colon <= 0 || !int.TryParse(rest.Substring(0, colon), out int peerId)) return;
        var peer = NetworkManager.GetClient(peerId)?.Peer;
        if (peer == null) return;   // 客户端已经断开：丢弃
        NetworkManager.SendTo(peer, prefix + rest.Substring(colon + 1));
        if (prefix == IntegrityProtocol.PullEnd)
            Console.WriteLine($"[扩展校验] Peer{peerId} 拉取结束：{(rest.Substring(colon + 1).StartsWith("1") ? "成功" : "失败")}");
    }
}
