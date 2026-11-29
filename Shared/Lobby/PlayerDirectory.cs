using System.Collections.Generic;

namespace HNC.Lobby;

/// <summary>
/// 玩家目录：PlayerId → 主线角色、游戏内名字。每次收到大厅状态（游戏中也会收到）就更新，人走了也保留——
/// 组队任务的 IP 占位符、邮件的收件人补全要用。
/// </summary>
internal static class PlayerDirectory
{
    private static readonly Dictionary<int, (string Role, string Name)> _players = new();

    public static void Update(LobbyState? s)
    {
        if (s == null) return;
        _players[0] = (s.HostRole, s.HostName);
        foreach (var m in s.Members) _players[m.PlayerId] = (m.Role, m.ShownName);
    }

    public static string RoleOf(int playerId) => _players.TryGetValue(playerId, out var p) ? p.Role : "";

    /// <summary>游戏内名字；不知道时用 fallback</summary>
    public static string NameOf(int playerId, string fallback) =>
        _players.TryGetValue(playerId, out var p) && p.Name.Length > 0 ? p.Name : fallback;

    public static void Clear() => _players.Clear();
}
