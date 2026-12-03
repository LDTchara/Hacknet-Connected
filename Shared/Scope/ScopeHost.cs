using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Hacknet;
using Hacknet.Mission;
using HarmonyLib;

namespace HNC.Scope;

/// <summary>
/// HncScope.Runtime 的实现（客户端、服务端主机共用；两边的 ScopeManager / 身份来源不同，用委托接上）。
/// 门控统一用插件自己的 ScopeGatePatches.ScopeGatePrefix，所以 mod 的对象和剧情对象走同一套判断。
/// </summary>
internal sealed class ScopeHost : IHncScopeRuntime
{
    // ── 插件接上的钩子 ──
    public Func<string> Role = () => "";
    public Func<IDictionary<string, string>> Slots = () => new Dictionary<string, string>();
    public Func<object, ScopeTag?> Get = _ => null;
    public Action<object, ScopeTag> Put = (_, _) => { };
    public Action<object> Remove = _ => { };

    private readonly Harmony _harmony;
    private readonly HarmonyMethod _gate;
    private readonly HashSet<MethodBase> _gated = new();

    public ScopeHost(Harmony harmony, MethodInfo gatePrefix)
    {
        _harmony = harmony;
        _gate = new HarmonyMethod(gatePrefix);
    }

    public string MyRole => (Role() ?? "").Trim().TrimEnd(';');

    public string? MySlot(string group) =>
        Slots().TryGetValue(group, out var slot) ? slot : null;

    public IDictionary<string, string> MySlots() =>
        new Dictionary<string, string>(Slots(), StringComparer.OrdinalIgnoreCase);

    public bool Allows(ScopeTag tag)
    {
        if (tag == null || tag.IsPublic) return true;
        if (tag.Group.Length == 0)
            return HNC.Scope.ScopeMatch.Has(tag.Players, MyRole);
        return HNC.Scope.ScopeMatch.Has(tag.Players, MySlot(tag.Group));
    }

    public void Register(object item, ScopeTag tag) => Put(item, tag);
    public ScopeTag? GetScope(object item) => Get(item);
    public void Unregister(object item) => Remove(item);

    public bool Gate(MethodBase method) => TryGate(_harmony, _gate, method, _gated, "mod");

    public int GateSubclasses(Type baseType, string methodName, Type[] parameterTypes) =>
        GateDeclaredIn(_harmony, _gate, baseType, methodName, parameterTypes, includeHacknet: true, _gated, "mod");

    // ═══════════════════════════════════════════════ 门控工具（插件自己的外部门控也用）

    /// <summary>
    /// 给一个方法加门控前置。跳过：静态 / 抽象方法、已经被这个前置补过的方法
    /// （HNC 自己已经门控的 Trigger / Check 不会被 mod 重复补）。
    /// </summary>
    internal static bool TryGate(Harmony harmony, HarmonyMethod gate, MethodBase m, HashSet<MethodBase>? seen, string who)
    {
        if (m == null || m.IsStatic || m.IsAbstract) return false;
        lock (GateLock)
        {
            if (seen != null && !seen.Add(m)) return true;
            var info = Harmony.GetPatchInfo(m);
            if (info != null && info.Prefixes.Any(p => p.PatchMethod == gate.method)) return true;
            try
            {
                harmony.Patch(m, prefix: gate);
                return true;
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;
                Console.WriteLine($"[Scope] 门控失败（{who}）{m.DeclaringType?.FullName}.{m.Name}: {inner.Message}");
                // 失败的前置可能已经登记在补丁表里，撤掉，免得别的 mod 补同一个方法时也跟着失败
                try { harmony.Unpatch(m, gate.method); } catch { }
                return false;
            }
        }
    }

    private static readonly object GateLock = new();

    /// <summary>
    /// baseType 的所有子类（含自己）上"自己声明、有方法体"的同名方法都加门控。
    /// includeHacknet = false 时跳过 Hacknet 本体（那部分在 PatchAll 时已由 TargetMethods 处理）。
    /// </summary>
    internal static int GateDeclaredIn(Harmony harmony, HarmonyMethod gate, Type baseType, string methodName,
        Type[] args, bool includeHacknet, HashSet<MethodBase>? seen, string who, Func<Type, bool>? skip = null)
    {
        var hacknetAsm = typeof(OS).Assembly;
        int count = 0;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm.IsDynamic || (!includeHacknet && asm == hacknetAsm)) continue;

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
            catch { continue; }

            foreach (var t in types)
            {
                if (t != baseType && !t.IsSubclassOf(baseType)) continue;
                if (skip != null && skip(t)) continue;
                // 只查这个类自己声明的：AccessTools.Method 在子类里找不到时会打 HarmonyX 警告再去父类找，
                // 而父类那个会在扫到父类时单独门控
                var m = t.GetMethod(methodName,
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, args, null);
                if (m == null || m.DeclaringType != t || m.IsAbstract) continue;
                if (TryGate(harmony, gate, m, seen, who)) count++;
            }
        }
        return count;
    }

    /// <summary>
    /// PostLoad 时调用：给 Hacknet 本体之外的程序集（Pathfinder、第三方 mod）补门控——
    /// SerializableCondition.Check、MisisonGoal.isComplete、SerializableAction.Trigger
    /// （自定义的非延时 PathfinderAction 只有这条路；DelayablePathfinderAction 已在 PatchAll 时补过）。
    /// </summary>
    internal static void PatchExternalGates(Harmony harmony, MethodInfo gatePrefix, string tag)
    {
        var gate = new HarmonyMethod(gatePrefix);
        int conds = GateDeclaredIn(harmony, gate, typeof(SerializableCondition), nameof(SerializableCondition.Check),
            new[] { typeof(object) }, false, null, tag, t => t == typeof(SerializableCondition));
        int goals = GateDeclaredIn(harmony, gate, typeof(MisisonGoal), "isComplete",
            new[] { typeof(List<string>) }, false, null, tag, t => t == typeof(MisisonGoal));
        int acts = GateDeclaredIn(harmony, gate, typeof(SerializableAction), nameof(SerializableAction.Trigger),
            new[] { typeof(object) }, false, null, tag, t => t == typeof(SerializableAction));
        Console.WriteLine($"[{tag}] 外部门控：Condition.Check x{conds}, Goal.isComplete x{goals}, Action.Trigger x{acts}");
    }
}
