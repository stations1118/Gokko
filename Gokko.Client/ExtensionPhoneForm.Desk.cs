using Gokko.Common;

namespace Gokko.Client;

// 固定電話（司令）
public sealed partial class ExtensionPhoneForm
{
    private static readonly Color Ink = Color.FromArgb(20, 24, 20), LcdFace = Color.FromArgb(128, 136, 128);
    private static readonly Color LampGreen = Color.FromArgb(46, 190, 88), LampRed = Color.FromArgb(232, 52, 40), LampAmber = Color.FromArgb(255, 160, 30);
    private const int ShortcutKeys = 23; // 24個目は一斉

    /// <summary>ショートカット。古いサーバー（項目がない）のときは、電話帳の初めから。</summary>
    private List<ExtensionShortcut> Shortcuts => _state?.Shortcuts is { Count: > 0 } list ? list
        : Directory.Take(ShortcutKeys).Select(d => new ExtensionShortcut { Number = d.Number, Label = d.Label, Kind = d.Kind }).ToList();

    private (string Label, Action Run)[] Softs()
    {
        var none = ("", (Action)(() => { }));
        var hangup = ("切断", (Action)(() => _ = HangupAsync()));
        var hold = ("保留", (Action)(() => _ = HoldAsync()));
        var transfer = ("転送", (Action)(() => _ = TransferKeyAsync()));
        var answer = ("応答", (Action)(() => _ = AnswerAsync()));
        if (_screen != LcdView.Home)
        {
            var choose = _screen == LcdView.Places ? "開く" : _screen == LcdView.Menu ? "決定" : _transferArmed ? "転送" : "発信";
            return [("戻る", Back), ("▲", () => MoveSelection(-1)), ("▼", () => MoveSelection(1)), (choose, SelectRow)];
        }

        if (Incoming != null) return Active == null ? [answer, none, none, none] : [hangup, hold, transfer, answer];
        if (_buffer.Length > 0)
            return [(_transferArmed ? "転送" : "発信", () => _ = DialBufferAsync()), ("1字消去", Erase), ("取消", ClearNumber), none];
        if (Active is { Status: "talking" }) return [hangup, hold, transfer, ("ミュート", ToggleMute)];
        if (Active != null) return [hangup, none, none, none];
        if (Intercom is { Hear: true }) return [("参加", () => _ = IntercomAsync()), none, none, none];
        return [("履歴", () => ShowHistory("")), ("乗務員", () => OpenPlace(CrewPlace)), none, none];
    }

    private void PushDesk(string id)
    {
        if (id.Length == 1 && "0123456789*#".Contains(id[0])) { Press(id[0]); return; }
        if (id.StartsWith("soft:")) { Softs()[int.Parse(id[5..])].Run(); return; }
        if (id.StartsWith("row:")) { _index = int.Parse(id[4..]); SelectRow(); return; }
        if (id.StartsWith("line:")) { ShortcutKey(int.Parse(id[5..])); return; }
        switch (id)
        {
            case "handset": _ = HandsetAsync(); break;
            case "speaker": _ = SpeakerAsync(); break;
            case "book":
                if (_screen == LcdView.Home) Show(LcdView.Places);
                else Show(LcdView.Home);
                break;
            case "menu":
                if (_screen == LcdView.Home) Show(LcdView.Menu);
                else Back();
                break;
            case "right":
                if (_screen == LcdView.Home) Show(LcdView.Places);
                else if (_screen is LcdView.Places or LcdView.Menu) SelectRow();
                break;
            case "redial": _ = RedialAsync(); break;
            case "mute": ToggleMute(); break;
            case "flash": _ = FlashAsync(); break;
            case "intercom": _ = IntercomAsync(); break;
            case "transfer": _ = TransferKeyAsync(); break;
            case "hold": _ = HoldAsync(); break;
            case "volup": StepVolume(1); break;
            case "voldown": StepVolume(-1); break;
            case "up" or "down":
                var up = id == "up" ? 1 : -1;
                if (_screen != LcdView.Home) MoveSelection(-up);
                else if (Incoming != null) StepRingVolume(up);
                else if (OffHook || Active != null) StepVolume(up);
                else
                {
                    _settings.ExtPhoneBrightness = Math.Clamp(Brightness + up, -2, 2);
                    Say($"画面の明るさ {Brightness + 3}", 1500);
                }

                break;
            case "center" or "enter":
                if (_screen != LcdView.Home) SelectRow();
                else if (_buffer.Length > 0) _ = DialBufferAsync();
                else if (Incoming != null) _ = AnswerAsync();
                else if (Active == null && Held.Count > 0) _ = HoldAsync();
                break;
            case "back": Erase(); break;
            case "escape":
                if (_screen != LcdView.Home) Back();
                else if (_transferArmed) _transferArmed = false;
                else if (_buffer.Length > 0) ClearNumber();
                else if (Active != null) _ = PutDownAsync();
                else if (OffHook) _handset = _speaker = false;
                else if (Held.Count > 0) _ = HangupAsync();
                break;
        }
    }

