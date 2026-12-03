using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Hacknet;
using Hacknet.Extensions;
using HarmonyLib;
using HNC.Lobby;
using HNC.Pause;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace HNC.Sequencer;

/// <summary>
/// Sequencer 的联机逻辑（客户端和服务端主机共用）。配置见 SequencerConfig。
///
/// 1. 选哪份配置：打开 Sequencer 时，本机可用的有默认（ExtensionInfo）和自定义（flag CustomSeq_{名字}）。
///    只有一个就直接用；带参数（Sequencer.exe 名字）就用指定的；多个时在程序界面里列出来让玩家选。
/// 2. 组等待（配置了 Group 时）：任意玩家点 ACTIVATE 成为发起者，进入等待；Group 里的角色各自打开自己的 Sequencer、
///    点 ACTIVATE 加入等待；人齐后发起者的按钮变成 START，点了所有就位的人同时启动（原版的倒计时、音乐、启动动作）。
///    不在 Group 里的人这时打开会看到 LOCKED。第一个人进入等待时终端会全员暂停、拍快照（见 SequencerRelay）。
/// 3. 自定义 Sequencer 的 flag：CustomSeq_{名字} → 启动后 CustomSeq_{名字}_Activated → &lt;CompleteCustomSeq/&gt; 后移除。
///    这些 flag 只在本机，不走全局 flag 同步。
/// 4. 效果广播：启动的人把启动动作文件广播给其他人执行（组模式下只由发起者广播，组员各自执行自己那份）。
/// 5. 进行中（等待中，或已启动还没完成）不允许退出游戏：隐藏顶部栏按钮，并拦截退出。
/// 状态只在游戏主线程改（补丁、消息、Update 都在主线程；拍快照的存档在后台线程，结果交回主线程）。
/// </summary>
internal static class SequencerScope
{
    // ═══════════════════════════════════════════════ 宿主钩子

    public static Func<string> MyRole = () => "";
    public static Func<string, string?> MySlot = _ => null;
    public static Func<int> MyPlayerId = () => -1;
    public static Func<bool> IsHost = () => false;
    public static Func<bool> IsOnline = () => false;
    public static Action<string> Send = _ => { };

    /// <summary>读本机当前存档（拍快照用；在后台线程调用）</summary>
    public static Func<OS, byte[]?> ReadSave = _ => null;

    /// <summary>交快照（主线程）：客户端上传给终端；主机存在本地后回 DONE</summary>
    public static Action<string, byte[]> SubmitSnapshot = (_, _) => { };

    /// <summary>回档（主线程）：退出游戏回到准备大厅（主机还要先把存档换成快照）</summary>
    public static Action OnRestore = () => { };

    internal static readonly Type? ExeType = AccessTools.TypeByName("Hacknet.ExtensionSequencerExe");
    private const int ActivateButtonId = 8310101;
    private const int SelectButtonBase = 8310200;

    // ═══════════════════════════════════════════════ 每个 Sequencer 程序的状态

    internal sealed class SeqRun
    {
        public string Name = "";
        public SeqResolved Resolved = new();
        public List<string> Options = new();
        public bool Selecting;
        public bool Joined;          // 组模式：已点 ACTIVATE、在等待中
        public DateTime JoinedAt;
        public bool Activated;       // 已启动（原版进入倒计时）
        public bool Resumed;         // 之前已经启动过、还没完成（倒计时里被 kill、崩溃重进）：再点直接启动，不走组等待也不再广播
        public bool Broadcast;       // 这次启动要不要广播启动动作
        public bool LeaveSent;
        public bool ForceActivate;   // 收到 GO：下一帧让 ACTIVATE 按钮"自动按下"
        public bool ActivatingNow;
    }

    private static readonly ConditionalWeakTable<ExeModule, SeqRun> _runs = new();
    private static readonly List<WeakReference<ExeModule>> _live = new();

    private static SeqRun? RunOf(ExeModule exe) => _runs.TryGetValue(exe, out var r) ? r : null;

    private static IEnumerable<(ExeModule Exe, SeqRun Run)> LiveRuns()
    {
        foreach (var w in _live.ToList())
        {
            if (!w.TryGetTarget(out var exe) || exe == null) { _live.Remove(w); continue; }
            var r = RunOf(exe);
            if (r != null) yield return (exe, r);
        }
    }

    // ── 组等待（终端广播来的状态） ──
    private static readonly Dictionary<string, SeqSessionView> _sessions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本机参与（就位或已启动）的 Sequencer：别人广播来的这些 Sequencer 的启动动作不再执行（自己执行自己那份）</summary>
    private static readonly HashSet<string> _participating = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>本机已启动、还没完成的 Sequencer（null = 没有）。Active 状态的程序被关掉后会自己重建，重建时直接用它</summary>
    private static string? _activeSeq;

