using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Hacknet;
using HarmonyLib;

namespace HNC.Scope;

/// <summary>
/// HackScript（.hackscript / 反黑客脚本）里逐条命令的 scope。
///
/// 原版格式：每条命令后面跟分隔符 <c>$#%#$</c> 再换行。在分隔符后面紧跟 <c>{scope}</c>，这条命令就只对匹配的玩家执行：
/// <code>
/// config playerComp hackerComp 0.5 $#%#$
/// writel Hello, operator. $#%#$
/// writel This line is only for p1. $#%#${p1}
/// writel Heist slot 2 sees this. $#%#${heist:2}
/// delete /home/secret.txt $#%#${players="p2"}
/// </code>
/// scope 的写法（三种等价）：
/// - <c>{p1}</c>：主线角色 p1；<c>{PUBLIC}</c>：所有人；
/// - <c>{heist:1}</c>：组队任务 heist 里的 1 号位置；
/// - <c>{players="1" group="heist"}</c>：和 XML 属性相同的写法。
/// 不写 scope 的命令所有人都执行（默认 PUBLIC），和其它 scope 一致。
///
/// 原版按"分隔符 + 换行"切命令，分隔符后面多了 {scope} 时这一行会和下一行粘在一起。
/// 所以在脚本开始执行前（executeThreadedScript 的前置补丁，脚本线程里）按 <c>$#%#${…}</c> 重新切开再过滤。
/// 判断用 HncScope（和剧情对象同一套规则）；单机 / 没装 HNC 时所有命令照常执行，只是去掉 {scope}。
/// </summary>
[HarmonyPatch(typeof(HackerScriptExecuter), "executeThreadedScript")]
internal static class HackScriptScope
{
    private static readonly Regex ScopedDelimiter = new(@"\$#%#\$[ \t]*\{([^{}\r\n]*)\}", RegexOptions.Compiled);
    private static readonly Regex Attr = new(@"(\w+)\s*=\s*""?([^""\s]*)""?", RegexOptions.Compiled);

    private static void Prefix(ref string[] script)
    {
        if (script == null) return;
        try
        {
            var result = new List<string>(script.Length);
            int dropped = 0;
            foreach (var entry in script)
            {
                if (entry == null || entry.IndexOf("$#%#$", StringComparison.Ordinal) < 0 || !ScopedDelimiter.IsMatch(entry))
                {
                    result.Add(entry!);
                    continue;
                }

                int pos = 0;
                foreach (Match m in ScopedDelimiter.Matches(entry))
                {
                    string cmd = entry.Substring(pos, m.Index - pos);
                    pos = m.Index + m.Length;
                    if (string.IsNullOrWhiteSpace(cmd)) continue;
                    if (HncScope.Allows(Parse(m.Groups[1].Value))) result.Add(cmd);
                    else dropped++;
                }
                string tail = entry.Substring(pos);
                if (!string.IsNullOrWhiteSpace(tail)) result.Add(tail);   // 后面不带 scope 的命令：所有人
            }

            if (dropped > 0)
                Console.WriteLine($"[HackScript] 按 scope 跳过 {dropped} 条命令（本机角色 {HncScope.MyRole}）");
            script = result.ToArray();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[HackScript] 解析 scope 失败，按原样执行: {ex.Message}");
        }
    }

    /// <summary>{p1} / {heist:1} / {players="1" group="heist"} → ScopeTag</summary>
    internal static ScopeTag Parse(string s)
    {
        s = (s ?? "").Trim();
        if (s.IndexOf('=') >= 0)
        {
            string players = "", group = "";
            foreach (Match a in Attr.Matches(s))
            {
                if (a.Groups[1].Value.Equals("players", StringComparison.OrdinalIgnoreCase)) players = a.Groups[2].Value;
                else if (a.Groups[1].Value.Equals("group", StringComparison.OrdinalIgnoreCase)) group = a.Groups[2].Value;
            }
            return new ScopeTag(players, group);
        }
        int colon = s.IndexOf(':');
        return colon > 0 ? new ScopeTag(s.Substring(colon + 1), s.Substring(0, colon)) : new ScopeTag(s);
    }
}
