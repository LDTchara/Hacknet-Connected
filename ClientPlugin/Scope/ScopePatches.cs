using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using System.Xml.Linq;
using Hacknet;
using Hacknet.Mission;
using HarmonyLib;
using Pathfinder.Action;
using Pathfinder.Replacements;
using Pathfinder.Util.XML;

namespace ClientPlugin;

/// <summary>
/// Scope 系统的 Harmony Patch 集合。
/// 覆盖原版 + PF 的四入口（反序列化/序列化/Trigger/Check）+ Goal 门控。
/// 自动由 ClientPluginMain.Load() → _harmony.PatchAll() 注册。
/// </summary>
[HarmonyPatch]
public static class ScopePatches
{
    // ═════════════════════════════════════════════════════════════
    // ① 反序列化入口：原版 + PF
    // ═════════════════════════════════════════════════════════════

    /// <summary>原版 Condition 反序列化 — 读 players/group 属性</summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SerializableCondition), nameof(SerializableCondition.Deserialize),
        new[] { typeof(XmlReader), typeof(Action<XmlReader, string>) })]
    public static void ConditionDeserializePrefix(XmlReader rdr)
    {
        _pendingCondScope = null;
        try
        {
            string players = null, group = null;
            if (rdr.MoveToAttribute("players"))
                players = rdr.ReadContentAsString();
            if (rdr.MoveToAttribute("group"))
                group = rdr.ReadContentAsString();
            rdr.MoveToElement();
            if (players != null)
                _pendingCondScope = new ScopeInfo { Players = players, Group = group ?? "" };
        }
        catch { }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SerializableCondition), nameof(SerializableCondition.Deserialize),
        new[] { typeof(XmlReader), typeof(Action<XmlReader, string>) })]
    public static void ConditionDeserializePostfix(ref SerializableCondition __result)
    {
        if (__result != null && _pendingCondScope != null)
            ScopeManager.Register(__result, _pendingCondScope);
        _pendingCondScope = null;
        SwapGatedOnConnect(ref __result);
    }

    [ThreadStatic] private static ScopeInfo _pendingCondScope;

    /// <summary>
    /// 带 scope 的原版 OnConnect 换成 HNC 的子类（在子类的 Check 里判断 scope）：
    /// SCOnConnect.Check 被 Pathfinder 用 ILManipulator 改写过，不能再打门控前置。见 Shared/Scope/GatedOnConnect.cs。
    /// </summary>
    private static void SwapGatedOnConnect(ref SerializableCondition cond)
    {
        if (cond == null || cond.GetType() != typeof(global::Hacknet.SCOnConnect)) return;
        var scope = ScopeManager.GetScope(cond);
        if (scope == null || scope.IsPublic) return;
        var gated = HNC.Scope.Gated.SCOnConnect.From((global::Hacknet.SCOnConnect)cond);
        ScopeManager.Register(gated, scope);
        cond = gated;
    }

    /// <summary>原版 Action 反序列化 — 读 players/group 属性（覆盖 SA* 全部类型）</summary>
    [HarmonyPrefix]
    [HarmonyPatch(typeof(SerializableAction), nameof(SerializableAction.Deserialize),
        new[] { typeof(XmlReader) })]
    public static void ActionDeserializePrefix(XmlReader rdr)
    {
        _pendingActionScope = null;
        try
        {
            string players = null, group = null;
            if (rdr.MoveToAttribute("players"))
                players = rdr.ReadContentAsString();
            if (rdr.MoveToAttribute("group"))
                group = rdr.ReadContentAsString();
            rdr.MoveToElement();
            if (players != null)
                _pendingActionScope = new ScopeInfo { Players = players, Group = group ?? "" };
        }
        catch { }
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SerializableAction), nameof(SerializableAction.Deserialize),
        new[] { typeof(XmlReader) })]
    public static void ActionDeserializePostfix(ref SerializableAction __result)
    {
        if (__result != null && _pendingActionScope != null)
            ScopeManager.Register(__result, _pendingActionScope);
        _pendingActionScope = null;
    }

    [ThreadStatic] private static ScopeInfo _pendingActionScope;

    /// <summary>PF ReadAction — 读 ElementInfo 属性</summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(ActionsLoader), nameof(ActionsLoader.ReadAction))]
    public static void ReadActionPostfix(ElementInfo actionInfo, ref SerializableAction __result)
    {
        if (__result == null) return;
        TryRegisterFromElementInfo(actionInfo, __result);
    }

    /// <summary>PF ReadCondition — 同上</summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(ActionsLoader), nameof(ActionsLoader.ReadCondition))]
    public static void ReadConditionPostfix(ElementInfo conditionInfo, ref SerializableCondition __result)
    {
        if (__result == null) return;
        TryRegisterFromElementInfo(conditionInfo, __result);
        SwapGatedOnConnect(ref __result);
    }

    /// <summary>PF LoadGoal — Goal 的 scope 注册</summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(MissionLoader), nameof(MissionLoader.LoadGoal))]
    public static void LoadGoalPostfix(ElementInfo info, ref MisisonGoal __result)
    {
        if (__result == null) return;
        TryRegisterFromElementInfo(info, __result);
    }

    // ═════════════════════════════════════════════════════════════
    // ② 序列化入口：原版 + PF（写回属性）
    // ═════════════════════════════════════════════════════════════

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SerializableAction), nameof(SerializableAction.GetSaveString))]
    public static void GetSaveStringPostfix(SerializableAction __instance, ref string __result)
    {
        var scope = ScopeManager.GetScope(__instance);
        if (scope == null || scope.IsPublic || __result == null) return;
        __result = HNC.Scope.ScopeXml.Insert(__result, scope.Players, scope.Group);
    }

    /// <summary>原版 Condition 存档写回 players/group（P0-3）</summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SerializableCondition), nameof(SerializableCondition.GetSaveString))]
    public static void ConditionGetSaveStringPostfix(SerializableCondition __instance, ref string __result)
    {
        var scope = ScopeManager.GetScope(__instance);
        if (scope == null || scope.IsPublic || __result == null) return;
        __result = HNC.Scope.ScopeXml.Insert(__result, scope.Players, scope.Group);
    }

    [HarmonyPostfix]
    [HarmonyPatch(typeof(PathfinderAction), nameof(PathfinderAction.GetSaveElement))]
    public static void GetSaveElementPostfix(PathfinderAction __instance, ref XElement __result)
    {
        var scope = ScopeManager.GetScope(__instance);
        if (scope == null || scope.IsPublic) return;
        __result.SetAttributeValue("players", scope.Players);
        __result.SetAttributeValue("group", scope.Group);
    }

    /// <summary>PF Condition 存档写回 players/group（P0-2）</summary>
    [HarmonyPostfix]
    [HarmonyPatch(typeof(PathfinderCondition), nameof(PathfinderCondition.GetSaveElement))]
    public static void ConditionGetSaveElementPostfix(PathfinderCondition __instance, ref XElement __result)
    {
        var scope = ScopeManager.GetScope(__instance);
        if (scope == null || scope.IsPublic || __result == null) return;
        __result.SetAttributeValue("players", scope.Players);
        __result.SetAttributeValue("group", scope.Group);
    }

    // ═════════════════════════════════════════════════════════════
    // 共享状态（ScopeGatePatches.ScopeGatePrefix 也会访问）
    // ═════════════════════════════════════════════════════════════

    /// <summary>
    /// 当前客户端在其 Private 组中的身份映射。
    /// Key = group name (如 "mission1-private")
    /// Value = 该玩家被分配的 Player name (如 "1")
    /// 在支线任务的角色选择阶段由 UI 代码填充。
    /// </summary>
    public static readonly Dictionary<string, string> MyPrivateIdentities =
        new(StringComparer.OrdinalIgnoreCase);

    // ═════════════════════════════════════════════════════════════
    // 工具方法
    // ═════════════════════════════════════════════════════════════

    private static void TryRegisterFromElementInfo(ElementInfo info, object item)
    {
        if (!info.Attributes.TryGetValue("players", out var players)) return;
        info.Attributes.TryGetValue("group", out var group);
        ScopeManager.Register(item, new ScopeInfo { Players = players, Group = group ?? "" });
    }
}