    /// <summary>联机、第一次启动：先经终端建立会话、拍快照。有 Group 的等组员，没有的拍完自动启动</summary>
    private static bool Gated(SeqRun r) => !r.Resumed && IsOnline();

    private static bool IsTeam(SeqRun r) => r.Resolved.Group.Count > 0;

    /// <summary>会话标识：有 Group 的全队共用 Sequencer 名字；单人的各开各的（名字#玩家id）</summary>
    private static string KeyOf(SeqRun r) => IsTeam(r) ? r.Name : $"{r.Name}#{MyPlayerId()}";

    private static bool Is(SeqRun r, string key) => KeyOf(r).Equals(key, StringComparison.OrdinalIgnoreCase);

    /// <summary>程序已经关了（正在退出，或虚拟机崩溃时被直接清掉）</summary>
    private static bool Closed(ExeModule exe) => exe.isExiting || exe.os?.exes?.Contains(exe) != true;

    private static SeqSessionView? SessionOf(SeqRun r) => _sessions.TryGetValue(KeyOf(r), out var s) ? s : null;

    private static bool IsLeader(SeqRun r) => SessionOf(r)?.LeaderPid == MyPlayerId();

    /// <summary>LOCKED：组模式下已经有别人在等待 / 运行，而我不在需要的角色里（或已经开始了）</summary>
    private static bool IsLocked(SeqRun r)
    {
        if (!IsTeam(r) || !Gated(r) || r.Joined || r.Activated) return false;
        var s = SessionOf(r);
        if (s == null) return false;
        // 我就是这次的参与者（崩溃重进、没有回档）：不锁，允许直接再启动
        if (s.Started && (s.LeaderPid == MyPlayerId() || s.Present.ContainsKey(MyRole())))
        {
            r.Resumed = true;
            return false;
        }
        return s.Started || !s.Required.Contains(MyRole(), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>会话标识 → Sequencer 名字（去掉单人会话的 #玩家id）</summary>
    private static string BaseName(string key)
    {
        int i = key.LastIndexOf('#');
        return i >= 0 && int.TryParse(key.Substring(i + 1), out _) ? key.Substring(0, i) : key;
    }

    // ═══════════════════════════════════════════════ 打开 Sequencer：选配置

    [HarmonyPatch]
    private static class CtorPatch
    {
        private static bool Prepare() => ExeType != null;

        private static MethodBase TargetMethod() => AccessTools.GetDeclaredConstructors(ExeType!).First();

        [ThreadStatic] private static SeqRun? _pending;
        [ThreadStatic] private static bool _blocked;
        [ThreadStatic] private static string? _blockMessage;

        private static void Prefix(OS operatingSystem, string[] p)
        {
            _blocked = false;
            _blockMessage = null;
            var run = new SeqRun();
            try
            {
                var opts = new List<string>();
                if (SequencerConfig.DefaultAvailable) opts.Add("");
                opts.AddRange(SequencerConfig.AvailableCustom(operatingSystem));
                run.Options = opts;

                string? pick = null;
                // 已启动的被关掉后自己重建。但只在它仍然可用时：回档后进程里还留着上一局的记录，
                // 比如一个没配目标的"默认"，照搬会再次 NRE（MoveToActiveState → discoverNode(null)）
                if (_activeSeq != null && opts.Any(o => o.Equals(_activeSeq, StringComparison.OrdinalIgnoreCase))) pick = _activeSeq;
                else
                {
                    var arg = (p ?? Array.Empty<string>()).FirstOrDefault(a => !string.IsNullOrEmpty(a) && opts.Any(o => o.Equals(a, StringComparison.OrdinalIgnoreCase)));
                    if (arg != null) pick = opts.First(o => o.Equals(arg, StringComparison.OrdinalIgnoreCase));
                    else if (opts.Count == 1) pick = opts[0];
                    else if (opts.Count == 0)
                    {
                        // 没有默认 Sequencer（ExtensionInfo 里没配目标），也没有开放的自定义 Sequencer：
                        // 不能按原版启动，原版会去连一个不存在的目标，启动时 NRE
                        _blocked = true;
                        _blockMessage = "SEQUENCER ERROR: No sequencer is available to you yet.";
                        Console.WriteLine("[Sequencer] 没有可用的 Sequencer（默认的没配目标，自定义的都没开放）");
                    }
                }

                if (_blocked)
                {
                    // 上面判定没有可用的：什么都不选
                }
                else if (pick == null)
                {
                    run.Selecting = true;
                    SequencerConfig.Apply("");   // 先还原成默认，选了再换
                }
                else
                {
                    run.Name = pick;
                    run.Resolved = SequencerConfig.Apply(pick);
                    _blocked = !run.Resolved.Mine;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sequencer] 选择配置失败（按原版处理）: {ex.Message}");
            }
            _pending = run;
        }

        private static void Postfix(ExeModule __instance, OS operatingSystem)
        {
            var run = _pending;
            _pending = null;
            if (run != null)
            {
                _runs.Remove(__instance);
                _runs.Add(__instance, run);
                _live.Add(new WeakReference<ExeModule>(__instance));
                run.Resumed = !run.Selecting &&
                              ((_activeSeq != null && run.Name.Equals(_activeSeq, StringComparison.OrdinalIgnoreCase)) ||
                               SequencerConfig.IsActivatedFlagged(operatingSystem, run.Name));
            }
            if (!_blocked) return;
            _blocked = false;
            operatingSystem?.write(_blockMessage ?? "SEQUENCER ERROR: This sequencer is not configured for you.");
            _blockMessage = null;
            __instance.isExiting = true;
        }
    }

    /// <summary>选了某个配置：写进 ActiveExtensionInfo，并改掉程序构造时已经读走的字段</summary>
    private static void Select(ExeModule exe, SeqRun run, string name)
    {
        var r = SequencerConfig.Apply(name);
        if (!r.Mine)
        {
            exe.os.write("SEQUENCER ERROR: This sequencer is not configured for you.");
            return;
        }
        run.Name = name;
        run.Resolved = r;
        run.Selecting = false;
        run.Resumed = SequencerConfig.IsActivatedFlagged(exe.os, name);
        var eif = ExtensionLoader.ActiveExtensionInfo;
        try
        {
            AccessTools.Field(ExeType, "targetID")?.SetValue(exe, eif?.SequencerTargetID);
            AccessTools.Field(ExeType, "flagForProgressionName")?.SetValue(exe, eif?.SequencerFlagRequiredForStart);
            AccessTools.Field(ExeType, "beatDropTime")?.SetValue(exe, (double)(eif?.SequencerSpinUpTime ?? 17f));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Sequencer] 切换配置失败: {ex.Message}");
        }
    }

    // ═══════════════════════════════════════════════ 绘制：ACTIVATE 按钮拦截 + 覆盖界面

    [ThreadStatic] private static ExeModule? _drawing;

    [HarmonyPatch]
    private static class DrawPatch
    {
        private static bool Prepare() => ExeType != null;

        private static MethodBase TargetMethod() => AccessTools.Method(ExeType!, "Draw", new[] { typeof(float) });

        private static void Prefix(ExeModule __instance) => _drawing = __instance;

        private static void Postfix(ExeModule __instance)
        {
            try { DrawOverlay(__instance); }
            catch (Exception ex) { Console.WriteLine($"[Sequencer] 绘制失败: {ex.Message}"); }
        }

        private static Exception? Finalizer(Exception? __exception)
        {
            _drawing = null;
            return __exception;
        }
    }

    /// <summary>
    /// Sequencer 绘制期间的 ACTIVATE 按钮（补 8 参数的重载：7 参数的只有一行转发，可能被 JIT 内联而补不上）：
    /// - 收到 GO：不画，直接当作按下（原版启动流程照常执行）；
    /// - 正在选配置 / LOCKED：不画；
    /// - 组模式：按钮文字换成 ACTIVATE / WAITING / START，点击由后置补丁接管。
    /// </summary>
    [HarmonyPatch(typeof(Hacknet.Gui.Button), nameof(Hacknet.Gui.Button.doButton),
        new[] { typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(string), typeof(Color?), typeof(Texture2D) })]
    private static class ButtonPatch
    {
        private static bool Prefix(int myID, ref string text, ref bool __result)
        {
            if (myID != ActivateButtonId || _drawing == null) return true;
            var run = RunOf(_drawing);
            if (run == null) return true;

            if (run.ForceActivate)
            {
                // 正在被追踪时原版只报错、不启动：等追踪结束再自动按下
                if (_drawing.os.TraceDangerSequence.IsActive) { __result = false; return false; }
                run.ForceActivate = false;
                run.ActivatingNow = true;
                __result = true;
                return false;
            }
            if (run.Selecting || IsLocked(run))
            {
                __result = false;
                return false;
            }
            if (!Gated(run)) return true;

            var s = SessionOf(run);
            if (!IsTeam(run)) { if (run.Joined) text = "SAVING SNAPSHOT..."; }
            else if (!run.Joined) text = s == null ? "ACTIVATE (TEAM)" : "JOIN";
            else if (s == null) text = "WAITING...";
            else if (IsLeader(run)) text = s.AllPresent ? "START" : $"WAITING FOR TEAM {s.Present.Count}/{s.Required.Count}";
            else text = $"WAITING FOR {LobbyUi.Clean(s.LeaderName)}";
            return true;
        }

        // 后置补丁在 doButton 返回、原版的 if 体（读启动动作、时长）执行之前运行：在这里把这份配置写进 ActiveExtensionInfo
        private static void Postfix(int myID, ref bool __result)
        {
            if (myID != ActivateButtonId || _drawing == null) return;
            var exe = _drawing;
            var run = RunOf(exe);
            if (run == null) return;

            if (run.ActivatingNow)
            {
                run.ActivatingNow = false;
                SequencerConfig.Apply(run.Name);
                OnActivated(exe, run);
                return;
            }
            if (!__result) return;
            if (!Gated(run))
            {
                SequencerConfig.Apply(run.Name);
                OnActivated(exe, run);
                return;
            }

            // 联机：点击不直接启动，先经终端（单人的拍完快照自动启动）
            __result = false;
            if (exe.os.TraceDangerSequence.IsActive)
            {
                exe.os.write("SEQUENCER ERROR: OS reports critical action already in progress.");
                return;
            }
            if (!run.Joined)
            {
                run.Joined = true;
                run.JoinedAt = DateTime.UtcNow;
                run.LeaveSent = false;
                _participating.Add(KeyOf(run));
                Send(SequencerProtocol.EncodeJoin(KeyOf(run), MyRole(), run.Resolved.Group));
                exe.os.write(IsTeam(run) ? "[Sequencer] Waiting for the team..." : "[Sequencer] Saving a snapshot before starting...");
            }
            else if (IsTeam(run) && IsLeader(run) && SessionOf(run)?.AllPresent == true)
            {
                Send(SequencerProtocol.EncodeSeq(SequencerProtocol.Go, KeyOf(run)));
            }
        }
    }

    /// <summary>原版启动了（普通点击，或组模式收到 GO 后自动按下）</summary>
    private static void OnActivated(ExeModule exe, SeqRun run)
    {
        if (exe.os.TraceDangerSequence.IsActive) return;   // 原版这时只报错、不启动
        // 第一次启动才广播；组模式下只由发起者广播（随后原版读启动动作时发出，见 EmptyActionsPatch）
        run.Broadcast = !run.Resumed && IsOnline() && (!Gated(run) || IsLeader(run));
        run.Activated = true;
        run.Resumed = true;
        _activeSeq = run.Name;
        if (run.Name.Length > 0)
        {
            var flags = exe.os.Flags;
            flags.RemoveFlag(SequencerConfig.FlagPrefix + run.Name);
            if (!flags.HasFlag(SequencerConfig.FlagPrefix + run.Name + SequencerConfig.ActivatedSuffix))
                flags.AddFlag(SequencerConfig.FlagPrefix + run.Name + SequencerConfig.ActivatedSuffix);
        }
        Console.WriteLine($"[Sequencer] 已启动 {(run.Name.Length > 0 ? run.Name : "(默认)")}");
    }

    private static void DrawOverlay(ExeModule exe)
    {
        var run = RunOf(exe);
        if (run == null || exe.isExiting) return;
        var area = exe.GetContentAreaDest();
        var font = GuiData.smallfont;

        if (run.Selecting)
        {
            LobbyUi.Fill(area, Color.Black * 0.85f);
            LobbyUi.Text(font, "SELECT SEQUENCER", area.X + 8, area.Y + 6, Color.White);
            int y = area.Y + 32;
            for (int i = 0; i < run.Options.Count && y + 26 < area.Bottom; i++)
            {
                string name = run.Options[i];
                string label = name.Length == 0 ? "DEFAULT" : name + (SequencerConfig.IsActivatedFlagged(exe.os, name) ? " (in progress)" : "");
                if (Hacknet.Gui.Button.doButton(SelectButtonBase + i, area.X + 8, y, area.Width - 16, 24, LobbyUi.Clean(label), exe.os.highlightColor))
                    Select(exe, run, name);
                y += 28;
            }
            return;
        }

        if (IsLocked(run))
        {
            LobbyUi.Fill(area, Color.Black * 0.85f);
            Hacknet.Gui.TextItem.doFontLabelToSize(Utils.InsetRectangle(area, 10), "LOCKED", GuiData.titlefont, Color.Gray);
            LobbyUi.Text(GuiData.tinyfont, "Another team is running this sequencer.", area.X + 8, area.Bottom - 18, Color.Gray);
            return;
        }

        // 组模式：等待中显示名单
        var s = SessionOf(run);
        if (!IsTeam(run) || !Gated(run) || run.Activated || (!run.Joined && s == null)) return;
        int ty = area.Y + 6;
        LobbyUi.Fill(new Rectangle(area.X, area.Y, area.Width, 22 + 18 * Math.Max(1, run.Resolved.Group.Count)), Color.Black * 0.7f);
        LobbyUi.Text(GuiData.tinyfont, s == null ? "TEAM: connecting..." : $"TEAM (leader: {s.LeaderName})", area.X + 8, ty, Color.LightGreen);
        ty += 18;
        foreach (var role in run.Resolved.Group)
        {
            bool here = s != null && s.Present.TryGetValue(role, out _);
            string who = here ? s!.Present[role] : "not ready";
            LobbyUi.Text(GuiData.tinyfont, $"{(here ? "[OK]" : "[..]")} {role}  {who}", area.X + 12, ty, here ? Color.LightGreen : Color.Gray);
            ty += 18;
        }
    }

    // ═══════════════════════════════════════════════ 启动动作：效果广播

    [ThreadStatic] private static bool _applyingRemote;
    private static readonly List<(string File, string Who, string Seq)> _pendingFires = new();

    /// <summary>
    /// 原版点 ACTIVATE 时无条件 LoadIntoOS(ActionsToRunOnSequencerStart)，没配动作文件会直接抛异常：空的跳过。
    /// 本机启动（发生在 Sequencer 的 Draw 里）时把启动动作广播给其他人；组模式下只有发起者广播。
    /// </summary>
    [HarmonyPatch(typeof(RunnableConditionalActions), nameof(RunnableConditionalActions.LoadIntoOS))]
    private static class EmptyActionsPatch
    {
        private static bool Prefix(string filepath)
        {
            if (string.IsNullOrWhiteSpace(filepath)) return false;
            var exe = _drawing;
            if (exe != null && !_applyingRemote && RunOf(exe) is { Broadcast: true } run)
            {
                run.Broadcast = false;
                Send(SequencerProtocol.EncodeFire(filepath, MyRole(), KeyOf(run)));
                Console.WriteLine($"[Sequencer] 已启动，广播启动动作 {filepath}");
            }
            return true;
        }
    }

    // ═══════════════════════════════════════════════ 消息

    private static string? _snapWanted;
    private static DateTime _snapWantedAt;
    private static string? _snapReadyId;
    private static byte[]? _snapReadyData;
    private static volatile bool _snapDone;
    private static bool _restorePending;
    private static DateTime _restoreAskAt;

    /// <summary>主机：有人在 Sequencer 进行中意外退出，问要不要回档（显示 F10 提示）</summary>
    public static string? RestoreAsk { get; private set; }

    public static bool TryHandle(string msg)
    {
        if (!msg.StartsWith(SequencerProtocol.Prefix, StringComparison.Ordinal)) return false;

        if (SequencerProtocol.TryDecodeFire(msg, out string file, out string who, out string seq))
        {
            if (!_participating.Contains(seq)) _pendingFires.Add((file, who, seq));
        }
        else if (msg.StartsWith(SequencerProtocol.Session, StringComparison.Ordinal))
        {
            var s = SequencerProtocol.DecodeSession(msg);
            if (s != null) _sessions[s.Seq] = s;
        }
        else if (msg.StartsWith(SequencerProtocol.End, StringComparison.Ordinal))
        {
            string name = SequencerProtocol.DecodeSeq(msg, SequencerProtocol.End);
            _sessions.Remove(name);
            // 等待被解散（发起者走了）：本机还没启动的回到可以点 ACTIVATE 的状态
            foreach (var (_, run) in LiveRuns())
                if (Is(run, name) && run.Joined && !run.Activated)
                    run.Joined = false;
            if (_activeSeq == null || !_activeSeq.Equals(BaseName(name), StringComparison.OrdinalIgnoreCase)) _participating.Remove(name);
        }
        else if (msg.StartsWith(SequencerProtocol.Go, StringComparison.Ordinal))
        {
            string name = SequencerProtocol.DecodeSeq(msg, SequencerProtocol.Go);
            foreach (var (_, run) in LiveRuns())
                if (Is(run, name) && run.Joined && !run.Activated)
                    run.ForceActivate = true;
        }
        else if (msg.StartsWith(SequencerProtocol.SnapTake, StringComparison.Ordinal))
        {
            // 管道消息可能乱序：等本机真的暂停了再存档（见 Update）
            _snapWanted = msg.Substring(SequencerProtocol.SnapTake.Length);
            _snapWantedAt = DateTime.UtcNow;
        }
        else if (msg.StartsWith(SequencerProtocol.AskRestore, StringComparison.Ordinal))
        {
            _restoreAskAt = DateTime.UtcNow;
            RestoreAsk = SequencerProtocol.FromB64(msg.Substring(SequencerProtocol.AskRestore.Length));
            OS.currentInstance?.write($"[Sequencer] {RestoreAsk} left during the sequencer. Press F10 to restore everyone to the snapshot.");
        }
        else if (msg == SequencerProtocol.Restore)
        {
            _restorePending = true;
        }
        Update();
        return true;
    }

    /// <summary>存档并交快照：在后台线程同步存档（暂停中，游戏状态不会变），读出存档，交回主线程提交</summary>
    private static void TakeSnapshot(string id)
    {
        var os = OS.currentInstance;
        if (os == null) return;
        _snapDone = false;
        Task.Run(() =>
        {
            try
            {
                os.threadedSaveExecute(true);
                _snapReadyData = ReadSave(os);
                _snapReadyId = id;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sequencer] 拍快照失败: {ex.Message}");
            }
            finally
            {
                _snapDone = true;
            }
        });
    }

