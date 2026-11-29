using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace HNC.Lobby;

/// <summary>
/// 准备大厅分配的主线角色，以"Config.tmp 内容"的形式交给原有的读取代码
/// （客户端 PlayerConfigLoader、服务端 CreateAccountPatch / ServerPtrPatch、阶段预设）。
///
/// 不改写扩展里的 Config.tmp 文件：同一台电脑上同时开服务端和客户端测试时不会互相覆盖；
/// 没有通过大厅分配（单机、扩展没定义角色）时 Override 为 null，照旧读文件。
/// 生成的内容：第一行是本机角色，@G 段是全体玩家的分配；原文件里的 @P 段（支线预设）原样保留。
/// </summary>
internal static class RoleConfig
{
    /// <summary>大厅分配生成的 Config.tmp 内容；null = 读文件</summary>
    public static string? Override;

    public static bool Exists(string path) => Override != null || File.Exists(path);

    public static string ReadAllText(string path) => Override ?? File.ReadAllText(path);

    public static string[] ReadAllLines(string path) =>
        Override != null ? Override.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None) : File.ReadAllLines(path);

    /// <summary>
    /// 用大厅状态生成 Config.tmp 内容。扩展没定义角色时返回 null（照旧读文件）。
    /// myRole 为空时第一行沿用原文件的第一行（例如主机没选角色，仍按它自己的 p0）。
    /// </summary>
    public static string? Build(LobbyState state, string? myRole, string configPath)
    {
        if (state.Roles.Count == 0) return null;

        string[] original = Array.Empty<string>();
        try { if (File.Exists(configPath)) original = File.ReadAllLines(configPath); }
        catch { }

        string first = !string.IsNullOrEmpty(myRole) ? myRole!
            : original.Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith("@"))?.TrimEnd(';') ?? "";

        var sb = new StringBuilder();
        sb.AppendLine(first);
        sb.AppendLine("@G {");
        if (state.HostRole.Length > 0) sb.AppendLine($"{state.HostName}:{state.HostRole};");
        foreach (var m in state.Members.Where(m => m.Role.Length > 0))
            sb.AppendLine($"{m.ShownName}:{m.Role};");   // 游戏内显示的名字（不是账户名）
        sb.AppendLine("}");

        // 原文件的 @P 段（支线身份预设）原样保留
        bool inP = false;
        foreach (var raw in original)
        {
            string t = raw.Trim();
            if (t.StartsWith("@P")) inP = true;
            else if (t.StartsWith("@G")) inP = false;
            if (inP) sb.AppendLine(raw);
            if (inP && t.StartsWith("}")) inP = false;
        }
        return sb.ToString();
    }
}
