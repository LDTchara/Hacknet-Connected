using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Hacknet;
using ClientPlugin.Listing;
using HarmonyLib;

namespace ClientPlugin;

/// <summary>
/// 存档版本戳：解决"进程重启后终端那份存档更旧、把本地进度覆盖掉"。
///
/// 每份存档带 (版本号, 内容哈希)：
/// - 本机：每次存档写完、内容变了，版本号 +1，记在 OnlineSaves/Stamps/{服务器}_{账户}.txt。
/// - 上传：等 Hacknet 的后台保存线程写完再读文件（以前调完 saveGame() 立刻读，常常读到上一次的存档），
///   并带上版本戳。冷却期内的保存不再丢掉，冷却结束后补传。
/// - 登录：终端回 HAS_SAVE:{版本}:{哈希}。内容相同 → 什么都不做；本地版本更新 → 保留本地并上传；
///   否则用终端那份，本地戳改成终端的版本。
/// 戳文件和本地存档内容对不上（比如手动替换过存档文件）时不信任它，按终端为准。
/// </summary>
internal static class SaveStamps
{
    public readonly struct Stamp
    {
        public readonly long Version;
        public readonly string Sha;

        public Stamp(long version, string sha)
        {
            Version = version;
            Sha = sha ?? "";
        }

        public override string ToString() => $"v{Version} {(Sha.Length >= 8 ? Sha.Substring(0, 8) : Sha)}";

        public string Encode() => $"{Version}:{Sha}";

        public static Stamp? Decode(string s)
        {
            var p = (s ?? "").Trim().Split(':');
            return p.Length >= 2 && long.TryParse(p[0], out long v) ? new Stamp(v, p[1]) : null;
        }
    }

    /// <summary>终端在 HAS_SAVE 里报的版本戳（旧终端只发 HAS_SAVE 时为 null）</summary>
    public static volatile string? ServerStampRaw;
    public static Stamp? ServerStamp => ServerStampRaw == null ? null : Stamp.Decode(ServerStampRaw);

    private const double UploadCooldownSeconds = 10;

    private static DateTime? _savedAt;        // 最近一次保存事件的时间（等它写完再处理）
    private static DateTime _lastUpload = DateTime.MinValue;
    private static string _lastUploadedSha = "";
    private static int _uploadSeq;

    private static readonly AccessTools.FieldRef<OS, bool>? SaveInProgress =
        AccessTools.Field(typeof(OS), "SaveInProgress") != null ? AccessTools.FieldRefAccess<OS, bool>("SaveInProgress") : null;

    // ═══════════════════════════════════════════════ 本地戳文件

    private static string? StampPath()
    {
        var server = ClientPluginMain.SelectedServer;
        var account = ClientPluginMain.SelectedAccount;
        if (server == null || account == null) return null;
        string key = $"{server.LocalID}_{account.Name}";
        foreach (char c in Path.GetInvalidFileNameChars()) key = key.Replace(c, '_');
        return Path.Combine(ClientProfileStorage.StorageDir, "Stamps", key + ".txt");
    }

    public static Stamp? Local()
    {
        try
        {
            string? p = StampPath();
            return p != null && File.Exists(p) ? Stamp.Decode(File.ReadAllText(p)) : null;
        }
        catch
        {
            return null;
        }
    }

