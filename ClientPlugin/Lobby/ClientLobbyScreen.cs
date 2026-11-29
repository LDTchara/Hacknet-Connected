using System;
using Hacknet;
using Hacknet.Gui;
using HNC.Lobby;
using Microsoft.Xna.Framework;

namespace ClientPlugin;

/// <summary>
/// 客户端的准备大厅界面：账户列表点"登录"后打开。
/// 显示名单和准备状态，等待其他玩家和服务端开始；服务端准备完毕后自动进入游戏。
/// 游戏已经开始时（中途加入、掉线重连）直接显示 Start Game 按钮。
/// </summary>
internal class ClientLobbyScreen : GameScreen
{
    // 按钮 id 段：8940000 起
    private const int IdReady = 8940001;
    private const int IdStart = 8940002;
    private const int IdBack = 8940003;
    private const int IdRetry = 8940004;
    private const int IdPhaseBase = 8940100;
    private const int IdRoleBase = 8940200;

    private bool _leaving;

    private readonly LobbyChatBox _chat = new();

    public ClientLobbyScreen()
    {
        TransitionOnTime = TimeSpan.FromSeconds(0.3);
        TransitionOffTime = TimeSpan.FromSeconds(0.3);
        IsPopup = false;
    }

    public override void Update(GameTime gameTime, bool otherScreenHasFocus, bool coveredByOtherScreen)
    {
        base.Update(gameTime, otherScreenHasFocus, coveredByOtherScreen);
        if (_leaving) return;

        ClientLobby.Update();
        if (ClientLobby.ConsumeStartRequest())
        {
            StartGame();
            return;
        }

        if (!otherScreenHasFocus)
        {
            string? text = _chat.Update();
            if (text != null) ClientLobby.SendChat(text);
        }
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
        int bottomY = viewport.Height - 80;

        var server = ClientLobby.Server;
        var account = ClientLobby.Account;
        LobbyUi.Centered(GuiData.font, "PREPARATION LOBBY", cx, 20f, Color.White);
        LobbyUi.Centered(GuiData.smallfont,
            $"{server?.HostName}  ({server?.IP}:{server?.Port})   Account: {account?.Name}", cx, 62f, Color.Gray);

        if (_leaving) return;

        // 左：名单 / 状态；右：聊天
        LobbyUi.TwoColumns(viewport, out var listArea, out var chatArea);
        _chat.Draw(chatArea, ClientLobby.Chat, canSend: ClientLobby.Status == ClientLobbyStatus.Joined);
        int lx = listArea.X + listArea.Width / 2;

        if (ClientLobby.ReturnedFromGame)
            LobbyUi.Centered(GuiData.smallfont, "Connection lost during the game. Your progress was saved locally.",
                cx, 88f, Color.Orange);

        switch (ClientLobby.Status)
        {
            case ClientLobbyStatus.Connecting:
            case ClientLobbyStatus.Joining:
                LobbyUi.Centered(GuiData.smallfont,
                    ClientExtCheck.Current == ClientExtCheck.State.Hashing ? "Checking your extension files..." : "Connecting to the lobby...",
                    lx, 160f, Color.Yellow);
                break;

            case ClientLobbyStatus.ExtMismatch:
                DrawExtMismatch(listArea, lx);
                break;

            case ClientLobbyStatus.NotOpen:
                LobbyUi.Centered(GuiData.smallfont, "The server has not opened the lobby yet.", lx, 160f, Color.Yellow);
                LobbyUi.Centered(GuiData.smallfont, "You will join automatically when it opens.", lx, 186f, Color.Gray);
                break;

            case ClientLobbyStatus.Full:
                LobbyUi.Centered(GuiData.smallfont,
                    $"The server is full ({ClientLobby.FullCount} / {ClientLobby.FullCapacity}).", lx, 160f, Color.OrangeRed);
                DrawRetry(lx, 210, "Try Again");
                break;

            case ClientLobbyStatus.Kicked:
                LobbyUi.Centered(GuiData.smallfont, "You were removed from the lobby by the server.", lx, 160f, Color.OrangeRed);
                DrawRetry(lx, 210, "Rejoin");
                break;

            case ClientLobbyStatus.Disconnected:
                LobbyUi.Centered(GuiData.smallfont, "Disconnected from the server.", lx, 160f, Color.OrangeRed);
                LobbyUi.Centered(GuiData.smallfont, $"Reconnecting automatically in {ClientLobby.SecondsUntilRetry}s...", lx, 186f, Color.Gray);
                DrawRetry(lx, 230, "Reconnect Now");
                break;

            case ClientLobbyStatus.Joined:
                DrawJoined(listArea, lx, bottomY);
                break;
        }

        // 返回账户列表（开局中不允许离开，避免服务端已在进游戏时名单变化）
        if (ClientLobby.State?.Phase != LobbyPhase.Launching &&
            Button.doButton(IdBack, viewport.Width - 190, bottomY, 150, 36, "Back", Color.Gray))
        {
            ClientLobby.Leave();
            Leave();
        }
    }

