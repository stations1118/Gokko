using Gokko.Common;

namespace Gokko.Client;

// 携帯電話（運転士・車掌）。液晶は 139×236 の座標で組む
public sealed partial class ExtensionPhoneForm
{
    private static readonly Color Blue = Color.FromArgb(31, 74, 130), Text1 = Color.FromArgb(18, 28, 44), Text2 = Color.FromArgb(80, 96, 120);
    private static readonly Color Alert = Color.FromArgb(190, 45, 35);

    private void PushKeitai(string id)
    {
        _lastOperation = DateTime.Now;
        if (!_open)
        {
            // 閉じている: 本体を押すと開く（着信中は、開いて応答）。キーボードは Enter で開き、数字はそのまま入る
            if (id is "body" or "enter")
            {
                OpenKeitai();
                if (Incoming != null) _ = AnswerAsync();
            }
            else if (id.Length == 1 && "0123456789*#".Contains(id[0]))
            {
                OpenKeitai();
                Press(id[0]);
            }

            return;
        }

        _endedText = "";
        if (id.Length == 1 && "0123456789*#".Contains(id[0])) { Press(id[0]); return; }
        if (id.StartsWith("row:")) { _index = int.Parse(id[4..]); SelectRow(); return; }
        var home = _screen == LcdView.Home;
        switch (id)
        {
            case "menu":
                if (home) Show(LcdView.Menu);
                else Show(LcdView.Home);
                break;
            case "up" or "down":
                var up = id == "up" ? 1 : -1;
                if (!home) MoveSelection(-up);
                else if (Incoming != null) StepRingVolume(up);
                else if (Active != null) StepVolume(up);
                else if (up > 0) Show(LcdView.Places);
                else ShowHistory("");
                break;
            case "left":
                if (!home) Back();
                else if (Active == null && Incoming == null) ShowHistory("in");
                break;
            case "right":
                if (!home) SelectRow();
                else if (Active == null && Incoming == null) ShowHistory("out");
                break;
            case "center" or "enter":
                if (!home) SelectRow();
                else if (_buffer.Length > 0) _ = DialBufferAsync();
                else if (Incoming != null) _ = AnswerAsync();
                else if (Active != null) break;
                else if (Held.Count > 0) _ = HoldAsync();
                else Show(LcdView.Menu);
                break;
            case "call":
                if (!home) SelectRow();
                else if (_buffer.Length > 0) _ = DialBufferAsync();
                else if (Incoming != null) _ = AnswerAsync();
                else if (Active != null || Held.Count > 0) _ = HoldAsync();
                break;
            case "clear" or "back":
                if (!home) Back();
                else Erase();
                break;
            case "end" or "escape":
                if (_transferArmed) { _transferArmed = false; ClearNumber(); Show(LcdView.Home); }
                else if (!home) Show(LcdView.Home);
                else if (_buffer.Length > 0) ClearNumber();
                else if (Active != null) _ = HangupAsync();
                else if (Incoming == null && Held.Count > 0) _ = HangupAsync();
                else CloseKeitai();
                break;
            case "book":
                if (_screen == LcdView.Places) Back();
                else Show(LcdView.Places);
                break;
            case "history":
                if (_screen == LcdView.History) Back();
                else ShowHistory("");
                break;
            case "hold":
                Show(LcdView.Home);
                _ = HoldAsync();
                break;
            // Ⅰ・Ⅱ・Ⅲ は、液晶の下の帯の左・中・右
            case "f1": BandKeys()[0].Run(); break;
            case "f2": BandKeys()[1].Run(); break;
            case "f3": BandKeys()[2].Run(); break;
        }
    }

    private void BuildKeitai()
    {
        if (!_open)
        {
            BuildClosed();
            return;
        }

        Picture(_face.Open);
        BuildScreen();
        BuildKeyLabels();
        TargetKeys();
    }

    private void BuildClosed()
    {
        Picture(_face.Close);
        var inc = Incoming;
        var near = Nearby.FirstOrDefault();
        if (_settings.ExtPhoneRingLamp)
        {
            if (inc != null) { if (Blink) Disc(_face.Lamp, LampRed); }
            else if (near != null) Disc(_face.Lamp, LampAmber);
        }

        var text = inc != null ? "着信 " + inc.Peer : near != null ? near.Label + " 着信" : DateTime.Now.ToString("HH:mm");
        Write(_face.Sub, text, inc != null || near != null ? 13 : 16, Color.FromArgb(225, 235, 250), Align.Center, vertical: true);
        Target("body", _face.Body);
    }

