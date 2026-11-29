using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Hacknet;
using Hacknet.Gui;
using HarmonyLib;
using HNC.Chat;
using HNC.IrcChat;
using HNC.Lobby;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace HNC.Mail;

/// <summary>
/// 邮件服务器界面里的写信界面（任何邮件服务器、任何登录的账户）：
/// 收件箱顶部的 Compose、看信界面的 Write Back 打开；收件人 / 主题 / 正文三个输入框。
/// - Tab：补全（多个候选时循环）；没有候选时跳到下一个输入框。
/// - 收件人补全：在线玩家、本服务器已知的账户、@ 后面的邮件服务器。
/// - 正文补全：@IP（已发现的节点）、@IP -p（附上账户密码），写法同 IRC / DHS，发出后是原版的 LINK / ACCOUNT 按钮。
/// - Enter：收件人 / 主题里跳到下一个框，正文里换行；Ctrl+Enter 发送。
/// 有焦点时屏蔽终端输入（TerminalInputBlocker）。绘制异常只记一次日志，不让游戏崩溃。
/// </summary>
[HarmonyPatch(typeof(MailServer))]
internal static class MailComposer
{
    private const int IdCompose = 70114001, IdBack = 70114002, IdSend = 70114003, IdWriteBack = 70114004;
    private const int IdTo = 70114010, IdSubject = 70114011, IdBody = 70114012, IdCandidate = 70114020;
    private const int MaxCandidates = 6, RowHeight = 20;

    private sealed class Box
    {
        public readonly int Id;
        public readonly ChatEditorModel Model;
        public readonly bool Multi;
        public int Scroll;
        public Rectangle Rect;

        public Box(int id, int maxLength, bool multi)
        {
            Id = id;
            Multi = multi;
            Model = new ChatEditorModel { MaxLength = maxLength, LineLimit = multi ? 60 : 1 };
        }
    }

    private static readonly Box To = new(IdTo, 300, false), Subject = new(IdSubject, MailBus.MaxSubject, false), Body = new(IdBody, MailBus.MaxBody, true);
    private static readonly Box[] Boxes = { To, Subject, Body };
    private static readonly Stopwatch Clock = Stopwatch.StartNew();

    private static WeakReference? _server;
    private static string _account = "";
    private static string _status = "";
    private static Color _statusColor = Color.Gray;
    private static long _lastDraw = long.MinValue / 2;
    private static Rectangle _list = Rectangle.Empty;
    private static bool _errorLogged;
    private static int _frames;

    // Tab 循环
    private static Box? _cycleBox;
    private static List<(string Show, string Text, int Cursor)>? _cycle;
    private static int _cycleIndex;

    /// <summary>玩家正在写信的输入框里打字（最近 200 毫秒内画过）</summary>
    public static bool IsTyping => Boxes.Any(b => GuiData.active == b.Id) && Clock.ElapsedMilliseconds - _lastDraw < 200;

    private static bool IsOpen(MailServer m) =>
        _server != null && ReferenceEquals(_server.Target, m) && m.userFolder != null && _account == m.user.name;

    private static void Open(MailServer m, string to, string subject)
    {
        // 换了服务器 / 账户，或是回信：不留旧草稿
        foreach (var b in Boxes) { b.Model.Clear(); b.Scroll = 0; }
        To.Model.Set(to, to.Length);
        Subject.Model.Set(subject.Length > MailBus.MaxSubject ? subject.Substring(0, MailBus.MaxSubject) : subject, 0);
        _server = new WeakReference(m);
        _account = m.user.name;
        _status = "";
        ResetCycle();
        GuiData.active = to.Length > 0 ? IdBody : IdTo;
    }

    private static void Close()
    {
        _server = null;
        if (Boxes.Any(b => GuiData.active == b.Id)) GuiData.active = -1;
    }

    // ═══════════════════════════════════════════════ 入口按钮