/// <summary>
/// Pathfinder 写存档时，挂着的条件动作集里的原版动作 / 条件走 SaveWriter（类型名当标签、公开字段当属性），
/// 不经过 GetSaveString，players / group 会丢：读档后这些私有剧情变成所有人都执行。在这里写回。
/// 单独一个补丁类：万一某个 Pathfinder 版本没有这两个方法，只跳过这里。
/// </summary>
[HarmonyPatch]
public static class ScopeSaveWriterPatches
{
    [HarmonyPostfix]
    [HarmonyPatch(typeof(SaveWriter), nameof(SaveWriter.GetActionSaveElement))]
    public static void ActionPostfix(SerializableAction action, XElement __result) => Write(action, __result);

    [HarmonyPostfix]
    [HarmonyPatch(typeof(SaveWriter), nameof(SaveWriter.GetConditionSaveElement))]
    public static void ConditionPostfix(SerializableCondition cond, XElement __result) => Write(cond, __result);

    private static void Write(object item, XElement e)
    {
        if (item == null || e == null) return;
        var scope = ScopeManager.GetScope(item);
        if (scope == null || scope.IsPublic) return;
        e.SetAttributeValue("players", scope.Players);
        e.SetAttributeValue("group", scope.Group);
    }
}

/// <summary>
/// 批量门控：自动枚举所有 SA*.Trigger(object) / SC*.Check(object) /
/// MisisonGoal.isComplete(List&lt;string&gt;) 并统一在 ScopeGatePrefix 中做 scope 匹配。
///
/// 不再用 Harmony 的 TargetMethods 约定：由 Load 调用 Apply() 逐个方法打，见 Apply 的说明。
/// </summary>
internal static class ScopeGatePatches
{
    /// <summary>
    /// Load 时调用：逐个方法打门控前置。不用 Harmony 的 TargetMethods 约定一次性打，
    /// 因为一组里只要有一个方法和别的补丁冲突（"Bad label content in ILGenerator"），整组都打不上。
    /// 打不上的跳过并记下方法名，再把这条前置撤掉，免得它留在补丁表里拖累别的 mod 补同一个方法。
    /// </summary>
    internal static void Apply(Harmony harmony)
    {
        var prefix = typeof(ScopeGatePatches).GetMethod(nameof(ScopeGatePrefix), BindingFlags.Public | BindingFlags.Static)!;
        var gate = new HarmonyMethod(prefix);
        int ok = 0, failed = 0;
        // SCOnConnect.Check 不补（和 Pathfinder 的 IL 改写冲突），带 scope 的 OnConnect 换成子类，见 SwapGatedOnConnect
        foreach (var m in GateTargets().Where(m => m != null && m.DeclaringType != typeof(global::Hacknet.SCOnConnect)).Distinct())
        {
            try
            {
                harmony.Patch(m, prefix: gate);
                ok++;
            }
            catch (Exception ex)
            {
                failed++;
                var inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;
                Console.WriteLine($"[ScopeGate] {m.DeclaringType?.FullName}.{m.Name} 打不上门控，已跳过（这个类型的 scope 不生效）：{inner.Message}");
                try { harmony.Unpatch(m, prefix); } catch { }
            }
        }
        Console.WriteLine($"[ScopeGate] 门控 {ok} 个方法" + (failed > 0 ? $"，{failed} 个打不上" : ""));
    }

