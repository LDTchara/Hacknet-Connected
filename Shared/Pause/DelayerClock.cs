using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Hacknet;
using HarmonyLib;

namespace HNC.Pause;

/// <summary>
/// 让 Hacknet 的 ActionDelayer 在暂停期间也"停表"。
///
/// ActionDelayer 按真实时间（DateTime.Now）判断到期：Wait(秒) 会生成一个闭包条件 x.Time >= 到期时间。
/// 暂停时 Game1.Update 被跳过、Pump 不执行，但真实时间照走，恢复后所有在暂停期间到期的动作会一起触发。
///
/// 做法：暂停开始时记下时间；恢复时把 os.delayer 里所有还没触发的条件闭包中的 DateTime 字段
/// 往后挪"暂停了多久"。DelayableActionSystem / FastDelayableActionSystem 按游戏帧时间走，暂停时本来就停着，不用管。
/// ActionDelayer 是 internal，全部按名字反射。
/// </summary>
internal static class DelayerClock
{
    private static DateTime? _frozenAt;
    private static object? _frozenOs;

    /// <summary>每帧（Game1.Update 前置补丁里）调用：paused = 本帧闸门是否关闭</summary>
    public static void Track(bool paused)
    {
        var os = OS.currentInstance;
        if (paused)
        {
            if (_frozenAt == null || _frozenOs != os)
            {
                _frozenAt = DateTime.Now;
                _frozenOs = os;
            }
            return;
        }

        if (_frozenAt == null) return;
        var d = DateTime.Now - _frozenAt.Value;
        bool sameGame = _frozenOs == os && os != null;
        _frozenAt = null;
        _frozenOs = null;
        if (sameGame && d > TimeSpan.Zero) Shift(os!, d);
    }

    private static void Shift(OS os, TimeSpan d)
    {
        try
        {
            var delayer = AccessTools.Field(typeof(OS), "delayer")?.GetValue(os);
            if (delayer == null) return;

            var seen = new HashSet<object>(RefEq.Instance);
            int shifted = 0;
            foreach (var listName in new[] { "pairs", "nextPairs" })
            {
                if (AccessTools.Field(delayer.GetType(), listName)?.GetValue(delayer) is not IList list) continue;
                foreach (var pair in list)
                {
                    if (pair == null) continue;
                    var cond = AccessTools.Field(pair.GetType(), "Condition")?.GetValue(pair) as Delegate;
                    var target = cond?.Target;
                    if (target == null || !seen.Add(target)) continue;   // 同一个闭包只挪一次

                    foreach (var f in target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (f.FieldType != typeof(DateTime) || f.IsInitOnly) continue;
                        var t = (DateTime)f.GetValue(target);
                        if (t == DateTime.MinValue || t == DateTime.MaxValue) continue;
                        f.SetValue(target, t + d);
                        shifted++;
                    }
                }
            }
            if (shifted > 0)
                Console.WriteLine($"[Pause] 延时动作顺延 {d.TotalSeconds:0.0} 秒（{shifted} 个）");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Pause] 顺延延时动作失败: {ex.Message}");
        }
    }

    private sealed class RefEq : IEqualityComparer<object>
    {
        public static readonly RefEq Instance = new();
        public new bool Equals(object? x, object? y) => ReferenceEquals(x, y);
        public int GetHashCode(object obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