    // ═══════════════════════════════════════════════ 每帧

    private static bool _restoreKeyWasDown;
    private const string RestoreHint = "F10: restore everyone to the snapshot    F9: continue without them";
    private static bool _weDisabledTopBar;
    private static DateTime _lockCheckedAt = DateTime.MinValue;
    private static bool _lockCached;

    private static object? _lastOs;

    public static void Update()
    {
        // 换了一局：上一局的启动状态作废（还没完成的由存档里的 CustomSeq_…_Activated 认出来）
        if (OS.currentInstance != null && !ReferenceEquals(OS.currentInstance, _lastOs))
        {
            _lastOs = OS.currentInstance;
            _activeSeq = null;
            _participating.Clear();
            _lockCheckedAt = DateTime.MinValue;
        }

        // 快照：等本机暂停后再存档（3 秒还没暂停也照样存）
        if (_snapWanted != null && (HncPause.IsPaused || (DateTime.UtcNow - _snapWantedAt).TotalSeconds > 3))
        {
            string wanted = _snapWanted;
            _snapWanted = null;
            TakeSnapshot(wanted);
        }

        // 快照存好了：在主线程提交
        if (_snapDone && _snapReadyId != null)
        {
            string id = _snapReadyId;
            var data = _snapReadyData;
            _snapReadyId = null;
            _snapReadyData = null;
            if (data != null && data.Length > 0) SubmitSnapshot(id, data);
            else Console.WriteLine("[Sequencer] 快照存档为空，没有提交");
        }

        if (_restorePending)
        {
            _restorePending = false;
            RestoreAsk = null;
            ClearLocal();
            try { OnRestore(); }
            catch (Exception ex) { Console.WriteLine($"[Sequencer] 回档失败: {ex}"); }
            return;
        }

        // 主机：有人在 Sequencer 进行中意外退出 → 暂停画面提示 F10 回档（F9 照常是不等了、继续）
        if (IsHost())
        {
            // 选了继续（F9）或他回来了：不再问（留 3 秒：询问可能比暂停消息先到）
            if (RestoreAsk != null && !HncPause.HasReasons && (DateTime.UtcNow - _restoreAskAt).TotalSeconds > 3) RestoreAsk = null;
            if (RestoreAsk != null && HncPause.HostHint != RestoreHint) HncPause.HostHint = RestoreHint;
            else if (RestoreAsk == null && HncPause.HostHint == RestoreHint)
                HncPause.HostHint = HncPause.HasReasons ? "F9: continue now (stop waiting)" : "";

            bool down = Keyboard.GetState().IsKeyDown(Keys.F10);
            if (RestoreAsk != null && down && !_restoreKeyWasDown && Game1.getSingleton()?.IsActive == true)
            {
                RestoreAsk = null;
                Send(SequencerProtocol.RestoreReq);
                Console.WriteLine("[Sequencer] 请求从快照回档");
            }
            _restoreKeyWasDown = down;
        }

        // 等待中关掉了 Sequencer：退出等待
        foreach (var (exe, run) in LiveRuns())
        {
            // 终端那边已经没有我了（断线期间被移出、等待被解散）：回到可以点 ACTIVATE 的状态
            if (run.Joined && !run.Activated && !run.ForceActivate && !Closed(exe) && SessionOf(run) == null &&
                (DateTime.UtcNow - run.JoinedAt).TotalSeconds > 5 && !HncPause.HasReasons)
            {
                run.Joined = false;
                _participating.Remove(KeyOf(run));
            }
            if (!run.Joined || run.Activated || run.LeaveSent || !Closed(exe)) continue;
            run.LeaveSent = true;
            run.Joined = false;
            _participating.Remove(KeyOf(run));
            Send(SequencerProtocol.EncodeSeq(SequencerProtocol.Leave, KeyOf(run)));
        }

        ApplyQuitLock();

        if (_pendingFires.Count == 0 || !HncPause.GameRunning()) return;
        var os = OS.currentInstance;
        if (os == null) return;
        var fires = _pendingFires.ToList();
        _pendingFires.Clear();
        foreach (var (file, who, seq) in fires)
        {
            _applyingRemote = true;
            try
            {
                os.write($"[Sequencer] {(who.Length > 0 ? who : "Another player")} activated the sequencer.");
                RunnableConditionalActions.LoadIntoOS(file, os);
                Console.WriteLine($"[Sequencer] 执行 {who} 广播的启动动作 {file}（{(seq.Length > 0 ? seq : "默认")}）");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sequencer] 执行广播的启动动作失败 {file}: {ex.Message}");
            }
            finally
            {
                _applyingRemote = false;
            }
        }
    }

    // ═══════════════════════════════════════════════ 进行中不允许退出

    /// <summary>本机有 Sequencer 在等待中，或已启动还没完成</summary>
    public static bool InProgress
    {
        get
        {
            if (_activeSeq != null || LiveRuns().Any(x => x.Run.Joined && !x.Run.Activated && !Closed(x.Exe))) return true;
            if ((DateTime.UtcNow - _lockCheckedAt).TotalSeconds >= 1)
            {
                _lockCheckedAt = DateTime.UtcNow;
                _lockCached = SequencerConfig.AllFlags(OS.currentInstance)
                    .Any(f => f.StartsWith(SequencerConfig.FlagPrefix, StringComparison.Ordinal) && f.EndsWith(SequencerConfig.ActivatedSuffix, StringComparison.Ordinal));
            }
            return _lockCached;
        }
    }

    private static void ApplyQuitLock()
    {
        var os = OS.currentInstance;
        if (os == null || !HncPause.GameRunning()) { _weDisabledTopBar = false; return; }
        bool locked = IsOnline() && InProgress;   // 只在联机时禁止退出（单机玩扩展照原版）
        if (locked && !os.DisableTopBarButtons)
        {
            os.DisableTopBarButtons = true;
            _weDisabledTopBar = true;
        }
        else if (!locked && _weDisabledTopBar)
        {
            os.DisableTopBarButtons = false;
            _weDisabledTopBar = false;
        }
    }

    [HarmonyPatch(typeof(OS), nameof(OS.quitGame))]
    private static class QuitPatch
    {
        private static bool Prefix(OS __instance)
        {
            if (!IsOnline() || !InProgress) return true;
            __instance.write("You cannot leave while a sequencer is running.");
            return false;
        }
    }

    // ═══════════════════════════════════════════════ 动作调用

    /// <summary>&lt;ActivateCustomSeq Name="…"/&gt;：给本机加 CustomSeq_{名字}（已经有、或已启动时不变）</summary>
    public static void ActivateCustom(OS os, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) { os.write("ActivateCustomSeq: missing Name."); return; }
        if (!SequencerConfig.CustomExists(name))
        {
            Console.WriteLine($"[Sequencer] 找不到自定义 Sequencer 配置 {SequencerConfig.CustomFile(name)}");
            return;
        }
        string flag = SequencerConfig.FlagPrefix + name;
        if (os.Flags.HasFlag(flag) || os.Flags.HasFlag(flag + SequencerConfig.ActivatedSuffix)) return;
        os.Flags.AddFlag(flag);
        Console.WriteLine($"[Sequencer] 本机可以使用 Sequencer {name}");
    }

    /// <summary>&lt;CompleteCustomSeq Name="…"/&gt;：完成，移除 flag，解除"不允许退出"。不写 Name = 当前已启动的那个（包括默认 Sequencer）</summary>
    public static void Complete(OS os, string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) name = _activeSeq ?? "";
        if (name.Length > 0)
        {
            os.Flags.RemoveFlag(SequencerConfig.FlagPrefix + name);
            os.Flags.RemoveFlag(SequencerConfig.FlagPrefix + name + SequencerConfig.ActivatedSuffix);
        }
        if (_activeSeq != null && _activeSeq.Equals(name, StringComparison.OrdinalIgnoreCase)) _activeSeq = null;
        _lockCheckedAt = DateTime.MinValue;
        CloseRunning(name);
        // 不知道它是组队的还是单人的：两个会话标识都报（没有的终端会忽略）
        foreach (var key in new[] { name, $"{name}#{MyPlayerId()}" })
        {
            _participating.Remove(key);
            if (IsOnline()) Send(SequencerProtocol.EncodeSeq(SequencerProtocol.Done, key));
        }
        Console.WriteLine($"[Sequencer] 完成 {(name.Length > 0 ? name : "(默认)")}");
    }

    /// <summary>
    /// 完成时关掉这个 Sequencer 的程序窗口。原版的 Sequencer 进入运行（Active）状态后关不掉：
    /// Killed() 会在下一帧重建一个。先把状态改回"不可用"（枚举的第一个值 Unavaliable），再让它退出，
    /// 原版的 Killed() 就会走不重建的分支（恢复地图、断开连接）。
    /// </summary>
    private static void CloseRunning(string name)
    {
        var stateField = ExeType == null ? null : AccessTools.Field(ExeType, "state");
        if (stateField == null) return;
        foreach (var (exe, run) in LiveRuns().ToList())
        {
            if (!run.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || Closed(exe)) continue;
            try
            {
                stateField.SetValue(exe, Enum.ToObject(stateField.FieldType, 0));
                exe.isExiting = true;
                Console.WriteLine($"[Sequencer] 关闭已完成的 {(name.Length > 0 ? name : "(默认)")}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Sequencer] 关闭程序失败: {ex.Message}");
            }
        }
    }

    public static void RegisterActions()
    {
        try { Pathfinder.Action.ActionManager.RegisterAction<ActivateCustomSeqAction>("ActivateCustomSeq"); }
        catch (Exception ex) { Console.WriteLine($"[Sequencer] 注册 ActivateCustomSeq 失败: {ex.Message}"); }
        try { Pathfinder.Action.ActionManager.RegisterAction<CompleteCustomSeqAction>("CompleteCustomSeq"); }
        catch (Exception ex) { Console.WriteLine($"[Sequencer] 注册 CompleteCustomSeq 失败: {ex.Message}"); }
    }

    // ═══════════════════════════════════════════════ 清空

    private static void ClearLocal()
    {
        _sessions.Clear();
        _participating.Clear();
        _pendingFires.Clear();
        _activeSeq = null;
        _lockCheckedAt = DateTime.MinValue;
    }

    /// <summary>断线重连成功：断线期间可能错过会话变化，清掉旧的，终端随后补发现在的会话</summary>
    public static void OnReconnected()
    {
        _sessions.Clear();
        foreach (var (_, run) in LiveRuns()) run.JoinedAt = DateTime.UtcNow;
    }

    /// <summary>进入大厅 / 退出扩展页时</summary>
    public static void Reset()
    {
        ClearLocal();
        RestoreAsk = null;
        _snapWanted = null;
        _snapReadyId = null;
        _snapReadyData = null;
    }
}

/// <summary>
/// &lt;ActivateCustomSeq Name="Name1" players="p1,p2"/&gt;：让玩家可以使用自定义 Sequencer（扩展根/Sequencer/Name1.xml），
/// 本机加 flag CustomSeq_Name1。谁能用由 HNC 的 scope 决定（players 可以写多个；不写 = 所有人）。支持 Delay。
/// </summary>
public sealed class ActivateCustomSeqAction : Pathfinder.Action.DelayablePathfinderAction
{
    [Pathfinder.Util.XMLStorage] public string Name = "";

    public override void Trigger(OS os) => SequencerScope.ActivateCustom(os, Name);
}

/// <summary>
/// &lt;CompleteCustomSeq Name="Name1"/&gt;：Sequencer 完成，移除 CustomSeq_Name1 / CustomSeq_Name1_Activated，
/// 解除"不允许退出"。不写 Name = 本机当前已启动的那个（包括 ExtensionInfo 里的默认 Sequencer）。支持 Delay 和 scope。
/// </summary>
public sealed class CompleteCustomSeqAction : Pathfinder.Action.DelayablePathfinderAction
{
    [Pathfinder.Util.XMLStorage] public string Name = "";

    public override void Trigger(OS os) => SequencerScope.Complete(os, Name);
}