    public static void SetLocal(Stamp s)
    {
        try
        {
            string? p = StampPath();
            if (p == null) return;
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            File.WriteAllText(p, s.Encode());
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SaveStamp] 写戳文件失败: {ex.Message}");
        }
    }

    public static string Hash(byte[] data)
    {
        using var sha = SHA1.Create();
        return string.Concat(sha.ComputeHash(data).Select(b => b.ToString("x2")));
    }

    /// <summary>本地存档内容变了就把版本号 +1（内容没变保持原样）。返回当前戳。</summary>
    private static Stamp Touch(byte[] data)
    {
        string h = Hash(data);
        var cur = Local();
        if (cur is { } c && c.Sha == h) return c;
        var next = new Stamp((cur?.Version ?? 0) + 1, h);
        SetLocal(next);
        return next;
    }

    // ═══════════════════════════════════════════════ 游戏中：保存 → 上传

    /// <summary>OnSaveGame（Pathfinder SaveEvent，此时文件还没写完）：记下时间，Update 里等写完再处理</summary>
    public static void OnSaved() => _savedAt = DateTime.UtcNow;

    /// <summary>终端要求上传（SAVE_REQUIRED）：存一次档，写完后立即上传（不等冷却）</summary>
    public static void RequestUpload()
    {
        _lastUpload = DateTime.MinValue;
        OS.currentInstance?.saveGame();
        OnSaved();
    }

    /// <summary>马上同步存一次档并记版本戳（退回大厅前调用）：重新加入时本地这份更新，不会被终端的旧存档覆盖</summary>
    public static void SaveNow()
    {
        var os = OS.currentInstance;
        if (os == null || !HNC.Pause.HncPause.GameRunning() || string.IsNullOrEmpty(os.SaveGameUserName)) return;
        try
        {
            os.threadedSaveExecute(true);
            var data = ReadSave(os.SaveGameUserName);
            if (data != null && data.Length > 0) Touch(data);
            _savedAt = null;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SaveStamp] 存档失败: {ex.Message}");
        }
    }

    /// <summary>每帧（游戏主线程）</summary>
    public static void Update()
    {
        if (_savedAt == null) return;
        var now = DateTime.UtcNow;
        if ((now - _savedAt.Value).TotalSeconds < 1) return;

        var os = OS.currentInstance;
        if (os == null || string.IsNullOrEmpty(os.SaveGameUserName))
        {
            _savedAt = null;
            return;
        }
        if (SaveInProgress != null && SaveInProgress(os)) return;   // 后台线程还在写

        bool online = ClientNetworkManager.IsConnected && ClientLobby.InSession;
        // 冷却中：先不处理，冷却结束后再来（不丢）
        if (online && (now - _lastUpload).TotalSeconds < UploadCooldownSeconds) return;
        _savedAt = null;

        byte[]? data = ReadSave(os.SaveGameUserName);
        if (data == null || data.Length == 0) return;
        var stamp = Touch(data);

        if (!online || stamp.Sha == _lastUploadedSha) return;
        string username = os.SaveUserAccountName ?? os.SaveGameUserName.Replace("save_", "").Replace(".xml", "");
        Upload(data, username, stamp);
    }

    public static byte[]? ReadSave(string filePath)
    {
        try
        {
            using var stream = SaveFileHelper.GetReadStream(filePath);
            if (stream == null) return null;
            var mem = new MemoryStream();
            stream.CopyTo(mem);
            return mem.ToArray();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SaveStamp] 读取存档失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>上传一份本地存档（内容变了先把版本号 +1）</summary>
    public static void UploadLocal(byte[] data, string username) => Upload(data, username, Touch(data));

    /// <summary>分块上传，带版本戳（终端按连接身份存，username 只作日志）</summary>
    public static void Upload(byte[] data, string username, Stamp stamp)
    {
        var b64 = Convert.ToBase64String(data);
        int chunkSize = 60000;
        int total = (b64.Length + chunkSize - 1) / chunkSize;
        int seq = EventForwarderClient.GetNextUploadSeq();
        for (int i = 0; i < total; i++)
        {
            int start = i * chunkSize;
            int len = Math.Min(chunkSize, b64.Length - start);
            ClientNetworkManager.Send($"SAVE_DATA_CHUNK:{i}:{total}:{seq}:{username}:{b64.Substring(start, len)}");
        }
        ClientNetworkManager.Send($"SAVE_DATA_DONE:{total}:{seq}:{stamp.Encode()}");
        _lastUpload = DateTime.UtcNow;
        _lastUploadedSha = stamp.Sha;
        Console.WriteLine($"[SaveStamp] 已上传存档 {stamp}（{data.Length} 字节, {total} 块）");
    }

    /// <summary>
    /// 放弃旧存档、按阶段预设开新游戏：版本号接着终端 / 本地里较大的那个往上走，
    /// 这样新游戏的第一次上传不会被终端当成"比已有版本旧"而拒收。
    /// </summary>
    public static void StartOver()
    {
        long v = Math.Max(ServerStamp?.Version ?? 0, Local()?.Version ?? 0);
        SetLocal(new Stamp(v, ""));
        Console.WriteLine($"[SaveStamp] 重新开局，版本号从 v{v} 往上");
    }

    // ═══════════════════════════════════════════════ 登录：终端那份 vs 本地

    /// <summary>
    /// GameLauncher 写入终端存档之前调用。返回 true = 保留本地存档，不要覆盖
    /// （内容相同，或本地版本更新——这种情况会顺便把本地这份传上去）。
    /// 返回 false 时调用方写入终端存档，并且这里已经把本地戳改成终端的版本。
    /// </summary>
    public static bool KeepLocalInsteadOf(string filePath, byte[] serverData)
    {
        string serverSha = Hash(serverData);
        var server = ServerStamp ?? new Stamp(0, serverSha);

        // 从快照回档：必须用终端这份，不比新旧
        if (ServerStampRaw?.EndsWith(":force", StringComparison.Ordinal) == true)
        {
            SetLocal(new Stamp(server.Version, serverSha));
            Console.WriteLine($"[SaveStamp] 终端要求使用快照存档 {server}，覆盖本地");
            return false;
        }
        byte[]? local = SaveFileHelper.SaveExists(filePath) ? ReadSave(filePath) : null;

        if (local != null && local.Length > 0)
        {
            string localSha = Hash(local);
            if (localSha == serverSha)
            {
                SetLocal(new Stamp(Math.Max(server.Version, Local()?.Version ?? 0), localSha));
                Console.WriteLine($"[SaveStamp] 本地存档和终端相同（{server}），不覆盖");
                return true;
            }

            // 戳文件必须和本地存档内容对得上才可信
            if (Local() is { } mine && mine.Sha == localSha && mine.Version > server.Version)
            {
                Console.WriteLine($"[SaveStamp] 本地存档更新（本地 {mine} > 终端 {server}），保留本地并上传");
                string user = ClientPluginMain.SelectedAccount?.GameUsername ?? "unknown";
                _ = Task.Run(() =>
                {
                    try { Upload(local, user, mine); }
                    catch (Exception ex) { Console.WriteLine($"[SaveStamp] 上传本地存档失败: {ex.Message}"); }
                });
                return true;
            }
        }

        string before = Local()?.ToString() ?? "无";
        SetLocal(new Stamp(server.Version, serverSha));
        Console.WriteLine($"[SaveStamp] 使用终端存档 {server}" + (local != null ? $"（本地戳 {before}）" : ""));
        return false;
    }
}
