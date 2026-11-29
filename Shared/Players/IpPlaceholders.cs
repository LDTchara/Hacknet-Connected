using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Hacknet;

namespace HNC.Players;

/// <summary>
/// IP 占位符全局替换（客户端和服务端主机共用）：#P1_IP#、#HEIST1_IP# 这类（PTR 的 Org 是 #PLAYER_IP#）
/// 在所有人那里都替换成对应玩家的 IP，不只在本人那里。
///
/// 玩家的 IP = 他的玩家节点（Players-Cli.xml 的 PlayersCompConfig / PlayerNodes）在本机世界里的 IP：
/// 节点已加载就读它现在的 IP（改过 IP 也对），还没加载就按主种子 + 节点 id 派生（各端一致）。
/// 这个角色没有配置玩家节点时不替换（本机世界里没有那台电脑）。
/// 自己的占位符仍由原来的 PTR 处理（→ #PLAYER_IP# → os.thisComputer.ip）。
/// </summary>
internal static class IpPlaceholders
{
    // ── 宿主钩子 ──
    public static Func<string, string?> NodeOfRole = _ => null;
    public static Func<string, string?> DeriveIp = _ => null;

    /// <summary>主线：占位符 → 角色</summary>
    private static readonly Dictionary<string, string> _main = new(StringComparer.Ordinal);

    /// <summary>组队任务：占位符 → 角色</summary>
    private static readonly Dictionary<string, string> _team = new(StringComparer.Ordinal);

    /// <summary>读 Globle 各角色的 IP 占位符（开局时）；组队的清空，由 TeamPlayer 重新应用</summary>
    public static void LoadMain(XElement? root)
    {
        _main.Clear();
        _team.Clear();
        var globle = root?.Element("PlayerToReplacements")?.Element("Globle");
        if (globle == null) return;
        foreach (var g in globle.Elements("PlayerReplacementsGroup"))
        {
            string role = ((string?)g.Attribute("name") ?? "").Trim();
            foreach (var ptr in g.Elements("PTR"))
            {
                string curr = (string?)ptr.Attribute("Curr") ?? "";
                if (role.Length > 0 && curr.Length > 0 && (string?)ptr.Attribute("Org") == "#PLAYER_IP#") _main[curr] = role;
            }
        }
    }

    public static void SetTeam(string curr, string role)
    {
        if (role.Length > 0) _team[curr] = role;
    }

    /// <summary>filter 前置补丁里调用（在自己的 PTR 替换之后）</summary>
    public static void Apply(ref string s)
    {
        if (string.IsNullOrEmpty(s) || s.IndexOf('#') < 0) return;
        Replace(_main, ref s);
        Replace(_team, ref s);
    }

    private static void Replace(Dictionary<string, string> map, ref string s)
    {
        foreach (var kv in map)
        {
            if (s.IndexOf(kv.Key, StringComparison.Ordinal) < 0) continue;
            string? ip = IpOf(kv.Value);
            if (ip != null) s = s.Replace(kv.Key, ip);
        }
    }

    private static string? IpOf(string role)
    {
        string? node = NodeOfRole(role);
        if (string.IsNullOrEmpty(node)) return null;
        var comp = OS.currentInstance?.netMap?.nodes?.FirstOrDefault(c => c?.idName == node);
        return comp != null ? comp.ip : DeriveIp(node!);
    }
}
