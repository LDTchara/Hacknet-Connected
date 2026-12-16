using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace HNC.Factions;

// 阵营 rank（Faction.playerValue）全局同步协议：终端（保存权威总值）、ServerPlugin、ClientPlugin 共用。纯 C#。
//
// 玩家（客户端 / 主机） → 终端：FACTION_ADD:{b64 阵营 id}:{增量}:{本机改完后的值}:{请求 id}[:{事件哈希}]
//     本机先生效；终端第一次见到这个阵营时以"本机改完后的值"为起点，之后按增量累加。
//     事件哈希：这次加分发生在公共剧情里（每个人的机器上都会各执行一次）时带上，各端相同；
//     终端见过同一个哈希就不再累加（只算一次）。私有剧情 / 引擎里的加分不带，每次都算。
// 终端 → 所有人（包括发起者）：FACTION_SET:{b64 id}:{总值}:{请求 id}
//     发起者凭请求 id 确认自己的增量已计入。
// 终端 → 新加入的玩家 / 准备完毕的主机：FACTION_ALL:{b64 id}={总值},{b64 id}={总值},…

internal static class FactionProtocol
{
    public const string Prefix = "FACTION_";
    public const string Add = "FACTION_ADD:";
    public const string Set = "FACTION_SET:";
    public const string All = "FACTION_ALL:";

    public static string ToB64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));

    public static string FromB64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

    private static bool P(string s, out int v) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);

    public static string EncodeAdd(string id, int delta, int newLocal, string req, string? eventHash = null) =>
        $"{Add}{ToB64(id)}:{I(delta)}:{I(newLocal)}:{req}" + (string.IsNullOrEmpty(eventHash) ? "" : $":{eventHash}");

    public static bool TryDecodeAdd(string msg, out string id, out int delta, out int newLocal, out string req, out string eventHash)
    {
        id = req = eventHash = "";
        delta = newLocal = 0;
        if (!msg.StartsWith(Add, StringComparison.Ordinal)) return false;
        var p = msg.Substring(Add.Length).Split(':');
        if (p.Length < 4 || !P(p[1], out delta) || !P(p[2], out newLocal)) return false;
        id = FromB64(p[0]);
        req = p[3];
        eventHash = p.Length > 4 ? p[4] : "";
        return id.Length > 0;
    }

    public static string EncodeSet(string id, int total, string req) => $"{Set}{ToB64(id)}:{I(total)}:{req}";

    public static bool TryDecodeSet(string msg, out string id, out int total, out string req)
    {
        id = req = "";
        total = 0;
        if (!msg.StartsWith(Set, StringComparison.Ordinal)) return false;
        var p = msg.Substring(Set.Length).Split(':');
        if (p.Length < 3 || !P(p[1], out total)) return false;
        id = FromB64(p[0]);
        req = p[2];
        return id.Length > 0;
    }

    public static string EncodeAll(IEnumerable<KeyValuePair<string, int>> totals) =>
        All + string.Join(",", totals.Select(kv => $"{ToB64(kv.Key)}={I(kv.Value)}"));

    public static Dictionary<string, int> DecodeAll(string msg)
    {
        var d = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in msg.Substring(All.Length).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = item.LastIndexOf('=');
            if (eq <= 0 || !P(item.Substring(eq + 1), out int v)) continue;
            string id = FromB64(item.Substring(0, eq));
            if (id.Length > 0) d[id] = v;
        }
        return d;
    }
}
