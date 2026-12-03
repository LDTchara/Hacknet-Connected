using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Hacknet.Extensions;
using HNC.Integrity;

namespace ClientPlugin;

/// <summary>
/// 扩展文件和服务端不一致时，从服务端拉取（客户端这一侧）：
/// 1. 校验不通过后列出要下载的文件（不同、缺少）和要移走的文件（多出）；
/// 2. 玩家确认（dll / exe 单独标出）后发 EXT_PULL，服务端分块发回，先写到 OnlineSaves/ExtPull/；
/// 3. 收齐后：扩展目录里的原文件和多余文件移到 OnlineSaves/ExtBackup/{时间}/，新文件放进去；
/// 4. 没换代码文件就自动重新校验；换了 dll 要重启游戏才会加载新代码。
/// 都在游戏主线程调用。
/// </summary>
internal static class ClientExtPull
{
    public enum PullState { Idle, Confirming, Waiting, Receiving, Done, Failed }

    public static PullState Current { get; private set; } = PullState.Idle;

    /// <summary>要从服务端下载的（服务端清单里的小写路径）</summary>
    public static readonly List<string> Download = new();

    /// <summary>要移到备份里的本机多余文件</summary>
    public static readonly List<string> Remove = new();

    public static string Message { get; private set; } = "";
    public static bool NeedsRestart { get; private set; }
    public static int FileCount { get; private set; }
    public static int FilesDone { get; private set; }
    public static long TotalBytes { get; private set; }
    public static long ReceivedBytes { get; private set; }

    public static bool HasExecutables => Download.Any(IntegrityProtocol.IsExecutable);
    public static bool CanPull => Download.Count + Remove.Count > 0;

    private static string _tempDir = "";
    private static readonly Dictionary<int, (string Rel, string Temp, int Chunks, bool Complete)> _files = new();

    /// <summary>校验不通过时（ClientExtCheck 调用）：记下要处理的文件</summary>
    public static void Prepare(List<string> changed, List<string> missing, List<string> extra)
    {
        Current = PullState.Idle;
        Message = "";
        NeedsRestart = false;
        _files.Clear();
        Download.Clear();
        Download.AddRange(changed);
        Download.AddRange(missing);
        Remove.Clear();
        Remove.AddRange(extra);
    }

    public static void AskConfirm()
    {
        if (CanPull) Current = PullState.Confirming;
    }

    public static void Cancel() => Current = PullState.Idle;

    public static void Start()
    {
        if (!ClientNetworkManager.IsConnected)
        {
            Fail("Not connected to the server. Press Check Again first, then download.");
            return;
        }
        try
        {
            _tempDir = Path.Combine(OnlineSaves.Dir, "ExtPull");
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
            Directory.CreateDirectory(_tempDir);
        }
        catch (Exception ex)
        {
            Fail("Cannot create the download folder: " + ex.Message);
            return;
        }
        _files.Clear();
        FileCount = Download.Count;
        FilesDone = 0;
        TotalBytes = ReceivedBytes = 0;
        Message = "";

        if (Download.Count == 0) { Finish(); return; }   // 只需要移走多余文件
        Current = PullState.Waiting;
        ClientNetworkManager.Send(IntegrityProtocol.Pull + IntegrityProtocol.ToB64(string.Join("\n", Download)));
        Console.WriteLine($"[ExtPull] 请求从服务端下载 {Download.Count} 个文件");
    }

    /// <summary>ClientExtCheck.TryHandle 先交给这里</summary>
    public static bool TryHandle(string msg)
    {
        if (msg.StartsWith(IntegrityProtocol.PullBegin, StringComparison.Ordinal))
        {
            var p = msg.Substring(IntegrityProtocol.PullBegin.Length).Split(':');
            if (p.Length >= 2 && int.TryParse(p[0], out int n) && long.TryParse(p[1], out long total))
            {
                FileCount = n;
                TotalBytes = total;
            }
            if (Current == PullState.Waiting) Current = PullState.Receiving;
            return true;
        }
        if (msg.StartsWith(IntegrityProtocol.File, StringComparison.Ordinal))
        {
            if (Current == PullState.Waiting || Current == PullState.Receiving) OnChunk(msg.Substring(IntegrityProtocol.File.Length));
            return true;
        }
        if (msg.StartsWith(IntegrityProtocol.PullEnd, StringComparison.Ordinal))
        {
            var p = msg.Substring(IntegrityProtocol.PullEnd.Length).Split(new[] { ':' }, 2);
            string text = p.Length > 1 ? IntegrityProtocol.FromB64(p[1]) : "";
            if (Current != PullState.Waiting && Current != PullState.Receiving) return true;
            if (p[0] == "1") Finish();
            else Fail("The server could not send the files: " + text);
            return true;
        }
        return false;
    }

