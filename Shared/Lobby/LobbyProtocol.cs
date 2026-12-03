using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace HNC.Lobby;

// 准备大厅协议：终端（HacknetServerTerminal）、ServerPlugin、ClientPlugin 三方共用这一份源码。
// 只用纯 C#，不依赖游戏程序集（终端是 net8，插件是 net472）。
//
// 大厅状态由终端持有；两边游戏里的大厅界面只负责显示和发操作。
//
// 终端 → 服务端游戏（Pipe）
//   LOBBY_OPEN:{上限}:{b64 服务器名}       打开大厅界面
//   LOBBY_STATE:...                       名单与准备状态（见 LobbyState.Encode）
//   LOBBY_CONFIRM_FORCE:{人数}:{上限}       全员已准备但人数不足，询问是否强制开始
//   LOBBY_CONFIRM_CANCEL                  撤回上面的询问
//   LAUNCH_SERVER:...                     （原有消息）开局
// 服务端游戏 → 终端（Pipe）
//   LOBBY_READY:{0|1}                     主机准备 / 取消准备
//   LOBBY_KICK:{playerId}                 把某个客户端移出大厅
//   LOBBY_FORCE_START                     确认强制开始
//   LOBBY_GAME_READY                      服务端已进入游戏并准备完毕，可以放客户端进来
// 客户端 → 终端（LiteNetLib）
//   LOBBY_JOIN:{b64 账户名}                加入大厅（同时确定玩家身份）
//   LOBBY_LEAVE                           离开大厅
//   LOBBY_READY:{0|1}                     准备 / 取消准备
// 终端 → 客户端（LiteNetLib）
//   LOBBY_JOINED:{playerId}               已加入
//   LOBBY_CLOSED                          大厅还没开放（终端还没 start）
//   LOBBY_OPENED                          大厅开放了（广播给所有连接，等待中的客户端据此重新加入）
//   LOBBY_FULL:{人数}:{上限}                满员，拒绝加入
//   LOBBY_KICKED                          被服务端移出
//   LOBBY_STATE:...                       同上
//   LOBBY_START                           服务端已准备完毕，进入游戏
//
// 主线角色（p1 / p2 …，即 Players-*.xml 的 <Globle> 组）
//   LOBBY_ROLES:{b64 角色,角色,…}           服务端游戏 → 终端：可选的角色（开放大厅时从 Players-Ser.xml 读出）
//   LOBBY_ROLE:{b64 角色}                  客户端 / 服务端游戏 → 终端：选角色（空 = 放弃）。角色不能重复；
//                                         客户端选了角色才能准备；开局后只有还没角色的人（中途加入）能选。
//   角色按玩家名保留（终端 Storage/Roles），重连、终端重开后自动拿回。
//
// 开局阶段（扩展有 HNC_Phases.xml 时）
//   LOBBY_PHASE_PICK:{b64 id}:{b64 标题}:{b64 flag,…}   服务端游戏 → 终端：开局前选阶段（空 id = 不选）。所有人取消准备。
//   开局时终端备份并清空这个服务器的存档、全局 flag、阵营值、组队、Sequencer 快照，全局 flag 设为预设的 flag；
//   给已加入的客户端发 LOBBY_FRESH 和新的 FLAG_ALL；LAUNCH_SERVER 末尾多一段 {b64 阶段 id}。
//   各方按自己角色的预设开新游戏（没有预设的角色从扩展默认起点开始）。
//
// 聊天（任何阶段，只有已加入的成员和服务端能发）
//   LOBBY_CHAT:{b64 文字}                  客户端 → 终端、服务端游戏 → 终端
//   LOBBY_CHAT_MSG:{playerId}:{b64 名字}:{b64 文字}
//                                         终端 → 所有成员 + 服务端游戏；发送者由终端盖上（服务端主机 id 为 0）。
//                                         加入大厅时终端会补发最近的聊天记录。

internal enum LobbyPhase
{
    /// <summary>终端还没 start</summary>
    Closed,
    /// <summary>等待玩家加入、准备</summary>
    Lobby,
    /// <summary>全员准备完毕，服务端正在进入游戏</summary>
    Launching,
    /// <summary>服务端已准备完毕，客户端可以进入（中途加入、重连也走这里）</summary>
    InGame
}

