using System;
using System.IO;
using System.Linq;

namespace ClientPlugin;

/// <summary>
/// 客户端自己的数据目录 {游戏程序目录}/OnlineSaves：服务器和账户列表、PlayerData.xml、存档版本戳等都在这里。
///
/// 以前服务器列表按工作目录（Environment.CurrentDirectory）、PlayerData.xml 按程序目录存，
/// 从别的工作目录启动游戏时数据会分成两份。现在统一用程序目录，启动时只算一次，之后工作目录变了也不受影响。
/// 工作目录下有旧的 OnlineSaves 时迁移一次：只复制，不删除旧的。
/// （扩展目录 Extensions 仍按工作目录找，和游戏本身一致。）
/// </summary>
internal static class OnlineSaves
{
    private const string Marker = ".migrated";

    public static string Dir { get; } = Resolve();

    private static string Resolve()
    {
        string dir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "OnlineSaves");
        try
        {
            string old = Path.Combine(Environment.CurrentDirectory, "OnlineSaves");
            if (!SamePath(old, dir) && Directory.Exists(old) && !File.Exists(Path.Combine(old, Marker)))
                Migrate(old, dir);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[OnlineSaves] 迁移旧数据失败（旧数据仍在原处，下次启动再试）: {ex.Message}");
        }
        return dir;
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>没有的文件复制过来；两边都有且不同时留较新的，被替换的那份改名为 *.bak-migrate</summary>
    private static void Migrate(string old, string dir)
    {
        string root = Path.GetFullPath(old).TrimEnd('\\', '/');
        int copied = 0, replaced = 0;
        foreach (var src in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).ToList())
        {
            string dst = Path.Combine(dir, src.Substring(root.Length).TrimStart('\\', '/'));
            if (File.Exists(dst))
            {
                if (File.GetLastWriteTimeUtc(src) <= File.GetLastWriteTimeUtc(dst) ||
                    File.ReadAllBytes(src).SequenceEqual(File.ReadAllBytes(dst))) continue;
                File.Copy(dst, dst + ".bak-migrate", true);
                File.Copy(src, dst, true);
                replaced++;
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst);
            copied++;
        }
        File.WriteAllText(Path.Combine(root, Marker), dir);
        Console.WriteLine($"[OnlineSaves] 已从 {root} 迁移到 {dir}：复制 {copied} 个，替换 {replaced} 个（旧目录保留）");
    }
}
