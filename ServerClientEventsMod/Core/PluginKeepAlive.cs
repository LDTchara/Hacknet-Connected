using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Hacknet;
using HarmonyLib;

namespace ServerClientEventsMod.Events;

/// <summary>
/// 让 HNC 的插件在整个进程里只加载一次、一直保持。
///
/// Pathfinder 对扩展 Plugins 目录里的插件：退出游戏（OS.quitGame）、离开扩展页面时卸载（Unload），
/// 再次进入扩展页面时把 dll 重新加载成一份新的程序集、重新执行 Load / PostLoad。这对 HNC 有两个问题：
///   1. 卸载会按程序集删掉 HNC 注册的命令（team、share、sendto…）、动作（ActivateCustomSeq…）和事件处理器，
///      而 HNC 的开局失败、退回大厅、回档等流程会退出游戏却不经过扩展页面，之后再开局时这些都没了；
///   2. 重新加载出的新程序集会把同一批 Harmony 补丁再打一遍（旧补丁没有被撤掉），叠在一起编出非法 IL，
///      插件加载失败（"Bad label content in ILGenerator"）。
/// 做法：HNC 的插件重写 Unload 为空操作（不走基类，Pathfinder 的卸载事件就不会触发）；
/// 再拦截 HacknetChainloader.LoadPlugin，已经加载过的 HNC 插件直接返回原来的实例，不执行新程序集的 Load。
/// 已加载的实例记在 AppDomain 里，所以不管是哪份程序集装的拦截，看到的都是同一份记录。
/// </summary>
public static class PluginKeepAlive
{
    private const string LiveKey = "HNC.PluginKeepAlive.Live";
    private const string PatchedKey = "HNC.PluginKeepAlive.Patched";
    private static readonly object Lock = new();

    private static Dictionary<string, object> Live
    {
        get
        {
            if (AppDomain.CurrentDomain.GetData(LiveKey) is Dictionary<string, object> d) return d;
            d = new Dictionary<string, object>(StringComparer.Ordinal);
            AppDomain.CurrentDomain.SetData(LiveKey, d);
            return d;
        }
    }

    /// <summary>在插件的 Load() 开头调用：记下这个实例，并（整个进程第一次时）装上 LoadPlugin 拦截。</summary>
    public static void Keep(HacknetPlugin plugin, string guid)
    {
        lock (Lock)
        {
            Live[guid] = plugin;
            if (AppDomain.CurrentDomain.GetData(PatchedKey) != null) return;

            var m = AccessTools.Method(typeof(HacknetChainloader), nameof(HacknetChainloader.LoadPlugin));
            if (m == null)
            {
                Console.WriteLine("[HNC] 找不到 HacknetChainloader.LoadPlugin：重新进入扩展时 HNC 插件会被重复加载");
                return;
            }
            try
            {
                new Harmony("HNC.PluginKeepAlive").Patch(m, prefix: new HarmonyMethod(typeof(PluginKeepAlive), nameof(LoadPluginPrefix)));
                AppDomain.CurrentDomain.SetData(PatchedKey, true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HNC] 安装插件保持失败：{ex.Message}");
            }
        }
    }

    private static bool LoadPluginPrefix(HacknetChainloader __instance, PluginInfo pluginInfo, ref HacknetPlugin __result)
    {
        string guid = pluginInfo?.Metadata?.GUID;
        if (guid == null) return true;
        object old;
        lock (Lock)
        {
            if (!Live.TryGetValue(guid, out old) || old is not HacknetPlugin) return true;
        }

        __result = (HacknetPlugin)old;
        // 和原方法一样记成扩展的临时插件：离开扩展时 Pathfinder 照常把它从插件表里移除（Unload 是空操作），
        // 下次进入时再走到这里，插件表不会出现重复的 GUID
        if (global::Hacknet.Settings.IsInExtensionMode)
        {
            try { Traverse.Create(__instance).Field("TemporaryPluginGUIDs").GetValue<List<string>>()?.Add(guid); }
            catch { /* 字段不存在：只是离开扩展时不会从插件表移除 */ }
        }
        Console.WriteLine($"[HNC] {guid} 已经加载过，沿用原来的实例（不重新执行 Load）");
        return false;
    }
}