    private void ShortcutKey(int i)
    {
        if (i == ShortcutKeys)
        {
            if (_state?.Kind == ExtensionExchangeKinds.Dispatcher) _ = PageAsync();
            return;
        }

        var list = Shortcuts;
        if (i >= list.Count || !Directory.Any(d => d.Number == list[i].Number && d.Present)) return;
        Show(LcdView.Home);
        _ = DialNumberAsync(list[i].Number);
    }

    private void BuildDesk()
    {
        Picture(_handset && !_speaker ? _face.Open : _face.Close);
        TargetKeys(); // 音量のキーは 24 個目のショートカットに重なるので、先に調べる
        BuildShortcuts();
        BuildLamp();
        BuildLcd();
        Target("handset", _face.Handset);
        for (var i = 0; i < _face.Soft.Length; i++) Target("soft:" + i, _face.Soft[i]);
    }

    private void BuildLamp()
    {
        if (!_settings.ExtPhoneRingLamp) return;
        if (Incoming != null) { if (Blink) Fill(_face.Lamp, LampRed, 6); }
        else if (Nearby.Count > 0) Fill(_face.Lamp, LampAmber, 6);
    }

    private void BuildShortcuts()
    {
        if (_face.Lines is not { } lines) return;
        var list = Shortcuts;
        var ringing = Calls.Where(c => c.Status == "incoming").Select(c => c.PeerNumber).Concat(Nearby.Select(n => n.Number)).ToHashSet();
        var busy = Calls.Where(c => c.Status != "incoming").Select(c => c.PeerNumber).ToHashSet();
        for (var i = 0; i < lines.Count; i++)
        {
            string name = "", tip = "";
            Color? lamp = null;
            if (i < ShortcutKeys && i < list.Count)
            {
                var s = list[i];
                var present = Directory.Any(d => d.Number == s.Number && d.Present);
                name = s.Label;
                var full = Directory.FirstOrDefault(d => d.Number == s.Number)?.Label ?? s.Label;
                tip = $"{full}（{s.Number}）" + (present ? "" : "\n出られる人がいません");
                lamp = ringing.Contains(s.Number) ? (Blink ? LampRed : null) : busy.Contains(s.Number) ? LampRed : present ? LampGreen : null;
            }
            else if (i == ShortcutKeys && _state?.Kind == ExtensionExchangeKinds.Dispatcher)
            {
                var paging = Active is { IsPage: true };
                lamp = paging ? LampRed : null;
                tip = paging ? "一斉呼出を終える" : "全駅を一斉に呼び出す";

                // 名前の欄の右には音量の印があるので、左に寄せて縦に書く
                var r = lines.Name(i);
                Write(new RectangleF(r.X, r.Y, 15, r.Height / 2), "一", 13, Color.FromArgb(30, 36, 48), Align.Center);
                Write(new RectangleF(r.X, r.Y + r.Height / 2, 15, r.Height / 2), "斉", 13, Color.FromArgb(30, 36, 48), Align.Center);
            }

            if (lamp is { } color) Fill(lines.Led(i), color, 2);
            if (name.Length > 0) ShortcutName(lines.Name(i), name);
            Target("line:" + i, lines.Key(i), tip: tip);
        }
    }

