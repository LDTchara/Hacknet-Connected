using System;
using System.Reflection;
using System.Xml.Linq;
using Hacknet;
using HarmonyLib;
using Pathfinder.Replacements;

namespace HNC.NodeSync;

/// <summary>将共享的 PortHack 授权映射为当前连接上的本机管理员权限。</summary>
internal static class SharedPortHack
{
    public static Action<string> Report = _ => { };

    private static Computer? _borrowed;
    private static string? _originalAdmin;
    private static string? _localIp;

    public static void Apply(OS os, bool granted)
    {
        var node = os.connectedComp;
        if (_borrowed != null && (!granted || _borrowed != node || _borrowed.adminIP != _localIp))
            Clear();

        string? localIp = os.thisComputer?.ip;
        if (!granted || node == null || string.IsNullOrEmpty(localIp) || node.adminIP == localIp)
            return;

        _borrowed = node;
        _originalAdmin = node.adminIP;
        _localIp = localIp;
        node.adminIP = localIp;
    }

    public static void Clear()
    {
        if (_borrowed != null && _borrowed.adminIP == _localIp)
            _borrowed.adminIP = _originalAdmin!;
        Forget();
    }

    private static void Forget()
    {
        _borrowed = null;
        _originalAdmin = null;
        _localIp = null;
    }

    public static void KeepLocalAdmin(Computer node)
    {
        if (_borrowed == node && node.adminIP == _localIp) Forget();
    }

    [HarmonyPatch(typeof(Computer), nameof(Computer.giveAdmin))]
    private static class NativeAdminGrant
    {
        private static void Postfix(Computer __instance) => KeepLocalAdmin(__instance);
    }

    [HarmonyPatch(typeof(SaveWriter), nameof(SaveWriter.GetNodeSaveElement))]
    private static class SaveOriginalAdmin
    {
        private static void Postfix(Computer node, XElement __result)
        {
            if (_borrowed == node && node.adminIP == _localIp)
                __result.Element("security")?.SetAttributeValue("adminIP", _originalAdmin);
        }
    }

    [HarmonyPatch]
    private static class PortHackCompleted
    {
        private static readonly Type? Exe = AccessTools.TypeByName("Hacknet.PortHackExe");
        private static readonly FieldInfo? TargetIp = Exe == null ? null : AccessTools.Field(Exe, "targetIP");

        private static bool Prepare() => TargetIp != null && AccessTools.Method(Exe, "Completed") != null;

        private static MethodBase TargetMethod() => AccessTools.Method(Exe, "Completed");

        private static void Postfix(object __instance)
        {
            var os = OS.currentInstance;
            var localIp = os?.thisComputer?.ip;
            if (string.IsNullOrEmpty(localIp) || TargetIp?.GetValue(__instance) is not string ip)
                return;
            var node = Programs.getComputer(os, ip);
            if (node != null && node.adminIP == localIp && SharedNodeConfig.Get().ContainsKey(node.idName))
                Report(node.idName);
        }
    }
}
