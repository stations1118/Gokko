using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 新しいモニターの、通信（放送・列車無線）・設定の画面と、重ねて出すポップ。状態と操作の受け付け。
/// 値は今の画面の部品と設定から読み、操作は今の画面と同じ処理を呼ぶ。
/// 合言葉は接続のときにページから受け取るだけで、ページへは入っているかどうかしか送らない。
/// </summary>
public sealed partial class MainForm
{
    private const int MaxPasswordLength = 256;

    private string? _capturingKey; // キー設定で、キーかボタンを押されるのを待っている操作
    private IReadOnlyList<LinkItem>? _previewLinkItems; // 見本の画像だけ、見本の通信状況を入れる

    private bool OnboardTalk => _role is CrewRole.Driver or CrewRole.Conductor;

    // ---- 重ねて出すポップ ----

    /// <summary>いま出ているポップ（なければ null）。特発がいちばん手前で、ほかは後から出したほう。</summary>
    private string? MonitorOverlay()
    {
        if (_incidentPopup.Visible) return "incident";
        var help = _helpPopup.Visible;
        var number = _numberCheckPopup.Visible;
        if (help && number)
            return _pageHost.Controls.GetChildIndex(_helpPopup) < _pageHost.Controls.GetChildIndex(_numberCheckPopup) ? "help" : "number";
        return help ? "help" : number ? "number" : null;
    }

    private object? OverlayState() => MonitorOverlay() switch
    {
        "incident" => new { kind = "incident", title = "▲　特 発 作 動 中", text = _incidentLabel.Text, go = "", canRestore = CanRestore },
        "number" => new { kind = "number", title = "列車番号確認", text = _numberCheckLabel.Text, go = _numberCheckGo.Text, canRestore = false },
        "help" => new { kind = "help", title = _helpTitle.Text, text = _helpText.Text, go = "", canRestore = false },
        _ => null
    };

    private bool CanRestore => _server.IsJoined && _restoreButton.Enabled && TrainStopped;

    /// <summary>ポップのキー。kind はいま出ているポップと同じときだけ受ける。</summary>
    private bool RunPopupCommand(string name, JsonElement args)
    {
        if (name != "overlay") return false;
        var kind = MonitorOverlay();
        if (kind == null || Str(args, "kind") != kind) return true;
        switch (kind, Str(args, "action"))
        {
            case ("incident", "close"): CloseIncidentPopup(); break;
            case ("incident", "restore"):
                if (CanRestore) _ = RestoreAsync();
                break;
            case ("number", "close"): CloseNumberCheck(); break;
            case ("number", "go"): GoFromNumberCheck(); break;
            case ("help", "close"): ShowHelp(false); break;
        }

        return true;
    }

    // ---- 画面の状態 ----

    private object BroadcastState()
    {
        object Key(CheckBox b) => new { on = b.Checked, enabled = OnboardTalk && b.Enabled };
        var radio = _config.Radio;
        return new
        {
            talk = OnboardTalk,
            rider = _role == CrewRole.Rider,
            passenger = _passengerBox.Checked,
            status = _onboardStatus.Text,
            statusColor = _onboardStatusColor == InsideColor ? "inside" : _onboardStatusColor == OutsideColor ? "outside" : _onboardStatusColor == Color.Gray ? "off" : "",
            members = _onboardMembers.Text,
            send = _onboardSend.Text,
            sendAlert = _onboardAudio is { } audio && (audio.Error.Length > 0 || audio.Transmitting),
            mic = _onboardMic.Value,
            inside = Key(_insideButton),
            outside = Key(_outsideButton),
            intercom = Key(_intercomButton),
            monitor = _onboardMonitorBox.Checked,
            broadcastVolume = Percent(radio.BroadcastVolume, 200),
            intercomVolume = Percent(radio.IntercomVolume, 200),
            sendVolume = Percent(radio.OnboardSendGain, 200),
            model = _onboardModel.Text
        };
    }

    private static int Percent(float value, int max) => (int)Math.Round(Math.Clamp(value * 100, 0, max));

    private object RadioState() => new
    {
        volume = Percent(_config.Radio.Volume, 100),
        listen = Percent(_config.Radio.ListenVolume, 100),
        listenOnly = _listenOnlyKey.Checked,
        voice = _voicePick.SelectedItem?.ToString() ?? ""
    };

    private object SettingsState()
    {
        object Line(Label l) => new { text = l.Text.TrimStart('●', ' '), color = Lamp(l.ForeColor) };
        return new
        {
            canEdit = _passwordBox.Enabled,
            hasPassword = _passwordBox.TextLength > 0, // 合言葉そのものは送らない
            connect = new { label = _connectButton.Text, enabled = _connectButton.Enabled },
            gameButton = new { label = _gameButton.Text, enabled = _gameButton.Enabled },
            mode = Line(_modeLabel),
            serverLine = Line(_serverLabel),
            gameLine = Line(_gameLabel)
        };
    }