    /// <summary>ショートカットの名前: 少し小さくして1行で入れば1行、入らなければ2行（空白で分ける。なければ字数で分ける）。</summary>
    private void ShortcutName(RectangleF r, string name)
    {
        const float size = 13;
        var ink = Color.FromArgb(30, 36, 48);
        var whole = size * r.Width / Width1(name, size);
        if (whole >= 10.5f)
        {
            Write(new RectangleF(r.X - 1, r.Bottom - 15, r.Width + 2, 15), name, Math.Min(size, whole), ink, Align.Center);
            return;
        }

        var cut = name.IndexOf(' ');
        var first = cut > 0 ? name[..cut] : name[..((name.Length + 1) / 2)];
        var second = cut > 0 ? name[(cut + 1)..] : name[((name.Length + 1) / 2)..];
        // 長い名前は、幅に入るまで少し小さくする（それでも入らなければ末尾を省く）
        var fit = Math.Clamp(size * r.Width / Math.Max(Width1(first, size), Width1(second, size)), 10.5f, size);
        Write(new RectangleF(r.X - 1, r.Y, r.Width + 2, r.Height / 2), first, fit, ink, Align.Center);
        Write(new RectangleF(r.X - 1, r.Y + r.Height / 2, r.Width + 2, r.Height / 2), second, fit, ink, Align.Center);
    }

    private void BuildLcd()
    {
        var lcd = _face.Lcd;
        var sx = lcd.Width / 323;
        var sy = lcd.Height / 119;
        RectangleF At(float x, float y, float w, float h) => new(lcd.X + x * sx, lcd.Y + y * sy, w * sx, h * sy);

        var act = Active;
        var talking = act is { Status: "talking" };
        var time = talking ? Clock(act!.Seconds) : DateTime.Now.ToString("HH:mm");
        Write(At(252, 3, 65, 19), time, 16, Ink, Align.Right, bold: true);

        if (_screen != LcdView.Home) BuildDeskList(At);
        else BuildDeskHome(At);

        var softs = Softs();
        for (var i = 0; i < softs.Length && i < _face.Soft.Length; i++)
        {
            if (softs[i].Label.Length == 0) continue;
            var key = _face.Soft[i];
            var r = new RectangleF(key.X + 2, lcd.Y + 96 * sy, key.Width - 4, 21 * sy);
            Fill(r, Color.FromArgb(45, 0, 0, 0), 3);
            Write(r, softs[i].Label, 14, Ink, Align.Center);
            Target("soft:" + i, r);
        }

        if (Brightness != 0) Fill(lcd, Color.FromArgb(Math.Abs(Brightness) * 38, Brightness > 0 ? Color.White : Color.Black));
    }

    private void BuildDeskList(Func<float, float, float, float, RectangleF> at)
    {
        var rows = Rows();
        _index = Math.Clamp(_index, 0, Math.Max(0, rows.Count - 1));
        Write(at(6, 3, 240, 19), rows.Count > 0 ? $"{ListTitle}　{_index + 1}/{rows.Count}" : ListTitle, 15, Ink, bold: true);
        if (rows.Count == 0) Write(at(6, 30, 310, 22), _screen == LcdView.History ? "履歴はありません" : "いま出られる人はいません", 16, Ink);
        var start = Math.Clamp(_index - 1, 0, Math.Max(0, rows.Count - 3));
        for (var i = start; i < rows.Count && i < start + 3; i++)
        {
            var r = at(4, 23 + (i - start) * 24, 315, 23);
            if (i == _index) Fill(r, Ink, 2);
            var color = i == _index ? Color.FromArgb(214, 222, 212) : rows[i].Dim ? Color.FromArgb(70, 76, 70) : Ink;
            if (i == _index) WriteSelected(RectangleF.Inflate(r, -4, 0), rows[i].Text, 16, color);
            else Write(RectangleF.Inflate(r, -4, 0), rows[i].Text, 16, color);
            Target("row:" + i, r);
        }
    }

