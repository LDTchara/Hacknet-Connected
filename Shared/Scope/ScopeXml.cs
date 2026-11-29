using System.Text.RegularExpressions;

namespace HNC.Scope;

/// <summary>
/// 把 players / group 写回存档字符串（原版 GetSaveString 的结果）。
/// 开始标签里已经有 players 就不再写：Pathfinder 的 GetSaveString 内部走 GetSaveElement，那里已经写过一遍，
/// 重复属性会让 XML 无法解析（带 scope 的 Pathfinder 延时动作到点读不出来）。
/// </summary>
internal static class ScopeXml
{
    private static readonly Regex StartTag = new(
        @"^\s*(?:<\?xml\s+[^?]*\?>\s*)?<(?<name>[\w:.-]+)(?:\s+(?<attribute>[^\s=>/]+)\s*=\s*(?:""[^""]*""|'[^']*'))*\s*/?>",
        RegexOptions.Compiled);

    public static string Insert(string xml, string players, string group)
    {
        if (string.IsNullOrEmpty(xml)) return xml;
        var tag = StartTag.Match(xml);
        if (!tag.Success) return xml;

        bool hasGroup = false;
        foreach (Capture attribute in tag.Groups["attribute"].Captures)
        {
            if (attribute.Value == "players") return xml;
            if (attribute.Value == "group") hasGroup = true;
        }

        var name = tag.Groups["name"];
        var attributes = $" players=\"{Escape(players)}\"";
        if (!hasGroup) attributes += $" group=\"{Escape(group)}\"";
        return xml.Insert(name.Index + name.Length, attributes);
    }

    private static string Escape(string s) =>
        (s ?? "").Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}
