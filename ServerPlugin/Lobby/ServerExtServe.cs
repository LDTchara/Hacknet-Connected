using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Hacknet.Extensions;
using HNC.Integrity;

namespace ServerPlugin;

/// <summary>
/// 客户端从服务端拉取不一致的扩展文件（主机这一侧）。
/// 终端已经核对过请求的路径都在服务端清单里（清单本身排除了 .ign 和 HNC 插件）；
/// 这里只再确认路径在扩展目录之内，然后在后台线程读文件、分块经管道发回，终端转给那个客户端。
/// 协议见 IntegrityProtocol。
/// </summary>
internal static class ServerExtServe
{
    public static bool TryHandlePipeMessage(string msg)
    {
        if (!msg.StartsWith(IntegrityProtocol.Pull, StringComparison.Ordinal)) return false;
        string rest = msg.Substring(IntegrityProtocol.Pull.Length);
        int colon = rest.IndexOf(':');
        if (colon <= 0 || !int.TryParse(rest.Substring(0, colon), out int peerId)) return true;
        var paths = IntegrityProtocol.FromB64(rest.Substring(colon + 1))
            .Split('\n').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        string ext = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        Task.Run(() => Serve(peerId, ext, paths));
        return true;
    }

    private static void Serve(int peerId, string ext, List<string> paths)
    {
        void End(bool ok, string text) =>
            ServerManager.SendToConsole($"{IntegrityProtocol.PullEnd}{peerId}:{(ok ? 1 : 0)}:{IntegrityProtocol.ToB64(text)}");
        try
        {
            if (ext.Length == 0 || !Directory.Exists(ext)) { End(false, "The server has no active extension."); return; }
            string root = Path.GetFullPath(ext).TrimEnd('\\', '/');

            // 清单里的路径是小写的：找出磁盘上真实的大小写，客户端新建的目录名才对
            var real = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                string rel = f.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
                real[rel] = rel;
            }

            var files = new List<(string Rel, string Full, long Len)>();
            foreach (var p in paths)
            {
                if (!IntegrityProtocol.IsSafeRelative(p) || !real.TryGetValue(p, out var rel)) continue;
                string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                files.Add((rel, full, new FileInfo(full).Length));
            }
            if (files.Count == 0) { End(false, "None of the requested files were found on the server."); return; }

            long total = files.Sum(f => f.Len);
            ServerManager.SendToConsole($"{IntegrityProtocol.PullBegin}{peerId}:{files.Count}:{total}");
            Console.WriteLine($"[ExtPull] 给 Peer{peerId} 发送 {files.Count} 个扩展文件，共 {total / 1024} KB");

            var buf = new byte[IntegrityProtocol.FileChunkBytes];
            int sent = 0;
            for (int i = 0; i < files.Count; i++)
            {
                var (rel, full, len) = files[i];
                int chunks = (int)Math.Max(1, (len + buf.Length - 1) / buf.Length);
                string relB64 = IntegrityProtocol.ToB64(rel);
                using var fs = File.OpenRead(full);
                for (int c = 0; c < chunks; c++)
                {
                    int n = ReadFull(fs, buf);
                    ServerManager.SendToConsole(
                        $"{IntegrityProtocol.File}{peerId}:{i}:{c}:{chunks}:{relB64}:{Convert.ToBase64String(buf, 0, n)}");
                    // 别一下子把管道、终端和网络缓冲塞满
                    if (++sent % 8 == 0) Thread.Sleep(5);
                }
            }
            End(true, $"{files.Count} file(s) sent.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ExtPull] 发送扩展文件失败: {ex.Message}");
            End(false, ex.Message);
        }
    }

    private static int ReadFull(Stream s, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
