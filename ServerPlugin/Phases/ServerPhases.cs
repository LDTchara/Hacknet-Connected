using System;
using System.Collections.Generic;
using System.Linq;
using Hacknet;
using Hacknet.Extensions;
using HNC.Lobby;
using HNC.Pause;
using HNC.Phases;

namespace ServerPlugin;

/// <summary>
/// 阶段判定（服务端是权威）：游戏中每秒按服务端的 flag 检查 HNC_Phases.xml 里各阶段的条件，
/// 满足即视为开始（之后不会变回未开始），有变化就把已开始的阶段报告给终端（HNC_PHASES），
/// 终端再转给大厅里等待的客户端。没有阶段定义文件时什么都不做。
/// </summary>
internal static class ServerPhases
{
    private static List<PhaseDef>? _phases;
    private static readonly HashSet<string> _started = new(StringComparer.OrdinalIgnoreCase);
    private static string _lastSent = "";
    private static DateTime _nextCheck = DateTime.MinValue;

    public static void Update()
    {
        ApplyPendingFlags();
        if (!HncPause.GameRunning() || !ServerManager.IsConnected) return;
        var now = DateTime.UtcNow;
        if (now < _nextCheck) return;
        _nextCheck = now.AddSeconds(1);

        if (_phases == null)
        {
            var eif = ExtensionLoader.ActiveExtensionInfo;
            if (eif == null) return;
            _phases = PhaseConfig.Load(eif.GetFullFolderPath());
        }
        if (_phases.Count == 0) return;

        var os = OS.currentInstance;
        if (os?.Flags == null) return;

        foreach (var phase in _phases)
        {
            if (_started.Contains(phase.Id)) continue;
            if (phase.IsMet(f => os.Flags.HasFlag(f)))
            {
                _started.Add(phase.Id);
                Console.WriteLine($"[Phases] 阶段开始: {phase.Id} ({phase.Title})");
            }
        }

        // 按定义顺序发送
        string msg = PauseProtocol.Phases + string.Join(",",
            _phases.Where(p => _started.Contains(p.Id)).Select(p => LobbyProtocol.ToB64(p.Id)));
        if (msg == _lastSent) return;
        _lastSent = msg;
        ServerManager.SendToConsole(msg);
    }

    // ═══════════════════════════════════════════════ 开局阶段（主机在大厅里选，所有人从这个阶段重开世界）

    /// <summary>LAUNCH_SERVER 带来的开局阶段 id；CreateAccountPatch 用掉后清空</summary>
    public static string? LaunchPhase;

    private static readonly List<string> _flagsToApply = new();
    private static ExtensionInfo? _patchedInfo;
    private static string? _origMission;
    private static string? _origActions;

    /// <summary>开局前：还原上一次预设对 ExtensionInfo 的改动</summary>
    public static void RestoreExtensionInfo()
    {
        if (_patchedInfo == null) return;
        _patchedInfo.StartingMissionPath = _origMission;
        _patchedInfo.StartingActionsPath = _origActions;
        _patchedInfo = null;
    }

    /// <summary>
    /// 新游戏时应用主机角色在开局阶段的预设：起始任务 / 起始动作写进 ExtensionInfo（下次开局前还原），
    /// 进入游戏后加预设的 flag。这个角色在该阶段没有预设时从扩展默认起点开始。
    /// </summary>
    public static void ApplyLaunchPreset(ExtensionInfo info, string role)
    {
        string? id = LaunchPhase;
        LaunchPhase = null;
        if (string.IsNullOrEmpty(id)) return;

        string folder = info.GetFullFolderPath();
        var def = PhaseConfig.Load(folder).FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        string? path = def?.SetFor(role);
        if (path == null)
        {
            Console.WriteLine($"[Phases] 开局阶段 {id}：主机角色 {(role.Length > 0 ? role : "(无)")} 没有预设，从扩展默认起点开始");
            return;
        }
        var set = PhaseSet.Load(folder, path);
        if (set == null) return;

        _patchedInfo = info;
        _origMission = info.StartingMissionPath;
        _origActions = info.StartingActionsPath;
        if (set.StartingMission != null)
            info.StartingMissionPath = set.StartingMission.Length > 0 ? set.StartingMission : null;
        if (set.StartingActions != null)
            info.StartingActionsPath = set.StartingActions.Length > 0 ? set.StartingActions : null;
        _flagsToApply.Clear();
        _flagsToApply.AddRange(set.Flags);
        Console.WriteLine($"[Phases] 主机按开局阶段 {id} 的预设 \"{set.Title}\" 开新游戏：mission={info.StartingMissionPath ?? "(none)"} actions={info.StartingActionsPath ?? "(none)"} flags={set.Flags.Count}");
    }

    /// <summary>进入游戏后加预设的 flag（只加在本机：终端的全局 flag 已经设成预设的了）</summary>
    private static void ApplyPendingFlags()
    {
        if (_flagsToApply.Count == 0 || !HncPause.GameRunning()) return;
        var flags = OS.currentInstance?.Flags;
        if (flags == null) return;
        foreach (var f in _flagsToApply)
            if (!flags.HasFlag(f)) flags.AddFlag(f);
        Console.WriteLine($"[Phases] 已添加开局预设 flag: {string.Join(", ", _flagsToApply)}");
        _flagsToApply.Clear();
    }

    /// <summary>
    /// 从选定阶段重开：备份主机现有的存档，再删掉，让这次按新游戏开始。
    /// 备份在游戏程序目录的 HNC_Backups/；存档在 HHBS 目录和账户根目录各有一份（同 RestoreHostSnapshot）。
    /// </summary>
    public static void BackupAndRemoveHostSave(string filePath)
    {
        try
        {
            string backupDir = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "HNC_Backups");
            System.IO.Directory.CreateDirectory(backupDir);
            string fileName = System.IO.Path.GetFileName(filePath);
            using (var st = SaveFileHelper.GetReadStream(filePath))
            {
                if (st != null)
                {
                    using var ms = new System.IO.MemoryStream();
                    st.CopyTo(ms);
                    string dst = System.IO.Path.Combine(backupDir, $"{DateTime.Now:yyyyMMdd-HHmmss}_{fileName}");
                    System.IO.File.WriteAllBytes(dst, ms.ToArray());
                    Console.WriteLine($"[Phases] 主机存档已备份到 {dst}");
                }
            }
            string hhbs = HostileHackerBreakinSequence.GetBaseDirectory();
            string? root = System.IO.Path.GetDirectoryName(hhbs.TrimEnd('\\', '/'));
            foreach (var p in new[] { System.IO.Path.Combine(hhbs, fileName), root == null ? null : System.IO.Path.Combine(root, fileName) })
                if (p != null && System.IO.File.Exists(p)) System.IO.File.Delete(p);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Phases] 备份 / 删除主机存档失败: {ex.Message}");
        }
    }

    /// <summary>每次开局 / 退出扩展页时清空（重新按 flag 判定）</summary>
    public static void Reset()
    {
        _phases = null;
        _started.Clear();
        _lastSent = "";
        _nextCheck = DateTime.MinValue;
    }
}