    private object ScreenSettingsState(bool device = false, bool can = true) => new
    {
        can,
        items = _screenToggles.Select((t, index) => (t, index)).Where(x => !device || x.t.Setting.Device)
            .Select(x => new { x.index, name = x.t.Setting.Name, description = x.t.Setting.Description, on = x.t.Toggle.Checked }).ToArray()
    };

    private object LinkState() => new
    {
        items = (_previewLinkItems ?? _link.Items).Select(i => new { group = i.Group, name = i.Name, value = i.Value, level = i.Level.ToString() }).ToArray(),
        log = LinkStatusForm.LogText(_link.LogPath)
    };

    private string DriverBinding(string name) =>
        name == "Buzzer" ? _crewPanel!.DriverBuzzerBindings : _crewPanel!.DriverKeys.GetValueOrDefault(name) ?? "";

    private object KeysState() => new
    {
        note = DriverKeyDialog.Note,
        capture = _capturingKey,
        rows = _crewPanel == null
            ? []
            : DriverKeyDialog.Rows().Select(r => new { name = r.Name, label = r.Label, binding = BindingListDialog.ShownText(DriverBinding(r.Name)) }).ToArray()
    };

    private object BuzzerState() => new
    {
        driver = _role == CrewRole.Driver,
        commuter = JoukouTexts[_config.Joukou.CommuterAlternate ? 1 : 0],
        limited = JoukouTexts[_config.Joukou.LimitedExpressAlternate ? 1 : 0],
        depart = BuzzerTexts[Math.Max(0, Array.IndexOf(BuzzerNames, _config.AutoConductorDepartBuzzer))],
        stop = BuzzerTexts[Math.Max(0, Array.IndexOf(BuzzerNames, _config.AutoConductorStopBuzzer))],
        note = BuzzerNote
    };

    // ---- 操作 ----

    /// <summary>通信・設定の画面の操作。受けた名前なら true（押せない状態なら何もしない）。</summary>
    private bool RunSettingsCommand(string? screen, string name, JsonElement args)
    {
        switch (name)
        {
            case "commItem" when screen == "comm":
                if (Str(args, "item") == "radio") ShowPage(_radioPage);
                else if (Str(args, "item") == "broadcast" && _broadcastPage >= 0) ShowPage(_broadcastPage);
                break;

            // ---- 放送 ----
            case "onboard" when screen == "broadcast":
                if (!OnboardTalk) break;
                switch (Str(args, "key"))
                {
                    case "inside" when _insideButton.Enabled: _ = ToggleBroadcastAsync(OnboardChannel.Inside); break;
                    case "outside" when _outsideButton.Enabled: _ = ToggleBroadcastAsync(OnboardChannel.Outside); break;
                    case "intercom" when _intercomButton.Enabled: _ = ToggleIntercomAsync(); break;
                }

                break;
            case "onboardPopup" when screen == "broadcast": OpenOnboardPopup(); break;
            case "onboardKeys" when screen == "broadcast": EditOnboardKeys(); break;
            case "soundSettings" when screen == "broadcast": _voiceConsole?.OpenSoundSettings(); break;
            case "onboardMonitor" when screen == "broadcast":
                if (OnboardTalk && Flag(args, "on") is { } monitor) _onboardMonitorBox.Checked = monitor;
                break;
            case "passenger" when screen == "broadcast":
                if (_role == CrewRole.Rider && Flag(args, "on") is { } passenger) _passengerBox.Checked = passenger;
                break;
            case "volume" when screen is "broadcast" or "radio": SetMonitorVolume(screen, Str(args, "key"), Num(args, "value")); break;

            // ---- 列車無線 ----
            case "radioOpen" when screen == "radio": OpenRadioConsole(); break;
            case "phoneOpen" when screen == "radio": OpenExtensionPhone(); break;
            case "radioListen" when screen == "radio":
                if (Flag(args, "on") is { } listen) _listenOnlyKey.Checked = listen;
                break;
            case "radioVoice" when screen == "radio":
                if (Num(args, "delta") is { } step && step is -1 or 1 && _voicePick.Items.Count is > 0 and var count)
                    _voicePick.SelectedIndex = (Math.Max(0, _voicePick.SelectedIndex) + step + count) % count;
                break;

            // ---- 接続設定 ----
            case "connect" when screen == "settings":
                if (!_connectButton.Enabled) break;
                if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("password", out _))
                {
                    // 値は、下の入力欄に入れるだけ（記録にもお知らせにも出さない）
                    if (Str(args, "password") is not { Length: > 0 and <= MaxPasswordLength } password || !_passwordBox.Enabled) break;
                    _passwordBox.Text = password;
                }

                _ = ToggleConnectionAsync();
                break;
            case "gameConnect" when screen == "settings":
                if (_gameButton.Enabled) _ = ToggleGameAsync();
                break;

            // ---- 画面設定・通信状況・キー設定・ブザー設定 ----
            case "screenSet" when screen == "screen":
                if (Num(args, "index") is { } index && index >= 0 && index < _screenToggles.Count && Flag(args, "on") is { } value)
                    _screenToggles[index].Toggle.Checked = value; // 変えたときの処理は、今の画面のキーと同じ
                break;
            case "detailBack" when screen is "link" or "keys" or "buzzer": LeaveSettingsDetail(); break;
            case "openLogFolder" when screen == "link": LinkStatusForm.OpenLogFolder(); break;
            case "keyCapture" when screen == "keys":
                if (DriverKeyName(Str(args, "name")) is { } capture && _capturingKey == null)
                {
                    _capturingKey = capture;
                    BeginInvoke(CaptureDriverKey); // 「登録待ち」をページに出してから、読み取りのウィンドウを開く
                }

                break;
            case "keyClear" when screen == "keys":
                if (DriverKeyName(Str(args, "name")) is { } clear && _capturingKey == null) SaveDriverKey(clear, "");
                break;
            case "buzzer" when screen == "buzzer": StepBuzzer(Str(args, "which"), Num(args, "delta")); break;
            default: return false;
        }

