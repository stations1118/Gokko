using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 新しいモニターに送る状態。上の段などの共通の値（head）と、表示中の画面の値（body）だけを送る。
/// ページは描くだけで、押せる条件はここで決める（操作の受け付けでも同じ関数を使う）。
/// 端末（<see cref="RemoteMonitorJson"/>）の値は、PC がどの画面を出していても同じになるように、画面の指定と、端末ごとの入力途中の値を引数で受ける。
/// </summary>
public sealed partial class MainForm
{
    private (bool Left, bool Right) _monitorDoorSides; // ドアが閉まりきるまで、開けた側を覚える

    private string MonitorJson(Snapshot snap)
    {
        var screen = MonitorScreen() ?? "driver";
        object body = screen switch
        {
            "conductor" => ConductorState(snap),
            "ac" => AcScreenState(snap),
            "menu" => new { items = MonitorMenuItems() },
            "state" => StateScreenState(snap, _stateView),
            "route" => RouteState(),
            "door" => DoorState(snap),
            "train" => TrainInputState(_trainBox.Text, _trainBox.Focused || _previewMode),
            "disp" => DispState(_dispDestMode, _dispDestPage, _dispPendType, _dispPendDest, DispKeysEnabled),
            "comm" => new { broadcast = _broadcastPage >= 0 },
            "pair" => PairState(),
            "broadcast" => BroadcastState(),
            "radio" => RadioState(),
            "settings" => SettingsState(),
            "screen" => ScreenSettingsState(),
            "link" => LinkState(),
            "keys" => KeysState(),
            "buzzer" => BuzzerState(),
            _ => DriverState(snap)
        };
        return JsonSerializer.Serialize(new { type = "state", screen, head = HeadState(snap, OverlayState()), body });
    }

    /// <summary>端末に出す画面で、この役・モードで使えるもの。接続・キー・ブザーの設定などは、ここにないので送らない。</summary>
    private string RemoteScreen(string screen)
    {
        var keys = MonitorKeys();
        var ok = screen switch
        {
            "train" or "driver" or "conductor" or "ac" or "comm" or "menu" => keys[screen],
            "route" or "door" or "state" or "broadcast" or "radio" or "screen" => MonitorMenuItems()[screen],
            "disp" => DispKeysEnabled,
            _ => false
        };
        return ok ? screen : keys["driver"] ? "driver" : "train";
    }

