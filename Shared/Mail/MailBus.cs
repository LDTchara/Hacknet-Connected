using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Hacknet;

namespace HNC.Mail;

/// <summary>
/// 玩家写的邮件（客户端和服务端主机共用）：地址解析、投递、邮件格式。
///
/// 发件人 = 当前登录的邮箱账户：{账户}@{邮件服务器名}。玩家可以登录任何账户（包括 NPC 的）发信，
/// 收件人看到的就是那个账户；终端另外按连接身份记下真正是谁发的（只写日志）。
///
/// 地址的写法（多个用逗号或分号分开）：
///   名字               玩家邮箱（jmail）上：先找玩家，再找本服务器账户；其它服务器上：先找本服务器账户，再找玩家
///   名字@jmail         玩家，或玩家邮箱上的账户
///   名字@服务器名       那台邮件服务器上的账户（当前服务器，或地图上已发现的）
/// 发给玩家的走终端，投到他自己的 jmail；发给账户的直接投进那台服务器的收件箱
/// （NPC 邮件服务器由 HNC.Sync 同步给所有人），并照常触发 MailResponder。
/// </summary>
internal static class MailBus
{
    public const int MaxSubject = 80;
    public const int MaxBody = 2000;
    private const string Delimiter = "@*&^#%@)_!_)*#^@!&*)(#^&";   // 原版邮件字段的分隔符（后面还有一个换行）

    // ── 宿主钩子 ──

    /// <summary>本机玩家 id（主机为 0）</summary>
    public static Func<int> MyId = () => 0;

    /// <summary>在线的其他玩家（id, 游戏内名字）</summary>
    public static Func<List<(int Id, string Name)>> Players = () => new();

    /// <summary>发给玩家：(收件人 id, 主题, 正文, 发件人, 附件) → 错误文字，null = 已提交</summary>
    public static Func<int, string, string, string, List<string>, string?> SendToPlayer = (_, _, _, _, _) => "未联机";

    internal sealed class Target
    {
        public string Address = "";
        public int? PlayerId;
        public MailServer? Server;
        public string Account = "";
    }

    // ═══════════════════════════════════════════════ 地址

    public static MailServer? ServerOf(Computer? c) => c?.getDaemon(typeof(MailServer)) as MailServer;

    private static bool IsPlayerMailbox(OS os, Computer? c) => c != null && ReferenceEquals(os.netMap?.mailServer, c);

    private static bool HasAccount(MailServer? m, string account) =>
        m?.accounts?.folders?.Any(f => f != null && f.name.Equals(account, StringComparison.Ordinal) && f.folders.Count > 0) == true;

    /// <summary>账户的真实大小写（输入不区分大小写）</summary>
    private static string? FindAccount(MailServer? m, string account) =>
        m?.accounts?.folders?.FirstOrDefault(f => f != null && f.name.Equals(account, StringComparison.OrdinalIgnoreCase) && f.folders.Count > 0)?.name;

