using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HNC.Factions;
using LiteNetLib;

namespace HacknetServerTerminal;

/// <summary>
/// 阵营 rank 全局同步（终端保存权威总值）：
/// - 任何玩家（客户端或服务端主机）报来 FACTION_ADD：第一次见到的阵营以对方改完后的值为起点，之后累加增量；
///   然后把新总值（带上请求 id）发给所有人，包括发起者；
/// - 新加入大厅的客户端、准备完毕的主机，收到 FACTION_ALL；
/// - 按服务器保存到 Storage/Factions/{服务器名}.txt，终端重开后照样生效。
/// - 公共剧情里的加分带事件哈希：每个人的机器上都会各执行一次同一件事，同一个哈希只累加一次
///   （重复的照样回 FACTION_SET，发起者据此对齐回总值）。见过的哈希存在 Storage/Factions/{服务器名}.events.txt，
///   中途加入的人重放公共剧情时也不会再加一次。
/// </summary>
internal static class FactionRelay
{
    private const int HostId = 0;

    private static readonly object _lock = new();
    private static readonly Dictionary<string, int> _totals = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _events = new(StringComparer.Ordinal);
    /// <summary>处理过的请求 id（断线重连后玩家会重发没确认的增量）</summary>
    private static readonly HashSet<string> _requests = new(StringComparer.Ordinal);
    private static string _serverName = "";

    private static string FilePath => Path.Combine("Storage", "Factions", $"{_serverName}.txt");
    private static string EventsPath => Path.Combine("Storage", "Factions", $"{_serverName}.events.txt");

    /// <summary>start 开放大厅时：读回该服务器的阵营值</summary>
    public static void Open(string serverName)
    {
        lock (_lock)
        {
            _serverName = serverName;
            _totals.Clear();
            _events.Clear();
            _requests.Clear();
            try
            {
                if (File.Exists(FilePath))
                    foreach (var kv in FactionProtocol.DecodeAll(FactionProtocol.All + string.Join(",", File.ReadAllLines(FilePath))))
                        _totals[kv.Key] = kv.Value;
                if (File.Exists(EventsPath))
                    foreach (var line in File.ReadAllLines(EventsPath))
                        if (line.Trim().Length > 0) _events.Add(line.Trim());
                if (_totals.Count > 0)
                    Console.WriteLine($"[faction] 读回 {_totals.Count} 个阵营: {string.Join(", ", _totals.Select(kv => $"{kv.Key}={kv.Value}"))}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[faction] 读取失败: {ex.Message}");
            }
        }
    }

    /// <summary>LiteNetLib 线程：客户端报来的 FACTION_ADD</summary>
    public static void OnClientMessage(NetPeer peer, string msg)
    {
        var c = NetworkManager.GetClient(peer.Id);
        if (c is { Joined: true }) Handle(c.PlayerId, msg);
    }

    /// <summary>Pipe 读线程：主机报来的 FACTION_ADD</summary>
    public static void OnModMessage(string msg) => Handle(HostId, msg);

    public static void SendAllTo(NetPeer peer)
    {
        string all;
        lock (_lock) all = FactionProtocol.EncodeAll(_totals);
        NetworkManager.SendTo(peer, all);
    }

    public static void SendAllToHost()
    {
        string all;
        lock (_lock) all = FactionProtocol.EncodeAll(_totals);
        if (Program.IsModConnected) _ = Program.SendToModFireForget(all);
    }

    public static void Seed(Dictionary<string, int> ranks)
    {
        lock (_lock)
        {
            foreach (var rank in ranks) _totals[rank.Key] = rank.Value;
            if (ranks.Count > 0) Save();
        }
    }

    private static void Handle(int fromPid, string msg)
    {
        if (!FactionProtocol.TryDecodeAdd(msg, out string id, out int delta, out int newLocal, out string req, out string evt)) return;

        int total;
        bool duplicate = false;
        lock (_lock)
        {
            bool known = _totals.TryGetValue(id, out int cur);
            if (!_requests.Add(req))
            {
                // 重连后重发的、已经算过的请求：只回总值
                duplicate = true;
                total = known ? cur : newLocal;
            }
            else if (evt.Length > 0 && !_events.Add(evt))
            {
                // 同一件公共剧情已经算过（别的玩家那边先报了）：不累加，只回总值让它对齐
                duplicate = true;
                total = known ? cur : newLocal - delta;
            }
            else
            {
                total = known ? cur + delta : newLocal;
                if (evt.Length > 0) SaveEvent(evt);
            }
            _totals[id] = total;
            Save();
        }

        // 发给所有人，包括发起者（它凭请求 id 确认自己的增量已计入）
        string set = FactionProtocol.EncodeSet(id, total, req);
        foreach (var c in NetworkManager.GetAllClients())
            if (c.Joined && c.Peer != null) NetworkManager.SendTo(c.Peer, set);
        if (Program.IsModConnected) _ = Program.SendToModFireForget(set);

        Console.WriteLine(duplicate
            ? $"[faction] {id} {(delta > 0 ? "+" : "")}{delta} 是已经算过的公共剧情，忽略（总值 {total}，来自 {(fromPid == HostId ? "服务端" : $"P{fromPid}")}）"
            : $"[faction] {id} {(delta > 0 ? "+" : "")}{delta} → {total}（来自 {(fromPid == HostId ? "服务端" : $"P{fromPid}")}{(evt.Length > 0 ? "，公共剧情" : "")}）");
    }

    private static void SaveEvent(string evt)
    {
        if (string.IsNullOrEmpty(_serverName)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(EventsPath)!);
            File.AppendAllLines(EventsPath, new[] { evt });
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[faction] 保存事件记录失败: {ex.Message}");
        }
    }

    private static void Save()
    {
        if (string.IsNullOrEmpty(_serverName)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllLines(FilePath, _totals.Select(kv => FactionProtocol.EncodeAll(new[] { kv }).Substring(FactionProtocol.All.Length)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[faction] 保存失败: {ex.Message}");
        }
    }
}
