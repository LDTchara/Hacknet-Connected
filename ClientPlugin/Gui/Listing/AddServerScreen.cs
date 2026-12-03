using System;
using System.Collections.Generic;
using System.Linq;
using Hacknet;
using Hacknet.Gui;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace ClientPlugin.Listing;

public class AddServerScreen : GameScreen
{
    private string terminalString = "";
    private List<string> history = new();
    private List<string> prompts = new()
    {
        "HOST NAME :",
        "IP ADDRESS :",
        "PORT :"
    };
    private List<string> answers = new();
    private int promptIndex = 0;
    private bool isReady = false;
    private bool nameError = false;

    private AvailableServer? editingServer;
    private bool isEditMode;

    public AddServerScreen() { }
    public AddServerScreen(AvailableServer serverToEdit)
    {
        editingServer = serverToEdit;
        isEditMode = true;
    }

    public override void LoadContent()
    {
        base.LoadContent();
        history.Clear();
        if (isEditMode && editingServer != null)
        {
            history.Add("-- EDIT SERVER --");
            history.Add("Press ENTER to keep current value or modify it.");
            answers = new List<string>
            {
                editingServer.HostName,
                editingServer.IP,
                editingServer.Port.ToString()
            };
            terminalString = answers[0];
        }
        else
        {
            history.Add("-- ADD NEW SERVER --");
            history.Add("Enter server details:");
            terminalString = "";
        }
        promptIndex = 0;
        isReady = false;
        TextBox.cursorPosition = terminalString.Length;
        nameError = false;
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
        Rectangle viewport = ScreenManager.GraphicsDevice.Viewport.Bounds;
        Rectangle dest = new(
            viewport.Width / 4, viewport.Height / 4,
            viewport.Width / 2, viewport.Height / 2
        );
        GuiData.spriteBatch.Draw(Utils.white, dest, new Color(15, 15, 15));

        string currentPrompt = isReady
            ? (isEditMode ? "READY - PRESS ENTER OR SAVE TO UPDATE" : "READY - PRESS ENTER TO SAVE")
            : prompts[promptIndex];

        SpriteFont font = GuiData.smallfont;
        int promptWidth = (int)(font.MeasureString(currentPrompt).X + 12f);
        int y = dest.Y + 60;
        int x = dest.X + 40;

        GuiData.spriteBatch.DrawString(font, currentPrompt, new Vector2(x, y), Color.White);

        if (!isReady)
        {
            TextBox.MaskingText = false;
            terminalString = TextBox.doTerminalTextField(
                8810202,
                x + promptWidth, y - 2,
                dest.Width - promptWidth - 80, 20, 1,
                terminalString, GuiData.UISmallfont
            );
        }

        if (TextBox.BoxWasActivated)
        {
            string displayStr = terminalString;
            bool advanced = AttemptAdvance(displayStr);
            if (advanced)
            {
                if (!nameError)
                    history.Add(currentPrompt + " " + displayStr);
                terminalString = "";
                TextBox.cursorPosition = 0;
                nameError = false;
                if (isEditMode && !isReady && promptIndex < answers.Count)
                {
                    terminalString = answers[promptIndex];
                    TextBox.cursorPosition = terminalString.Length;
                }
            }
            else
            {
                nameError = true;
                terminalString = "";
                TextBox.cursorPosition = 0;
            }
            TextBox.BoxWasActivated = false;
        }

        if (!isReady && promptIndex > 0)
        {
            int backBtnX = dest.X + 10;
            int backBtnY = dest.Y + dest.Height - 40;
            if (Button.doButton(8810207, backBtnX, backBtnY, 80, 25, "Back", Color.Gray))
                GoBack();
        }

        y += 50;
        float lineHT = GuiData.ActiveFontConfig.tinyFontCharHeight + 10f;
        Vector2 pos = new Vector2(x, y);
        for (int i = history.Count - 1; i >= 0; i--)
        {
            if (pos.Y + lineHT > dest.Y + dest.Height - 120) break;
            GuiData.spriteBatch.DrawString(GuiData.tinyfont, history[i], pos, Color.White * 0.6f);
            pos.Y += lineHT;
        }

        int btnY2 = dest.Y + dest.Height - 60;

        if (isReady)
        {
            if (Button.doButton(8810209, x, btnY2 - 40, 100, 25, "Back", Color.Gray))
                GoBack();

            if (Button.doButton(8810204, x, btnY2, 150, 30, "SAVE", Color.White) ||
                Utils.keyPressed(GuiData.lastInput, Keys.Enter, null))
                SaveServer();
        }

        if (Button.doButton(8810206, x + dest.Width - 150 - 80, btnY2, 150, 25, "CANCEL", new Color(125, 82, 82)))
            ExitScreen();

        GuiData.endDraw();
        PostProcessor.end();
    }