internal sealed class LobbyMember
{
    public int PlayerId;
    public string Name = "";
    public bool Ready;

    /// <summary>主线角色（p1 / p2 …）；空 = 还没选</summary>
    public string Role = "";

    /// <summary>游戏内显示的名字（#P1NAME# 用它）；空 = 和账户名相同</summary>
    public string GameName = "";

    public string ShownName => GameName.Length > 0 ? GameName : Name;
}

internal sealed class LobbyState
{
    public LobbyPhase Phase = LobbyPhase.Closed;

    /// <summary>客户端人数上限（profile 的 PlayersCount，只算客户端）；0 = 不限</summary>
    public int Capacity;

    public bool HostReady;
    public string HostName = "";

    /// <summary>服务端主机的主线角色（可不选：不选时用它自己 Config.tmp 的第一行）</summary>
    public string HostRole = "";

    /// <summary>可选的主线角色；空 = 扩展没定义角色（不需要选）</summary>
    public List<string> Roles = new();

    /// <summary>
    /// 主机选的开局阶段（HNC_Phases.xml 的阶段 id）；空 = 从扩展默认起点开始 / 照常读存档。
    /// 非空时这次开局是"从这个阶段重开世界"：所有人按各自角色的预设开新游戏（旧存档备份），
    /// 终端的全局状态清空后以预设的 flag 起步。服务端进入游戏后清空。
    /// </summary>
    public string StartPhase = "";

    /// <summary>客户端都选好了角色（扩展没定义角色时恒为 true）</summary>
    public bool RolesComplete => Roles.Count == 0 || Members.All(m => m.Role.Length > 0);

    /// <summary>这个角色被谁占了（主机为 0；没人占返回 null）</summary>
    public int? RoleTakenBy(string role)
    {
        if (role.Length == 0) return null;
        if (string.Equals(HostRole, role, StringComparison.OrdinalIgnoreCase)) return 0;
        foreach (var m in Members)
            if (string.Equals(m.Role, role, StringComparison.OrdinalIgnoreCase)) return m.PlayerId;
        return null;
    }
    public List<LobbyMember> Members = new();

    public int Count => Members.Count;

    /// <summary>服务端主机和所有已加入的客户端都已准备</summary>
    public bool AllReady => HostReady && Members.All(m => m.Ready);

    /// <summary>人数已达上限（上限为 0 时视为永远满员，即不限人数也不提示人数不足）</summary>
    public bool IsFull => Capacity <= 0 || Members.Count >= Capacity;

    /// <summary>
    /// LOBBY_STATE:{阶段}:{上限}:{主机已准备 0|1}:{b64 主机名}:{成员列表}:{b64 可选角色,…}:{b64 主机角色}:{b64 开局阶段}
    /// 成员列表：{playerId}.{0|1}.{b64 名字}.{b64 角色}.{b64 游戏内名字}，用逗号分隔；没有成员时为空。
    /// 名字用 base64，避免名字里的冒号、逗号、点号破坏格式。
    /// </summary>
    public string Encode()
    {
        var list = string.Join(",", Members.Select(m =>
            $"{m.PlayerId}.{(m.Ready ? 1 : 0)}.{LobbyProtocol.ToB64(m.Name)}.{LobbyProtocol.ToB64(m.Role)}.{LobbyProtocol.ToB64(m.GameName)}"));
        return $"{LobbyProtocol.State}{Phase}:{Capacity}:{(HostReady ? 1 : 0)}:{LobbyProtocol.ToB64(HostName)}:{list}:" +
               $"{LobbyProtocol.ToB64(string.Join(",", Roles))}:{LobbyProtocol.ToB64(HostRole)}:{LobbyProtocol.ToB64(StartPhase)}";
    }

