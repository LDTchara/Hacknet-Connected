using System;
using Hacknet;
using HNC.Pause;
using Microsoft.Xna.Framework.Input;

namespace ServerPlugin;

/// <summary>
/// 服务端游戏这一侧的全员暂停：按终端下发的 HNC_PAUSE 暂停/恢复本机，
/// 主机在游戏里按 F8 请求全员暂停、F9 强制继续（不再等掉线的人）。
/// 权威状态在终端（PauseManager）。都在游戏主线程调用（GameUpdatePatch 后置补丁，暂停时照常执行）。
/// </summary>
internal static class ServerPause
{
    private const Keys PauseKey = Keys.F8;
    private const Keys ResumeKey = Keys.F9;

    // ── 与终端断开：冻结本机等重连 ──
    private const Keys OfflineKey = Keys.F10;
    private const string OfflineHint = "F10: stop waiting and continue offline";
    private static bool _linkLost;
    private static DateTime _linkLostAt;
    private static bool _offline;
    private static bool _offlineWasDown;

    /// <summary>游戏中与终端断开：冻结本机（客户端那边由终端全员暂停），自动重连后解除；等太久可以 F10 离线继续</summary>
    private static void UpdateLink()
    {
        bool lost = ServerManager.IsActive && ServerManager.IsServerMode && HncPause.GameRunning() && !ServerManager.IsConnected;
        bool down = Keyboard.GetState().IsKeyDown(OfflineKey);
        if (lost)
        {
            if (!_linkLost)
            {
                _linkLost = true;
                _offline = false;
                _linkLostAt = DateTime.UtcNow;
                HncPause.Set(HncPause.ReasonNet, "Lost connection to the server console. Reconnecting...");
            }
            else if (!_offline && (DateTime.UtcNow - _linkLostAt).TotalSeconds > 10)
            {
                if (HncPause.HostHint != OfflineHint) HncPause.HostHint = OfflineHint;
                if (down && !_offlineWasDown && Game1.getSingleton()?.IsActive == true)
                {
                    _offline = true;
                    HncPause.ClearAll();
                    HncPause.HostHint = "";
                }
            }
        }
        else if (_linkLost)
        {
            _linkLost = false;
            HncPause.Clear(HncPause.ReasonNet);
            if (HncPause.HostHint == OfflineHint) HncPause.HostHint = "";
        }
        _offlineWasDown = down;
    }

    private static bool _pauseWasDown;
    private static bool _resumeWasDown;

    public static bool TryHandlePipeMessage(string msg)
    {
        if (!PauseProtocol.TryDecodeState(msg, out bool paused, out string text)) return false;

        if (paused)
        {
            HncPause.Set(HncPause.ReasonGlobal, text);
            HncPause.HostHint = "F9: continue now (stop waiting)";
        }
        else
        {
            HncPause.Clear(HncPause.ReasonGlobal);
            HncPause.HostHint = "";
        }
        return true;
    }

    /// <summary>每帧：主机快捷键（只在游戏中、窗口有焦点时）</summary>
    public static void Update()
    {
        UpdateLink();
        var kb = Keyboard.GetState();
        bool pauseDown = kb.IsKeyDown(PauseKey);
        bool resumeDown = kb.IsKeyDown(ResumeKey);

        bool focused = Game1.getSingleton()?.IsActive == true;
        if (focused && HncPause.GameRunning() && ServerManager.IsConnected)
        {
            if (pauseDown && !_pauseWasDown && !HncPause.HasReasons)
                ServerManager.SendToConsole(PauseProtocol.Request + "1");
            if (resumeDown && !_resumeWasDown && HncPause.HasReasons)
                ServerManager.SendToConsole(PauseProtocol.Request + "0");
        }

        _pauseWasDown = pauseDown;
        _resumeWasDown = resumeDown;
    }

    /// <summary>退出扩展页时清空</summary>
    public static void Reset()
    {
        HncPause.ClearAll();
        HncPause.HostHint = "";
    }
}
