using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 開発用: メイン画面の見本の画像（どの画面も並べた1枚の PNG と、画面ごとの PNG）。環境変数 GOKKO_MAIN_PREVIEW に PNG のパスを入れて起動すると作って終わる。
/// GOKKO_MAIN_PREVIEW_ROLE（Driver／Conductor／Rider）で役を、GOKKO_MAIN_PREVIEW_MODE=CrossingOnly で特発だけのモードを選ぶ。GOKKO_MAIN_CARS で両数（1〜10）を、GOKKO_PREVIEW_ZOOM で拡大率（0.3〜2.0）を変えられる。
/// サーバーにはつながない。表の中身・列番・号車の値は見本の値。
/// </summary>
public sealed partial class MainForm
{
    /// <summary>開発用: 見本だけ、画面の文字の書体を変える（GOKKO_MAIN_FONT。ふつうに起動したときは使わない）。</summary>
    internal static string? PreviewFont;

    /// <summary>見本の号車の値（見本の HTML と同じ）。running: 走っている（ブレーキ中）か、駅に止まってドアが開いているか。</summary>
    private static Snapshot PreviewSnapshot(int cars, bool running)
    {
        double[] temp = [25.8, 26.1, 29.4, 26.0, 25.9, 26.2];
        int[] load = [62, 71, 88, 80, 65, 54];
        var snap = new Snapshot { Cars = cars, HasRun = true, Power = 0, Brake = running ? 4 : 4 };
        snap.Game = new CarGame?[cars];
        snap.Server = new CarMonitor?[cars];
        for (var i = 0; i < cars; i++)
        {
            var motor = i % 6 is 1 or 2 or 4;
            var panto = i % 6 is 1 or 4;
            snap.Game[i] = new CarGame(!running, motor, panto, motor && running ? -182 : 0, running ? motor ? 60 : 190 : 240, load[i % 6]);
            snap.Server[i] = new CarMonitor
            {
                Mode = AcMode.CoolAuto, Target = 26, Fan = i % 6 == 2, Temp = temp[i % 6], Load = load[i % 6]
            };
        }

        return snap;
    }

