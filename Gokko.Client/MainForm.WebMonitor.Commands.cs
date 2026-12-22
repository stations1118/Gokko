using System.Text.Json;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 新しいモニターの操作の受け付け。{type:"cmd", name, args} だけを受ける。
/// 名前は下の一覧にあるものだけで、画面の操作はその画面を出しているときだけ。
/// 引数の型・範囲と、いま押せる状態かを確かめ、合わないものは何もしない。
/// </summary>
public sealed partial class MainForm
{
    private void OnMonitorMessage(string json)
    {
        if (_closing) return;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "cmd"
                || !root.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String) return;
            var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
            var name = n.GetString()!;

            // 離す操作は、ページを隠したあとに届いても受ける
            var release = name == "hold" && Flag(args, "on") == false;
            if (!release && _monitorWeb is not { Visible: true }) return;
            if (name == "beep") // キーを押した瞬間の「ピッ」。操作は、離したときに別の通知で届く
            {
                KeyBeep.Play();
                return;
            }

            RunMonitorCommand(name, args);
            if (!_closing && !IsDisposed) RefreshMonitor();
        }
    }

    private static string? Str(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Flag(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static int? Num(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)
            ? i
            : null;

    private void RunMonitorCommand(string name, JsonElement args)
    {
        var screen = MonitorScreen();
        if (RunPopupCommand(name, args)) return;
        // ポップを重ねている間は、下の画面の操作は受けない（押しているものを離すのは受ける）
        if (MonitorOverlay() != null && name is not ("go" or "link" or "help" or "incident" or "drag" or "resize" or "windowMenu")
            && !(name == "hold" && Flag(args, "on") == false) && !LateDoor(name, args)) return;
        if (RunSettingsCommand(screen, name, args)) return;
        switch (name)
        {
            // ---- どの画面でも ----
            case "go": MonitorGo(Str(args, "page")); break;
            case "link": OpenLinkStatus(); break;
            case "help": ShowHelp(!_helpPopup.Visible); break;
            case "incident":
                if (_incidentKey.Visible) ReopenIncident();
                break;
            case "drag":
                if (WindowState == FormWindowState.Normal) BorderlessWindow.BeginMove(this);
                break;
            case "resize":
                if (WindowState == FormWindowState.Normal && Str(args, "edge") is { } edge) BorderlessWindow.BeginResize(this, edge);
                break;
            case "windowMenu": _windowMenu.Show(Cursor.Position); break;
            case "hold": // 離すのは、画面が替わったあとでも受ける
                if (Str(args, "name") is { } held && Flag(args, "on") is { } on && (!on || screen == "door"))
                    _crewPanel?.MonitorHold(held, on, Flag(args, "repeat") == true);
                break;

            // ---- 画面ごと ----
            case "menuItem" when screen == "menu": MonitorMenu(Str(args, "item")); break;
            case "pairNew" or "pairAnswer" or "pairRemove" or "pairStop" when screen == "pair":
                RunPairCommand(name, Str(args, "id"), Flag(args, "accept"));
                break;
            case "stateView" when screen == "state":
                if (Str(args, "view") is { } view && Enum.GetNames<StateView>().Contains(view)) _stateView = Enum.Parse<StateView>(view);
                break;
            case "acTarget" when screen == "ac":
                if (Flag(args, "individual") is { } individual && AcCanOperate) _acIndividualKey.Checked = individual;
                break;
            case "acCar" when screen == "ac":
                if (Num(args, "car") is { } car && car >= 0 && car < BuildSnapshot().Cars) ToggleAcCar(car);
                break;
            case "acOp" when screen == "ac": MonitorAc(Str(args, "action"), Str(args, "mode")); break;
            case "track" when screen == "route": MonitorTrack(Str(args, "station"), Str(args, "track")); break;
            case "routeToggle" when screen == "route": MonitorRouteToggle(Str(args, "key"), Flag(args, "on")); break;
            case "depart" when screen == "route":
                if (RouteKey(name).Enabled) _ = RequestDepartureFromKeyAsync();
                break;
            case "shunt" when screen == "route":
                if (RouteKey(name).Enabled) _ = ShuntMoveFromKeyAsync();
                break;
            case "shuntCancel" when screen == "route":
                if (RouteKey(name).Enabled) _ = ShuntCancelFromKeyAsync();
                break;
            case "ignoreAppear" when screen == "route":
                if (RouteKey(name).Enabled) _ = IgnoreAppearFromKeyAsync();
                break;
            case "door" when screen == "door" || LateDoor(name, args):
                if (Str(args, "name") is { } door) _crewPanel?.MonitorDoorPress(door); // 走行中の開・名前は CrewController が確かめる
                break;
            case "trainKey" when screen == "train":
                if (Str(args, "key") is { Length: 1 } k && ("0123456789".Contains(k) || TrainLetters.Contains(k))) TypeTrainFromMonitor(() => TypeTrain(k));
                break;
            case "trainPrefix" when screen == "train":
                if (Str(args, "key") is { } p && TrainPrefixes.Contains(p)) TypeTrainFromMonitor(() => TogglePrefix(p));
                break;
            case "trainClear" when screen == "train": TypeTrainFromMonitor(_trainBox.Clear); break;
            case "trainBack" when screen == "train": TypeTrainFromMonitor(BackspaceTrain); break;
            case "trainFocus" when screen == "train": _trainBox.Focus(); break; // ページを押したあとも、キーボードで打てるように
            case "trainSet" when screen == "train": _ = ConfirmTrainAsync(); break;
            case "dispOpen" when screen == "train":
                if (DispKeysEnabled) OpenDispPage();
                break;
            case "dispItem" when screen == "disp":
                if (Flag(args, "dest") is { } destMode) _dispDestMode = destMode;
                break;
            case "dispPage" when screen == "disp":
                if (_dispDestMode && Num(args, "delta") is -1 or 1) _dispDestPage = Math.Clamp(_dispDestPage + Num(args, "delta")!.Value, 0, DispPages - 1);
                break;
            case "dispCell" when screen == "disp":
                if (DispKeysEnabled && Str(args, "value") is { } value && Array.IndexOf(DispCellValues(), value) is var cell and >= 0) OnDispCell(cell);
                break;
            case "dispGo" when screen == "disp":
                if (DispKeysEnabled) OnDispGo();
                break;
        }
    }

    /// <summary>ドア操作の画面で［設定］を押し、わざと遅らせて届いた閉・開。待つ間に画面を替えても受ける。</summary>
    private static bool LateDoor(string name, JsonElement args) => name == "door" && Flag(args, "late") == true;

    /// <summary>下のキー・上の段・画面の［戻る］での切り替え。</summary>
    private void MonitorGo(string? page)
    {
        if (page == null || !MonitorKeys().GetValueOrDefault(page)) return;
        ShowPage(page switch
        {
            "train" => _trainPage,
            "driver" => _driverPage,
            "conductor" => _conductorPage,
            "ac" => _acPage,
            "comm" => _commPage,
            _ => _menuPage
        });
    }

    private void MonitorMenu(string? item)
    {
        if (item == null || !MonitorMenuItems().GetValueOrDefault(item)) return;
        switch (item)
        {
            case "route": ShowPage(_routePage); break;
            case "door": ShowPage(_doorPage); break;
            case "switch": _crewPanel!.ToggleDriverPanel(); break;
            case "state": ShowPage(_statePage); break;
            case "ac": ShowPage(_acPage); break;
            case "broadcast": ShowPage(_broadcastPage); break;
            case "radio": ShowPage(_radioPage); break;
            case "link": OpenLinkStatus(); break;
            case "settings": ShowPage(_settingsPage); break;
            case "keys": OpenKeySettings(); break;
            case "buzzer": OpenBuzzerSettings(); break;
            case "screen": ShowPage(_screenPage); break;
            case "mode": ReturnToModeSelect(); break;
            case "clock": ToggleClock(); break;
            case "tablet": OpenTablet(); break;
            case "browser": OpenMenuInBrowser(); break;
            case "pair": ShowPage(_pairPage); break;
        }
    }

    private void MonitorAc(string? action, string? mode)
    {
        if (!AcCanOperate || action == null || !Enum.GetNames<AcAction>().Contains(action)) return;
        var act = Enum.Parse<AcAction>(action);
        var acMode = AcMode.Off;
        if (act == AcAction.Mode)
        {
            if (mode == null || !Enum.GetNames<AcMode>().Contains(mode)) return;
            acMode = Enum.Parse<AcMode>(mode);
        }

        if (act is AcAction.Up or AcAction.Down or AcAction.Standard && !AcStepEnabled(BuildSnapshot())) return;
        _ = SendAcAsync(act, acMode);
    }

    private bool MonitorTrack(string? station, string? track)
    {
        if (!_routeTab.Enabled || station == null || track == null) return false;
        if (_planShown.FirstOrDefault(p => p.StationId == station) is not { } plan) return false;
        if (TrackReadOnly(plan) || !TrackItems(plan).Contains(track) || track == CurrentTrackText(plan)) return false;
        SelectTrack(station, track);
        return true;
    }

    private void MonitorRouteToggle(string? key, bool? on)
    {
        var box = key switch { "permit" => _allowConductorButton, "auto" => _autoTwomanButton, "keep" => _continueButton, _ => null };
        if (box == null || on is not { } value || !RouteKey(key!).Enabled) return;
        box.Checked = value; // 変えたときの処理は、今の画面のキーと同じ
    }

    /// <summary>列番のキー。続けてキーボードでも打てるように、入力欄にフォーカスを置く。</summary>
    private void TypeTrainFromMonitor(Action type)
    {
        type();
        _trainBox.Focus();
    }
}
