using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Hacknet;
using Hacknet.Extensions;
using HarmonyLib;

namespace HNC.Sequencer;

/// <summary>配置里的一个值（可带 scope：players / group，players 可以写多个角色）</summary>
internal sealed class SeqEntry
{
    public string Players = "";
    public string Group = "";
    public string Value = "";
    public bool Scoped => Players.Length > 0 && !Players.Equals("PUBLIC", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 一份 Sequencer 定义：Name 为空 = ExtensionInfo.xml 里的默认 Sequencer，否则 = Sequencer/{Name}.xml。
/// Fields 的 key：Target / Flag / Actions / Spin。Group = 需要一起启动的角色（空 = 不需要组等待）。
/// </summary>
internal sealed class SeqDef
{
    public string Name = "";
    public string File = "";
    public readonly Dictionary<string, List<SeqEntry>> Fields = new();
    public List<string> Group = new();
    public bool AnyScoped => Fields.Values.Any(l => l.Any(e => e.Scoped));
}

/// <summary>一份定义对本机的取值</summary>
internal sealed class SeqResolved
{
    public string Name = "";
    /// <summary>false = TargetID 全都带 scope 且没有一份是本机的：这个 Sequencer 不属于本机</summary>
    public bool Mine = true;
    public string? Target;
    public string? Flag;
    public string? Actions;
    public float Spin = 17f;
    public List<string> Group = new();
}

/// <summary>
/// Sequencer 配置：
/// - 默认：ExtensionInfo.xml 的 SequencerTargetID / SequencerFlagRequiredForStart / ActionsToRunOnSequencerStart /
///   SequencerSpinUpTime（都可以按玩家写多份），以及 &lt;SequencerGroup players="p1,p2"/&gt;（也认 &lt;Group&gt;）。
/// - 自定义：扩展根/Sequencer/{名字}.xml，根元素随意（建议 &lt;CustomSequencer&gt;），子元素
///   TargetID / FlagRequired / ActionsOnStart / SpinUpTime / Group（也认 ExtensionInfo 的元素名）。
///   玩家本机有 flag CustomSeq_{名字} 时可用（由动作 &lt;ActivateCustomSeq Name="…"/&gt; 加）。
/// 写进 ActiveExtensionInfo 前总是先还原它的原值，几份配置不会互相串。
/// </summary>
internal static class SequencerConfig
{
    public const string FlagPrefix = "CustomSeq_";
    public const string ActivatedSuffix = "_Activated";

    private static readonly Dictionary<string, string[]> DefaultNames = new()
    {
        ["Target"] = new[] { "SequencerTargetID" },
        ["Flag"] = new[] { "SequencerFlagRequiredForStart" },
        ["Actions"] = new[] { "ActionsToRunOnSequencerStart" },
        ["Spin"] = new[] { "SequencerSpinUpTime" },
    };

    private static readonly Dictionary<string, string[]> CustomNames = new()
    {
        ["Target"] = new[] { "TargetID", "SequencerTargetID" },
        ["Flag"] = new[] { "FlagRequired", "SequencerFlagRequiredForStart" },
        ["Actions"] = new[] { "ActionsOnStart", "ActionsToRunOnSequencerStart" },
        ["Spin"] = new[] { "SpinUpTime", "SequencerSpinUpTime" },
    };

    private static readonly Dictionary<string, SeqDef?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private static string _cacheFolder = "";

    private static string Folder => ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";

    public static string CustomFile(string name) => Path.Combine(Folder, "Sequencer", name + ".xml");

    public static bool CustomExists(string name) => name.Length > 0 && Folder.Length > 0 && System.IO.File.Exists(CustomFile(name));

    /// <summary>读一份定义（按扩展目录缓存）；自定义的文件不存在返回 null</summary>
    public static SeqDef? Load(string name)
    {
        if (Folder != _cacheFolder) { _cache.Clear(); _cacheFolder = Folder; }
        if (_cache.TryGetValue(name, out var cached)) return cached;

        bool custom = name.Length > 0;
        string file = custom ? CustomFile(name) : Path.Combine(Folder, "ExtensionInfo.xml");
        SeqDef? def = null;
        if (Folder.Length > 0 && System.IO.File.Exists(file))
        {
            def = new SeqDef { Name = name, File = file };
            try
            {
                var root = XDocument.Load(file).Root;
                if (root != null)
                {
                    foreach (var kv in custom ? CustomNames : DefaultNames)
                        def.Fields[kv.Key] = root.Elements().Where(e => kv.Value.Contains(e.Name.LocalName)).Select(e => new SeqEntry
                        {
                            Players = ((string?)e.Attribute("players") ?? "").Trim(),
                            Group = ((string?)e.Attribute("group") ?? "").Trim(),
                            Value = e.Value.Trim()
                        }).ToList();
                    var g = root.Elements().FirstOrDefault(e => e.Name.LocalName is "SequencerGroup" or "Group");
                    if (g != null) def.Group = SequencerProtocol.SplitRoles((string?)g.Attribute("players") ?? "");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sequencer] 读取 {file} 失败: {ex.Message}");
            }
        }
        _cache[name] = def;
        return def;
    }

    // ═══════════════════════════════════════════════ 本机取值

    private static bool Matches(SeqEntry e)
    {
        if (!e.Scoped) return true;
        return e.Group.Length == 0
            ? HNC.Scope.ScopeMatch.Has(e.Players, SequencerScope.MyRole())
            : HNC.Scope.ScopeMatch.Has(e.Players, SequencerScope.MySlot(e.Group));
    }

    private static SeqEntry? Pick(List<SeqEntry>? list) =>
        list?.FirstOrDefault(e => e.Scoped && Matches(e)) ?? list?.FirstOrDefault(e => !e.Scoped);

    // ═══════════════════════════════════════════════ 写进 ActiveExtensionInfo

    private static ExtensionInfo? _origFor;
    private static string? _origTarget, _origFlag, _origActions;
    private static float _origSpin = 17f;

    /// <summary>ActiveExtensionInfo 现在是不是 HNC 改过的值（不是就把当前值当作原值——保留 Stuxnet 的 ChangeSequencerFromID 等改动）</summary>
    private static bool _dirty;

    private static void CaptureOriginal(ExtensionInfo eif)
    {
        if (_dirty && _origFor == eif) return;
        _dirty = false;
        _origFor = eif;
        _origTarget = eif.SequencerTargetID;
        _origFlag = eif.SequencerFlagRequiredForStart;
        _origActions = eif.ActionsToRunOnSequencerStart;
        _origSpin = eif.SequencerSpinUpTime;
    }

    /// <summary>ExtensionInfo 里原来有没有默认 Sequencer（有目标）</summary>
    public static bool DefaultAvailable
    {
        get
        {
            var eif = ExtensionLoader.ActiveExtensionInfo;
            if (eif == null) return false;
            CaptureOriginal(eif);
            return !string.IsNullOrWhiteSpace(_origTarget) || (Load("")?.Fields.TryGetValue("Target", out var t) == true && t.Count > 0);
        }
    }

    /// <summary>
    /// 把这份定义对本机的取值写进 ActiveExtensionInfo（先还原原值）。
    /// 默认 Sequencer 没写任何 scope 时完全不改（和原版、Stuxnet 的 ChangeSequencerFromID 一样）。
    /// </summary>
    public static SeqResolved Apply(string name)
    {
        var r = new SeqResolved { Name = name };
        var eif = ExtensionLoader.ActiveExtensionInfo;
        if (eif == null) return r;
        CaptureOriginal(eif);
        if (_dirty)
        {
            eif.SequencerTargetID = _origTarget;
            eif.SequencerFlagRequiredForStart = _origFlag;
            eif.ActionsToRunOnSequencerStart = _origActions;
            eif.SequencerSpinUpTime = _origSpin;
            _dirty = false;
        }

        var def = Load(name);
        r.Group = def?.Group ?? new List<string>();
        r.Target = eif.SequencerTargetID;
        r.Flag = eif.SequencerFlagRequiredForStart;
        r.Actions = eif.ActionsToRunOnSequencerStart;
        r.Spin = eif.SequencerSpinUpTime;
        if (def == null) return r;

        bool custom = name.Length > 0;
        if (!custom && !def.AnyScoped) return r;

        def.Fields.TryGetValue("Target", out var targets);
        var t = Pick(targets);
        if (t == null && targets is { Count: > 0 }) { r.Mine = false; return r; }

        // 自定义：每个字段都按配置（没写 = 原版默认）；默认 Sequencer：只改写了的字段（只写了别人的 → 原版默认）
        if (custom || t != null) r.Target = t?.Value ?? "";
        if (Has(def, "Flag", custom, out var f)) r.Flag = f is { Length: > 0 } ? f : null;
        if (Has(def, "Actions", custom, out var a)) r.Actions = a is { Length: > 0 } && !a.Equals("NONE", StringComparison.OrdinalIgnoreCase) ? a : null;
        if (Has(def, "Spin", custom, out var s))
            r.Spin = s != null && float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : 17f;

        eif.SequencerTargetID = r.Target;
        eif.SequencerFlagRequiredForStart = r.Flag;
        eif.ActionsToRunOnSequencerStart = r.Actions;
        eif.SequencerSpinUpTime = r.Spin;
        _dirty = true;
        Console.WriteLine($"[Sequencer] 本机（{SequencerScope.MyRole()}）的 Sequencer {(custom ? name : "(默认)")}：目标 {r.Target}，" +
                          $"flag {r.Flag ?? "(无)"}，动作 {r.Actions ?? "(无)"}，组 {(r.Group.Count > 0 ? string.Join(",", r.Group) : "(无)")}");
        return r;
    }

    /// <summary>这个字段要不要改写：自定义总是改；默认的只在写过时改。value = 本机取到的值（没有 = null）</summary>
    private static bool Has(SeqDef def, string key, bool custom, out string? value)
    {
        def.Fields.TryGetValue(key, out var list);
        value = Pick(list)?.Value;
        return custom || list is { Count: > 0 };
    }

    // ═══════════════════════════════════════════════ 本机 flag

    private static readonly System.Reflection.FieldInfo? FlagsField = AccessTools.Field(typeof(ProgressionFlags), "Flags");

    public static List<string> AllFlags(OS? os) =>
        os?.Flags != null && FlagsField?.GetValue(os.Flags) is List<string> l ? l.ToList() : new List<string>();

    /// <summary>本机可用的自定义 Sequencer（有 CustomSeq_{名字} 或 CustomSeq_{名字}_Activated，且配置文件存在）</summary>
    public static List<string> AvailableCustom(OS? os) =>
        AllFlags(os).Where(f => f.StartsWith(FlagPrefix, StringComparison.Ordinal))
            .Select(f => f.Substring(FlagPrefix.Length))
            .Select(n => n.EndsWith(ActivatedSuffix, StringComparison.Ordinal) ? n.Substring(0, n.Length - ActivatedSuffix.Length) : n)
            .Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Where(CustomExists).ToList();

    public static bool IsActivatedFlagged(OS? os, string name) =>
        name.Length > 0 && os?.Flags?.HasFlag(FlagPrefix + name + ActivatedSuffix) == true;
}
