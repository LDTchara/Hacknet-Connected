using System;
using Hacknet;
using Hacknet.Gui;
using HNC.Lobby;
using Microsoft.Xna.Framework;

namespace ServerPlugin;

/// <summary>
/// 服务端游戏里的准备大厅界面：终端 start 后弹出，开局（LAUNCH_SERVER）时关闭。
/// 显示客户端人数、名单和准备状态；主机可以准备 / 取消准备、移出客户端；
/// 全员准备但人数不足时弹出"是否强制开始"确认框。
/// </summary>
internal class ServerLobbyScreen : GameScreen
{
    // 按钮 id 段：8930000 起（避开原版和其它插件界面）
    private const int IdReady = 8930001;
    private const int IdForce = 8930002;
    private const int IdDecline = 8930003;
    private const int IdClose = 8930004;
    private const int IdKickBase = 8930100;
    private const int IdRoleBase = 8930200;
    private const int IdPhaseBase = 8930300;

    private readonly LobbyChatBox _chat = new();

    public ServerLobbyScreen()
    {
        TransitionOnTime = TimeSpan.FromSeconds(0.3);
        TransitionOffTime = TimeSpan.FromSeconds(0.3);
        IsPopup = false;
    }

    public override void Update(GameTime gameTime, bool otherScreenHasFocus, bool coveredByOtherScreen)
    {
        base.Update(gameTime, otherScreenHasFocus, coveredByOtherScreen);
        if (otherScreenHasFocus || IsExiting) return;

        string? text = _chat.Update();
        if (text != null && ServerManager.IsConnected && ServerLobby.State != null)
            ServerLobby.SendChat(text);
    }

    public override void UnloadContent()
    {
        base.UnloadContent();
        ServerLobby.OnScreenUnloaded(this);
    }

    public override void HandleInput(InputState input)
    {
        base.HandleInput(input);
        GuiData.doInput(input);
    }

