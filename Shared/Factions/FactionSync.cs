using System;
using System.Collections.Generic;
using System.Linq;
using Hacknet;
using HarmonyLib;
using HNC.Pause;

namespace HNC.Factions;

/// <summary>
/// 阵营 rank（Faction.playerValue）全局同步：所有玩家（客户端和服务端主机）的同一个阵营共用一个值。
///
/// - 本机任何 addValue / 放弃合同扣分：立即在本机生效，同时把增量报给终端（FACTION_ADD）。
/// - 终端累加出权威总值，广播给所有人（FACTION_SET）。每台机器把本机值对齐到
///   "总值 + 自己还没被确认的增量"，所以两个人同时加分也会收敛到同一个值。
/// - 对齐时值变大走原版 addValue：阈值、CSEC 晋升、CustomFaction 动作（受 Scope 门控）在每台机器上照常触发；
///   这一过程中连带产生的加分不再上报（发起者那边已经报过）。值变小直接改字段。
/// - 公共剧情里的加分（不带 scope 的动作、任务函数——每个人的机器上都会各执行一次）只算一次：
///   上报时带上这件剧情事件的哈希（FlagSync.Context，各端相同），终端见过就不再累加，发起者随后对齐回总值。
///   私有剧情（带 scope）和引擎里的加分不带哈希，每次都算。
/// - 不经过 addValue / contractAbbandoned、直接改 playerValue 的代码（原版只有两处重置成 2）不会被同步。
/// 都在游戏主线程调用。
/// </summary>
internal static class FactionSync
{
    // ── 插件接上的钩子 ──
    public static Func<bool> IsOnline = () => false;
    public static Action<string> Send = _ => { };

    /// <summary>终端最近一次告诉我们的总值</summary>
    private static readonly Dictionary<string, int> _auth = new(StringComparer.Ordinal);

    /// <summary>本机已报出、终端还没确认的增量：请求 id → (阵营, 增量)</summary>
    private static readonly Dictionary<string, (string Id, int Delta, string Msg)> _unconfirmed = new(StringComparer.Ordinal);

    private static bool _dirty;
    private static bool _applying;
    private static object? _lastOs;
    private static int _seq;
    private static readonly string _session = Guid.NewGuid().ToString("N").Substring(0, 8);

    // ═══════════════════════════════════════════════ 本机变化 → 终端

    private static void Report(Faction f, int delta)
    {
        if (delta == 0 || _applying || string.IsNullOrEmpty(f.idName)) return;
        if (!HncPause.GameRunning() || !IsOnline()) return;
        // 只同步本机当前存档里的阵营对象
        var factions = Factions(OS.currentInstance);
        if (factions == null || !factions.TryGetValue(f.idName, out var mine) || mine != f) return;

        // 公共剧情里的加分：每个人的机器上都会各执行一次同一件事，带上事件哈希让终端只算一次
        var ctx = HNC.Flags.FlagSync.Context;
        string? evt = ctx.InStory && !ctx.Private && ctx.Key != null ? EventHash($"{ctx.Key}|{f.idName}|{delta}") : null;

        string req = $"{_session}.{++_seq}";
        string add = FactionProtocol.EncodeAdd(f.idName, delta, f.playerValue, req, evt);
        _unconfirmed[req] = (f.idName, delta, add);
        Send(add);
        Console.WriteLine($"[Faction] {f.idName} {(delta > 0 ? "+" : "")}{delta} → {f.playerValue}（已上报{(evt != null ? "，公共剧情" : "")}）");
    }

    /// <summary>
    /// 所有阵营的 addValue 最终都会调用基类 Faction.addValue。只在最外层统计
    /// （playerPassedValue 里再加分时，增量已经算在外层里）。
    /// </summary>
    [HarmonyPatch(typeof(Faction), nameof(Faction.addValue))]
    private static class AddValuePatch
    {
        [ThreadStatic] private static int _depth;