    private void DrawJoined(Rectangle listArea, int cx, int bottomY)
    {
        var state = ClientLobby.State;
        if (state == null)
        {
            LobbyUi.Centered(GuiData.smallfont, "Joined. Waiting for lobby state...", cx, 160f, Color.Gray);
            return;
        }

        if (!ClientLobby.ReturnedFromGame)
            LobbyUi.Centered(GuiData.smallfont, "Clients: " + LobbyUi.CapacityText(state), cx, 88f, Color.White);

        float y = LobbyUi.DrawRoster(state, listArea, ClientNetworkManager.PlayerId);

        string status;
        Color statusColor = Color.Gray;
        switch (state.Phase)
        {
            case LobbyPhase.Lobby when state.AllReady && !state.IsFull:
                status = "Everyone is ready. Waiting for the server to decide whether to start.";
                break;
            case LobbyPhase.Lobby when !state.HostReady && AllClientsReady(state):
                status = "Waiting for the server to get ready.";
                break;
            case LobbyPhase.Lobby:
                status = "Waiting for everyone to get ready.";
                break;
            case LobbyPhase.Launching:
                status = "The server is starting the game. You will enter automatically...";
                statusColor = Color.Yellow;
                break;
            case LobbyPhase.InGame:
                status = "The game is already running. You can enter now.";
                statusColor = Color.LightGreen;
                break;
            default:
                status = "";
                break;
        }
        LobbyUi.Centered(GuiData.smallfont, status, cx, y + 16f, statusColor);

        // 主线角色：开局前随时可选（换角色要重新准备）；开局后只有还没角色的人（中途加入）能选
        string myRole = ClientLobby.Self?.Role ?? "";
        bool needRole = state.Roles.Count > 0 && myRole.Length == 0;
        float below = y + 40;
        if (state.Phase == LobbyPhase.Lobby || (state.Phase == LobbyPhase.InGame && needRole))
            below = LobbyUi.DrawRolePicker(state, new Rectangle(listArea.X, (int)y + 46, listArea.Width, 90),
                ClientNetworkManager.PlayerId, myRole, IdRoleBase, enabled: true, allowNone: false, ClientLobby.SetRole);

        if (state.Phase == LobbyPhase.Lobby)
        {
            bool ready = ClientLobby.Self?.Ready == true;
            if (needRole)
            {
                Button.doButton(IdReady, cx - 110, bottomY, 220, 36, "Pick a role first", Color.DimGray);
            }
            else if (Button.doButton(IdReady, cx - 110, bottomY, 220, 36,
                ready ? "Cancel Ready" : "Ready", ready ? Color.Gray : Color.LightGreen))
            {
                ClientLobby.SetReady(!ready);
            }
        }
        else if (ClientLobby.CanStartNow)
        {
            if (needRole)
            {
                Button.doButton(IdStart, cx - 110, bottomY, 220, 36, "Pick a role first", Color.DimGray);
                return;
            }

            bool offer = ClientPhases.ShouldOffer(state);
            if (offer)
                DrawPhasePicker(listArea, (int)below + 4, bottomY - 10);

            // 选了阶段预设时由预设自动进入；没选时照常可以直接开始：
            // 有存档 → 继续存档；没有 → 从扩展默认起点开新游戏
            bool hasSave = ClientPhases.HasSave;
            string label = !offer ? "Start Game" : hasSave ? "Continue from save" : "Start without preset";
            if (ClientPhases.Chosen == null &&
                Button.doButton(IdStart, cx - 110, bottomY, 220, 36, label,
                    !offer || hasSave ? Color.LightGreen : Color.Gray))
            {
                StartGame();
            }
        }
    }