    internal static void SavePreview(string path)
    {
        PreviewFont = Environment.GetEnvironmentVariable("GOKKO_MAIN_FONT") is { Length: > 0 } f ? f : null;
        var role = Environment.GetEnvironmentVariable("GOKKO_MAIN_PREVIEW_ROLE")?.ToLowerInvariant() switch
        {
            "conductor" => CrewRole.Conductor,
            "rider" => CrewRole.Rider,
            _ => CrewRole.Driver
        };
        var cars = int.TryParse(Environment.GetEnvironmentVariable("GOKKO_MAIN_CARS"), out var n) ? Math.Clamp(n, 1, 10) : 6;
        var config = new ClientConfig { TrainNumber = "1215A", Ephemeral = true, NewMonitor = false }; // 新しいモニターの画像は、あとで別に作る
        if (double.TryParse(Environment.GetEnvironmentVariable("GOKKO_PREVIEW_ZOOM"), System.Globalization.CultureInfo.InvariantCulture, out var pz)) config.MainZoom = pz; // 拡大率（0.3〜2.0）
        PreviewDoorUrl = PreviewConductorUrl();
        var mode = Environment.GetEnvironmentVariable("GOKKO_MAIN_PREVIEW_MODE") == "CrossingOnly" ? ShareMode.CrossingOnly : ShareMode.Shared;
        using var form = new MainForm(config, mode, new CrewSession("00000000", ""), role) { StartPosition = FormStartPosition.Manual, Location = new Point(-3000, 0) };
        form._previewMode = true;
        form.Show();
        Application.DoEvents();

        // 見本の値（サーバーにつながっていないので、表と上の段は手で入れる）
        form._previewDisp = ("普通", "館浜");
        SetText(form._trainTitle, "1215A");
        SetText(form._dispTitle, TrainDisplay.Text("普通", "館浜"));
        SetText(form._clockTitle, "時刻　12:51:44");
        SetText(form._infoLabel, "現在地　駒野〜赤山町");
        form._serverLamp.LampColor = Mon.Ok;
        form._gameLamp.LampColor = Mon.Ok;
        form._linkLamp.LampColor = Mon.Wait;
        form._routeTab.Enabled = true;
        form._routeMessage.Text = "番線は、手前の駅を通過するまで選べます";
        form.UpdatePlan(
        [
            new StationPlanView { StationId = "a", Name = "赤山町", StopType = "停車", Track = 2, TrackOptions = [1, 2], TrackSource = "ダイヤ", Status = "開通" },
            new StationPlanView { StationId = "b", Name = "江ノ原", StopType = "通過", Track = 1, TrackOptions = [1, 2], TrackSource = "選択", Status = "先行列車待ち" },
            new StationPlanView { StationId = "c", Name = "大道寺", StopType = "停車", Track = 3, TrackOptions = [3], TrackSource = "ダイヤ", Locked = true, Status = "未構成" },
            new StationPlanView { StationId = "d", Name = "館浜", StopType = "終着", Track = 4, TrackOptions = [4], TrackSource = "ダイヤ", Status = "未構成" }
        ]);
        form._departButton.Enabled = true;
        form._departButton.BackColor = Mon.Green;
        form._incidentLamp.LampColor = Mon.Red;
        form._incidentLabel.ForeColor = Mon.Red;
        form._incidentLabel.Text = "◆ 赤山町1号踏切\n　踏切支障（12:48:10）";
        form._restoreButton.Enabled = true;
        form._restoreButton.BackColor = Mon.Red;
        form._previewBlink = true;
        var dir = Path.ChangeExtension(path, null) + "-shots";
        Directory.CreateDirectory(dir);
        var shots = new List<Bitmap>();
        void Shot(string name)
        {
            Application.DoEvents();
            Bitmap? web = null;
            var webAt = Point.Empty;
            if (form._doorWeb != null && form._pageIndex == form._doorPage && form._doorWeb.CoreWebView2 != null)
            {
                web = CapturePage(form._doorWeb); // WebView2 は、画像に写すとページの中身が写らないので、ページの画像を別に取って重ねる
                webAt = form._doorWeb.PointToScreen(Point.Empty) - (Size)form.Location;
            }

            var bmp = Framed(form, web, webAt);
            web?.Dispose();
            shots.Add(bmp);
            bmp.Save(Path.Combine(dir, $"{shots.Count:00}-{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
        }

        // 見本の号車の値を入れて、画面を出して写す
        void Page(int index, string name, Snapshot? snap = null)
        {
            if (index < 0) return;
            form._previewSnapshot = snap ?? PreviewSnapshot(cars, running: false);
            form.ShowPage(index);
            form.RefreshMonitor();
            Shot(name);
        }

        var stopped = PreviewSnapshot(cars, running: false);
        var running = PreviewSnapshot(cars, running: true);

        form._previewSnapshot = stopped;
        form.RefreshMonitor();
        form.ShowPage(form._trainPage);
        form._trainBox.Text = "回1215A";
        form.RefreshMonitor();
        form.ShowMessage("列車番号を 1215A に確定しました"); // お知らせは、あるときだけ出る（見本では運行設定の画面だけ）
        Shot("trainset");
        form._messageShown = false;
        form.UpdateBar();

        // 行先・種別設定: 種別（急行を選んで点滅中）・行先（赤山町を選んで点滅中）。点滅は点いている瞬間
        form._dispDestMode = false;
        form._dispPendType = "急行";
        Page(form._dispPage, "disp-type", stopped);
        form._dispDestMode = true;
        form._dispPendDest = "赤山町";
        Page(form._dispPage, "disp-dest", stopped);
        form._dispDestPage = 1; // 赤山町は2ページ目にある
        Page(form._dispPage, "disp-dest2", stopped);
        form._dispDestPage = 0;
        form._dispPendType = form._dispPendDest = null;

        Page(form._driverPage, "driver", stopped);
        Page(form._driverPage, "driver-running", running);
        Page(form._conductorPage, "conductor", stopped);
        Page(form._routePage, "route", stopped);
        Page(form._acPage, "ac", stopped);
        // 空調設定: 個別設定（2・4号車を選んでいて点滅の白）と、温度補正
        if (form._acPage >= 0)
        {
            form._acIndividualKey.Checked = true;
            if (cars >= 2) form._acSelected.Add(1);
            if (cars >= 4) form._acSelected.Add(3);
            form._acCorrectKey.Checked = true;
            Page(form._acPage, "ac-individual-correct", stopped);
            form._previewBlink = false;
            Page(form._acPage, "ac-individual-blinkoff", stopped);
            form._previewBlink = true;
            form._acIndividualKey.Checked = false;
            form._acCorrectKey.Checked = false;
        }

        if (form._statePage >= 0)
        {
            foreach (var (view, name) in new[] { (StateView.Run, "state-run"), (StateView.Brake, "state-brake"), (StateView.Power, "state-power") })
            {
                form._stateView = view;
                Page(form._statePage, name, running);
            }
        }

        Page(form._commPage, "comm", stopped);
        Page(form._broadcastPage, "broadcast", stopped);
        Page(form._radioPage, "radio", stopped);
        Page(form._menuPage, "menu", stopped);
        Page(form._settingsPage, "settings", stopped);
        Page(form._screenPage, "screen-settings", stopped);
        if (form._doorPage >= 0)
        {
            // ドア操作: ローカルの conductor.html を preview=1&embed=1 で開き、読み込みを待ってから写す
            form.ShowPage(form._doorPage);
            Pump(() => form.DoorNavigated, 30000);
            Pump(() => false, 2500);
            Page(form._doorPage, "door", stopped);
        }


        // メニューの下の画面（通信状況・キー設定・ブザー設定）
        form._previewSnapshot = stopped;
        form.OpenLinkStatus();
        Shot("detail-link");
        if (form._crewPanel != null && role == CrewRole.Driver)
        {
            var view = new DriverKeyDialog(form._crewPanel.DriverBuzzerBindings, form._crewPanel.DriverKeys);
            view.Embed(_ => { });
            form.ShowSettingsDetail("キー設定", view);
            Shot("detail-keys");
        }

        if (form._crewPanel != null)
        {
            form.ShowSettingsDetail("ブザー設定", form.BuildBuzzerView(form._crewPanel));
            Shot("detail-buzzer");
        }

        form.CloseSettingsDetail();

        // 画像に写すと重なり順が反映されないので、重ねたポップは別に写して上に重ねる
        void Overlay(Control popup)
        {
            using var pop = new Bitmap(popup.Width, popup.Height);
            using var g = Graphics.FromImage(shots[^1]);
            popup.DrawToBitmap(pop, new Rectangle(0, 0, popup.Width, popup.Height));
            var at = popup.PointToScreen(Point.Empty);
            g.DrawImage(pop, at.X - form.Left + FrameMargin, at.Y - form.Top + FrameMargin);
        }

        // 特発のポップ（どの画面の上にも重ねて出す）
        form.ShowPage(form._routePage);
        form.ShowIncidentPopup(true);
        Shot("incident");
        Overlay(form._incidentPopup);
        form.ShowIncidentPopup(false);

        // 説明のポップ（［説明］キー）と、特発を閉じたあとの［特発］キー
        form.ShowPage(form._trainPage);
        form._incidentKey.Visible = true;
        form.ShowHelp(true);
        Shot("help");
        Overlay(form._helpPopup);
        form.ShowHelp(false);
        form._incidentKey.Visible = false;

        // 在線の報告を受け付けていないとき（理由を赤字で出し、［確認］を出す）
        form.ShowPage(form._routePage);
        form._routeMessage.Text = RouteMessageText("出現待ち: ワープの疑い: 1215A の在線が 駒野2番線 に残っています（その在線の番線で始めると引き継げます）");

        form._routeMessage.ForeColor = Mon.Red;
        form._routeMessageRow.Height = 2 * form.Font.Height + 10;
        form._ignoreAppearButton.Width = form.IgnoreWidth;
        form.SetIgnoreShown(true);
        Shot("route-ignore");

        // X線入換: 止まっていて押せるとき（出発要求の右に橙のキー）と、入換で動かしている途中（2行の表示と［取消］）
        form.SetIgnoreShown(false);
        form._routeMessage.ForeColor = Mon.Caption;
        form._routeMessageRow.Height = form.Font.Height + 8;
        form._routeMessage.Text = "番線は、手前の駅を通過するまで選べます";
        form.ApplyShunt("X線入換", true, false);
        Shot("route-shunt");
        form._routeMessage.Text = "X線入換: シナリオを終了して、藤江2番線のシナリオを始めてください（在線はX線に残します）";
        form.ApplyShunt("X線入換中\nシナリオを終了", false, true);
        Shot("route-shunt-busy");
        // 確認と入換の2つが同時に出たとき（文字が切れないか）
        form.ApplyShunt("X線入換", true, false);
        form._ignoreAppearButton.Width = form.IgnoreWidth;
        form.SetIgnoreShown(true);
        Shot("route-ignore-shunt");

        // 乗務タブレットのウィンドウ（縁なし。上の細い帯と、右クリックのメニュー）
        if (TabletForm.Available)
        {
            var tabletConfig = new ClientConfig { Ephemeral = true };
            using var tablet = new TabletForm(tabletConfig, PreviewDoorUrl ?? "about:blank", 0) { Bounds = new Rectangle(-3000, 0, 560, 640) };
            tablet.Show();
            Application.DoEvents();
            _ = tablet.StartAsync();
            Pump(() => tablet.Ready, 20000);
            Pump(() => false, 3500);
            Bitmap? page = null;
            try
            {
                page = CapturePage(tablet.Web);
                var tabletBmp = Framed(tablet, page, tablet.Web.PointToScreen(Point.Empty) - (Size)tablet.Location);
                // 右クリックのメニュー（別のウィンドウなので、別に写して重ねる）
                var menuAt = new Point(330, 60);
                tablet.Menu.Show(tablet, menuAt);
                Application.DoEvents();
                using (var pop = new Bitmap(tablet.Menu.Width, tablet.Menu.Height))
                using (var g = Graphics.FromImage(tabletBmp))
                {
                    tablet.Menu.DrawToBitmap(pop, new Rectangle(0, 0, pop.Width, pop.Height));
                    g.DrawImage(pop, menuAt.X + FrameMargin, menuAt.Y + FrameMargin);
                }

                tablet.Menu.Close();
                tabletBmp.Save(Path.Combine(dir, "99-tablet.png"), System.Drawing.Imaging.ImageFormat.Png);
                tabletBmp.Dispose();
            }
            finally
            {
                page?.Dispose();
            }
        }

        if (TabletForm.Available) form.SaveMonitorShots(dir);

        const int perRow = 3;
        var w = shots[0].Width;
        var h = shots[0].Height;
        var rows = (shots.Count + perRow - 1) / perRow;
        using var all = new Bitmap(perRow * (w + 8) + 8, rows * (h + 8) + 8);
        using (var g = Graphics.FromImage(all))
        {
            g.Clear(Color.FromArgb(200, 200, 200));
            for (var i = 0; i < shots.Count; i++) g.DrawImage(shots[i], 8 + i % perRow * (w + 8), 8 + i / perRow * (h + 8));
        }

        all.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        foreach (var b in shots) b.Dispose();
        form._closing = true;
        Environment.Exit(0); // 無線・ゲームの見張りなどは止めずに、そのまま終わる
    }

    /// <summary>
    /// 新しいモニターの画像。ページだけを写す。
    /// 運転情報は6両・10両・未接続、ほかの画面は6両（号車の表がある画面は10両も）。通信・設定の画面と、重ねて出すポップも。
    /// 拡大率 100% と、主な画面は 40% も。
    /// </summary>
    private void SaveMonitorShots(string dir)
    {
        _config.NewMonitor = true;
        _messageShown = false;
        _incidentKey.Visible = false;
        ShowPage(_driverPage >= 0 ? _driverPage : _routePage);
        _previewSnapshot = PreviewMonitorSnapshot(("4000R", 6, null));
        UpdateWebMonitor();
        Pump(() => _monitorWebReady || _monitorWebFailed, 30000);
        if (!_monitorWebReady) return;

        foreach (var zoom in _driverPage >= 0 ? new[] { 1.0, 0.4 } : [])
        {
            SetMainZoom(zoom);
            foreach (var (name, snap, connected) in new[]
                     {
                         ("6", PreviewMonitorSnapshot(("4000R", 6, null)), true),
                         ("10", PreviewMonitorSnapshot(("50000", 6, "A"), ("5300", 4, "B")), true),
                         ("off", new Snapshot { Game = new CarGame?[6], Server = new CarMonitor?[6] }, false)
                     })
            {
                _previewSnapshot = snap;
                _previewSpeed = connected ? 62 : null;
                SetText(_trainTitle, connected ? "1215A" : "―");
                SetText(_dispTitle, connected ? TrainDisplay.Text("普通", "館浜") : "");
                SetText(_clockTitle, connected ? "時刻　13:05:38" : "時刻　--:--:--");
                SetText(_infoLabel, connected ? "現在地　駒野〜赤山町" : "現在地　不明");
                _serverLamp.LampColor = _gameLamp.LampColor = connected ? Mon.Ok : Mon.Ng;
                RefreshMonitor();
                SaveMonitorShot(dir, $"monitor-{name}-{Math.Round(zoom * 100)}");
            }
        }

        SaveMonitorScreenShots(dir);
    }

    private void SaveMonitorShot(string dir, string name, string script = "")
    {
        UpdateWebMonitor();
        Pump(() => false, 300);
        if (script.Length > 0) _ = _monitorWeb!.CoreWebView2.ExecuteScriptAsync(script); // ページだけが持つ状態（選んだドアなど）
        Pump(() => false, 400);
        using var page = CapturePage(_monitorWeb!);
        page?.Save(Path.Combine(dir, $"{name}.png"), System.Drawing.Imaging.ImageFormat.Png);
    }

    /// <summary>運転情報のほかの画面。</summary>
    private void SaveMonitorScreenShots(string dir)
    {
        SetText(_trainTitle, "1215A");
        SetText(_dispTitle, TrainDisplay.Text("普通", "館浜"));
        SetText(_clockTitle, "時刻　13:05:38");
        SetText(_infoLabel, "現在地　駒野〜赤山町");
        _serverLamp.LampColor = _gameLamp.LampColor = Mon.Ok;
        _messageShown = false;

        var six = PreviewMonitorSnapshot(("4000R", 6, null));
        var ten = PreviewMonitorSnapshot(("50000", 6, "A"), ("5300", 4, "B"));
        var sixOpen = OpenDoors(PreviewMonitorSnapshot(("4000R", 6, null)));
        var tenOpen = OpenDoors(PreviewMonitorSnapshot(("50000", 6, "A"), ("5300", 4, "B")));

        void Screen(int page, string name, Snapshot snap, float speed, string script = "")
        {
            if (page < 0) return;
            _previewSnapshot = snap;
            _previewSpeed = speed;
            ShowPage(page);
            RefreshMonitor();
            SaveMonitorShot(dir, $"monitor-{name}-{Math.Round(_zoomValue * 100)}", script);
        }

        SetMainZoom(1.0);
        Screen(_conductorPage, "conductor6", sixOpen, 0);
        Screen(_conductorPage, "conductor10", tenOpen, 0);
        Screen(_acPage, "ac6", six, 0);
        Screen(_acPage, "ac10", ten, 0);
        if (_acPage >= 0)
        {
            _acIndividualKey.Checked = true;
            _acSelected.Add(1);
            _acSelected.Add(3);
            Screen(_acPage, "ac-individual", six, 0);
            _acIndividualKey.Checked = false;
        }

        Screen(_menuPage, "menu", six, 0);
        foreach (var view in new[] { StateView.Run, StateView.Brake, StateView.Power })
        {
            _stateView = view;
            Screen(_statePage, $"state-{view}".ToLowerInvariant() + "6", six, 62);
            Screen(_statePage, $"state-{view}".ToLowerInvariant() + "10", ten, 62);
        }

        // 進路情報: ふつう・在線を受け付けていないとき・X線入換・入換の途中・駅が多いとき
        ShowPage(_routePage);
        _routeMessage.Text = "番線は、手前の駅を通過するまで選べます";
        _routeMessage.ForeColor = Mon.Caption;
        SetIgnoreShown(false);
        ApplyShunt(null, false, false);
        _departButton.Enabled = true;
        Screen(_routePage, "route", six, 0);
        _routeMessage.Text = RouteMessageText("出現待ち: ワープの疑い: 1215A の在線が 駒野2番線 に残っています（その在線の番線で始めると引き継げます）")!;
        _routeMessage.ForeColor = Mon.Red;
        SetIgnoreShown(true);
        ApplyShunt("X線入換", true, false);
        Screen(_routePage, "route-ignore-shunt", six, 0);
        SetIgnoreShown(false);
        _routeMessage.ForeColor = Mon.Caption;
        _routeMessage.Text = "X線入換: シナリオを終了して、藤江2番線のシナリオを始めてください（在線はX線に残します）";
        ApplyShunt("X線入換中\nシナリオを終了", false, true);
        Screen(_routePage, "route-shunt-busy", six, 0);
        ApplyShunt(null, false, false);
        _routeMessage.Text = "番線は、手前の駅を通過するまで選べます";
        var plan = Enumerable.Range(0, 9).Select(i => new StationPlanView
        {
            StationId = "s" + i, Name = i == 0 ? "高井戸八幡" : "江ノ原", StopType = i == 0 ? "臨時停車" : "停車", Track = 1, CanPass = i == 0,
            TrackOptions = [1, 2], EndOptions = i == 0 ? [2, 3] : [], TurnbackTracks = [2], TrackSource = "選択", Locked = i == 2, Status = "先行列車待ち"
        }).ToList();
        UpdatePlan(plan);
        Screen(_routePage, "route-many", six, 0);

        Screen(_doorPage, "door6", sixOpen, 0);
        Screen(_doorPage, "door10", tenOpen, 0);
        Screen(_doorPage, "door-pick", sixOpen, 0, "pickDoor('DoorClsLeft'); state.blink = false; redraw()");
        Screen(_doorPage, "door-moving", six, 62);

        _trainBox.Text = "1215A";
        _trainBox.SelectionStart = _trainBox.TextLength;
        Screen(_trainPage, "train", six, 0);
        _trainBox.Text = "回1215A";
        _trainBox.SelectionStart = _trainBox.TextLength;
        Screen(_trainPage, "train-pending", six, 0);
        _trainBox.Text = "1215A";

        _previewDisp = ("普通", "館浜");
        _dispDestMode = false;
        _dispPendType = "急行";
        Screen(_dispPage, "disp-type", six, 0);
        _dispDestMode = true;
        _dispPendDest = "六日市町↔三原台";
        _dispDestPage = 0;
        Screen(_dispPage, "disp-dest", six, 0);
        _dispDestPage = 1;
        Screen(_dispPage, "disp-dest2", six, 0);
        ClearDispPending();

        SaveMonitorSettingShots(six, Screen);

        SetMainZoom(0.4);
        Screen(_conductorPage, "conductor10", tenOpen, 0);
        Screen(_acPage, "ac6", six, 0);
        Screen(_routePage, "route", six, 0);
        Screen(_doorPage, "door6", sixOpen, 0);
        _dispDestPage = 0;
        Screen(_dispPage, "disp-dest", six, 0);
        Screen(_settingsPage, "settings", six, 0);
        Screen(_radioPage, "radio", six, 0);
        SetMainZoom(1.0);
    }

    /// <summary>通信・設定の画面と、重ねて出すポップ。</summary>
    private void SaveMonitorSettingShots(Snapshot six, Action<int, string, Snapshot, float, string> screen)
    {
        void Shot(int page, string name, string script = "") => screen(page, name, six, 0, script);
        Shot(_commPage, "comm");
        Shot(_broadcastPage, "broadcast");
        Shot(_radioPage, "radio");
        Shot(_settingsPage, "settings");
        _passwordBox.Text = "preview";
        Shot(_settingsPage, "settings-saved");
        _passwordBox.Text = "";
        Shot(_screenPage, "screen");

        _previewLinkItems =
        [
            new LinkItem("自分", "サーバー", "接続中（往復 24 ms）", LinkLevel.Ok),
            new LinkItem("自分", "サーバーからの配信", "0.3 秒前", LinkLevel.Ok),
            new LinkItem("自分", "TRAIN CREW", "データが 2.4 秒届いていません", LinkLevel.Warn),
            new LinkItem("車掌 見本の乗務員", "サーバー", "途切れています", LinkLevel.Bad),
            new LinkItem("車掌 見本の乗務員", "中継の往復", "―", LinkLevel.None),
            new LinkItem("添乗 見本の乗務員", "サーバー", "接続中", LinkLevel.Ok),
            new LinkItem("添乗 見本の乗務員", "中継の往復", "31 ms", LinkLevel.Ok)
        ];
        OpenLinkStatus();
        Shot(_detailPage, "link");
        _previewLinkItems = null;
        if (_crewPanel != null && _role == CrewRole.Driver)
        {
            OpenKeySettings();
            Shot(_detailPage, "keys");
            Shot(_detailPage, "keys-waiting", "state.capture = state.rows[1].name; redraw()");
        }

        if (_crewPanel != null)
        {
            OpenBuzzerSettings();
            Shot(_detailPage, "buzzer");
        }

        CloseSettingsDetail();

        ShowPage(_routePage);
        _incidentLabel.Text = "◆ 赤山町1号踏切\n　踏切支障（12:48:10）\n◆ 駒野2号踏切\n　非常ボタンが押されました（12:49:02）";
        _restoreButton.Enabled = true;
        ShowIncidentPopup(true);
        Shot(_routePage, "incident");
        ShowIncidentPopup(false);
        _numberCheckLabel.Text = "列番が 1182C のままです。折り返しの列番 1215A に打ち直してください。打ち直すまで、進路は出ません。";
        _numberCheckGo.Text = "1215Aにする";
        ShowNumberCheckPopup(true);
        Shot(_trainPage, "number-check");
        ShowNumberCheckPopup(false);
        ShowPage(_radioPage);
        ShowHelp(true);
        Shot(_radioPage, "help");
        Shot(_radioPage, "help-2", "overlayPage = 1; redraw()");
        ShowHelp(false);
    }

    private static Snapshot OpenDoors(Snapshot snap)
    {
        for (var i = 0; i < snap.Cars; i++) snap.Game[i] = snap.Game[i]!.Value with { DoorOpen = true };
        return snap;
    }

    /// <summary>新しいモニターの見本の値。編成ごとに（形式・両数・編成番号）を渡す。走行中（回生ブレーキ）。</summary>
    private static Snapshot PreviewMonitorSnapshot(params (string Model, int Cars, string? Set)[] sets)
    {
        int[] load = [62, 71, 88, 80, 65, 54];
        var models = sets.SelectMany(s => Enumerable.Repeat((s.Model, s.Set), s.Cars)).ToList();
        var cars = models.Count;
        var snap = new Snapshot { Cars = cars, HasRun = true, Brake = 4, Game = new CarGame?[cars], Server = new CarMonitor?[cars] };
        for (var i = 0; i < cars; i++)
        {
            var motor = i % 6 is 1 or 2 or 4;
            var pantograph = sets.Length == 1 ? i % 6 is 0 or 2 or 5 : i is 1 or 4 or 7;
            snap.Game[i] = new CarGame(false, motor, pantograph, motor ? -182 : 0, motor ? 60 : 190, load[i % 6], models[i].Model);
            snap.Server[i] = new CarMonitor
            {
                Set = models[i].Set, Load = load[i % 6], Mode = i % 6 == 3 ? AcMode.Off : AcMode.CoolAuto, Target = 26, Fan = i % 6 == 2,
                Temp = 25.8 + i % 3 * 0.3
            };
        }

        return snap;
    }

    /// <summary>見本の画像: ウィンドウの周りにあける、机の色の余白。</summary>
    private const int FrameMargin = 28;

    /// <summary>
    /// 縁なしのウィンドウ全体を、机の色の上に置いた1枚の画像にする（縁がないこと・角丸・影が分かるように）。
    /// WebView2 は DrawToBitmap では中身が写らないので、取ったページの画像を、位置を指定して重ねる。
    /// </summary>
    internal static Bitmap Framed(Form form, Bitmap? pageImage, Point pageAt)
    {
        using var inner = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(inner, new Rectangle(0, 0, form.Width, form.Height));
        if (pageImage != null)
        {
            using var g = Graphics.FromImage(inner);
            g.DrawImage(pageImage, pageAt.X, pageAt.Y, pageImage.Width, pageImage.Height);
        }

        var canvas = new Bitmap(form.Width + 2 * FrameMargin, form.Height + 2 * FrameMargin);
        using (var g = Graphics.FromImage(canvas))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Color.FromArgb(0xc8, 0xb9, 0xa0)); // 机の色
            var rect = new Rectangle(FrameMargin, FrameMargin, form.Width, form.Height);
            for (var i = 10; i >= 1; i--) // 影
            {
                using var shadow = new SolidBrush(Color.FromArgb(10, 0, 0, 0));
                var r = Rectangle.Inflate(rect, i, i);
                r.Offset(0, 5);
                using var p = RoundedRect(r, 8 + i);
                g.FillPath(shadow, p);
            }

            using var clip = RoundedRect(rect, 8); // Windows 11 の角丸
            g.SetClip(clip);
            g.DrawImage(inner, rect.Location);
        }

        return canvas;
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var d = radius * 2;
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>見本の画像: 条件が揃うか、時間が来るまで、画面の処理を回しながら待つ。</summary>
    internal static void Pump(Func<bool> done, int milliseconds)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    /// <summary>見本の画像: WebView2 の中のページを画像にして取る（取れなければ null）。</summary>
    internal static Bitmap? CapturePage(Microsoft.Web.WebView2.WinForms.WebView2 web)
    {
        try
        {
            using var ms = new MemoryStream();
            var task = web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, ms);
            Pump(() => task.IsCompleted, 15000);
            if (!task.IsCompletedSuccessfully) return null;
            ms.Position = 0;
            using var img = Image.FromStream(ms);
            return new Bitmap(img);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>見本の画像: ドア操作のページに出す、ローカルの conductor.html（見本の値で出す preview=1・埋め込み表示 embed=1）。</summary>
    private static string? PreviewConductorUrl()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 10 && dir != null; i++, dir = Path.GetDirectoryName(dir))
        {
            var file = Path.Combine(dir, "Gokko.Server", "wwwroot", "conductor.html");
            if (File.Exists(file)) return new Uri(file).AbsoluteUri + "?preview=1&embed=1";
        }

        return null;
    }

    /// <summary>見本を作っている間は、0.5秒ごとの表示の書き換えで見本の値を消さない。</summary>
    private bool _previewMode;
}