    /// <summary>枚举所有需要门控的 Trigger/Check/Goal 方法。</summary>
    private static IEnumerable<MethodBase> GateTargets()
    {
        // SA* Trigger(object)
        foreach (var m in EnumerateConcreteMethods<SerializableAction>(
            nameof(SerializableAction.Trigger), typeof(object)))
            yield return m;

        // SC* Check(object)
        foreach (var m in EnumerateConcreteMethods<SerializableCondition>(
            nameof(SerializableCondition.Check), typeof(object)))
            yield return m;

        // PF DelayablePathfinderAction.Trigger(object) — sealed override
        var dpaMethod = AccessTools.Method(typeof(DelayablePathfinderAction),
            nameof(SerializableAction.Trigger), new[] { typeof(object) });
        if (dpaMethod != null) yield return dpaMethod;

        // 所有 MisisonGoal.isComplete(List<string>)
        foreach (var m in EnumerateConcreteMethods<MisisonGoal>(
            "isComplete", typeof(List<string>)))
            yield return m;
        yield return AccessTools.Method(typeof(MisisonGoal),
            "isComplete", new[] { typeof(List<string>) });
    }

    private static IEnumerable<MethodBase> EnumerateConcreteMethods<T>(string name, params Type[] args)
    {
        var baseType = typeof(T);
        foreach (var t in baseType.Assembly.GetTypes())
        {
            if (!t.IsSubclassOf(baseType) || t.IsAbstract) continue;
            var m = AccessTools.Method(t, name, args);
            if (m != null && m.DeclaringType == t)
                yield return m;
        }
    }