    public static string[] SplitAddresses(string to) =>
        (to ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(a => a.Trim()).Where(a => a.Length > 0).ToArray();

    public static Target? Resolve(OS os, MailServer here, string address, out string? error)
    {
        error = null;
        string user = address, server = "";
        int at = address.LastIndexOf('@');
        if (at > 0)
        {
            user = address.Substring(0, at).Trim();
            server = address.Substring(at + 1).Trim();
        }
        if (user.Length == 0) { error = $"Invalid address: {address}"; return null; }

        MailServer? target = here;
        if (server.Length > 0)
        {
            target = FindServer(os, here, server);
            if (target == null) { error = $"Unknown mail server: {server}"; return null; }
        }

        bool playerBox = IsPlayerMailbox(os, target!.comp);
        int? pid = PlayerByName(user);
        if (playerBox && pid != null) return new Target { Address = address, PlayerId = pid };

        string? account = FindAccount(target, user);
        if (account != null) return new Target { Address = address, Server = target, Account = account };

        if (server.Length == 0 && pid != null) return new Target { Address = address, PlayerId = pid };
        error = $"No such account: {address}";
        return null;
    }

    private static int? PlayerByName(string name)
    {
        foreach (var p in Players())
            if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return p.Id;
        return null;
    }

    /// <summary>按名字 / idName 找邮件服务器：当前这台，或地图上已发现的</summary>
    private static MailServer? FindServer(OS os, MailServer here, string name)
    {
        if (Matches(here.comp, name)) return here;
        var box = os.netMap?.mailServer;
        if (box != null && (name.Equals("jmail", StringComparison.OrdinalIgnoreCase) || Matches(box, name))) return ServerOf(box);
        foreach (var c in VisibleNodes(os))
            if (Matches(c, name) && ServerOf(c) is { } m) return m;
        return null;
    }

    private static bool Matches(Computer? c, string name) =>
        c != null && (string.Equals(c.name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(c.idName, name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<Computer> VisibleNodes(OS os)
    {
        var map = os.netMap;
        if (map?.nodes == null || map.visibleNodes == null) yield break;
        foreach (int i in map.visibleNodes.ToArray())
            if (i >= 0 && i < map.nodes.Count && map.nodes[i] != null) yield return map.nodes[i];
    }

    /// <summary>
    /// 收件人补全：在线玩家、本服务器上已知的账户（不列出没发现的，免得剧透；手动输入仍然可以）、
    /// 以及输入 @ 之后已发现的邮件服务器。prefix = 正在输入的那一段。
    /// </summary>
    public static List<string> Suggest(OS os, MailServer here, string prefix, int max)
    {
        var list = new List<string>();
        int at = prefix.LastIndexOf('@');
        if (at > 0)
        {
            string user = prefix.Substring(0, at), part = prefix.Substring(at + 1);
            var servers = new List<string> { here.comp.name };
            if (os.netMap?.mailServer != null) servers.Add(os.netMap.mailServer.name);
            servers.AddRange(VisibleNodes(os).Where(c => ServerOf(c) != null).Select(c => c.name));
            list.AddRange(servers.Distinct().Where(s => s.StartsWith(part, StringComparison.OrdinalIgnoreCase)).Select(s => $"{user}@{s}"));
        }
        else
        {
            bool box = IsPlayerMailbox(os, here.comp);
            string suffix = box ? "" : "@" + (os.netMap?.mailServer?.name ?? "jmail");
            list.AddRange(Players().Where(p => p.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(p => p.Name + suffix));
            list.AddRange(here.comp.users.Where(u => (u.known || u.name == here.user.name) && HasAccount(here, u.name) &&
                                                     u.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(u => u.name));
        }
        return list.Distinct().Where(s => s != prefix).Take(max).ToList();
    }

    // ═══════════════════════════════════════════════ 发送

    /// <summary>
    /// 发送。返回错误文字（什么都没发）或 null。先把所有收件人都解析好，有一个不对就一封都不发；
    /// 开始发之后某个人失败不影响其他人，失败的放进 failed（地址, 原因），调用方只需重发这些。
    /// 发件箱（sent）里留一份，只记发成功的收件人。
    /// </summary>
    public static string? Send(OS os, MailServer here, string to, string subject, string body, List<string> attachments,
        out List<(string Address, string Why)> failed, out int sent)
    {
        failed = new List<(string, string)>();
        sent = 0;
        subject = (subject ?? "").Trim();
        if (subject.Length == 0) return "Subject is empty.";
        if (subject.Length > MaxSubject) return $"Subject is too long (max {MaxSubject}).";
        if (string.IsNullOrWhiteSpace(body) && attachments.Count == 0) return "The message is empty.";
        if (body.Length > MaxBody) return $"Message is too long (max {MaxBody}).";

        var addresses = SplitAddresses(to);
        if (addresses.Length == 0) return "No recipient.";
        var targets = new List<Target>();
        foreach (var a in addresses)
        {
            var t = Resolve(os, here, a, out string? error);
            if (t == null) return error;
            // 同一个人写了两遍（名字 和 名字@jmail）只发一封
            if (!targets.Any(x => x.PlayerId == t.PlayerId && ReferenceEquals(x.Server, t.Server) && x.Account == t.Account)) targets.Add(t);
        }

        string from = $"{here.user.name}@{here.comp.name}";
        var done = new List<string>();
        foreach (var t in targets)
        {
            string? err = null;
            try
            {
                if (t.PlayerId is int pid) err = SendToPlayer(pid, subject, body, from, attachments);
                else Deliver(t.Server!, Build(subject, body, from, attachments), t.Account);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }
            if (err != null) failed.Add((t.Address, err));
            else done.Add(t.Address);
        }
        sent = done.Count;
        if (sent == 0) return $"{failed[0].Address}: {failed[0].Why}";

        try
        {
            string copy = Build(subject, $"To: {string.Join(", ", done)}\n\n{body}", from, attachments);
            var sentFolder = here.userFolder?.searchForFolder("sent");
            sentFolder?.files.Add(new FileEntry(copy, UniqueName(sentFolder, MailServer.getSubject(copy), null)));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Mail] 保存已发送副本失败: {ex.Message}");
        }
        return null;
    }

    /// <summary>投进一个账户的收件箱（照常触发 MailResponder），并保证文件名唯一</summary>
    public static void Deliver(MailServer server, string mail, string account)
    {
        server.addMail(mail, account);
        var inbox = server.accounts.folders.FirstOrDefault(f => f != null && f.name.Equals(account))?.folders[0];
        if (inbox == null || inbox.files.Count == 0) return;
        var file = inbox.files[0];
        // 会同步的邮件服务器：两台机器可能同时投同主题的信，文件名总是带上投递者和时间；玩家自己的邮箱不同步，重名才加
        string name = file.name;
        if (!IsPlayerMailbox(OS.currentInstance!, server.comp)) name += $"#{MyId()}.{DateTime.UtcNow.Ticks % 10_000_000_000L}";
        file.name = UniqueName(inbox, name, file);
    }

    /// <summary>
    /// 原版用主题当邮件的文件名，而 HNC.Sync 按文件名认文件：同主题的两封会互相覆盖，所以要唯一。
    /// 斜杠也换掉（同步层会转义，但 cat / rm 等命令会把它当成路径）。
    /// </summary>
    private static string UniqueName(Folder folder, string name, FileEntry? self)
    {
        name = name.Replace('/', '_').Replace('\\', '_');
        if (name.Length == 0) name = "mail";
        string result = name;
        for (int i = 2; folder.files.Any(f => f != null && !ReferenceEquals(f, self) && f.name == result); i++) result = $"{name}#{i}.{MyId()}";
        return result;
    }

    /// <summary>拼成原版邮件（去掉字段分隔符，附件只留原版认识的 link / account），本机写的和收到的都走这里</summary>
    public static string Build(string subject, string body, string from, List<string>? attachments)
    {
        var att = (attachments ?? new List<string>()).Select(CleanAttachment).Where(a => a != null).Select(a => a!).ToList();
        string s = Strip(subject), b = Strip(body), f = Strip(from);
        return att.Count > 0 ? MailServer.generateEmail(s, b, f, att) : MailServer.generateEmail(s, b, f);
    }

    private static string Strip(string? s) => (s ?? "").Replace(Delimiter, "").Replace("\r", "");

    /// <summary>聊天附件 "!ATTACHMENT:link#%#…" → 邮件附件 "link#%#…"；字段数不对的丢弃（原版按下标读，会越界崩溃）</summary>
    private static string? CleanAttachment(string a)
    {
        a = Strip(a).Replace("\n", "");
        if (a.StartsWith(HNC.Chat.Attachments.Prefix, StringComparison.Ordinal)) a = a.Substring(HNC.Chat.Attachments.Prefix.Length);
        var f = a.Split(new[] { "#%#" }, StringSplitOptions.RemoveEmptyEntries);
        bool ok = (f.Length == 3 && f[0] == "link") || (f.Length == 5 && f[0] == "account");
        return ok ? a : null;
    }

    // ── 传输编码 ──

    public static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));

    public static string Un64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }

    public static string PackAttachments(List<string>? list) => B64(string.Join("\n", list ?? new List<string>()));

    public static List<string> UnpackAttachments(string b64) =>
        Un64(b64).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
}
