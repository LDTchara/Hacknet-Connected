using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace ServerClientEventsMod.Events;

/// <summary>
/// 每个程序集只 PatchAll 一次。
///
/// 正常部署时 ServerPlugin / ClientPlugin 和 ServerClientEventsMod 是各自独立的 dll，
/// 各自 PatchAll 自己的程序集，互不影响。
/// 但"单 dll 合并构建"（-p:SingleDll=true）把它们编译进同一个程序集，
/// 两个插件的 Load() 都会 PatchAll 同一个程序集——不拦一下，每个补丁都会被打两遍。
///
/// 和 Harmony.PatchAll 做的事一样（逐个补丁类处理），但每个类单独 try：
/// 一个补丁和别的 mod 冲突时只跳过这一个并打印出类名，整个插件照常加载。
/// </summary>
public static class HarmonyPatchOnce
{
    private static readonly HashSet<Assembly> Done = new();

    /// <returns>true = 这次真的打了补丁；false = 该程序集已经打过，跳过。</returns>
    public static bool PatchAll(Harmony harmony, Assembly assembly)
    {
        lock (Done)
        {
            if (!Done.Add(assembly)) return false;
        }

        int failed = 0;
        foreach (var type in AccessTools.GetTypesFromAssembly(assembly))
        {
            try
            {
                harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception ex)
            {
                failed++;
                var inner = ex;
                while (inner.InnerException != null) inner = inner.InnerException;
                Console.WriteLine($"[HNC] 补丁 {type.FullName} 打不上，已跳过（这部分功能不可用）：{inner.GetType().Name}: {inner.Message}");
                Console.WriteLine($"[HNC]   目标：{DescribeTargets(type)}");
            }
        }
        if (failed > 0)
            Console.WriteLine($"[HNC] {assembly.GetName().Name}：{failed} 个补丁类打不上。多半是和别的 mod 补了同一个方法，把上面的类名发给开发者。");
        return true;
    }

    /// <summary>补丁类上 [HarmonyPatch] 写的目标（类型.方法），方便定位冲突</summary>
    private static string DescribeTargets(Type type)
    {
        var parts = new List<string>();
        try
        {
            foreach (var m in new[] { (MemberInfo)type }.Concat(type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)))
            foreach (var a in m.GetCustomAttributes(typeof(HarmonyPatch), false))
            {
                var info = ((HarmonyPatch)a).info;
                if (info.declaringType != null || info.methodName != null)
                    parts.Add($"{info.declaringType?.Name ?? "?"}.{info.methodName ?? "?"}");
            }
        }
        catch { }
        return parts.Count > 0 ? string.Join(", ", parts) : "（TargetMethods 动态指定）";
    }
}