    public static LobbyState? Decode(string msg)
    {
        if (!msg.StartsWith(LobbyProtocol.State, StringComparison.Ordinal)) return null;
        var p = msg.Substring(LobbyProtocol.State.Length).Split(':');
        if (p.Length < 5) return null;

        var state = new LobbyState();
        if (!Enum.TryParse(p[0], out state.Phase)) return null;
        int.TryParse(p[1], out state.Capacity);
        state.HostReady = p[2] == "1";
        state.HostName = LobbyProtocol.FromB64(p[3]);

        foreach (var item in p[4].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var f = item.Split('.');
            if (f.Length < 3 || !int.TryParse(f[0], out int id)) continue;
            state.Members.Add(new LobbyMember
            {
                PlayerId = id,
                Ready = f[1] == "1",
                Name = LobbyProtocol.FromB64(f[2]),
                Role = f.Length > 3 ? LobbyProtocol.FromB64(f[3]) : "",
                GameName = f.Length > 4 ? LobbyProtocol.FromB64(f[4]) : ""
            });
        }
        if (p.Length > 5)
            state.Roles = LobbyProtocol.FromB64(p[5]).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (p.Length > 6)
            state.HostRole = LobbyProtocol.FromB64(p[6]);
        if (p.Length > 7)
            state.StartPhase = LobbyProtocol.FromB64(p[7]);
        return state;
    }
}

internal static class LobbyProtocol
{
    public const string Prefix = "LOBBY_";

    public const string Open = "LOBBY_OPEN:";
    public const string State = "LOBBY_STATE:";
    public const string ConfirmForce = "LOBBY_CONFIRM_FORCE:";
    public const string ConfirmCancel = "LOBBY_CONFIRM_CANCEL";
    public const string Ready = "LOBBY_READY:";
    public const string Kick = "LOBBY_KICK:";
    public const string ForceStart = "LOBBY_FORCE_START";
    public const string GameReady = "LOBBY_GAME_READY";
    /// <summary>管道连上后服务端游戏先报自己的状态（HOST_STATE:{进程标识}:{0|1 在游戏中}），终端据此判断是原地继续还是重新开局</summary>
    public const string HostState = "HOST_STATE:";
    /// <summary>服务端游戏重启过：终端 → 客户端，存档后退回准备大厅</summary>
    public const string Return = "LOBBY_RETURN";
    /// <summary>开局失败：服务端游戏 → 终端（带原因），终端 → 服务端游戏（超时 / 手动撤回）。LOBBY_LAUNCH_FAILED:{b64 原因}</summary>
    public const string LaunchFailed = "LOBBY_LAUNCH_FAILED:";
    public const string Role = "LOBBY_ROLE:";
    public const string Roles = "LOBBY_ROLES:";
    /// <summary>服务端游戏 → 终端：开局前选开局阶段。LOBBY_PHASE_PICK:{b64 阶段 id}:{b64 标题}:{b64 预设 flag,…}（id 为空 = 不选）</summary>
    public const string PhasePick = "LOBBY_PHASE_PICK:";
    /// <summary>
    /// 终端 → 已加入的客户端：这次开局从选定阶段重开世界，终端的存档和全局状态已清空。
    /// 收到后丢掉加入时收到的全局 flag / 阵营值 / 组队身份和存档状态（随后终端会补发新的 flag）。
    /// 服务端游戏不收这条，开局阶段放在 LAUNCH_SERVER 的最后一段里。
    /// </summary>
    public const string Fresh = "LOBBY_FRESH";

    public const string Join = "LOBBY_JOIN:";
    public const string Leave = "LOBBY_LEAVE";
    public const string Joined = "LOBBY_JOINED:";
    public const string Closed = "LOBBY_CLOSED";
    public const string Opened = "LOBBY_OPENED";
    public const string Full = "LOBBY_FULL:";
    public const string Kicked = "LOBBY_KICKED";
    public const string Start = "LOBBY_START";

    public const string Chat = "LOBBY_CHAT:";
    public const string ChatMsg = "LOBBY_CHAT_MSG:";

    /// <summary>一条聊天的最大字数</summary>
    public const int ChatMaxLength = 200;

    /// <summary>去掉控制字符、截断长度；空消息返回空串</summary>
    public static string CleanChat(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text ?? "")
            if (!char.IsControl(c)) sb.Append(c);
        string s = sb.ToString().Trim();
        return s.Length > ChatMaxLength ? s.Substring(0, ChatMaxLength) : s;
    }

    public static string EncodeChat(int playerId, string name, string text) =>
        $"{ChatMsg}{playerId}:{ToB64(name)}:{ToB64(text)}";

    public static string ToB64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));

    public static string FromB64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }
}