    [HarmonyPrefix]
    [HarmonyPatch(nameof(MailServer.doInboxDisplay))]
    private static bool InboxPrefix(MailServer __instance, Rectangle bounds, SpriteBatch sb)
    {
        if (!IsOpen(__instance)) return true;
        Guard(() => Draw(__instance, bounds, sb));
        return false;
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(MailServer.doInboxDisplay))]
    private static void InboxPostfix(MailServer __instance, Rectangle bounds)
    {
        if (IsOpen(__instance) || __instance.userFolder == null) return;
        Guard(() =>
        {
            if (Button.doButton(IdCompose, bounds.X + bounds.Width - 195, bounds.Y + 46, 95, 30, "Compose", __instance.themeColor))
                Open(__instance, "", "");
        });
    }

    [HarmonyPostfix]
    [HarmonyPatch(nameof(MailServer.doEmailViewerDisplay))]
    private static void ViewerPostfix(MailServer __instance, Rectangle bounds)
    {
        if (__instance.userFolder == null || __instance.emailData == null || __instance.emailData.Length < 4) return;
        Guard(() =>
        {
            // 原版 Reply（完成任务用）在左边，宽 300
            int x = bounds.X + 22 + 310, w = Math.Min(130, bounds.Right - 8 - x);
            if (w < 60 || !Button.doButton(IdWriteBack, x, bounds.Y + bounds.Height - 35, w, 30, "Write Back", null)) return;
            string subject = __instance.emailData[2];
            Open(__instance, __instance.emailData[1], subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? subject : "Re: " + subject);
            __instance.state = 3;
        });
    }

    private static void Guard(Action draw)
    {
        try { draw(); }
        catch (Exception ex)
        {
            if (_errorLogged) return;
            _errorLogged = true;
            Console.WriteLine($"[Mail] 写信界面绘制失败，已跳过: {ex}");
        }
    }

    // ═══════════════════════════════════════════════ 界面

    private static void Draw(MailServer m, Rectangle bounds, SpriteBatch sb)
    {
        var os = m.os;
        _lastDraw = Clock.ElapsedMilliseconds;
        _frames++;
        var font = GuiData.tinyfont;
        int lineH = (int)(GuiData.ActiveFontConfig.tinyFontCharHeight + 8f);
        m.drawBackingGradient(bounds, sb);

        int x = bounds.X + 10, w = bounds.Width - 20, y = bounds.Y + 20;
        if (Button.doButton(IdBack, bounds.X + 2, y, bounds.Width - 20 - m.corner.Width, 30, LocaleTerms.Loc("Return to Inbox"), os.darkBackgroundColor))
        {
            Close();
            return;
        }
        y += 38;
        LobbyUi.Text(font, $"From: {m.user.name}@{m.comp.name}", x, y, m.textColor);
        y += 20;

        const int labelW = 64;
        LobbyUi.Text(font, "To", x, y + 4, m.textColor);
        To.Rect = new Rectangle(x + labelW, y, w - labelW, lineH + 4);
        y += lineH + 10;
        LobbyUi.Text(font, "Subject", x, y + 4, m.textColor);
        Subject.Rect = new Rectangle(x + labelW, y, w - labelW, lineH + 4);
        y += lineH + 10;
        int bottom = bounds.Y + bounds.Height - 44;
        Body.Rect = new Rectangle(x, y, w, Math.Max(lineH + 4, bottom - y));

        // ── 鼠标 ──
        var mouse = GuiData.getMousePoint();
        if (GuiData.mouseWasPressed() && !_list.Contains(mouse))
        {
            var hit = Boxes.FirstOrDefault(b => b.Rect.Contains(mouse));
            if (hit != null)
            {
                GuiData.active = hit.Id;
                ClickToCursor(hit, mouse, font, lineH);
                ResetCycle();
            }
            else if (Boxes.Any(b => GuiData.active == b.Id)) GuiData.active = -1;
        }

        // ── 键盘 ──
        bool send = false;
        var focus = Boxes.FirstOrDefault(b => GuiData.active == b.Id);
        if (focus != null)
        {
            GuiData.willBlockTextInput = true;
            HandleKeys(os, m, focus, ref send);
            focus = Boxes.FirstOrDefault(b => GuiData.active == b.Id);
        }

        foreach (var b in Boxes) DrawBox(sb, font, b, lineH, b == Body ? "message…   @IP: link a node   @IP -p: with account   Ctrl+Enter: send" : b == To ? "recipient (Tab to complete), separate with ;" : "");

        // ── 候选（画在最上面；收件人在框下方，正文在框底部） ──
        DrawCandidates(os, m, sb, focus);

        // ── 底部 ──
        bool clicked = Button.doButton(IdSend, x, bounds.Y + bounds.Height - 36, 120, 28, LocaleTerms.Loc("Send"), m.themeColor);
        LobbyUi.Text(font, _status.Length > 0 ? _status : $"{Body.Model.Text.Length} / {MailBus.MaxBody}", x + 130, bounds.Y + bounds.Height - 30,
            _status.Length > 0 ? _statusColor : Color.Gray);
        if (send || clicked) Send(os, m);
    }

    private static void Send(OS os, MailServer m)
    {
        // 正文里的 @IP / @IP -p 变成附件（规则同 IRC / DHS：没发现的节点、密码不对都会拒绝）
        string body = Body.Model.Text;
        var attachments = new List<string>();
        string? error = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            var plan = MessageParser.Parse(body, new GameWorld(os, Array.Empty<string>()), MailBus.MaxBody);
            error = plan.Error;
            body = plan.Text;
            attachments = plan.Attachments.Distinct().ToList();
        }
        var failed = new List<(string Address, string Why)>();
        int sent = 0;
        error ??= MailBus.Send(os, m, To.Model.Text, Subject.Model.Text, body, attachments, out failed, out sent);

        if (error != null)
        {
            _status = error;
            _statusColor = Color.OrangeRed;
            return;
        }
        if (failed.Count > 0)
        {
            // 部分失败：收件人框只留失败的，再点 Send 只重发给他们
            string left = string.Join("; ", failed.Select(f => f.Address));
            To.Model.Set(left, left.Length);
            _status = $"Sent to {sent}. Failed: {failed[0].Address} ({failed[0].Why})" + (failed.Count > 1 ? $" and {failed.Count - 1} more" : "");
            _statusColor = Color.Orange;
            return;
        }
        os.write($"[Mail] {m.user.name}@{m.comp.name} → {To.Model.Text}");
        Close();
    }

    private static void HandleKeys(OS os, MailServer m, Box box, ref bool send)
    {
        var kb = GuiData.getKeyboadState();
        var last = GuiData.getLastKeyboadState();
        var model = box.Model;

        if (model.Insert(ChatInput.TakeText())) Edited();

        if (ChatInput.Pressed(Keys.Enter, kb, last))
        {
            if (kb.IsKeyDown(Keys.LeftControl) || kb.IsKeyDown(Keys.RightControl)) send = true;
            else if (box.Multi) { if (model.InsertNewline()) Edited(); }
            else Next(box);
        }
        if (ChatInput.Pressed(Keys.Tab, kb, last) && !Complete(os, m, box)) Next(box);

        if (ChatInput.Triggered(Keys.Back, kb, last)) { model.Backspace(); Edited(); }
        if (ChatInput.Triggered(Keys.Delete, kb, last)) { model.Delete(); Edited(); }
        if (ChatInput.Triggered(Keys.Left, kb, last)) model.Left();
        if (ChatInput.Triggered(Keys.Right, kb, last)) model.Right();
        // 正文自动换行：上下、行首行尾按看到的行走
        if (ChatInput.Triggered(Keys.Up, kb, last)) { if (box.Multi) MoveRow(box, -1); else model.Up(); }
        if (ChatInput.Triggered(Keys.Down, kb, last)) { if (box.Multi) MoveRow(box, 1); else model.Down(); }
        if (ChatInput.Triggered(Keys.Home, kb, last)) { if (box.Multi) RowEdge(box, false); else model.Home(); }
        if (ChatInput.Triggered(Keys.End, kb, last)) { if (box.Multi) RowEdge(box, true); else model.End(); }
    }

    // ═══════════════════════════════════════════════ 正文自动换行

    private static readonly Dictionary<char, float> _charWidth = new();
    private static SpriteFont? _charFont;
    private static List<(int Start, int Len)> _rows = new() { (0, 0) };
    private static string? _rowsText;
    private static int _rowsWidth;

    private static float CharWidth(SpriteFont font, char c)
    {
        if (!ReferenceEquals(font, _charFont)) { _charFont = font; _charWidth.Clear(); _rowsText = null; }
        if (!_charWidth.TryGetValue(c, out float w)) _charWidth[c] = w = Width(font, c.ToString()) + font.Spacing;
        return w;
    }

    /// <summary>正文按宽度折成看到的行（在全文里的起点和长度）；优先在空格处折，没有空格（中文、长串）按字折</summary>
    private static List<(int Start, int Len)> Rows(Box box)
    {
        var font = GuiData.tinyfont;
        string text = box.Model.Text;
        int maxW = Math.Max(40, box.Rect.Width - 14);
        CharWidth(font, 'a');   // 字体换了就作废缓存
        if (_rowsText == text && _rowsWidth == maxW) return _rows;
        _rowsText = text;
        _rowsWidth = maxW;

        var rows = new List<(int, int)>();
        int lineStart = 0;
        while (true)
        {
            int nl = text.IndexOf('\n', lineStart);
            int lineEnd = nl < 0 ? text.Length : nl;
            int start = lineStart;
            while (true)
            {
                float w = 0f;
                int space = -1, j = start;
                for (; j < lineEnd; j++)
                {
                    w += CharWidth(font, text[j]);
                    if (w > maxW && j > start) break;
                    if (text[j] == ' ') space = j;
                }
                if (j >= lineEnd) break;
                int cut = space > start ? space + 1 : j;
                rows.Add((start, cut - start));
                start = cut;
            }
            rows.Add((start, lineEnd - start));
            if (nl < 0) break;
            lineStart = nl + 1;
        }
        return _rows = rows;
    }

    /// <summary>光标所在的行：起点不超过光标的最后一行（正好在折行处算下一行）</summary>
    private static int RowOfCursor(Box box, List<(int Start, int Len)> rows)
    {
        int r = 0;
        for (int i = 0; i < rows.Count && rows[i].Start <= box.Model.Cursor; i++) r = i;
        return r;
    }

    private static int ColumnAt(string text, (int Start, int Len) row, float x)
    {
        var font = GuiData.tinyfont;
        float w = 0f;
        int i = 0;
        for (; i < row.Len; i++)
        {
            float c = CharWidth(font, text[row.Start + i]);
            if (w + c / 2f > x) break;
            w += c;
        }
        return row.Start + i;
    }

    private static void MoveRow(Box box, int delta)
    {
        var rows = Rows(box);
        string text = box.Model.Text;
        int r = RowOfCursor(box, rows), to = r + delta;
        if (to < 0) { box.Model.Set(text, 0); return; }
        if (to >= rows.Count) { box.Model.Set(text, text.Length); return; }
        float x = 0f;
        for (int i = rows[r].Start; i < box.Model.Cursor; i++) x += CharWidth(GuiData.tinyfont, text[i]);
        box.Model.Set(text, ClampToRow(rows, to, ColumnAt(text, rows[to], x)));
    }

    private static void RowEdge(Box box, bool end)
    {
        var rows = Rows(box);
        int r = RowOfCursor(box, rows);
        box.Model.Set(box.Model.Text, end ? ClampToRow(rows, r, rows[r].Start + rows[r].Len) : rows[r].Start);
    }

    /// <summary>软折行的行尾就是下一行的行首，停在最后一个字之前，光标才留在这一行</summary>
    private static int ClampToRow(List<(int Start, int Len)> rows, int r, int cursor) =>
        r + 1 < rows.Count && rows[r + 1].Start == cursor && rows[r].Len > 0 ? cursor - 1 : cursor;

    private static void DrawRows(SpriteBatch sb, SpriteFont font, Box box, int lineH, bool active)
    {
        var r = box.Rect;
        var rows = Rows(box);
        string text = box.Model.Text;
        int cur = RowOfCursor(box, rows);
        int visible = Math.Max(1, (r.Height - 4) / lineH);
        if (cur < box.Scroll) box.Scroll = cur;
        if (cur >= box.Scroll + visible) box.Scroll = cur - visible + 1;
        box.Scroll = Math.Max(0, Math.Min(box.Scroll, Math.Max(0, rows.Count - visible)));

        for (int i = 0; i < visible && box.Scroll + i < rows.Count; i++)
        {
            var row = rows[box.Scroll + i];
            int y = r.Y + 4 + i * lineH;
            string line = text.Substring(row.Start, row.Len);
            LobbyUi.Text(font, line, r.X + 5, y, Color.White);
            if (!active || box.Scroll + i != cur || _frames % 60 >= 40) continue;
            int col = Math.Max(0, Math.Min(box.Model.Cursor - row.Start, line.Length));
            sb.Draw(Utils.white, new Rectangle((int)(r.X + 5 + Width(font, line.Substring(0, col))), y, 1, lineH - 4), Color.White);
        }
    }

    private static void Edited()
    {
        _status = "";
        ResetCycle();
    }

    private static void Next(Box box)
    {
        GuiData.active = box == To ? IdSubject : box == Subject ? IdBody : IdTo;
        ResetCycle();
    }

    // ═══════════════════════════════════════════════ 补全

    /// <summary>候选：显示文字，以及选中后整个输入框的文字和光标</summary>
    private static List<(string Show, string Text, int Cursor)> Candidates(OS os, MailServer m, Box box)
    {
        var list = new List<(string, string, int)>();
        string text = box.Model.Text;
        int cursor = box.Model.Cursor;

        if (box == To)
        {
            int start = cursor == 0 ? 0 : text.LastIndexOfAny(new[] { ',', ';' }, cursor - 1) + 1;
            while (start < cursor && text[start] == ' ') start++;
            foreach (var s in MailBus.Suggest(os, m, text.Substring(start, cursor - start), MaxCandidates))
                list.Add((s, text.Substring(0, start) + s + text.Substring(cursor), start + s.Length));
        }
        else if (box == Body)
        {
            // 邮件没有 @提及：只补全节点链接和 -p
            foreach (var c in Completer.Suggest(text, cursor, new GameWorld(os, Array.Empty<string>()), MaxCandidates + 1))
            {
                if (c.Replacement == "@everyone") continue;
                string applied = Completer.Apply(text, cursor, c, true, out int nc);
                list.Add((c.Display, applied, nc));
            }
        }
        return list.Take(MaxCandidates).ToList();
    }

    private static bool Complete(OS os, MailServer m, Box box)
    {
        if (_cycle != null && _cycleBox == box) _cycleIndex = (_cycleIndex + 1) % _cycle.Count;
        else
        {
            var list = Candidates(os, m, box);
            // 收件人框空着时按 Tab 是要跳到下一个框，不是补全第一个玩家
            if (list.Count == 0 || (box == To && box.Model.IsEmpty)) return false;
            _cycle = list;
            _cycleBox = box;
            _cycleIndex = 0;
        }
        box.Model.Set(_cycle[_cycleIndex].Text, _cycle[_cycleIndex].Cursor);
        if (_cycle.Count == 1) ResetCycle();
        return true;
    }

    private static void ResetCycle()
    {
        _cycle = null;
        _cycleBox = null;
        _cycleIndex = 0;
    }

    private static void DrawCandidates(OS os, MailServer m, SpriteBatch sb, Box? focus)
    {
        _list = Rectangle.Empty;
        if (focus == null || focus == Subject) return;
        var list = _cycle != null && _cycleBox == focus ? _cycle : Candidates(os, m, focus);
        if (list.Count == 0) return;

        int h = list.Count * RowHeight, width = Math.Min(focus.Rect.Width, 400);
        _list = focus == To
            ? new Rectangle(focus.Rect.X, focus.Rect.Bottom + 1, width, h)
            : new Rectangle(focus.Rect.X, focus.Rect.Bottom - h - 2, width, h);
        sb.Draw(Utils.white, _list, Color.Black * 0.95f);
        for (int i = 0; i < list.Count; i++)
        {
            string label = (_cycle == list && i == _cycleIndex ? "> " : "  ") + LobbyUi.Clean(list[i].Show);
            if (!Button.doButton(IdCandidate + i, _list.X, _list.Y + i * RowHeight, width, RowHeight - 1, label, null)) continue;
            focus.Model.Set(list[i].Text, list[i].Cursor);
            ResetCycle();
            GuiData.active = focus.Id;
            break;
        }
    }

    // ═══════════════════════════════════════════════ 输入框

    private static float Width(SpriteFont font, string s) => s.Length == 0 ? 0f : font.MeasureString(LobbyUi.Clean(s)).X;

    private static int WindowStart(string line, int col, int maxW, SpriteFont font)
    {
        int start = 0;
        while (start < col && Width(font, line.Substring(start, col - start)) > maxW - 6) start++;
        return start;
    }

    private static void DrawBox(SpriteBatch sb, SpriteFont font, Box box, int lineH, string hint)
    {
        bool active = GuiData.active == box.Id;
        var r = box.Rect;
        LobbyUi.Fill(r, active ? GuiData.Default_Lit_Backing_Color : GuiData.Default_Dark_Background_Color);
        LobbyUi.Fill(new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), GuiData.Default_Light_Backing_Color);

        if (box.Model.IsEmpty && !active)
        {
            LobbyUi.Text(font, hint, r.X + 6, r.Y + 4, Color.Gray * 0.7f);
            return;
        }

        if (box.Multi)
        {
            DrawRows(sb, font, box, lineH, active);
            return;
        }

        string[] lines = box.Model.Lines();
        box.Model.GetCursorPosition(out int curLine, out int curCol);
        int visible = Math.Max(1, (r.Height - 4) / lineH);
        if (curLine < box.Scroll) box.Scroll = curLine;
        if (curLine >= box.Scroll + visible) box.Scroll = curLine - visible + 1;
        box.Scroll = Math.Max(0, Math.Min(box.Scroll, Math.Max(0, lines.Length - visible)));

        int maxW = r.Width - 12;
        for (int i = 0; i < visible && box.Scroll + i < lines.Length; i++)
        {
            int index = box.Scroll + i;
            string line = lines[index];
            int y = r.Y + 4 + i * lineH;
            int start = index == curLine ? WindowStart(line, curCol, maxW, font) : 0;
            string shown = line.Substring(start);
            while (shown.Length > 0 && Width(font, shown) > maxW) shown = shown.Substring(0, shown.Length - 1);
            LobbyUi.Text(font, shown, r.X + 5, y, Color.White);
            if (active && index == curLine && _frames % 60 < 40)
                sb.Draw(Utils.white, new Rectangle((int)(r.X + 5 + Width(font, line.Substring(start, curCol - start))), y, 1, lineH - 4), Color.White);
        }
    }

    private static void ClickToCursor(Box box, Point mouse, SpriteFont font, int lineH)
    {
        if (box.Multi)
        {
            var rows = Rows(box);
            int r = Math.Max(0, Math.Min(box.Scroll + (mouse.Y - box.Rect.Y - 4) / Math.Max(1, lineH), rows.Count - 1));
            box.Model.Set(box.Model.Text, ClampToRow(rows, r, ColumnAt(box.Model.Text, rows[r], mouse.X - box.Rect.X - 5)));
            return;
        }

        string[] lines = box.Model.Lines();
        int index = Math.Max(0, Math.Min(box.Scroll + (mouse.Y - box.Rect.Y - 4) / Math.Max(1, lineH), lines.Length - 1));
        string line = lines[index];
        box.Model.GetCursorPosition(out int curLine, out int curCol);
        int start = index == curLine ? WindowStart(line, curCol, box.Rect.Width - 12, font) : 0;
        int col = start;
        while (col < line.Length && Width(font, line.Substring(start, col + 1 - start)) <= mouse.X - box.Rect.X - 5) col++;
        box.Model.MoveTo(index, col);
    }
}