    /// <summary>
    /// 端末へ送る状態。operable（操作権がある端末）でなければ、操作のキーは押せない値にする（ドア操作は、端末のページが operable を見る）。
    /// ポップは出すかを端末が決めるので、別に送る。
    /// </summary>
    private string RemoteMonitorJson(Snapshot snap, RemoteDevice device, bool operable, bool withHelp = true)
    {
        var view = device.View;
        var screen = RemoteScreen(view.Screen);
        var stateView = Enum.GetNames<StateView>().Contains(view.StateView) ? Enum.Parse<StateView>(view.StateView) : StateView.Run;
        object body = screen switch
        {
            "conductor" => ConductorState(snap),
            "ac" => AcScreenState(snap, device, operable),
            "menu" => new { items = MonitorMenuItems().ToDictionary(x => x.Key, x => x.Value && x.Key is "route" or "door" or "state" or "ac" or "broadcast" or "radio" or "screen") },
            "state" => StateScreenState(snap, stateView),
            "route" => RouteState(operable),
            "door" => DoorState(snap),
            "train" => TrainInputState(device.TrainDraft ?? _confirmedTrain),
            "disp" => DispState(view.DestMode, view.DestPage, device.PendType, device.PendDest, operable && DispKeysEnabled),
            "comm" => new { broadcast = _broadcastPage >= 0 },
            "screen" => ScreenSettingsState(device: true, operable),
            "broadcast" or "radio" => new { }, // 今のブラウザのページの案内だけ
            _ => DriverState(snap)
        };
        var numberCheck = _server.IsJoined && _server.Mode == ShareMode.Shared && _role == CrewRole.Driver ? _server.State?.NumberCheck : null;
        var page = screen switch
        {
            "train" => _trainPage, "driver" => _driverPage, "conductor" => _conductorPage, "ac" => _acPage, "comm" => _commPage,
            "menu" => _menuPage, "route" => _routePage, "door" => _doorPage, "state" => _statePage, "broadcast" => _broadcastPage,
            "radio" => _radioPage, "screen" => _screenPage, _ => _dispPage
        };
        var pops = new
        {
            incident = _incidentActive ? new { kind = "incident", title = "▲　特 発 作 動 中", text = _incidentLabel.Text, go = "",
                canRestore = operable && RouteKey("restore").Enabled, seen = RouteKey("restore").Seen } : null,
            number = numberCheck == null ? null : new { kind = "number", title = "列車番号確認", text = numberCheck,
                go = operable ? "運行設定へ" : "列車番号は PC で設定します", canRestore = false, seen = "" },
            help = view.Help ? new { kind = "help", title = "説明　―　" + _pages[page].Title, text = withHelp ? HelpTextOf(page) : "説明は PC で見てください", go = "", canRestore = false, seen = "" } : null
        };
        // 停車でドア操作に切り替える設定は、操作する端末の画面にも効かせる（切り替えは端末が速度を見て行う）
        var autoDoor = operable && _config.AutoDoorSwitch && MonitorMenuItems()["door"] ? new { below = DoorBelowKmh, above = DoorAboveKmh } : null;
        return JsonSerializer.Serialize(new { type = "state", screen, head = HeadState(snap, null), body, pops, operable, stopped = _control.Stopped, autoDoor });
    }

    /// <summary>状態が上限を超えるときに送る。値は入れず、下のキーでほかの画面へ移れるようにする。</summary>
    private string TooBigJson(RemoteDevice device)
    {
        var screen = RemoteScreen(device.View.Screen);
        return JsonSerializer.Serialize(new { type = "state", screen, tooBig = true, head = new { keys = MonitorKeys() } });
    }

    /// <summary>状態の色を、ページの色にする。</summary>
    private static string Lamp(Color c) =>
        c == Mon.Ok ? "#00ff00" : c == Mon.Wait ? "#ff8000" : c == Mon.Ng ? "#808080" : c == Mon.Red ? "#ff0000" : $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    /// <summary>上の段の文字とランプ（今の上段の部品の値）と、下のキー。</summary>
    private object HeadState(Snapshot snap, object? overlay)
    {
        var train = MonitorTrain;
        var game = _game.Latest;
        var speed = _previewSpeed ?? (_game.IsConnected && game?.InGame == true ? Math.Abs(game.Speed) : null);
        return new
        {
            train,
            disp = _dispTitle.Text,
            info = MonitorInfo,
            alert = _infoLabel.ForeColor == Mon.Red,
            speed = speed is { } v ? Math.Round(v).ToString("0") : "",
            handle = NotchText(snap),
            clock = _clockTitle.Text.Replace("時刻", "").Replace("--:--:--", "").Trim(),
            server = Lamp(_serverLamp.LampColor),
            game = Lamp(_gameLamp.LampColor),
            message = _messageShown ? _messageLabel.Text : "",
            incident = _incidentKey.Visible,
            overlay,
            keys = MonitorKeys(),
            blink = _previewBlink // 見本の画像だけ。ふだんはページが 0.5 秒ごとに点滅させる
        };
    }

    /// <summary>上の段の現在地の行。現在地だけ、駅を列車の走る順に並べる（今の画面の表示は変えない）。</summary>
    private string MonitorInfo => _shownPosition is { Length: > 0 } p
        ? _infoLabel.Text.Replace($"現在地　{p}", $"現在地　{PositionText.InTravelOrder(p, MonitorDown)}")
        : _infoLabel.Text;