    public override void Draw(GameTime gameTime)
    {
        base.Draw(gameTime);
        PostProcessor.begin();
        ScreenManager.GraphicsDevice.Clear(Color.Black);
        GuiData.startDraw();
        try
        {
            DrawContent();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Lobby] 界面绘制错误: {ex.Message}");
        }
        GuiData.endDraw();
        PostProcessor.end();
    }

    private void DrawContent()
    {
        Rectangle viewport = ScreenManager.GraphicsDevice.Viewport.Bounds;
        int cx = viewport.Width / 2;
        var state = ServerLobby.State;

        LobbyUi.Centered(GuiData.font, "PREPARATION LOBBY", cx, 20f, Color.White);
        LobbyUi.Centered(GuiData.smallfont, "Server: " + ServerLobby.ServerName, cx, 62f, Color.Gray);

        // 与终端断开：大厅无法继续，只能关闭
        if (!ServerManager.IsConnected)
        {
            LobbyUi.Centered(GuiData.smallfont, "Lost connection to the server terminal.", cx, 140f, Color.OrangeRed);
            if (Button.doButton(IdClose, cx - 80, 190, 160, 32, "Close", Color.Gray))
                ServerLobby.Reset();
            return;
        }

        if (state == null)
        {
            LobbyUi.Centered(GuiData.smallfont, "Waiting for lobby state from the terminal...", cx, 140f, Color.Gray);
            return;
        }

        LobbyUi.Centered(GuiData.smallfont, "Clients: " + LobbyUi.CapacityText(state), cx, 88f,
            state.Capacity > 0 && state.Count >= state.Capacity ? Color.LightGreen : Color.White);

        bool prompt = ServerLobby.ForcePrompt.HasValue && state.Phase == LobbyPhase.Lobby;
        bool canAct = state.Phase == LobbyPhase.Lobby && !prompt;

        // 左：名单（每个客户端一行，右侧 Kick）；右：聊天
        LobbyUi.TwoColumns(viewport, out var listArea, out var chatArea);
        _chat.Draw(chatArea, ServerLobby.Chat, canSend: true);
        int listCx = listArea.X + listArea.Width / 2;
        float y = LobbyUi.DrawRoster(state, listArea, selfPlayerId: int.MinValue, (m, row) =>
        {
            if (!canAct) return;
            if (Button.doButton(IdKickBase + m.PlayerId, row.Right - 70, row.Y + 2, 64, 20, "Kick", new Color(200, 80, 80)))
                ServerLobby.Kick(m.PlayerId);
        });

        // 状态说明
        string status = state.Phase switch
        {
            LobbyPhase.Lobby when state.AllReady && !state.IsFull => "Everyone is ready, but the lobby is not full.",
            LobbyPhase.Lobby => $"Waiting for everyone to get ready ({ReadyCount(state)}/{state.Count + 1}).",
            LobbyPhase.Launching => "Starting the game...",
            LobbyPhase.InGame => "Game in progress.",
            _ => ""
        };
        LobbyUi.Centered(GuiData.smallfont, status, listCx, y + 16f, Color.Gray);

        // 主机的主线角色（可不选：None = 沿用自己 Config.tmp 的第一行，例如 p0）
        if (canAct)
        {
            float below = LobbyUi.DrawRolePicker(state, new Rectangle(listArea.X, (int)y + 46, listArea.Width, 90), 0, state.HostRole,
                IdRoleBase, enabled: true, allowNone: true, ServerLobby.SetRole);
            DrawPhasePicker(state, listArea, (int)Math.Max(below, y + 46) + 10, viewport.Height - 100);
        }
        else if (state.StartPhase.Length > 0 && state.Phase == LobbyPhase.Launching)
        {
            LobbyUi.Centered(GuiData.smallfont, "Restarting the world from phase " + LobbyUi.Clean(state.StartPhase) + "...", listCx, y + 46, Color.Yellow);
        }

        // 准备 / 取消准备
        if (canAct)
        {
            bool ready = state.HostReady;
            if (Button.doButton(IdReady, listCx - 110, viewport.Height - 80, 220, 36,
                ready ? "Cancel Ready" : "Ready", ready ? Color.Gray : Color.LightGreen))
            {
                ServerLobby.SetReady(!ready);
            }
        }

        if (prompt)
            DrawForcePrompt(viewport, ServerLobby.ForcePrompt!.Value);
    }

    /// <summary>
    /// 开局阶段（扩展有 HNC_Phases.xml 时）：默认照常开局；选了某个阶段，所有人都按自己角色在这一阶段的预设开新游戏，
    /// 旧存档备份，终端的全局状态清空后以预设的 flag 起步。
    /// </summary>
    private static void DrawPhasePicker(LobbyState state, Rectangle area, int top, int bottom)
    {
        var defs = ServerLobby.PhaseDefs;
        if (defs.Count == 0 || top + 60 > bottom) return;

        LobbyUi.Text(GuiData.smallfont, "Start from:", area.X + 8, top, Color.LightGreen);
        int x = area.X + 8, y = top + 24, w = 170, h = 24, gap = 6;

        void Option(int id, string label, bool selected, Action onClick)
        {
            if (x + w > area.Right - 8) { x = area.X + 8; y += h + gap; }
            if (y + h > bottom) return;
            if (Button.doButton(id, x, y, w, h, (selected ? "> " : "") + label, selected ? Color.LightGreen : Color.Gray))
                onClick();
            x += w + gap;
        }

        Option(IdPhaseBase, "Normal start", state.StartPhase.Length == 0, () => ServerLobby.SetStartPhase(null));
        for (int i = 0; i < defs.Count; i++)
        {
            var p = defs[i];
            if (p.Sets.Count == 0) continue;   // 没有任何角色的预设：选了也只是从默认起点开始
            Option(IdPhaseBase + 1 + i, LobbyUi.Clean(p.Title), p.Id.Equals(state.StartPhase, StringComparison.OrdinalIgnoreCase),
                () => ServerLobby.SetStartPhase(p));
        }

        if (state.StartPhase.Length > 0 && y + h + gap + 18 <= bottom)
            LobbyUi.Text(GuiData.tinyfont, "Everyone starts a NEW game from this phase. Current saves and the server's global state are backed up and reset.",
                area.X + 8, y + h + gap, Color.Yellow);
    }

    /// <summary>全员已准备但人数不足：询问是否强制开始（不建议）</summary>
    private static void DrawForcePrompt(Rectangle viewport, (int Count, int Capacity) p)
    {
        var box = LobbyUi.DialogBox(viewport, 620, 210);
        int cx = box.X + box.Width / 2;
        LobbyUi.Centered(GuiData.font, "NOT ENOUGH PLAYERS", cx, box.Y + 16, Color.OrangeRed);
        LobbyUi.Centered(GuiData.smallfont, $"Clients: {p.Count} / {p.Capacity}. Everyone in the lobby is ready.", cx, box.Y + 62, Color.White);
        LobbyUi.Centered(GuiData.smallfont, "Force start anyway? NOT recommended:", cx, box.Y + 88, Color.White);
        LobbyUi.Centered(GuiData.smallfont, "the extension's story presets usually break with fewer players.", cx, box.Y + 110, Color.Gray);

        if (Button.doButton(IdForce, cx - 200, box.Bottom - 52, 180, 34, "Force Start", new Color(220, 120, 40)))
            ServerLobby.ForceStart();
        if (Button.doButton(IdDecline, cx + 20, box.Bottom - 52, 180, 34, "Wait for players", Color.Gray))
            ServerLobby.DeclineForceStart();
    }

    private static int ReadyCount(LobbyState s)
    {
        int n = s.HostReady ? 1 : 0;
        foreach (var m in s.Members) if (m.Ready) n++;
        return n;
    }
}