    /// <summary>
    /// P0-1 / P1-7：对 Hacknet.dll 之外的程序集（PathfinderAPI、第三方扩展）里
    /// SerializableCondition.Check、MisisonGoal.isComplete、SerializableAction.Trigger 的实现补门控
    /// （实现在 Shared/Scope/ScopeHost.cs，服务端共用）。
    /// Apply() 在 Load 时执行，那时其它插件可能还没加载，
    /// 所以这里必须在 PostLoad（所有插件 Load 完毕）之后手动补丁。
    /// </summary>
    internal static void PatchExternalGates(Harmony harmony) =>
        HNC.Scope.ScopeHost.PatchExternalGates(harmony, typeof(ScopeGatePatches).GetMethod(
            nameof(ScopeGatePrefix), BindingFlags.Public | BindingFlags.Static)!, "ScopeGate");

    // 同一 (类型, players, group, 结果) 只打一次日志，避免 Condition 每帧 Check 刷屏
    private static readonly HashSet<string> _logged = new();

    public static bool ScopeGatePrefix(object __instance)
    {
        var scope = ScopeManager.GetScope(__instance);
        if (scope == null || scope.IsPublic)
            return true; // 默认全局 → 放行

        bool allow = Evaluate(scope);

        string key = $"{__instance.GetType().Name}|{scope.Players}|{scope.Group}|{allow}";
        if (_logged.Add(key))
            Console.WriteLine($"[ScopeGate] {__instance.GetType().Name} players=\"{scope.Players}\" group=\"{scope.Group}\" " +
                              $"我={ClientPluginMain.SelectPlayerConfig ?? "(空)"} → {(allow ? "放行" : "拦截")}");
        return allow;
    }

    private static bool Evaluate(ScopeInfo scope)
    {
        // 当前客户的 Globle 身份
        string myGloble = ClientPluginMain.SelectPlayerConfig ?? "";

        if (string.IsNullOrEmpty(scope.Group))
        {
            // 无 group → 用 Globle 身份匹配 (players="p1")
            return HNC.Scope.ScopeMatch.Has(scope.Players, myGloble);
        }

        // 有 group → 检查私有身份映射 (group="m1" players="1")
        if (ScopePatches.MyPrivateIdentities.TryGetValue(scope.Group, out var myName))
            return HNC.Scope.ScopeMatch.Has(scope.Players, myName);

        return false; // 不匹配 → 跳过
    }
}
