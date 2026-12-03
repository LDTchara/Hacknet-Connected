using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace HacknetServerTerminal;

/// <summary>
/// 玩家存档（终端保存的那份）：Storage/Saves/{服务器名}/{玩家名}.xml，旁边的 .stamp 记版本戳 "{版本}:{哈希}"。
/// - 版本号由客户端维护：每次存档内容变化 +1，登录时双方比较，谁新用谁（见 ClientPlugin/Persistence/SaveStamps.cs）。
/// - 拒收比已有版本更旧的上传（比如旧进程迟到的上传），防止进度倒退。
/// - 兼容旧位置 Storage/Saves/{玩家名}.xml（以前不分服务器）：找不到新位置时读它。
/// </summary>
internal static class SaveStore
{
    public readonly struct Stamp
    {
        public readonly long Version;
        public readonly string Sha;
        public Stamp(long v, string sha) { Version = v; Sha = sha ?? ""; }
        public override string ToString() => $"v{Version} {(Sha.Length >= 8 ? Sha[..8] : Sha)}";
    }

    private static string Clean(string s)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
        return s;
    }

    private static string PathFor(string player, string server) =>
        string.IsNullOrEmpty(server)
            ? Path.Combine("Storage", "Saves", $"{Clean(player)}.xml")
            : Path.Combine("Storage", "Saves", Clean(server), $"{Clean(player)}.xml");

    /// <summary>该玩家在该服务器的存档路径；没有返回 null</summary>
    /// <summary>服务器存档目录里有这个文件 = 从选定阶段重开过世界，不再用 Storage/Saves 根目录下的旧格式存档</summary>
    public const string NoLegacyMarker = ".nolegacy";

    public static string? Find(string player, string server)
    {
        string p = PathFor(player, server);
        if (File.Exists(p)) return p;
        if (!string.IsNullOrEmpty(server) && File.Exists(Path.Combine("Storage", "Saves", Clean(server), NoLegacyMarker))) return null;
        string legacy = PathFor(player, "");
        return File.Exists(legacy) ? legacy : null;
    }

    public static string Hash(byte[] data)
    {
        using var sha = SHA1.Create();
        return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
    }

    private static Stamp? Parse(string? raw)
    {
        var p = (raw ?? "").Trim().Split(':');
        return p.Length >= 2 && long.TryParse(p[0], out long v) ? new Stamp(v, p[1]) : null;
    }

    /// <summary>从快照回档的存档：客户端下次登录必须用这份（HAS_SAVE 带 :force），他再上传新存档后取消</summary>
    public static bool IsForced(string savePath) => File.Exists(savePath + ".force");

    /// <summary>
    /// 回档：把快照里的存档写成该玩家的存档。版本号远高于现有的，旧进程迟到的上传都会被拒收；
    /// 标记 .force，客户端登录时不和本地比新旧。
    /// </summary>
    public static void RestoreFromSnapshot(string player, string server, byte[] data)
    {
        string path = PathFor(player, server);
        string? existing = Find(player, server);
        long v = (existing != null ? ReadStamp(existing).Version : 0) + 1_000_000;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        File.WriteAllText(path + ".stamp", $"{v}:{Hash(data)}");
        File.WriteAllText(path + ".force", "");
        Console.WriteLine($"[存档] {player} 的存档已还原为快照（v{v}）");
    }

    /// <summary>存档的版本戳；没有 .stamp（旧存档）时版本 0、哈希现算</summary>
    public static Stamp ReadStamp(string savePath)
    {
        try
        {
            string sp = savePath + ".stamp";
            if (File.Exists(sp) && Parse(File.ReadAllText(sp)) is { } s) return s;
            return new Stamp(0, Hash(File.ReadAllBytes(savePath)));
        }
        catch
        {
            return new Stamp(0, "");
        }
    }

    /// <summary>
    /// 保存上传的存档。stampRaw 为客户端带来的 "{版本}:{哈希}"（旧客户端没有，按已有版本 +1）。
    /// 比已有版本旧的上传拒收。
    /// </summary>
    public static void Store(string player, string server, byte[] data, string? stampRaw)
    {
        string path = PathFor(player, server);
        string? existing = Find(player, server);
        var old = existing != null ? ReadStamp(existing) : (Stamp?)null;

        string sha = Hash(data);
        var incoming = Parse(stampRaw) is { } s ? new Stamp(s.Version, sha) : new Stamp((old?.Version ?? 0) + 1, sha);

        if (old is { } o && incoming.Version < o.Version)
        {
            Console.WriteLine($"\n[存档] 拒收 {player} 的旧存档 {incoming}（已有 {o}）");
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        File.WriteAllText(path + ".stamp", $"{incoming.Version}:{incoming.Sha}");
        try { if (File.Exists(path + ".force")) File.Delete(path + ".force"); } catch { }   // 回档后他已经上传了新存档
        Console.WriteLine($"\n[存档] 已保存 {player} 的存档 {incoming}（{data.Length} 字节）-> {path}");
    }
}