    private string MonitorTrain => _trainTitle.Text == "―" ? "" : _trainTitle.Text;

    /// <summary>下のキーで、この役・モードで使えるもの。</summary>
    private Dictionary<string, bool> MonitorKeys() => new()
    {
        ["train"] = true,
        ["driver"] = _driverPage >= 0 && _role != CrewRole.Rider, // 添乗は運転情報を出さない
        ["conductor"] = _conductorPage >= 0,
        ["ac"] = _acPage >= 0,
        ["comm"] = true,
        ["menu"] = true
    };

    /// <summary>メニューの項目で、この役・モードで使えるもの。</summary>
    private Dictionary<string, bool> MonitorMenuItems()
    {
        var driver = _crewPanel != null && _role == CrewRole.Driver;
        return new()
        {
            ["route"] = true, ["door"] = driver && _doorPage >= 0, ["switch"] = driver,
            ["state"] = _statePage >= 0, ["faults"] = false, ["ac"] = _acPage >= 0, // 故障一覧は場所だけ
            ["broadcast"] = _broadcastPage >= 0, ["radio"] = true, ["link"] = true,
            ["settings"] = true, ["keys"] = driver, ["buzzer"] = _crewPanel != null, ["screen"] = true,
            ["mode"] = true, ["clock"] = true, ["tablet"] = true, ["browser"] = true, ["pair"] = true
        };
    }

    /// <summary>号車ごとのパンタグラフの印。</summary>
    private static object?[] PantoState(Snapshot snap) =>
        Pantograph.Marks(Enumerable.Range(0, snap.Cars)
                .Select(i => (snap.Server[i]?.Set, snap.Game[i]?.Model, snap.Game[i]?.HasPantograph == true, snap.Game[i]?.HasCab == true)).ToList())
            .Select(p => p is { } m ? (object)new { at = m.At, diamond = m.Diamond } : null).ToArray();

    private bool? MonitorDown => Unyo.IsDown(MonitorTrain);

    private object DriverState(Snapshot snap)
    {
        static double Ratio(GridCell cell) => Math.Round(cell.Bar, 3);
        var panto = PantoState(snap);
        var cars = Enumerable.Range(0, snap.Cars).Select(i =>
        {
            var g = snap.Game[i];
            return new
            {
                door = DoorCell(snap, i).Text,
                amp = g is { HasMotor: true } m ? Ratio(BarCell(m.Amp, AmpMax, default)) : (double?)null,
                regen = g is { Amp: < 0 },
                bc = g is { } b ? Ratio(BarCell(b.Bc, BcMax, default)) : (double?)null,
                load = LoadCell(snap, i).Text,
                panto = panto[i]
            };
        }).ToArray();
        return new { down = MonitorDown, cars };
    }

    private object ConductorState(Snapshot snap)
    {
        var panto = PantoState(snap);
        var cars = Enumerable.Range(0, snap.Cars).Select(i => new
        {
            door = DoorCell(snap, i).Text,
            load = LoadCell(snap, i).Text,
            temp = TempCell(snap, i).Text,
            set = SetCell(snap, i).Text,
            mode = ModeCell(snap, i).Text,
            fan = FanCell(snap, i).Text,
            panto = panto[i]
        }).ToArray();
        return new { down = MonitorDown, cars };
    }

