using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace HNC.Sequencer;

// Sequencer 协议：终端、ServerPlugin、ClientPlugin 共用。纯 C#。
// seq = Sequencer 名字：空串 = ExtensionInfo 里的默认 Sequencer，否则 = 自定义 Sequencer（Sequencer/{名字}.xml）。
//
// ── 效果广播 ──
//   SEQ_FIRE:{b64 启动动作文件}:{b64 发起者}:{b64 seq}      玩家 → 终端 → 其他所有人（不回发起者）
//
// ── 组等待（配置了 Group 时） ──
//   SEQ_JOIN:{b64 seq}:{b64 我的角色}:{b64 需要的角色,逗号分隔}   点 ACTIVATE：第一个人建立等待、成为发起者
//   SEQ_LEAVE:{b64 seq}                                        等待中关掉了 Sequencer
//   SEQ_GO:{b64 seq}                                           发起者点 START（人齐）；终端转给所有人，就位的人同时启动
//   SEQ_SESSION:{b64 seq}:{发起者id}:{b64 发起者名}:{b64 需要的角色}:{b64 已就位 角色=名字;…}:{0|1 已开始}
//   SEQ_END:{b64 seq}                                          等待 / 运行结束（解散、全员完成）
//   SEQ_DONE:{b64 seq}                                         本机完成（CompleteCustomSeq）
//
// ── 快照与回档 ──
//   SEQ_SNAP_TAKE:{id}                                         终端 → 所有人：存档并交快照（全员暂停中）
//   SEQ_SNAP_CHUNK:{id}:{序号}:{总数}:{b64 片段}  SEQ_SNAP_DONE:{id}   客户端 → 终端；主机只发 DONE（自己存在本地）
//   SEQ_ASK_RESTORE:{b64 掉线的人}                             终端 → 主机：有人在 Sequencer 进行中意外退出
//   SEQ_RESTORE_REQ                                            主机 → 终端：从快照回档
//   SEQ_RESTORE                                                终端 → 所有人：回档，退回准备大厅

internal sealed class SeqSessionView
{
    public string Seq = "";
    public int LeaderPid = -1;
    public string LeaderName = "";
    public List<string> Required = new();
    /// <summary>已就位：角色 → 名字</summary>
    public Dictionary<string, string> Present = new(StringComparer.OrdinalIgnoreCase);
    public bool Started;

    public bool AllPresent => Required.All(r => Present.ContainsKey(r));
}

internal static class SequencerProtocol
{
    public const string Prefix = "SEQ_";
    public const string Fire = "SEQ_FIRE:";
    public const string Join = "SEQ_JOIN:";
    public const string Leave = "SEQ_LEAVE:";
    public const string Go = "SEQ_GO:";
    public const string Session = "SEQ_SESSION:";
    public const string End = "SEQ_END:";
    public const string Done = "SEQ_DONE:";
    public const string SnapTake = "SEQ_SNAP_TAKE:";
    public const string SnapChunk = "SEQ_SNAP_CHUNK:";
    public const string SnapDone = "SEQ_SNAP_DONE:";
    public const string AskRestore = "SEQ_ASK_RESTORE:";
    public const string RestoreReq = "SEQ_RESTORE_REQ";
    public const string Restore = "SEQ_RESTORE";

    public const int ChunkSize = 50000;

    public static string ToB64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));

    public static string FromB64(string s)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(s)); }
        catch { return ""; }
    }

    public static List<string> SplitRoles(string csv) =>
        (csv ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                   .Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    // ── 效果广播 ──

    public static string EncodeFire(string actionsFile, string who, string seq) =>
        $"{Fire}{ToB64(actionsFile)}:{ToB64(who)}:{ToB64(seq)}";

    public static bool TryDecodeFire(string msg, out string actionsFile, out string who, out string seq)
    {
        actionsFile = who = seq = "";
        if (!msg.StartsWith(Fire, StringComparison.Ordinal)) return false;
        var p = msg.Substring(Fire.Length).Split(':');
        actionsFile = FromB64(p[0]);
        who = p.Length > 1 ? FromB64(p[1]) : "";
        seq = p.Length > 2 ? FromB64(p[2]) : "";
        return actionsFile.Length > 0;
    }

    // ── 组等待 ──

    public static string EncodeJoin(string seq, string role, IEnumerable<string> required) =>
        $"{Join}{ToB64(seq)}:{ToB64(role)}:{ToB64(string.Join(",", required))}";

    /// <summary>只带 seq 名的消息（LEAVE / GO / END / DONE）</summary>
    public static string EncodeSeq(string prefix, string seq) => prefix + ToB64(seq);

    public static string DecodeSeq(string msg, string prefix) => FromB64(msg.Substring(prefix.Length));

    public static string EncodeSession(SeqSessionView s) =>
        $"{Session}{ToB64(s.Seq)}:{s.LeaderPid}:{ToB64(s.LeaderName)}:{ToB64(string.Join(",", s.Required))}:" +
        $"{ToB64(string.Join(";", s.Present.Select(kv => $"{kv.Key}={kv.Value}")))}:{(s.Started ? 1 : 0)}";

    public static SeqSessionView? DecodeSession(string msg)
    {
        if (!msg.StartsWith(Session, StringComparison.Ordinal)) return null;
        var p = msg.Substring(Session.Length).Split(':');
        if (p.Length < 6 || !int.TryParse(p[1], out int leader)) return null;
        var v = new SeqSessionView
        {
            Seq = FromB64(p[0]),
            LeaderPid = leader,
            LeaderName = FromB64(p[2]),
            Required = SplitRoles(FromB64(p[3])),
            Started = p[5] == "1"
        };
        foreach (var pair in FromB64(p[4]).Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0) v.Present[pair.Substring(0, eq)] = pair.Substring(eq + 1);
        }
        return v;
    }

    // ── 快照 ──

    public static List<string> EncodeSnapChunks(string id, byte[] data)
    {
        string b64 = Convert.ToBase64String(data);
        int total = Math.Max(1, (b64.Length + ChunkSize - 1) / ChunkSize);
        var list = new List<string>(total + 1);
        for (int i = 0; i < total; i++)
        {
            int start = i * ChunkSize;
            int len = Math.Max(0, Math.Min(ChunkSize, b64.Length - start));
            list.Add($"{SnapChunk}{id}:{i}:{total}:{b64.Substring(start, len)}");
        }
        list.Add(SnapDone + id);
        return list;
    }
}
