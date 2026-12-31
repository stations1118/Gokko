using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 内線電話（列車無線とは別の回線。別ウィンドウ）。駅・司令・列車とかけ合う。
/// 電話機の画像を1枚の面に描き、座標表（<see cref="PhoneFaces"/>）の位置で押したキーを調べる。
/// ・司令（desk）: 固定電話。受話器・スピーカー・液晶と4つのソフトキー・ショートカット（ランプ: 緑 = 出られる人がいる、赤 = 通話中、赤の点滅 = 着信）
///   受話器かスピーカーを上げて番号を押すと、押し終えて 2.5 秒か # でかかる。転送は通話中に［転送］→ 転送先の番号
/// ・運転士・車掌（keitai）: 折りたたみの携帯電話。閉じた本体を押すと開く
/// ・運転士は停車中（0km/h）だけ使える（走り出すと、話している通話は保留になる）
/// ・着信すると、閉じていても前に出てくる（ほかの画面の操作は奪わない）
/// ・ウィンドウの端を引っぱると、形を保ったまま大きさが変わる（60〜200%。設定に覚えておく）
/// </summary>
public sealed partial class ExtensionPhoneForm : Form
{
    private readonly ServerLink _server;
    private readonly ExtensionAudio _audio;
    private readonly bool _keitai;
    private readonly RadioSettings _settings;
    private readonly PhoneFace _face;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 100 };
    private readonly System.Windows.Forms.Timer _dialTimer = new() { Interval = 2500 }; // 番号を押し終えてからかかるまで
    private static string _lastNumber = "";

    private ExtensionState? _state;
    private bool _online, _micLive;
    private string _buffer = "", _message = "";
    private DateTime _messageUntil;
    private bool _busy, _shuttingDown, _transferArmed;
    private bool _handset, _speaker; // 固定電話: 受話器を上げている・スピーカーで話している
    private float _volume = 1f;      // 受話音量
    private long _lastIncoming = -1, _lastActive = -1, _flash = -1;
    private int _lastSeconds;

    // 液晶の一覧（電話帳・発着信履歴・メニュー）
    private enum LcdView { Home, Places, Phones, History, Menu }
    private LcdView _screen = LcdView.Home;
    private int _index;
    private string _place = "";
    private string _direction = ""; // 履歴の絞り込み（""・"in"・"out"）
    private const string CrewPlace = "乗務員";

    // 携帯電話: 開いているか、最後に操作した時刻、通話終了の表示
    private bool _open;
    private DateTime _lastOperation = DateTime.Now, _endedAt, _endedUntil;
    private string _endedText = "";

    // しまってあるウィンドウを出すかを決めるための、前回の同じ場所の着信・内線
    private long _lastNearby = -1, _lastIntercom = -1;

    public ExtensionPhoneForm(ServerLink server, RadioSettings settings, bool keitai)
    {
        _server = server;
        _keitai = keitai;
        _settings = settings;
        _audio = new ExtensionAudio(server, settings);
        using (var json = Resource(PhoneFaces.Resource))
        {
            var faces = PhoneFaces.Load(json);
            _face = keitai ? faces.Keitai : faces.Desk;
        }

        Text = keitai ? "内線電話（携帯）" : "内線電話 — 司令";
        MaximizeBox = false;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        DoubleBuffered = true;
        KeyPreview = true;
        ShowInTaskbar = true;
        BackColor = keitai ? Color.FromArgb(214, 217, 222) : Color.FromArgb(72, 76, 82);
        _dialTimer.Tick += async (_, _) => await FireDialAsync();
        _timer.Tick += (_, _) => Tick();
        InitializeSize();
        Rebuild();
        _timer.Start();
    }

    // ---- 状態の読み方 ----

    private List<ExtensionCall> Calls => _state?.Calls ?? new();
    private ExtensionCall? Active => Calls.FirstOrDefault(c => c.Status is "talking" or "outgoing");
    private ExtensionCall? Incoming => Calls.FirstOrDefault(c => c.Status == "incoming");
    private List<ExtensionCall> Held => Calls.Where(c => c.Status == "held").ToList();
    private List<ExtensionEntry> Directory => _state?.Directory ?? new();
    private List<ExtensionEntry> Crew => _state?.Crew ?? new();
    private List<ExtensionNearby> Nearby => _state?.Nearby ?? new();
    private ExtensionIntercom? Intercom => _state?.Intercom;
    private bool Linked => _state?.HandsetLinked == true;
    private bool OffHook => _handset || _speaker;

    private static bool IsCrew(ExtensionEntry d) => d.Kind is ExtensionExchangeKinds.Driver or ExtensionExchangeKinds.Conductor;

    /// <summary>相手に声が聞こえる状態（マイクが開いていて、ミュートでも相手の保留でもない）。</summary>
    private bool Sending => Active is { Status: "talking", PeerHeld: false } && !_audio.Muted && !Linked && _micLive;

    private static string Clock(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";

    private static bool Blink => Environment.TickCount64 / 500 % 2 == 0;

    /// <summary>いま出す知らせ（操作の結果など。時間がたつと消える）。</summary>
    private string Note => DateTime.Now < _messageUntil ? _message : "";

    // ---- 電話帳と履歴 ----

    /// <summary>電話帳の場所。表示名は「場所 電話機」。場所だけのものは、司令か信号扱所の電話機。駅の携帯電話は Place。</summary>
    private static string PlaceOf(ExtensionEntry d) => d.Place ?? d.Label.Split(' ', 2)[0];

    private static string PhoneOf(ExtensionEntry d)
    {
        var parts = d.Label.Split(' ', 2);
        return parts.Length == 2 ? parts[1] : d.Kind == ExtensionExchangeKinds.Dispatcher ? "司令" : "信号扱所";
    }

    private sealed record Row(string Text, bool Dim, Action Select);

    private sealed record Log(string Direction, string Number, string Label, DateTime At);

    /// <summary>発着信の履歴（自分の番号ごと。起動している間だけ）。</summary>
    private static readonly Dictionary<string, List<Log>> Logs = new();

    private List<Log> History
    {
        get
        {
            var number = _state?.Number ?? "";
            if (!Logs.TryGetValue(number, out var list)) Logs[number] = list = new();
            return list;
        }
    }

    // 通話ごとに、履歴に何を書くかを覚える（着信は、出たか切れたかが分かるまで書かない）
    private readonly Dictionary<long, (string Number, string Label, bool Waiting)> _seen = new();

    private void AddLog(string direction, string number, string label)
    {
        var list = History;
        list.Insert(0, new Log(direction, number, label, DateTime.Now));
        if (list.Count > 30) list.RemoveRange(30, list.Count - 30);
    }

    private void TrackHistory()
    {
        if (_state == null) return;
        foreach (var c in Calls)
        {
            if (c.IsIntercom || c.IsPage) continue;
            if (!_seen.TryGetValue(c.Id, out var seen))
            {
                _seen[c.Id] = (c.PeerNumber, c.Peer, c.Status == "incoming");
                if (c.Status != "incoming") AddLog(c.Status == "outgoing" ? "out" : "in", c.PeerNumber, c.Peer);
            }
            else if (seen.Waiting && c.Status != "incoming")
            {
                _seen[c.Id] = (seen.Number, seen.Label, false);
                AddLog("in", seen.Number, seen.Label);
            }
        }

        foreach (var (id, seen) in _seen.ToList())
        {
            if (Calls.Any(c => c.Id == id)) continue;
            if (seen.Waiting) AddLog("missed", seen.Number, seen.Label);
            _seen.Remove(id);
        }
    }

    private string ListTitle => _screen switch
    {
        LcdView.Places => "電話帳",
        LcdView.Phones => _place,
        LcdView.History => _direction == "in" ? "着信履歴" : _direction == "out" ? "発信履歴" : "発着信履歴",
        LcdView.Menu => _keitai ? "メニュー" : "設定",
        _ => ""
    };

    private List<Row> Rows()
    {
        switch (_screen)
        {
            case LcdView.Places:
                return new[] { CrewPlace }.Concat(Directory.Select(PlaceOf).Distinct())
                    .Select(p => new Row(p, p == CrewPlace && Crew.Count == 0, () => OpenPlace(p))).ToList();
            case LcdView.Phones:
                var crew = _place == CrewPlace;
                return (crew ? Crew : Directory.Where(d => PlaceOf(d) == _place))
                    .Select(d => new Row(crew ? $"{d.Label}　{d.Number}" : $"{PhoneOf(d)}　{d.Number}", !d.Present, () => Choose(d.Number))).ToList();
            case LcdView.History:
                return History.Where(h => _direction == "" || (_direction == "out") == (h.Direction == "out"))
                    .Select(h => new Row($"{(h.Direction == "out" ? "→" : h.Direction == "in" ? "←" : "不在")} {(h.Label.Length > 0 ? h.Label : h.Number)} {h.At:HH:mm}",
                        false, () => Choose(h.Number))).ToList();
            case LcdView.Menu:
                return MenuRows();
            default:
                return new();
        }
    }

    private List<Row> MenuRows()
    {
        var tone = new Row($"着信音色　{_settings.ExtPhoneRingTone + 1}", false,
            () => { _settings.ExtPhoneRingTone = (_settings.ExtPhoneRingTone + 1) % ExtensionAudio.RingTones; _audio.Preview(_keitai); });
        var ring = new Row($"着信音量　{RingPercent}%", false, () =>
        {
            _settings.ExtPhoneRingVolume = _settings.ExtPhoneRingVolume >= 2 ? 0 : Math.Min(2, _settings.ExtPhoneRingVolume + 0.25f);
            _audio.Preview(_keitai);
        });
        if (!_keitai)
        {
            return
            [
                tone,
                new Row($"着信ランプ　{(_settings.ExtPhoneRingLamp ? "入" : "切")}", false, () => _settings.ExtPhoneRingLamp = !_settings.ExtPhoneRingLamp),
                new Row($"画面の明るさ　{Brightness + 3}", false, () => _settings.ExtPhoneBrightness = Brightness >= 2 ? -2 : Brightness + 1),
                ring
            ];
        }

        var rows = new List<Row>
        {
            new("電話帳", false, () => Show(LcdView.Places)),
            new("発着信履歴", false, () => ShowHistory(""))
        };
        if (_state?.CanIntercom == true) rows.Add(new Row("内線", false, () => { _screen = LcdView.Home; _ = IntercomAsync(); }));
        rows.Add(tone);
        rows.Add(ring);
        rows.Add(new Row($"マイク　{(_audio.Muted ? "切" : "入")}", false, ToggleMute));
        return rows;
    }

    private int RingPercent => (int)Math.Round(Math.Clamp(_settings.ExtPhoneRingVolume, 0, 2) * 100);
    private int Brightness => Math.Clamp(_settings.ExtPhoneBrightness, -2, 2);

    private void Show(LcdView screen)
    {
        _screen = screen;
        _index = 0;
    }

    private void ShowHistory(string direction)
    {
        _direction = direction;
        Show(LcdView.History);
    }

    private void OpenPlace(string place)
    {
        _place = place;
        Show(LcdView.Phones);
    }

    private void Back()
    {
        if (_screen == LcdView.Phones)
        {
            var places = new[] { CrewPlace }.Concat(Directory.Select(PlaceOf).Distinct()).ToList();
            Show(LcdView.Places);
            _index = Math.Max(0, places.IndexOf(_place));
        }
        else Show(LcdView.Home);
    }

    private void MoveSelection(int step)
    {
        var n = Rows().Count;
        if (n > 0) _index = (Math.Clamp(_index, 0, n - 1) + step + n) % n;
    }

    private void SelectRow()
    {
        var rows = Rows();
        if (_index >= 0 && _index < rows.Count) rows[_index].Select();
    }

    /// <summary>一覧で選んだ番号にかける（転送先を待っているときは、転送する）。</summary>
    private void Choose(string number)
    {
        Show(LcdView.Home);
        if (number.Length == 0) return;
        _ = DialNumberAsync(number);
    }

    // ---- 開く・閉じる ----

    public void OpenPhone()
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override bool ShowWithoutActivation => true; // 着信で出てきても、ゲームの操作を奪わない

    private void Tick()
    {
        _online = _server.IsJoined;
        _state = _online ? _server.Extension : null;
        _audio.Volume = _volume;
        _audio.Synchronize(_state, _online, _keitai);
        _micLive = _audio.MicOpen;

        // 自分への着信、同じ場所の着信・内線の呼び出しが新しく始まったら、しまってあるウィンドウを出す
        var inc = Incoming;
        var near = Nearby.Count > 0 ? Nearby[^1].CallId : -1;
        var call = Intercom is { Hear: true } open ? open.CallId : -1;
        var news = (inc != null && inc.Id != _lastIncoming) || (near >= 0 && near > _lastNearby) || (call >= 0 && call != _lastIntercom);
        _lastNearby = Math.Max(_lastNearby, near);
        _lastIntercom = call;
        if (_state == null) _lastNearby = -1; // サーバーが更新されると、通話の番号は初めからになる
        if (news && !_shuttingDown)
        {
            if (!Visible) Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        }

        Follow();
        TrackHistory();
        _audio.DialTone = Dialing && _buffer.Length == 0;
        Rebuild();
    }

    /// <summary>通話の始まりと終わりに、受話器と携帯の開け閉めを合わせる。</summary>
    private void Follow()
    {
        var act = Active;
        var now = DateTime.Now;
        if (_lastActive >= 0 && act == null && Held.All(h => h.Id != _lastActive))
        {
            if (_flash != _lastActive) _handset = _speaker = false;
            if (_keitai)
            {
                _endedText = Clock(_lastSeconds);
                _endedAt = now;
                _endedUntil = now.AddSeconds(3);
            }
            else Say("通話が終わりました", 2000);

            _flash = -1;
        }

        _lastIncoming = Incoming?.Id ?? -1;
        _lastActive = act?.Id ?? -1;
        if (act != null)
        {
            _lastSeconds = act.Status == "talking" ? act.Seconds : 0;
            if (!OffHook)
            {
                if (act.IsIntercom) _speaker = true;
                else _handset = true;
            }

            _open = true;
        }

        if (act is not { Status: "talking" }) _transferArmed = false;

        if (!_keitai || !_open) return;
        if (act != null || Incoming != null || Held.Count > 0)
        {
            _lastOperation = now; // 通話や着信があるあいだは閉じない（60秒は、そのあとから数える）
            return;
        }

        var ended = _endedText.Length > 0 && now >= _endedUntil;
        if (ended) _endedText = "";
        if ((ended && _lastOperation <= _endedAt) || now - _lastOperation > TimeSpan.FromSeconds(60)) CloseKeitai();
    }

    private void CloseKeitai()
    {
        _open = false;
        _buffer = "";
        _endedText = "";
        _transferArmed = false;
        Show(LcdView.Home);
    }

    private void OpenKeitai()
    {
        _open = true;
        _lastOperation = DateTime.Now;
    }

    // ---- 操作 ----

    private void Say(string text, int ms = 3500)
    {
        _message = text;
        _messageUntil = DateTime.Now.AddMilliseconds(Math.Max(ms, text.Length * 150)); // 長い文は読み終わるまで出す
        Rebuild();
    }

    private async Task<ExtensionResult?> CommandAsync(string method, params object?[] args)
    {
        if (_busy) return null;
        _busy = true;
        try
        {
            var r = await _server.ExtensionCommandAsync(method, args);
            if (!r.Ok) Say(r.Message);
            return r;
        }
        finally
        {
            _busy = false;
        }
    }

    // 固定電話: 受話器かスピーカーを上げて、まだ通話も着信もないとき（番号を押すとかかる）
    private bool Dialing => !_keitai && OffHook && Active == null && Incoming == null;

    private void StartDialTimer()
    {
        _dialTimer.Stop();
        _dialTimer.Start();
    }

    private void ClearNumber()
    {
        _buffer = "";
        _dialTimer.Stop();
    }

    private async Task FireDialAsync()
    {
        _dialTimer.Stop();
        if (_buffer.Length == 0) return;
        if (_transferArmed || Dialing) await DialBufferAsync();
    }

    private void Press(char d)
    {
        _audio.Key(d);
        var waiting = Dialing || (!_keitai && _transferArmed);
        if (waiting && d == '#' && _buffer.Length > 0) { _ = FireDialAsync(); return; }
        if (_buffer.Length < 12) _buffer += d;
        _endedText = "";
        Show(LcdView.Home);
        if (waiting) StartDialTimer();
    }

    private void Erase()
    {
        if (_buffer.Length == 0) return;
        _buffer = _buffer[..^1];
        if (_buffer.Length == 0) _dialTimer.Stop();
    }

    /// <summary>押してある番号にかける（転送先を待っているときは、転送する）。</summary>
    private async Task DialBufferAsync()
    {
        if (_buffer.Length == 0) return;
        var n = _buffer;
        ClearNumber();
        await DialNumberAsync(n);
    }

    private async Task DialNumberAsync(string number)
    {
        ClearNumber();
        _endedText = "";
        if (_transferArmed)
        {
            _transferArmed = false;
            if (Active is { Status: "talking" } act && await CommandAsync(ExtensionProtocol.Transfer, act.Id, number) is { Ok: true } t) Say(t.Message);
            return;
        }

        var lifted = !_keitai && !OffHook;
        if (lifted) _handset = true;
        if (await CommandAsync(ExtensionProtocol.Dial, number) is { Ok: true } r)
        {
            _lastNumber = number;
            Say(r.Message, 2000);
        }
    }

    private async Task AnswerAsync()
    {
        if (Incoming is not { } inc) return;
        ClearNumber();
        if (!_keitai && !OffHook) _handset = true;
        await CommandAsync(ExtensionProtocol.Answer, inc.Id);
    }

    private async Task HangupAsync()
    {
        if (Active is { } act) await CommandAsync(ExtensionProtocol.Hangup, act.Id);
        else if (Held.Count > 0) await CommandAsync(ExtensionProtocol.Hangup, Held[0].Id);
    }

    private async Task HoldAsync()
    {
        if (Active is { Status: "talking" } act)
        {
            if (act.IsIntercom) Say("内線は保留にできません");
            else await CommandAsync(ExtensionProtocol.Hold, act.Id, true);
        }
        else if (Active == null && Held.Count > 0)
        {
            if (!_keitai && !OffHook) _handset = true;
            await CommandAsync(ExtensionProtocol.Hold, Held[0].Id, false);
        }
    }

    /// <summary>通話中は転送先の番号を待つ（もう一度で取り消し）。通話も着信もなければ、同じ場所の着信を取る。</summary>
    private async Task TransferKeyAsync()
    {
        if (Active is { Status: "talking" } act)
        {
            if (act.IsIntercom) { Say("内線は転送できません"); return; }
            if (act.IsPage) { Say("一斉呼出は転送できません"); return; }
            if (_transferArmed && _buffer.Length > 0) { await DialBufferAsync(); return; }
            _transferArmed = !_transferArmed;
            ClearNumber();
            Show(LcdView.Home);
            return;
        }

        if (Active != null || Incoming != null || Nearby.FirstOrDefault() is not { } near) return;
        ClearNumber();
        if (!_keitai && !OffHook) _handset = true;
        if (await CommandAsync(ExtensionProtocol.Pickup, near.CallId) is not { Ok: true } && !_keitai && Active == null) _handset = _speaker = false;
    }

    /// <summary>内線（同じ場所の一斉呼び出し）。参加しているときは抜ける。</summary>
    private async Task IntercomAsync()
    {
        if (Active is { IsIntercom: true } act) { await CommandAsync(ExtensionProtocol.Hangup, act.Id); return; }
        ClearNumber();
        _transferArmed = false;
        var lifted = !_keitai && !OffHook;
        if (lifted) _speaker = true;
        if (await CommandAsync(ExtensionProtocol.Intercom) is not { Ok: true } && lifted) _speaker = false;
    }

    private async Task PageAsync()
    {
        if (Active is { IsPage: true } act) { await CommandAsync(ExtensionProtocol.Hangup, act.Id); return; }
        if (await CommandAsync(ExtensionProtocol.Page) is { Ok: true } r) Say(r.Message);
    }

    /// <summary>受話器かスピーカーを上げたとき: 着信に出る・押してあった番号にかける・保留に戻る（何もなければ発信音）。</summary>
    private async Task LiftAsync()
    {
        if (Active != null) return;
        if (Incoming != null) await AnswerAsync();
        else if (_buffer.Length > 0) await DialBufferAsync();
        else if (Held.Count > 0) await CommandAsync(ExtensionProtocol.Hold, Held[0].Id, false);
    }

    private async Task PutDownAsync()
    {
        _handset = _speaker = false;
        _transferArmed = false;
        ClearNumber();
        if (Active is { } act) await CommandAsync(ExtensionProtocol.Hangup, act.Id);
    }

    private async Task HandsetAsync()
    {
        if (_speaker) { _speaker = false; _handset = true; return; } // スピーカーから受話器へ（切らない）
        if (_handset && !(Active == null && Incoming != null)) { await PutDownAsync(); return; }
        _handset = true;
        await LiftAsync();
    }

    private async Task SpeakerAsync()
    {
        if (_speaker) { await PutDownAsync(); return; }
        var wasHandset = _handset;
        _handset = false;
        _speaker = true;
        if (!wasHandset || Incoming != null) await LiftAsync();
    }

    /// <summary>フック: 受話器を戻さずに切り、発信音に戻る（番号を押している途中なら消す）。</summary>
    private async Task FlashAsync()
    {
        if (_buffer.Length > 0) { ClearNumber(); return; }
        if (_transferArmed) { _transferArmed = false; return; }
        if (Active is not { } act) return;
        _flash = act.Id;
        await CommandAsync(ExtensionProtocol.Hangup, act.Id);
    }

    private async Task RedialAsync()
    {
        if (_lastNumber.Length == 0) { Say("再呼できる番号がありません"); return; }
        if (Active != null && !_transferArmed) { Say("通話中は再呼できません"); return; }
        Show(LcdView.Home);
        await DialNumberAsync(_lastNumber);
    }

    private void StepVolume(int step)
    {
        _volume = Math.Clamp(_volume + step * 0.25f, 0, 2);
        _audio.Volume = _volume;
        Say($"受話音量 {(int)Math.Round(_volume * 100)}%", 1500);
    }

    private void StepRingVolume(int step)
    {
        _settings.ExtPhoneRingVolume = Math.Clamp(_settings.ExtPhoneRingVolume + step * 0.25f, 0, 2);
        Say($"着信音量 {RingPercent}%", 1500);
    }

    private void ToggleMute() => _audio.Muted = !_audio.Muted;

    /// <summary>押された所（id は <see cref="Hit"/>）の操作。</summary>
    private void Push(string id)
    {
        if (_keitai) PushKeitai(id);
        else PushDesk(id);
        Rebuild();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var digit = e.KeyCode switch
        {
            Keys.D3 when e.Shift => "#",
            >= Keys.D0 and <= Keys.D9 when !e.Shift => ((char)('0' + (e.KeyCode - Keys.D0))).ToString(),
            >= Keys.NumPad0 and <= Keys.NumPad9 => ((char)('0' + (e.KeyCode - Keys.NumPad0))).ToString(),
            Keys.Multiply => "*",
            _ => null
        };
        var id = digit ?? e.KeyCode switch
        {
            Keys.Enter => "enter",
            Keys.Escape => "escape",
            Keys.Back => "back",
            Keys.Up => "up",
            Keys.Down => "down",
            Keys.Left => _keitai ? "left" : "menu",
            Keys.Right => "right",
            _ => null
        };
        if (id == null) return;
        e.Handled = e.SuppressKeyPress = true;
        Push(id);
    }

    // ---- 終わり ----

    /// <summary>通話のマイクを開いているか（その声を、引き継ぎの会話へ送らないため）。</summary>
    public bool MicOpen => _audio.MicOpen;

    /// <summary>サーバーから抜けたとき: マイクと音を止める。</summary>
    public void StopForDisconnect() => _audio.Suspend();

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_shuttingDown && e.CloseReason == CloseReason.UserClosing)
        {
            // ×は隠すだけ（着信があれば、また出てくる）。通話はそのまま
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnFormClosing(e);
    }

    public void Shutdown()
    {
        _shuttingDown = true;
        _timer.Stop();
        _audio.Dispose();
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _shuttingDown = true;
            _timer.Dispose();
            _dialTimer.Dispose();
            _audio.Dispose();
            DisposeDrawing();
        }

        base.Dispose(disposing);
    }
}

/// <summary>サーバーの <c>ExtensionExchange</c> の電話機の種類（ExtensionState.Kind）。</summary>
internal static class ExtensionExchangeKinds
{
    public const string Dispatcher = "dispatcher";
    public const string Driver = "driver";
    public const string Conductor = "conductor";
}
