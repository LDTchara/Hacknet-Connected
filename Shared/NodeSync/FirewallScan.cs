using System;
using System.Collections.Generic;
using System.Linq;
using Hacknet;
using HarmonyLib;

namespace HNC.NodeSync;

/// <summary>请求由主机裁决。获准后执行原版动画，输出结束才释放该轮分析。</summary>
[HarmonyPatch(typeof(Firewall), nameof(Firewall.writeAnalyzePass))]
internal static class FirewallScan
{
    public static Func<bool> Online = () => false;
    public static Action<string, string, int> Send = (_, _, _) => { };

    private static readonly Dictionary<string, (int Ticket, Computer Node)> Pending = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, (int Ticket, Computer Node)> Active = new(StringComparer.Ordinal);
    private static int _nextTicket;
    private static bool _granted;

    private static bool Prefix(object __0, object __1)
    {
        if (__0 is not OS os || __1 is not Computer node) return true;
        if (_granted || !Online() || node.firewallAnalysisInProgress ||
            !SharedNodeConfig.Get().TryGetValue(node.idName, out var flags) || !flags.Firewall)
            return true;

        string id = node.idName;
        if (Pending.ContainsKey(id))
        {
            WriteWait(os);
            return false;
        }

        int ticket = ++_nextTicket;
        Pending[id] = (ticket, node);
        Send(id, "A", ticket);
        return false;
    }

    public static void Answer(string id, int ticket, bool allowed)
    {
        if (!Pending.TryGetValue(id, out var request) || request.Ticket != ticket)
        {
            if (allowed && (!Active.TryGetValue(id, out var current) || current.Ticket != ticket))
                Send(id, "D", ticket);
            return;
        }

        Pending.Remove(id);
        var os = OS.currentInstance;
        if (!allowed)
        {
            if (os != null) WriteWait(os);
            return;
        }

        var node = request.Node;
        if (os == null || os.connectedComp != node || node.firewall == null || node.firewall.solved)
        {
            Send(id, "D", ticket);
            return;
        }

        _granted = true;
        try
        {
            node.firewall.writeAnalyzePass(os, node);
        }
        finally
        {
            _granted = false;
            if (node.firewallAnalysisInProgress) Active[id] = request;
            else Send(id, "D", ticket);
        }
    }

    public static void Update()
    {
        foreach (var entry in Active.ToArray())
        {
            if (entry.Value.Node.firewallAnalysisInProgress) continue;
            Active.Remove(entry.Key);
            Send(entry.Key, "D", entry.Value.Ticket);
        }
    }

    public static void Reset()
    {
        Pending.Clear();
        Active.Clear();
    }

    private static void WriteWait(OS os) => os.write("-" + LocaleTerms.Loc("Analysis already in Progress") + "-");
}
