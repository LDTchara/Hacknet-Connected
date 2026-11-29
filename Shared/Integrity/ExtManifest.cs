using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace HNC.Integrity;

/// <summary>
/// 扩展目录的全量清单：每个文件的 MD5（服务端和客户端用同一套规则算，客户端用服务端的 .ign）。
///
/// .ign（扩展根目录）：每行一条要排除的路径，相对扩展根目录，'/' 或 '\' 都行，不区分大小写。
///   # 开头是注释；
///   Saves/            以 / 结尾：整个目录；
///   Docs/readme.txt   具体文件（写目录名不带 / 也会排除整个目录）；
///   *.bak             不含 / 的规则匹配任何目录下的文件名；
///   Music/**/*.ogg    * 匹配一段路径里的任意字符，** 跨目录，? 一个字符。
/// 另外总是排除：.ign 本身、每个人不同的 Config.tmp、两端各放一份的 Players-Ser.xml / Players-Cli.xml，以及两端本来就不同的 HNC 插件
/// （plugins 目录下的 ClientPlugin*.dll / ServerPlugin*.dll）。
/// </summary>
internal static class ExtManifest
{
    private static readonly string[] BuiltInExcludes =
    {
        ".ign",
        "Config.tmp",
        "Players-Ser.xml",   // 只放在服务端
        "Players-Cli.xml",   // 只放在客户端
        "plugins/ClientPlugin*.dll",
        "plugins/ServerPlugin*.dll",
        "plugins/ClientPlugin*.pdb",
        "plugins/ServerPlugin*.pdb",
    };

    public static string ReadIgn(string extFolder)
    {
        try
        {
            string p = Path.Combine(extFolder, ".ign");
            return File.Exists(p) ? File.ReadAllText(p) : "";
        }
        catch
        {
            return "";
        }
    }

    /// <summary>算清单文本（"{md5} {路径}" 每行一个，按路径排序）。ignText = 服务端的 .ign 内容。</summary>
    public static string Build(string extFolder, string ignText)
    {
        var rules = Rules(ignText);
        string root = Path.GetFullPath(extFolder).TrimEnd('\\', '/');
        var lines = new List<string>();

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            string rel = file.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
            if (rules.Any(r => r(rel))) continue;
            // 路径统一小写：Windows 下大小写不同的同一个文件不算不一致
            lines.Add($"{Md5File(file)} {rel.ToLowerInvariant()}");
        }
        lines.Sort((a, b) => string.CompareOrdinal(a.Substring(33), b.Substring(33)));
        return string.Join("\n", lines);
    }

    public static string Digest(string manifest) => Md5(Encoding.UTF8.GetBytes(manifest ?? ""));

    /// <summary>清单文本 → 路径（小写）→ (原路径, md5)</summary>
    public static Dictionary<string, (string Path, string Md5)> Parse(string manifest)
    {
        var d = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (manifest ?? "").Split('\n'))
        {
            if (line.Length < 34) continue;
            string md5 = line.Substring(0, 32), path = line.Substring(33);
            d[path] = (path, md5);
        }
        return d;
    }

    /// <summary>逐个文件比对：(不一致, 客户端缺少, 客户端多出)</summary>
    public static (List<string> Changed, List<string> Missing, List<string> Extra) Diff(string serverManifest, string clientManifest)
    {
        var s = Parse(serverManifest);
        var c = Parse(clientManifest);
        var changed = s.Where(kv => c.TryGetValue(kv.Key, out var cv) && cv.Md5 != kv.Value.Md5).Select(kv => kv.Value.Path).OrderBy(p => p).ToList();
        var missing = s.Keys.Where(k => !c.ContainsKey(k)).Select(k => s[k].Path).OrderBy(p => p).ToList();
        var extra = c.Keys.Where(k => !s.ContainsKey(k)).Select(k => c[k].Path).OrderBy(p => p).ToList();
        return (changed, missing, extra);
    }

    // ═══════════════════════════════════════════════ .ign 规则

    private static List<Func<string, bool>> Rules(string ignText)
    {
        var list = new List<Func<string, bool>>();
        foreach (var raw in BuiltInExcludes.Concat((ignText ?? "").Split('\n')))
        {
            string line = raw.Trim().Replace('\\', '/');
            if (line.Length == 0 || line.StartsWith("#")) continue;
            if (line.StartsWith("/")) line = line.TrimStart('/');
            bool dirOnly = line.EndsWith("/");
            line = line.TrimEnd('/');
            if (line.Length == 0) continue;

            bool hasSlash = line.IndexOf('/') >= 0;
            bool hasWild = line.IndexOfAny(new[] { '*', '?' }) >= 0;
            var rx = new Regex("^" + GlobToRegex(line) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

            list.Add(rel =>
            {
                // 目录规则：路径本身或它的任何上级目录匹配
                var segs = rel.Split('/');
                for (int i = 1; i <= segs.Length; i++)
                {
                    bool isFile = i == segs.Length;
                    if (dirOnly && isFile) break;
                    string prefix = string.Join("/", segs, 0, i);
                    string name = segs[i - 1];
                    if (hasSlash ? rx.IsMatch(prefix) : rx.IsMatch(name)) return true;
                    if (!hasWild && !hasSlash && !isFile && string.Equals(name, line, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            });
        }
        return list;
    }

    private static string GlobToRegex(string glob)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < glob.Length; i++)
        {
            char ch = glob[i];
            if (ch == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                    else sb.Append(".*");
                }
                else sb.Append("[^/]*");
            }
            else if (ch == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(ch.ToString()));
        }
        return sb.ToString();
    }

    private static string Md5File(string path)
    {
        using var md5 = MD5.Create();
        using var fs = File.OpenRead(path);
        return string.Concat(md5.ComputeHash(fs).Select(b => b.ToString("x2")));
    }

    private static string Md5(byte[] data)
    {
        using var md5 = MD5.Create();
        return string.Concat(md5.ComputeHash(data).Select(b => b.ToString("x2")));
    }
}