    /// <summary>空調設定の値。端末では、PC の個別設定の選び方を写さず、端末ごとの選び方を使う。</summary>
    private object AcScreenState(Snapshot snap, RemoteDevice? device = null, bool operable = false)
    {
        var can = device == null ? AcKeysEnabled : operable && AcKeysEnabled;
        var individual = device?.Individual ?? (_acPage >= 0 && _acIndividualKey.Checked);
        var selected = device?.Cars ?? _acSelected;
        var panto = PantoState(snap);
        var cars = Enumerable.Range(0, snap.Cars).Select(i => new
        {
            load = LoadCell(snap, i).Text,
            temp = TempCell(snap, i).Text,
            set = SetCell(snap, i).Text,
            mode = ModeCell(snap, i).Text,
            fan = FanCell(snap, i).Text,
            sel = individual && selected.Contains(i),
            panto = panto[i]
        }).ToArray();
        // 対象の号車がすべて同じなら、そのモードのキーを点ける
        var targets = Enumerable.Range(0, snap.Cars).Where(i => !individual || selected.Contains(i)).Select(i => snap.Server[i]).ToList();
        var known = targets.Count > 0 && targets.All(c => c != null);
        var mode = known && targets.All(c => c!.Mode == targets[0]!.Mode) ? targets[0]!.Mode.ToString() : "";
        var fan = known && targets.All(c => c!.Fan);
        return new { down = MonitorDown, cars, can, individual, step = can && AcStepEnabled(snap), mode, fan };
    }

    private object StateScreenState(Snapshot snap, StateView view)
    {
        var panto = PantoState(snap);
        var notch = NotchText(snap);
        var volts = LineVolts(snap);
        var output = AuxOutput(snap);
        var cars = Enumerable.Range(0, snap.Cars).Select(i =>
        {
            var g = snap.Game[i];
            var motor = g is { HasMotor: true };
            var supply = g is { HasPantograph: true };
            return new
            {
                amp = motor ? (int?)Math.Round(g!.Value.Amp) : null,
                volts = supply ? volts : (int?)null,
                notch = HasNotch(snap, i, notch) ? notch : "",
                bc = g is { } b ? (int?)Math.Round(b.Bc) : null,
                regen = motor && (g!.Value.Amp < 0 || snap.Regen),
                output = supply ? output : null,
                supply,
                panto = panto[i]
            };
        }).ToArray();
        return new { down = MonitorDown, view = view.ToString(), ampMax = AmpMax, bcMax = BcMax, cars };
    }

    /// <summary>進路情報のキーの、いま出すか・押せるか。画面の部品の Visible は見ない（PC がほかの画面を出していても同じ値にする）。</summary>
    private MonitorKeyState RouteKey(string key)
    {
        var crewKeys = _role == CrewRole.Driver && _crewPanel != null;
        MonitorKeyState Of(bool show, Control c, bool on = false, string detail = "") => new(show, show && c.Enabled, on, MonitorKeyState.SeenOf(MonitorTrain, detail));
        return key switch
        {
            "permit" => Of(crewKeys, _allowConductorButton, _allowConductorButton.Checked),
            "auto" => Of(crewKeys, _autoTwomanButton, _autoTwomanButton.Checked),
            "keep" => Of(true, _continueButton, _continueButton.Checked, _continueButton.Checked ? "入" : "切"),
            "depart" => Of(!_shuntBusy, _departButton),
            "shunt" => Of(_shuntShown, _shuntButton, detail: _shuntButton.Text),
            "shuntCancel" => Of(_shuntBusy, _shuntCancelButton, detail: $"{_shuntButton.Text}\n{_shuntCancelButton.Text}"),
            "ignoreAppear" => Of(_ignoreShown, _ignoreAppearButton, detail: _routeMessage.Text), // 理由が変わったら、確認を閉じて実行しない
            "restore" => new(_incidentActive, _incidentActive && CanRestore, false, $"{MonitorTrain}\n{_incidentLabel.Text}"),
            _ => default
        };
    }

    private object RouteState(bool operable = true)
    {
        var shared = _routeTab.Enabled;
        object Key(string key, Button b)
        {
            var k = RouteKey(key);
            return new { show = k.Show, label = b.Text, enabled = operable && k.Enabled, seen = k.Seen };
        }

        object Toggle(string key)
        {
            var k = RouteKey(key);
            return new { show = k.Show, on = k.On, enabled = operable && k.Enabled, seen = k.Seen };
        }