        return true;
    }

    private void SetMonitorVolume(string screen, string? key, int? value)
    {
        if (value is not { } v || v < 0) return;
        var radio = _config.Radio;
        Action<float>? set = (screen, key) switch
        {
            ("broadcast", "broadcast") when v <= 200 => x => radio.BroadcastVolume = x,
            ("broadcast", "intercom") when v <= 200 => x => radio.IntercomVolume = x,
            ("broadcast", "send") when v <= 200 && OnboardTalk => x => radio.OnboardSendGain = x,
            ("radio", "volume") when v <= 100 => x => radio.Volume = x,
            ("radio", "listen") when v <= 100 => x => radio.ListenVolume = x,
            _ => null
        };
        if (set == null) return;
        set(v / 100f);
        _config.Save(); // 今の画面や無線機のつまみは、周期の処理で追従する
    }

    private string? DriverKeyName(string? name) =>
        _crewPanel != null && _role == CrewRole.Driver && DriverKeyDialog.Rows().Any(r => r.Name == name) ? name : null;

    private void CaptureDriverKey()
    {
        if (_capturingKey is not { } name) return;
        try
        {
            if (_closing) return;
            var label = DriverKeyDialog.Rows().First(r => r.Name == name).Label;
            using var dialog = new KeyCaptureDialog(DriverKeyDialog.Prompt(label));
            if (dialog.ShowDialog(this) == DialogResult.OK && dialog.Selected is { } chosen)
                SaveDriverKey(name, BindingListDialog.Merge(DriverBinding(name), chosen));
        }
        finally
        {
            _capturingKey = null;
            if (!_closing && !IsDisposed) RefreshMonitor();
        }
    }

    private void SaveDriverKey(string name, string bindings)
    {
        var all = DriverKeyDialog.Rows().ToDictionary(r => r.Name, r => DriverBinding(r.Name));
        all[name] = bindings;
        _crewPanel!.SetDriverKeys(all);
        if (_pageIndex == _detailPage && _detailKind == "keys") OpenKeySettings(); // 下の画面の表示も作り直す
    }

    private void StepBuzzer(string? which, int? delta)
    {
        if (_crewPanel != null && (which is "commuter" or "limited") && (delta is -1 or 1))
        {
            var now = _config.Joukou;
            _crewPanel.SetJoukou(now.CommuterAlternate ^ which == "commuter", now.LimitedExpressAlternate ^ which == "limited");
            OpenBuzzerSettings(); // 下の画面の表示も作り直す
            return;
        }

        if (_crewPanel == null || _role != CrewRole.Driver || which is not ("depart" or "stop") || delta is not { } d || d is not (-1 or 1)) return;
        var depart = _config.AutoConductorDepartBuzzer;
        var stop = _config.AutoConductorStopBuzzer;
        string Next(string current) => BuzzerNames[(Math.Max(0, Array.IndexOf(BuzzerNames, current)) + d + BuzzerNames.Length) % BuzzerNames.Length];
        if (which == "depart") depart = Next(depart);
        else stop = Next(stop);
        _crewPanel.SetAutoConductorStyle(depart, stop);
        OpenBuzzerSettings(); // 下の画面の表示も作り直す
    }
}