    private static void OnChunk(string rest)
    {
        // {文件序号}:{块序号}:{块数}:{b64 路径}:{b64 数据}
        var p = rest.Split(':');
        if (p.Length < 5 || !int.TryParse(p[0], out int idx) || !int.TryParse(p[1], out int c) || !int.TryParse(p[2], out int chunks)) return;
        try
        {
            if (!_files.TryGetValue(idx, out var f))
            {
                string rel = IntegrityProtocol.FromB64(p[3]);
                f = (rel, Path.Combine(_tempDir, idx + ".part"), chunks, false);
                File.WriteAllBytes(f.Temp, new byte[0]);
            }
            byte[] data = p[4].Length > 0 ? Convert.FromBase64String(p[4]) : new byte[0];
            using (var fs = new FileStream(f.Temp, FileMode.Append, FileAccess.Write))
                fs.Write(data, 0, data.Length);
            ReceivedBytes += data.Length;
            if (c == chunks - 1)
            {
                f.Complete = true;
                FilesDone++;
            }
            _files[idx] = f;
            Current = PullState.Receiving;
        }
        catch (Exception ex)
        {
            Fail("Failed to write a downloaded file: " + ex.Message);
        }
    }

    /// <summary>收齐：原文件和多余文件移到备份，新文件放进扩展目录</summary>
    private static void Finish()
    {
        string ext = ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        if (ext.Length == 0) { Fail("No active extension folder."); return; }
        string root = Path.GetFullPath(ext).TrimEnd('\\', '/');
        string backup = Path.Combine(OnlineSaves.Dir, "ExtBackup", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        int placed = 0, movedOut = 0;
        var problems = new List<string>();

        string? Target(string rel)
        {
            if (!IntegrityProtocol.IsSafeRelative(rel)) return null;
            string full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        void ToBackup(string full, string rel)
        {
            string dst = Path.Combine(backup, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Move(full, dst);
        }

        foreach (var f in _files.Values)
        {
            string? dest = Target(f.Rel);
            if (dest == null) { problems.Add("unsafe path " + f.Rel); continue; }
            if (!f.Complete) { problems.Add("incomplete " + f.Rel); continue; }
            try
            {
                if (File.Exists(dest)) ToBackup(dest, f.Rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Move(f.Temp, dest);
                placed++;
                if (IntegrityProtocol.IsExecutable(f.Rel)) NeedsRestart = true;
            }
            catch (Exception ex)
            {
                problems.Add($"{f.Rel}: {ex.Message}");
            }
        }
        foreach (var rel in Remove)
        {
            string? full = Target(rel);
            if (full == null || !File.Exists(full)) continue;
            try { ToBackup(full, rel); movedOut++; }
            catch (Exception ex) { problems.Add($"{rel}: {ex.Message}"); }
        }

        Console.WriteLine($"[ExtPull] 已放入 {placed} 个文件，移走 {movedOut} 个多余文件，备份在 {backup}" +
                          (problems.Count > 0 ? $"；{problems.Count} 个问题：{string.Join("; ", problems)}" : ""));
        Current = PullState.Done;
        Message = $"Updated {placed} file(s), moved {movedOut} extra file(s) out. Old files: {backup}" +
                  (problems.Count > 0 ? $"  ({problems.Count} problem(s), see the log)" : "");
        if (NeedsRestart)
            Message += "  Code files (dll / exe) were replaced: restart Hacknet before joining.";
        else
            ClientLobby.Retry();   // 重新校验并加入
    }

    private static void Fail(string why)
    {
        Current = PullState.Failed;
        Message = why;
        Console.WriteLine("[ExtPull] " + why);
    }
}