        return new
        {
            note = _routeMessage.Text,
            rejected = _routeMessage.ForeColor == Mon.Red,
            rows = _planShown.Select(p =>
            {
                var rowFixed = !shared || TrackReadOnly(p);
                return new
                {
                    id = p.StationId,
                    name = p.Name,
                    stop = p.StopType,
                    track = CurrentTrackText(p),
                    source = p.TrackSource + (p.Locked ? "・確定" : ""),
                    status = p.Status,
                    @fixed = rowFixed,
                    options = rowFixed ? [] : TrackItems(p).ToArray() // 変更できない駅の番線の一覧はページで使わない（状態を小さくする）
                };
            }).ToArray(),
            permit = Toggle("permit"),
            auto = Toggle("auto"),
            keep = Toggle("keep"),
            depart = Key("depart", _departButton),
            shunt = Key("shunt", _shuntButton),
            cancel = Key("shuntCancel", _shuntCancelButton),
            ignore = Key("ignoreAppear", _ignoreAppearButton)
        };
    }

    private object DoorState(Snapshot snap)
    {
        var door = _crewPanel?.MonitorDoorState() ?? default;
        if (_previewMode) // 見本の画像: 左が開いている（走っていれば開は押せない）
            door = new(_role == CrewRole.Driver, _previewSpeed > 0.5f, _previewSpeed > 0.5f, !(_previewSpeed > 0.5f), false, false);
        if (_role == CrewRole.Driver) _monitorDoorSides = (door.LeftOpen, door.RightOpen); // 運転士は OpenDoorSides が閉まりきるまで保持している
        else if (door.AllClose) _monitorDoorSides = (false, false);
        else if (door.LeftOpen || door.RightOpen) _monitorDoorSides = (door.LeftOpen, door.RightOpen);
        var any = !_monitorDoorSides.Left && !_monitorDoorSides.Right; // 開けた側が分からなければ両側に出す

        string Cell(int i, bool side) => snap.Game[i] is not { } g ? "" : g.DoorOpen && (side || any) ? door.Door34 ? "3/4" : "開" : "閉";
        var cars = Enumerable.Range(0, snap.Cars).Select(i => new { left = Cell(i, _monitorDoorSides.Left), right = Cell(i, _monitorDoorSides.Right) }).ToArray();
        return new { down = MonitorDown, ready = door.Ready, locked = door.Locked, cars };
    }

    /// <summary>typing はキーボードの入力を受け付けているか（PC だけ）。そのあいだは、入力位置（caret）と選んでいる文字数（sel）も送る。</summary>
    private object TrainInputState(string input, bool typing = false)
    {
        return new
        {
            input,
            caret = typing ? _trainBox.SelectionStart : (int?)null,
            sel = typing ? _trainBox.SelectionLength : 0,
            confirmed = _confirmedTrain,
            pending = input.Trim() != _confirmedTrain,
            prefixes = string.Concat(input.TakeWhile(c => TrainPrefixes.Contains(c.ToString()))),
            canDisp = DispKeysEnabled
        };
    }

    private bool DispKeysEnabled => DispCanOperate || _previewMode && _role != CrewRole.Rider;

    private object DispState(bool destMode, int page, string? pendType, string? pendDest, bool can)
    {
        var (type, dest) = DispNow();
        if (page < 0) page = Math.Max(0, Array.FindIndex(TrainDisplay.Dests, d => d.Name == dest)) / DispPerPage; // いまの行先があるページ
        page = Math.Min(page, DispPages - 1);
        return new
        {
            destMode,
            page,
            pages = DispPages,
            values = DispCellValues(destMode, page),
            dispTrain = _previewMode ? "1215A" : EffectiveTrainNumber(_game.Latest),
            type,
            dest,
            pendType,
            pendDest,
            can
        };
    }
}
