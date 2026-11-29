using System;

namespace HNC.Scope;

/// <summary>
/// scope 的 players 支持多个角色：players="p1,p2"（逗号或分号分隔，不区分大小写），
/// 本机的角色 / 位置是其中任何一个就算匹配；列表里有 PUBLIC 也算匹配（等于所有人）。
/// group 只能写一个：group="heist" players="1,2" = heist 组里的 1 号或 2 号。
/// 所有 scope 判断（动作、条件、目标、任务函数、Sequencer、HackScript、HncScope）都走这里。
/// </summary>
internal static class ScopeMatch
{
    private static readonly char[] Separators = { ',', ';' };

    public static bool Has(string? players, string? mine)
    {
        if (string.IsNullOrWhiteSpace(players)) return false;
        foreach (var raw in players!.Split(Separators, StringSplitOptions.RemoveEmptyEntries))
        {
            string p = raw.Trim();
            if (p.Length == 0) continue;
            if (p.Equals("PUBLIC", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrEmpty(mine) && p.Equals(mine!.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