    private void BuildDeskHome(Func<float, float, float, float, RectangleF> at)
    {
        var act = Active;
        var inc = Incoming;
        var held = Held;

        var marks = new List<string>();
        if (_speaker) marks.Add("スピーカー");
        if (_audio.Muted) marks.Add("消音");
        if (held.Count > 0) marks.Add("保留");
        if (_transferArmed) marks.Add("転送");
        if (Sending) marks.Add("● 送話中");
        Write(at(6, 3, 245, 19), string.Join("　", marks), 15, Ink);

        var current = act ?? inc ?? held.FirstOrDefault();
        var number = _buffer.Length > 0 ? _buffer : _transferArmed ? "" : current?.PeerNumber ?? "";
        Write(at(6, 21, 311, 32), number, 29, Ink, bold: true);

        string status = "", reason = "";
        var blink = false;
        if (!_online) status = "未接続";
        else if (_state == null) reason = "サーバーが内線に対応していません";
        else if (Linked) reason = "スマホの携帯電話につないでいます";
        else if (_transferArmed) status = "転送先の番号を押してください";
        else if (inc != null && act == null)
        {
            status = (inc.IsPage ? "一斉呼出　" : "着信　") + inc.Peer + (inc.TransferredBy.Length > 0 ? $"（{inc.TransferredBy}から転送）" : "");
            blink = true;
        }
        else if (act is { Status: "outgoing" }) status = (act.IsPage ? "一斉呼出中　" : "呼出中　") + act.Peer;
        else if (act != null) status = (act.IsIntercom ? "内線　" : act.IsPage ? "一斉　" : "通話中　") + act.Peer + (act.PeerHeld ? "（相手が保留中）" : "");
        else if (_state.CanUse != true) reason = _state.Reason;
        else if (held.Count > 0) status = "保留中　" + held[0].Peer;
        else if (Nearby.Count > 0) status = Nearby[0].Peer;
        else if (OffHook && _buffer.Length == 0) status = "番号を押してください";

        // 4行目: 知らせ → 同じ場所の着信 → 内線 → 着信・保留 → 自分の名前と番号
        var near = Nearby.FirstOrDefault();
        var line = Note.Length > 0 ? Note
            : near != null ? $"{near.Label}　着信" + (act == null && inc == null ? "　［転送］で応答" : "")
            : Intercom is { } ic ? (ic.Answered ? "内線 通話中" : "内線 " + ic.Caller)
            : inc != null && act != null ? "着信　" + inc.Peer
            : held.Count > 0 && (act != null || inc != null) ? $"保留 {held.Count}件"
            : _audio.Error.Length > 0 ? _audio.Error
            : _state is { Label.Length: > 0 } ? $"{_state.Label}　内線 {_state.Number}" : "";

        if (reason.Length > 0)
        {
            // 長いわけは、3・4行目を使って出す
            Write(at(6, 53, 311, 41), Note.Length > 0 ? Note : reason, 16, Ink, wrap: true);
            return;
        }

        if (Note.Length > 0 && Width1(Note, 15) > 305)
        {
            Write(at(6, 53, 311, 41), Note, 15, Ink, wrap: true); // 長い知らせも、3・4行目を使って出す
            return;
        }

        if (!blink || Blink) Write(at(6, 53, 311, 21), status, 16, Ink);
        if (near != null && Note.Length == 0 && Width1(line, 15) > 311) Write(at(6, 74, 311, 21), line, 13, Ink);
        else Write(at(6, 74, 311, 21), line, 15, Ink);
    }
}