    /// <summary>
    /// 中途加入时的阶段预设列表（本角色可用的）：已经过去的阶段不能选；
    /// 正在进行的阶段点 Join now 立即进入；还没开始的点 Wait for it，开始后自动进入。
    /// </summary>
    private static void DrawPhasePicker(Rectangle area, int top, int bottom)
    {
        var font = GuiData.smallfont;
        var options = ClientPhases.OptionsForRole();
        var current = ClientPhases.Current;
        var chosen = ClientPhases.Chosen;

        LobbyUi.Text(font, $"Choose a starting point (role: {ClientPhases.Role})", area.X + 8, top, Color.LightGreen);
        int y = top + LobbyUi.RowHeight + 4;
        if (ClientPhases.HasSave)
        {
            // 有存档的人：不选就继续存档；选了预设会备份旧存档后按预设开新游戏
            LobbyUi.Text(GuiData.tinyfont, "You have a save. Pick a phase only if your save is behind; the old save will be backed up.",
                area.X + 8, y - 4, Color.Yellow);
            y += LobbyUi.RowHeight - 6;
        }

        for (int i = 0; i < options.Count && y + LobbyUi.RowHeight <= bottom; i++)
        {
            var p = options[i];
            bool started = ClientPhases.IsStarted(p);
            bool isCurrent = p == current;
            bool passed = started && !isCurrent;

            string status = passed ? "PASSED" : isCurrent ? "IN PROGRESS" : "NOT STARTED";
            Color color = passed ? Color.Gray : isCurrent ? Color.LightGreen : Color.White;
            LobbyUi.Text(font, $"[{p.Id}] {p.Title}", area.X + 8, y, color);
            LobbyUi.Text(font, status, area.X + area.Width * 0.5f, y, color * 0.8f);

            int bx = area.Right - 130;
            if (chosen == p)
            {
                if (Button.doButton(IdPhaseBase + i, bx, y, 124, 22, "Cancel", Color.Gray))
                    ClientPhases.ClearChoice();
            }
            else if (chosen == null && ClientPhases.CanChoose(p))
            {
                if (Button.doButton(IdPhaseBase + i, bx, y, 124, 22,
                    started ? "Join now" : "Wait for it", started ? Color.LightGreen : Color.LightBlue))
                    ClientPhases.Choose(p);
            }
            y += LobbyUi.RowHeight;

            if (!string.IsNullOrEmpty(p.Description) && y + LobbyUi.RowHeight <= bottom)
            {
                LobbyUi.Text(GuiData.tinyfont, p.Description, area.X + 24, y, Color.Gray);
                y += LobbyUi.RowHeight - 6;
            }
        }

        if (chosen != null && !ClientPhases.ChosenReady)
            LobbyUi.Text(font, $"Waiting for phase {chosen.Id} to start. You will enter automatically.",
                area.X + 8, Math.Min(y + 6, bottom), Color.Yellow);
    }

    /// <summary>扩展文件和服务端不一致：列出差异（最多显示能放下的行数，完整列表在日志里）</summary>
    private static void DrawExtMismatch(Rectangle area, int cx)
    {
        LobbyUi.Centered(GuiData.smallfont, "Your extension files do not match the server's. Connection refused.", cx, 150f, Color.OrangeRed);
        LobbyUi.Centered(GuiData.tinyfont, "Update or restore these files (the full list is in the log), then press Check Again.", cx, 176f, Color.Gray);

        var problems = ClientExtCheck.Problems;
        int y = 204, maxY = area.Bottom - 60;
        int shown = 0;
        foreach (var line in problems)
        {
            if (y + 18 > maxY) break;
            Color c = line.StartsWith("MISSING") ? Color.Yellow : line.StartsWith("EXTRA") ? Color.LightBlue : Color.OrangeRed;
            LobbyUi.Text(GuiData.tinyfont, line, area.X + 8, y, c);
            y += 18;
            shown++;
        }
        if (shown < problems.Count)
            LobbyUi.Text(GuiData.tinyfont, $"... and {problems.Count - shown} more", area.X + 8, y, Color.Gray);

        DrawRetry(cx, area.Bottom - 40, "Check Again");
    }

    private static void DrawRetry(int cx, int y, string label)
    {
        if (Button.doButton(IdRetry, cx - 90, y, 180, 32, label, Color.LightBlue))
            ClientLobby.Retry();
    }

    private static bool AllClientsReady(LobbyState s)
    {
        foreach (var m in s.Members) if (!m.Ready) return false;
        return true;
    }

    /// <summary>进入游戏：关掉大厅界面，走原有的 GameLauncher 流程（种子、存档在加入大厅时已经收到）</summary>
    private void StartGame()
    {
        var server = ClientLobby.Server;
        var account = ClientLobby.Account;

        // 主线角色：按大厅的分配生成"Config.tmp 内容"，GameLauncher 里的 PlayerConfigLoader 随后读它。
        // 必须在 End() 之前（End 会清掉大厅状态）
        var lobby = ClientLobby.State;
        string ext = Hacknet.Extensions.ExtensionLoader.ActiveExtensionInfo?.GetFullFolderPath() ?? "";
        RoleConfig.Override = lobby != null && ext.Length > 0
            ? RoleConfig.Build(lobby, ClientLobby.Self?.Role, System.IO.Path.Combine(ext, "Config.tmp"))
            : null;

        ClientLobby.End();
        Leave();
        if (server != null && account != null)
        {
            ClientPhases.PrepareForStart();   // 选了阶段预设就加载它（没选则什么都不做）
            ClientLobby.MarkInSession();
            GameLauncher.LoginAndStart(server, account);
        }
    }

    private void Leave()
    {
        if (_leaving) return;
        _leaving = true;
        ExitScreen();
    }
}