    /// <summary>キーの字を描く（画像のキーは無地）。</summary>
    private void BuildKeyLabels()
    {
        foreach (var (name, label) in _face.Labels)
        {
            if (!_face.Keys.TryGetValue(name, out var r) || label.Length == 0) continue;
            var white = _face.Colors.TryGetValue(name, out var color) ? color : Color.FromArgb(240, 244, 250);
            if (label.Length >= 3)
            {
                Write(new RectangleF(r.X + 4, r.Y, r.Width / 2 - 4, r.Height), label[0], 15, white, bold: true);
                Write(new RectangleF(r.X + r.Width / 2 - 4, r.Y + 1, r.Width / 2 + 3, r.Height / 2), label[1], 9, white, Align.Center);
                Write(new RectangleF(r.X + r.Width / 2 - 4, r.Y + r.Height / 2 - 1, r.Width / 2 + 3, r.Height / 2), label[2], 7.5f, white, Align.Center);
            }
            else
            {
                var size = Math.Min(11, (r.Width - 2) / Math.Max(1, label[0].Length));
                Write(new RectangleF(r.X - 2, r.Y, r.Width + 4, r.Height), label[0], size, white, Align.Center);
            }
        }
    }

    // ---- 液晶 ----

    private RectangleF Lcd(float x, float y, float w, float h)
    {
        var lcd = _face.Lcd;
        var sx = lcd.Width / 139;
        var sy = lcd.Height / 236;
        return new RectangleF(lcd.X + x * sx, lcd.Y + y * sy, w * sx, h * sy);
    }

    private void BuildScreen()
    {
        Fill(Lcd(0, 0, 139, 236), Color.FromArgb(246, 249, 253));
        Fill(Lcd(0, 0, 139, 16), Blue);
        if (_online && _state != null)
            for (var i = 0; i < 3; i++) Fill(Lcd(4 + i * 4, 9 - i * 3, 3, 3 + i * 3), Color.White); // アンテナ
        else Write(Lcd(3, 0, 30, 16), "圏外", 10, Color.White);
        var me = _state?.Label ?? "";
        Write(Lcd(30, 0, 77, 16), me.Length > 0 ? me : "内線", 10, Color.White, Align.Center);
        Write(Lcd(106, 0, 30, 16), DateTime.Now.ToString("HH:mm"), 10, Color.White, Align.Right);

        if (_screen != LcdView.Home) BuildList();
        else BuildHome();

        // 下の帯: Ⅰ・Ⅱ・Ⅲ と同じ操作
        Fill(Lcd(0, 218, 139, 18), Blue);
        var band = BandKeys();
        for (var i = 0; i < band.Length; i++)
        {
            if (band[i].Label.Length == 0) continue;
            var r = Lcd(1 + i * 46, 218, 45, 18);
            Write(r, band[i].Label, 11, Color.White, Align.Center);
            Target("f" + (i + 1), r);
        }
    }

    /// <summary>液晶の下の帯の3つの操作（Ⅰ・Ⅱ・Ⅲ のキーも同じ）。中は、待受と一覧では決定キーと同じ。</summary>
    private (string Label, Action Run)[] BandKeys()
    {
        var none = ("", (Action)(() => { }));
        var home = _screen == LcdView.Home;
        var talking = Active is { Status: "talking" };
        var enter = (Action)(() => PushKeitai("center"));
        var center = !home ? (_screen == LcdView.Places ? "開く" : _screen == LcdView.Menu ? "決定" : _transferArmed ? "転送" : "発信", enter)
            : _buffer.Length > 0 ? (_transferArmed ? "転送" : "発信", enter)
            : Incoming != null && Active == null ? ("応答", enter)
            : talking ? ("ミュート", ToggleMute)
            : Active != null ? none
            : Held.Count > 0 ? ("再開", enter)
            : ("メニュー", enter);
        var intercom = home && _state?.CanIntercom == true ? ("内線", () => _ = IntercomAsync()) : none;
        var transfer = home && (talking || (Active == null && Incoming == null && Nearby.Count > 0)) ? ("転送", () => _ = TransferKeyAsync()) : none;
        return [intercom, center, transfer];
    }

    private void BuildList()
    {
        var rows = Rows();
        _index = Math.Clamp(_index, 0, Math.Max(0, rows.Count - 1));
        Write(Lcd(5, 17, 129, 17), ListTitle, 11, Blue, bold: true);
        Fill(Lcd(3, 34, 133, 1), Color.FromArgb(180, 196, 220));
        if (rows.Count == 0) Write(Lcd(5, 40, 129, 20), _screen == LcdView.History ? "履歴はありません" : "いま出られる人はいません", 11, Text2);
        const int visible = 9;
        var start = Math.Clamp(_index - 4, 0, Math.Max(0, rows.Count - visible));
        for (var i = start; i < rows.Count && i < start + visible; i++)
        {
            var r = Lcd(2, 36 + (i - start) * 20, 135, 20);
            if (i == _index) Fill(r, Blue);
            if (i == _index) WriteSelected(RectangleF.Inflate(r, -3, 0), rows[i].Text, 11, Color.White);
            else Write(RectangleF.Inflate(r, -3, 0), rows[i].Text, 11, rows[i].Dim ? Color.FromArgb(140, 152, 172) : Text1);
            Target("row:" + i, r);
        }

        if (Note.Length > 0)
        {
            var h = Math.Max(30, NoteHeight(Note, 10));
            Fill(Lcd(2, 214 - h, 135, h + 2), Color.FromArgb(255, 243, 200));
            Write(Lcd(5, 215 - h, 129, h), Note, 10, Text1, wrap: true);
        }
    }