    private bool AttemptAdvance(string answer)
    {
        if (string.IsNullOrWhiteSpace(answer) && promptIndex == 0)
        {
            history.Add("ERROR: Host name cannot be empty.");
            return false;
        }

        if (promptIndex == 0 && !isEditMode)
        {
            if (ClientProfileStorage.Servers.Any(s =>
                s.HostName.Equals(answer, StringComparison.OrdinalIgnoreCase)))
            {
                history.Add($"ERROR: Server '{answer}' already exists.");
                return false;
            }
        }

        // 这一步已经有答案（保存失败后重填、回退后再前进）就覆盖，不要追加：
        // 追加会让 answers 和 prompts 错位，保存时一直读到旧的错误值
        if (promptIndex < answers.Count)
            answers[promptIndex] = answer;
        else
            answers.Add(answer);

        promptIndex++;
        if (promptIndex >= prompts.Count)
            isReady = true;
        return true;
    }

    private void GoBack()
    {
        if (isReady)
        {
            isReady = false;
            promptIndex = prompts.Count - 1;
            if (promptIndex < answers.Count)
            {
                answers[promptIndex] = "";
                terminalString = "";
                TextBox.cursorPosition = 0;
            }
        }
        else
        {
            if (promptIndex <= 0) return;
            if (promptIndex < answers.Count)
                answers[promptIndex] = terminalString;
            else
                answers.Add(terminalString);
            promptIndex--;
        }
        if (promptIndex < answers.Count)
            terminalString = answers[promptIndex];
        else
            terminalString = "";
        TextBox.cursorPosition = terminalString.Length;
        history.Add($"--- Back to {prompts[promptIndex]} ---");
        nameError = false;
    }

    private void SaveServer()
    {
        if (!int.TryParse(answers[2], out int port))
        {
            history.Add("INVALID PORT NUMBER. TRY AGAIN.");
            promptIndex = prompts.Count - 1;
            isReady = false;
            terminalString = answers[2];
            TextBox.cursorPosition = terminalString.Length;
            return;
        }

        string hostName = answers[0];
        string ip = answers[1];

        if (isEditMode && editingServer != null)
        {
            // 编辑模式：更新
            editingServer.HostName = hostName;
            editingServer.IP = ip;
            editingServer.Port = port;
            ClientProfileStorage.Save();
            history.Add($"SERVER UPDATED: {hostName} ({ip}:{port})");
        }
        else
        {
            // 新增
            var server = new AvailableServer
            {
                LocalID = Guid.NewGuid().ToString("N").Substring(0, 8),
                HostName = hostName,
                IP = ip,
                Port = port,
                FolderPath = System.IO.Path.Combine(ClientProfileStorage.StorageDir, "Client", hostName)
            };
            ClientProfileStorage.AddServer(server);
            history.Add($"SERVER ADDED: {hostName} ({ip}:{port})");
        }

        history.Add("Press CANCEL or ESC to return.");
        ExitScreen();
    }
}
