using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Hacknet.Extensions;
using HNC.Integrity;

namespace ClientPlugin;

/// <summary>
/// 客户端这一侧的扩展文件一致性检查（加入大厅前）：
/// 1. 连上后发 EXT_HELLO，终端回服务端的 .ign（EXT_IGN）；服务端还没算好时回 EXT_WAIT，2 秒后再问；
/// 2. 按服务端的 .ign 排除路径，后台算本机扩展目录的清单和摘要；
/// 3. ClientLobby 用这个摘要发 LOBBY_JOIN；
/// 4. 不一致时终端发来服务端清单（EXT_SERVER 分段）和 EXT_MISMATCH：逐个文件比对，列出差异。
///    连接保持着：玩家可以从服务端拉取不一致的文件（ClientExtPull），也可以自己换好后点 Check Again。
/// 都在游戏主线程调用（算清单在后台线程，结果用 volatile 字段交回）。
/// </summary>
internal static class ClientExtCheck
{
    public enum State { Idle, Requested, Hashing, Ready, Mismatch }

    public static State Current { get; private set; } = State.Idle;

    /// <summary>本机清单的摘要（Ready 之后有效；不检查时为空串）</summary>
    public static string Digest { get; private set; } = "";

    /// <summary>不一致的文件（界面显示用）</summary>
    public static readonly List<string> Problems = new();

    private static string? _ign;
    private static string _clientManifest = "";
    private static volatile string? _hashResult;
    private static volatile string? _hashError;
    private static DateTime _askAgainAt = DateTime.MaxValue;

    private static readonly StringBuilder _serverB64 = new();
    private static int _serverParts;

    /// <summary>进入大厅 / 重试时：重新检查（服务端的 .ign 和本机文件都可能变了）</summary>
    public static void Reset()
    {
        Current = State.Idle;
        Digest = "";
        Problems.Clear();
        _ign = null;
        _clientManifest = "";
        _hashResult = null;
        _hashError = null;
        _askAgainAt = DateTime.MaxValue;
        _serverB64.Clear();
        _serverParts = 0;
    }

    /// <summary>
    /// 每帧（ClientLobby.Update，已连上、还没发加入时）：推进检查。返回 true = 摘要已就绪，可以发 LOBBY_JOIN。
    /// </summary>
    public static bool Tick()
    {
        switch (Current)
        {
            case State.Idle:
                Current = State.Requested;
                ClientNetworkManager.Send(IntegrityProtocol.Hello);
                return false;

            case State.Requested:
                if (DateTime.UtcNow >= _askAgainAt)
                {
                    _askAgainAt = DateTime.MaxValue;
                    ClientNetworkManager.Send(IntegrityProtocol.Hello);
                }
                return false;

            case State.Hashing:
                if (_hashError != null)
                {
                    Console.WriteLine($"[ExtCheck] 计算本机扩展文件清单失败: {_hashError}");
                    Digest = "";
                    Current = State.Ready;   // 交给终端判断（摘要为空 → 不一致）
                    return true;
                }
                if (_hashResult == null) return false;
                _clientManifest = _hashResult;
                Digest = ExtManifest.Digest(_clientManifest);
                Current = State.Ready;
                Console.WriteLine($"[ExtCheck] 本机扩展文件摘要 {Digest}");
                return true;

            case State.Ready:
                return true;

            default:
                return false;
        }
    }

    /// <summary>连接断开时：下次连上重新问 .ign（已经算好的摘要保留，.ign 没变就不重算）</summary>
    public static void OnDisconnected()
    {
        if (Current == State.Requested) Current = State.Idle;
    }

    public static bool TryHandle(string msg)
    {
        if (!msg.StartsWith(IntegrityProtocol.Prefix, StringComparison.Ordinal)) return false;
        if (ClientExtPull.TryHandle(msg)) return true;

        if (msg.StartsWith(IntegrityProtocol.Ign, StringComparison.Ordinal))
        {
            string ign = IntegrityProtocol.FromB64(msg.Substring(IntegrityProtocol.Ign.Length));
            if (Current == State.Ready && ign == _ign) return true;   // 同一份规则，摘要已经算过
            _ign = ign;
            StartHashing(ign);
        }
        else if (msg == IntegrityProtocol.Wait)
        {
            _askAgainAt = DateTime.UtcNow.AddSeconds(2);
        }
        else if (msg == IntegrityProtocol.Off)
        {
            Digest = "";
            Current = State.Ready;
            Console.WriteLine("[ExtCheck] 服务端没有提供扩展文件清单，不检查");
        }
        else if (msg.StartsWith(IntegrityProtocol.ServerPart, StringComparison.Ordinal))
        {
            var p = msg.Substring(IntegrityProtocol.ServerPart.Length).Split(new[] { ':' }, 3);
            if (p.Length == 3 && int.TryParse(p[0], out int i))
            {
                if (i == 0) { _serverB64.Clear(); _serverParts = 0; }
                _serverB64.Append(p[2]);
                _serverParts++;
            }
        }
        else if (msg == IntegrityProtocol.Mismatch)
        {
            OnMismatch(IntegrityProtocol.FromB64(_serverB64.ToString()));
        }
        return true;
    }

    private static void StartHashing(string ign)
    {
        string ext = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        Current = State.Hashing;
        _hashResult = null;
        _hashError = null;
        if (ext.Length == 0 || !Directory.Exists(ext))
        {
            _hashError = "no active extension folder";
            return;
        }
        Task.Run(() =>
        {
            try { _hashResult = ExtManifest.Build(ext, ign); }
            catch (Exception ex) { _hashError = ex.Message; }
        });
    }

    private static void OnMismatch(string serverManifest)
    {
        Current = State.Mismatch;
        Problems.Clear();
        var (changed, missing, extra) = ExtManifest.Diff(serverManifest, _clientManifest);
        foreach (var f in changed) Problems.Add("DIFFERENT  " + f);
        foreach (var f in missing) Problems.Add("MISSING    " + f);
        foreach (var f in extra) Problems.Add("EXTRA      " + f);
        if (Problems.Count == 0)
            Problems.Add(_clientManifest.Length == 0
                ? "Could not read your extension folder."
                : "File lists differ, but no single file could be identified.");

        Console.WriteLine($"[ExtCheck] 扩展文件和服务端不一致：{changed.Count} 个不同，{missing.Count} 个缺少，{extra.Count} 个多出");
        foreach (var line in Problems) Console.WriteLine("[ExtCheck]   " + line);

        // 不加入大厅；连接保持着，供"从服务端下载"使用（ClientLobby 在 Mismatch 状态下不会自动加入）
        ClientExtPull.Prepare(changed, missing, extra);
        ClientLobby.OnExtMismatch();
    }
}
