using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Hacknet;
using Hacknet.Daemons.Helpers;
using HarmonyLib;
using HNC.Chat;
using HNC.Pause;
using Microsoft.Xna.Framework;

namespace HNC.IrcChat;

/// <summary>
/// 有人在 IRC / DHS 里 @ 你（或 @everyone）时，地图上那个节点闪白并放出一圈外扩的环，
/// n 条消息放 n 次（隔一小段时间一圈）。效果和原版邮件 LINK 按钮发现节点时相同。
///
/// 别的玩家发的消息由 HNC.Sync 直接改日志文件，不走 AddLog / LogAdded，所以定期比较日志内容找新增的条目。
/// 自己发的、附件和公告不算；没发现的节点不放（免得暴露）。
/// 进入游戏后的前 10 秒只记基准：这时同步会补上离线期间的旧消息，不算新消息。
/// 都在游戏主线程。
/// </summary>
internal static class MentionRings
{
    private const long ScanMs = 500, RingMs = 400, SettleMs = 10_000;
    private const int MaxQueued = 20;

    private sealed class Seen
    {
        public string Data = "";
    }

    private static readonly FieldInfo? LogFile = AccessTools.Field(typeof(IRCSystem), "ActiveLogFile");
    private static readonly string[] EntryDelimiter = { "\n#" };
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static ConditionalWeakTable<IRCSystem, Seen> _seen = new();
    private static readonly Dictionary<Computer, int> _queue = new();
    private static object? _os;
    private static long _startedAt, _lastScan, _lastRing;
    private static bool _errorLogged;

    /// <summary>每帧</summary>
    public static void Update()
    {
        var os = OS.currentInstance;
        if (os == null || LogFile == null || !HncPause.GameRunning() || HncPause.IsPaused) return;
        long now = Clock.ElapsedMilliseconds;
        if (!ReferenceEquals(os, _os))
        {
            _os = os;
            _startedAt = now;
            _seen = new ConditionalWeakTable<IRCSystem, Seen>();
            _queue.Clear();
        }

        try
        {
            if (now - _lastScan >= ScanMs)
            {
                _lastScan = now;
                Scan(os, settle: now - _startedAt < SettleMs);
            }
            if (_queue.Count > 0 && now - _lastRing >= RingMs)
            {
                _lastRing = now;
                Ring(os);
            }
        }
        catch (Exception ex)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            Console.WriteLine($"[IrcChat] 提及提示失败: {ex}");
        }
    }

    private static void Scan(OS os, bool settle)
    {
        var map = os.netMap;
        if (map?.nodes == null) return;
        string me = os.defaultUser.name ?? "";

        for (int i = 0; i < map.nodes.Count; i++)
        {
            var comp = map.nodes[i];
            if (comp?.daemons == null) continue;
            foreach (var sys in IrcLocator.SystemsOn(comp))
            {
                string data = (LogFile!.GetValue(sys) as FileEntry)?.data ?? "";
                if (!_seen.TryGetValue(sys, out var seen))
                {
                    _seen.Add(sys, new Seen { Data = data });
                    continue;
                }
                if (seen.Data == data) continue;
                string old = seen.Data;
                seen.Data = data;
                if (settle || !map.visibleNodes.Contains(i)) continue;

                int n = NewEntries(old, data).Count(e => IsMention(e, me));
                if (n > 0) _queue[comp] = Math.Min(MaxQueued, (_queue.TryGetValue(comp, out int q) ? q : 0) + n);
            }
        }
    }

    /// <summary>新增的条目。两个人同时发时同步会换掉整份日志（顺序可能变），所以按条目比，不按末尾比。</summary>
    private static IEnumerable<string> NewEntries(string old, string data)
    {
        var known = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var e in Split(old)) known[e] = (known.TryGetValue(e, out int c) ? c : 0) + 1;
        foreach (var e in Split(data))
        {
            if (known.TryGetValue(e, out int c) && c > 0) known[e] = c - 1;
            else yield return e;
        }
    }

    private static string[] Split(string data) =>
        data.Length <= 1 ? Array.Empty<string>() : data.Substring(1).Split(EntryDelimiter, StringSplitOptions.RemoveEmptyEntries);

    private static bool IsMention(string raw, string me)
    {
        var e = IRCSystem.IRCLogEntry.DeserializeSafe(raw);
        if (string.IsNullOrEmpty(e.Message) || string.IsNullOrEmpty(e.Author)) return false;
        if (e.Author.Equals(me, StringComparison.OrdinalIgnoreCase)) return false;
        if (e.Message.StartsWith(Attachments.Prefix, StringComparison.Ordinal) || e.Message.StartsWith("!ANNOUNCEMENT!", StringComparison.Ordinal)) return false;
        return Mentions.IsMentioned(e.Message, me);
    }

    /// <summary>每个有未提示消息的节点放一圈</summary>
    private static void Ring(OS os)
    {
        foreach (var comp in _queue.Keys.ToList())
        {
            if (--_queue[comp] <= 0) _queue.Remove(comp);
            comp.highlightFlashTime = 1f;
            SFX.addCircle(comp.getScreenSpacePosition(), Color.White, 32f);
        }
    }
}