        private static void Prefix(Faction __instance, out int __state)
        {
            __state = __instance.playerValue;
            _depth++;
        }

        private static void Finalizer(Faction __instance, int __state, Exception? __exception)
        {
            _depth--;
            if (_depth == 0 && __exception == null) Report(__instance, __instance.playerValue - __state);
        }
    }

    /// <summary>放弃合同扣分（PlayerLosesValueOnAbandon），直接改字段，不经过 addValue</summary>
    [HarmonyPatch(typeof(Faction), nameof(Faction.contractAbbandoned))]
    private static class AbandonPatch
    {
        private static void Prefix(Faction __instance, out int __state) => __state = __instance.playerValue;

        private static void Postfix(Faction __instance, int __state) => Report(__instance, __instance.playerValue - __state);
    }

    // ═══════════════════════════════════════════════ 终端 → 本机

    public static bool TryHandle(string msg)
    {
        if (!msg.StartsWith(FactionProtocol.Prefix, StringComparison.Ordinal)) return false;

        if (FactionProtocol.TryDecodeSet(msg, out string id, out int total, out string req))
        {
            _unconfirmed.Remove(req);
            _auth[id] = total;
            _dirty = true;
        }
        else if (msg.StartsWith(FactionProtocol.All, StringComparison.Ordinal))
        {
            foreach (var kv in FactionProtocol.DecodeAll(msg)) _auth[kv.Key] = kv.Value;
            _dirty = true;
        }
        Update();
        return true;
    }

    /// <summary>每帧：游戏运行时把本机阵营值对齐到权威值（进游戏前收到的先存着，换了存档也重新对齐）</summary>
    public static void Update()
    {
        var os = OS.currentInstance;
        if (os != _lastOs)
        {
            _lastOs = os;
            _dirty = true;
        }
        if (!_dirty || _auth.Count == 0 || os == null || !HncPause.GameRunning()) return;

        var factions = Factions(os);
        if (factions == null) return;
        _dirty = false;

        foreach (var kv in _auth.ToList())
        {
            if (!factions.TryGetValue(kv.Key, out var f) || f == null) continue;
            int target = kv.Value + _unconfirmed.Values.Where(u => u.Id == kv.Key).Sum(u => u.Delta);
            int d = target - f.playerValue;
            if (d == 0) continue;

            _applying = true;
            try
            {
                if (d > 0) f.addValue(d, os);   // 阈值 / 晋升 / CustomFaction 动作照常触发
                else f.playerValue = target;
                Console.WriteLine($"[Faction] {kv.Key} 对齐到 {f.playerValue}（{(d > 0 ? "+" : "")}{d}）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Faction] 对齐 {kv.Key} 失败: {ex.Message}");
            }
            finally
            {
                _applying = false;
            }
        }
    }

    /// <summary>断线重连后：还没确认的增量重发一次（终端按请求 id 去重，不会算两次）</summary>
    public static void ResendUnconfirmed()
    {
        foreach (var u in _unconfirmed.Values.ToList()) Send(u.Msg);
    }

    /// <summary>进入大厅 / 退出扩展页时清空（终端会在加入时发 FACTION_ALL）</summary>
    public static void Reset()
    {
        _auth.Clear();
        _unconfirmed.Clear();
        _dirty = false;
    }

    private static string EventHash(string key)
    {
        using var sha = System.Security.Cryptography.SHA1.Create();
        return string.Concat(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(key)).Select(b => b.ToString("x2")));
    }

    /// <summary>os.allFactions.factions（AllFactions 是 internal，按名字取）</summary>
    private static Dictionary<string, Faction>? Factions(OS? os)
    {
        if (os == null) return null;
        try
        {
            return Traverse.Create(os).Field("allFactions").Field("factions").GetValue<Dictionary<string, Faction>>();
        }
        catch
        {
            return null;
        }
    }
}