    private void Center(float y, float h, string text, float size, Color color, bool bold = false, bool wrap = false) =>
        Write(Lcd(4, y, 131, h), text, size, color, Align.Center, bold, wrap);

    private void BuildHome()
    {
        var act = Active;
        var inc = Incoming;
        var held = Held;
        var near = Nearby.FirstOrDefault();

        if (!_online) Center(80, 24, "未接続", 16, Text1, true);
        else if (_state == null) Center(70, 60, "サーバーが内線に対応していません", 12, Text1, wrap: true);
        else if (Linked) Center(70, 60, "スマホの携帯電話につないでいます", 12, Text1, wrap: true);
        else if (_transferArmed)
        {
            Center(50, 20, "転送先", 14, Blue, true);
            Center(90, 30, _buffer, 22, Text1, true);
        }
        else if (_buffer.Length > 0) Center(80, 30, _buffer, 22, Text1, true);
        else if (inc != null && act == null)
        {
            if (Blink) Center(34, 26, inc.IsPage ? "一斉呼出" : "着信", 18, Alert, true);
            Center(66, 38, inc.Peer, 14, Text1, true, true);
            Center(108, 18, inc.PeerNumber, 12, Text2);
            if (inc.TransferredBy.Length > 0) Center(128, 32, inc.TransferredBy + "から転送", 11, Text2, wrap: true);
        }
        else if (act != null)
        {
            var outgoing = act.Status == "outgoing";
            Center(24, 20, outgoing ? "呼出中" : act.IsIntercom ? "内線" : act.IsPage ? "一斉" : "通話中", 13, Blue, true);
            if (!outgoing) Center(46, 34, Clock(act.Seconds), 28, Text1, true);
            Center(86, 38, act.Peer, 14, Text1, true, true);
            Center(126, 18, act.PeerNumber, 12, Text2);
            if (act.PeerHeld) Center(146, 18, "相手が保留中", 11, Alert);
            if (!outgoing) Center(164, 18, _audio.Muted ? "消音" : Sending ? "● 送話中" : "", 12, _audio.Muted ? Alert : Blue, true);
        }
        else if (_endedText.Length > 0)
        {
            Center(70, 22, "通話終了", 14, Text1, true);
            Center(98, 30, _endedText, 24, Text1, true);
        }
        else if (held.Count > 0)
        {
            Center(50, 22, "保留中", 16, Blue, true);
            Center(80, 40, held[0].Peer, 14, Text1, true, true);
        }
        else
        {
            var now = DateTime.Now;
            Center(34, 42, now.ToString("HH:mm"), 36, Text1, true);
            Center(78, 18, $"{now.Month}月{now.Day}日({"日月火水木金土"[(int)now.DayOfWeek]})", 12, Text2);
            if (_state.Number.Length > 0) Center(100, 18, "内線 " + _state.Number, 12, Text2);
            if (!_state.CanUse) Center(128, 34, _state.Reason, 11, Alert, wrap: true);
        }

        // 下の方: 知らせ → 通話中の着信・保留 → 同じ場所の着信 → 内線 → マイクのエラー
        var line = Note.Length > 0 ? Note
            : inc != null && act != null ? "着信　" + inc.Peer
            : held.Count > 0 && (act != null || inc != null) ? $"保留 {held.Count}件"
            : near != null ? near.Label + "　着信"
            : Intercom is { } ic ? (ic.Answered ? "内線 通話中" : "内線 " + ic.Caller)
            : _audio.Error;
        if (line.Length == 0) return;
        // 文が全部入るように、欄を上に広げる
        var height = Math.Max(29, NoteHeight(line, 11));
        Fill(Lcd(3, 214 - height, 133, height + 2), Color.FromArgb(226, 235, 248), 3);
        Write(Lcd(5, 215 - height, 129, height), line, 11, Text1, Align.Center, wrap: Width1(line, 11 * Zoom) / Zoom > 127);
    }

    /// <summary>知らせの欄の文の高さ（行の端数で最後の行が消えないように、少し足す）。</summary>
    private float NoteHeight(string text, float size) => Math.Min(170, HeightOf(text, size, 129) + 3);
}
