using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 画面の並び。下の切替キー（タブレット｜運行設定｜運転士｜車掌｜運転情報｜空調設定｜通信｜メニュー）と、その画面。
/// 通信（放送・列車無線）・メニュー（状態監視・接続設定・通信状況・キー設定・ブザー設定…）の下の画面には、切替キーがない。
/// 各画面の専用のキーは、いつも切替キーのすぐ上の段に、中央寄せで置く。
/// </summary>
public sealed partial class MainForm
{
    private const int KeyGap = 5; // キーの間

    /// <summary>画面の専用のキーの1段（キーを中央寄せで並べる。キーの幅は、画面の幅の6分の1）。</summary>
    internal sealed class KeyRow : Panel
    {
        private readonly Control[] _keys;
        private readonly int _slots;

        public KeyRow(int height, int slots = 6, params Control[] keys)
        {
            _keys = keys;
            _slots = slots;
            Dock = DockStyle.Top;
            Height = height;
            Margin = Padding.Empty;
            foreach (var k in keys)
            {
                k.VisibleChanged += (_, _) => PerformLayout();
                Controls.Add(k);
            }
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var shown = _keys.Where(k => k.Visible).ToList();
            if (shown.Count == 0 || Width <= 0) return;
            var gap = Math.Max(1, (int)Math.Round(KeyGap * Zoom));
            var keyWidth = (Width - (_slots - 1) * gap) / _slots;
            var total = shown.Count * keyWidth + (shown.Count - 1) * gap;
            var x = (Width - total) / 2;
            foreach (var k in shown)
            {
                var pad = Math.Max(1, (int)Math.Round(3 * Zoom));
                k.SetBounds(x, pad, keyWidth, Height - pad * 2);
                x += keyWidth + gap;
            }
        }
    }

    /// <summary>画面の下に置く、専用のキーの段（切替キーのすぐ上）。</summary>
    private Panel KeyStrip(params KeyRow[] rows)
    {
        var strip = new Panel { Dock = DockStyle.Bottom, Height = rows.Length * (KeyHeight + 6) + 2, Margin = Padding.Empty };
        for (var i = rows.Length - 1; i >= 0; i--) strip.Controls.Add(rows[i]); // 上の段を先に（Top に積む）
        return strip;
    }

    private KeyRow Row(params Control[] keys) => new(KeyHeight + 6, 6, keys);

    private MonitorKey MakeKey(string text, Action click)
    {
        var key = new MonitorKey { Text = text };
        key.Click += (_, _) => click();
        return key;
    }

    /// <summary>入・切のある専用のキー（入のとき水色に点灯）。</summary>
    private static MonitorToggle MakeLit(string text)
    {
        var key = new MonitorToggle { Text = text };
        key.CheckedChanged += (_, _) => PaintLit(key);
        return key;
    }

    private static void PaintLit(CheckBox key)
    {
        key.BackColor = key.Checked ? Mon.KeyLit : Mon.Key;
        key.ForeColor = key.Checked ? Mon.KeyLitText : Mon.Text;
    }

    /// <summary>画面の中身（Fill）と、下の専用のキーの段を、1枚にまとめる。</summary>
    private static Panel Compose(Control main, Control? strip)
    {
        var page = new Panel();
        main.Dock = DockStyle.Fill;
        page.Controls.Add(main);
        if (strip != null) page.Controls.Add(strip);
        return page;
    }

    private Control BuildLayout()
    {
        BackColor = Mon.Bezel;
        ForeColor = Mon.Text;
        Padding = new Padding(10);

        var screen = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, BackColor = Mon.Screen, ForeColor = Mon.Text, Margin = Padding.Empty, Padding = new Padding(0, 0, 0, 4)
        };
        screen.RowStyles.Add(new RowStyle(SizeType.AutoSize));                      // 上の段（列車番号・時刻・ランプ）
        screen.RowStyles.Add(new RowStyle(SizeType.Absolute, Font.Height + 14));    // 見出しの帯（お知らせもここに出す）
        screen.RowStyles.Add(new RowStyle(SizeType.Percent, 100));                 // 中身
        screen.RowStyles.Add(new RowStyle(SizeType.Absolute, KeyHeight + 10));      // 切替キー

        var header = BuildHeader();
        screen.Controls.Add(header, 0, 0);
        SetupBorderless(header);

        _pageTitle.Dock = DockStyle.Fill;
        _pageTitle.BackColor = Mon.Bar;
        _pageTitle.ForeColor = Mon.Text;
        _pageTitle.Font = new Font(Font.FontFamily, 13f);
        _pageTitle.TextAlign = ContentAlignment.MiddleCenter;
        _pageTitle.AutoEllipsis = true;
        _pageTitle.Margin = new Padding(0, 2, 0, 6);
        _pageTitle.Padding = new Padding(0, 0, 4, 0);
        screen.Controls.Add(_pageTitle, 0, 1);
        // 見出しの帯の右端: 小さな［i］（説明）とと、［特発］（特発のポップを閉じたあとにまた開く）
        _incidentKey.Dock = DockStyle.Right;
        _incidentKey.Width = 60;
        _incidentKey.Font = Font;

        _incidentKey.BackColor = Mon.Red;
        _incidentKey.Click += (_, _) => ReopenIncident();
        var help = new MonitorKey { Text = "i", Dock = DockStyle.Right, Width = 30, Font = new Font("Georgia", 11f, FontStyle.Bold | FontStyle.Italic), TakesFocus = false };
        help.Click += (_, _) => ShowHelp(!_helpPopup.Visible);
        _tips.SetToolTip(help, "この画面の説明");
        _pageTitle.Controls.Add(_incidentKey);
        _pageTitle.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 6, BackColor = Color.Transparent }); // キーとキーの間
        _pageTitle.Controls.Add(help); // 後に足したものほど右（いちばん右が［i］）

        _pageHost.Margin = new Padding(10, 0, 10, 0);
        screen.Controls.Add(_pageHost, 0, 2);

        // 中身の画面。下の切替キーは、画面の並びのあとで作る
        var shared = _mode == ShareMode.Shared;
        _trainPage = AddPage("運行設定", BuildTrainInputPageWithStrip(), TrainInputHelp);
        if (shared)
        {
            _driverPage = AddPage("運転士", Compose(_driverGrid, null), DriverScreenHelp);
            _conductorPage = AddPage("車掌", Compose(_conductorGrid, null), ConductorScreenHelp);
        }

        _routePage = AddPage("運転情報", BuildRoutePage(),
            "この先の駅ごとの番線と状態です。黄色の番線は、手前の駅を通過するまで選べます。\n\n" +
            "出発要求: 出発信号機の進路を要求します。\n\n" +
            "継続乗務: 入れたまま運転画面を出ると、在線位置を5分間残します。同じ番線から次のシナリオを始めると、この列番で続けます。\n\n" +
            "車掌乗務許可: 入れているときだけ、車掌の乗務の申し込みが届きます。\n\n" +
            "自動車掌: 車掌がいない列車で、ドアをクライアントが扱います。\n\n" +
            "在線の報告を受け付けていないときは、理由を赤字で出します。［確認］が出たら、押すと、そのまま続けるかを選べます。");
        if (shared) _acPage = AddPage("空調設定", BuildAcPage(), AcScreenHelp);
        _commPage = AddPage("通信", BuildCommPage(), "放送: 車内放送・車外放送・連絡（インターホン）を扱います。\n\n列車無線: 無線機と業務用携帯を開きます。");
        if (shared) _broadcastPage = AddPage("放送", BuildOnboardTab(), _role is CrewRole.Driver or CrewRole.Conductor ? OnboardTexts.CrewHelp + "\n\nモニター: " + OnboardTexts.MonitorCheck : OnboardTexts.RiderHelp);
        _radioPage = AddPage("列車無線", BuildTrainRadioTab(), TrainRadioHelp);
        _broadcastKey.Enabled = _broadcastPage >= 0; // 在線共有でないモードでは、放送はない
        _menuPage = AddPage("メニュー", BuildMenuPage(),
            "状態監視: 走行・ブレーキ・電源の様子を号車ごとに出します。\n\n" +
            "接続設定: 合言葉を入れて、サーバーにつなぎます。\n\n" +
            "車掌スイッチ: 運転台からドア・ブザーを扱うウィンドウを開きます（ワンマンなど）。\n\n" +
            "画面設定: 画面の動きの設定です（停車でドア操作に切り替える、など）。\n\n" +
            "ドア操作: 運転士として乗っているとき、ドアの扱いの画面を出します。\n\n" +
            "ブラウザメニュー: 乗務メニューを、ふつうのブラウザで開きます。タブレットは、乗務タブレットをクライアントの中のウィンドウで開きます。\n\n" +
            "モード選択: クライアントを起動し直さずに、運転士・車掌・司令などを選び直します。");
        _settingsPage = AddPage("接続設定", BuildSettingsPage(),
            "接続: 合言葉を入れて、サーバーにつなぎます。\n\n" +
            "ゲーム接続・切断: TRAIN CREW とのつなぎを、手で切ったりつなぎ直したりします。");
        _dispPage = AddPage("行先・種別設定", BuildDispPage(), DispPageHelp);
        _screenPage = AddPage("画面設定", BuildScreenSettingsPage(), ScreenSettingsHelp);
        if (shared) _doorPage = AddPage("ドア操作", BuildDoorPage(), DoorHelp);
        _detailPage = AddPage("", BuildDetailPage(), "");
        if (shared)
        {
            _statePage = AddPage("状態監視", BuildStatePage(),
                "走行・ブレーキ・電源の3つの面を、下のキーで切り替えます。\n\n" +
                "走行: 電流の棒（力行は水色・回生は緑、上限 800A）・モータ電流・架線電圧・ノッチ（力行・切のときはモータのある車両だけ）。\n\n" +
                "ブレーキ: ブレーキシリンダ圧・回生・ノッチ。\n\n" +
                "電源: パンタグラフのある車両の出力電流・電圧・周波数。");
        }

        _pairPage = AddPage("端末接続", BuildPairPage(), "車両モニターを、タブレット・スマホのブラウザに表示します。\n\n" +
            "端末のカメラで QR コードを読み、同じ確認番号が出ていることを確かめて［許可］してください。QR コードは1回限りで、2分で使えなくなります。\n\n" +
            "端末は3台まで、登録は12時間です。\n\n" +
            "操作できる端末は1台で、ほかの端末は表示のみです（端末の［操作を取る］で移せます）。［操作を止める］を押すと、すべての端末が表示のみになります。\n\n" +
            "端末から操作できるのは、空調・行先と種別・列番・番線・出発要求・特発の復帰・X線入換・継続乗務・ドア操作（再開閉・乗降促進・ブザーを含む）などです。");

        BuildIncidentPopup(); // 特発は、どの画面の上にも重ねて出す
        BuildNumberCheckPopup(); // 列車番号確認も、どの画面の上にも重ねて出す
        BuildHelpPopup();

        screen.Controls.Add(BuildTabKeys(), 0, 3);
        ShowPage(_settingsPage); // 最初は接続設定（接続したら、運転情報・車掌などに切り替える）
        return screen;
    }

    private readonly List<(MonitorKey Key, int Page)> _tabs = new();

    /// <summary>下の切替キー: タブレット｜運行設定｜運転士｜車掌｜運転情報｜空調設定｜通信｜メニュー（8つ収まる同じ幅。出さないものは詰める）。</summary>
    private Control BuildTabKeys()
    {
        var shared = _mode == ShareMode.Shared;
        var font = new Font(Font.FontFamily, 9.5f);

        void Tab(string text, int page, bool show)
        {
            if (!show) return;
            var key = new MonitorKey { Text = text, Dock = DockStyle.Fill, Margin = new Padding(KeyGap / 2, 0, KeyGap / 2, 0), Font = font };
            key.Click += (_, _) => ShowPage(page);
            _tabs.Add((key, page));
        }

        Tab("運行設定", _trainPage, true);
        Tab("運転士", _driverPage, shared && _role != CrewRole.Rider); // 添乗は運転士を出さない
        Tab("車掌", _conductorPage, shared);
        Tab("運転情報", _routePage, true);
        Tab("空調設定", _acPage, shared);
        Tab("通信", _commPage, true);
        Tab("メニュー", _menuPage, true);

        const int slots = 8;
        var row = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = slots, RowCount = 1, Margin = new Padding(10, 4, 10, 0) };
        for (var i = 0; i < slots; i++) row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / slots));
        row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _tabletButton.Text = "タブレット";
        _tabletButton.Font = font;
        _tabletButton.Dock = DockStyle.Fill;
        _tabletButton.Margin = new Padding(KeyGap / 2, 0, KeyGap / 2, 0);
        row.Controls.Add(_tabletButton, 0, 0);
        for (var i = 0; i < _tabs.Count; i++) row.Controls.Add(_tabs[i].Key, slots - _tabs.Count + i, 0); // 右に寄せて並べる
        return row;
    }

    private int AddPage(string title, Control page, string help)
    {
        var index = _pages.Count;
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _pageHost.Controls.Add(page);
        _pages.Add(new PageInfo(page, title, help));
        return index;
    }

    private void ShowPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        if (index != _pageIndex)
        {
            if (_pageIndex == _dispPage) ClearDispPending(); // 行先・種別設定を離れたら、選んだ状態は捨てる
            _pageIndex = index;
            for (var i = 0; i < _pages.Count; i++) _pages[i].Page.Visible = i == index;
            if (_helpPopup.Visible) ShowHelp(true); // 説明を出していれば、その画面の説明に替える
        }

        ScaleNewControls(); // 画面を出すときに作る部品にも、拡大率を掛ける
        if (index != _doorPage) _crewPanel?.ReleaseMonitorHeld();
        // 車両モニターで出すときは、下の conductor.html を開かない（開くと、サーバーにスマホの車掌盤としてつながる）
        if (index == _doorPage && !UseWebMonitor) EnsureDoorWeb();
        UpdateBar();
        UpdateKeyColors();
        if (!_previewMode) RefreshMonitor();
    }

    /// <summary>見出しの帯: ふだんは画面の名前。お知らせがあるあいだ（5秒）は、緑の帯でお知らせを出す。</summary>
    private void UpdateBar()
    {
        if (_messageShown)
        {
            _pageTitle.BackColor = Color.FromArgb(0, 96, 48);
            _pageTitle.TextAlign = ContentAlignment.MiddleLeft;
            _pageTitle.Font = new Font(Font.FontFamily, 10.5f * (float)Zoom);
            _pageTitle.Text = "▶ " + _messageLabel.Text;
        }
        else if (_pageIndex >= 0)
        {
            _pageTitle.BackColor = Mon.Bar;
            _pageTitle.TextAlign = ContentAlignment.MiddleCenter;
            _pageTitle.Font = new Font(Font.FontFamily, 13f * (float)Zoom);
            _pageTitle.Text = "◆　" + string.Join(" ", _pages[_pageIndex].Title.ToCharArray());
        }
    }

    /// <summary>切替キーの色: 運行設定・運転士・車掌・運転情報は、選んでいる画面が水色。ほかの画面（空調設定・通信・メニューとその下）では、全部ふつうの色。</summary>
    private void UpdateKeyColors()
    {
        foreach (var (key, page) in _tabs)
        {
            var lit = page == _pageIndex && (page == _trainPage || page == _driverPage || page == _conductorPage || page == _routePage);
            var back = lit ? Mon.KeyLit : Mon.Key;
            var fore = lit ? Mon.KeyLitText : Mon.Text;
            if (key.BackColor != back) key.BackColor = back;
            if (key.ForeColor != fore) key.ForeColor = fore;
        }
    }

    // =====================================================================================
    // 通信（放送・列車無線）
    // =====================================================================================

    private Control BuildCommPage()
    {
        var host = new Panel { Padding = new Padding(10, 34, 10, 0) };
        var table = new TableLayoutPanel { Dock = DockStyle.Top, Height = 5 * KeyHeight, ColumnCount = 2, RowCount = 1 };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        table.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _broadcastKey = new MonitorKey { Text = "放送", Dock = DockStyle.Fill, Margin = new Padding(6), Font = new Font(Font.FontFamily, 18f) };
        _broadcastKey.Click += (_, _) => ShowPage(_broadcastPage);
        var radio = new MonitorKey { Text = "列車無線", Dock = DockStyle.Fill, Margin = new Padding(6), Font = new Font(Font.FontFamily, 18f) };
        radio.Click += (_, _) => ShowPage(_radioPage);
        table.Controls.Add(_broadcastKey, 0, 0);
        table.Controls.Add(radio, 1, 0);
        host.Controls.Add(table);
        return host;
    }

    private MonitorKey _broadcastKey = new();

    // =====================================================================================
    // メニュー（状態監視・接続設定・通信状況／キー設定・車掌スイッチ・ブザー設定／ブラウザメニュー・デジタル時計・モード選択）
    // =====================================================================================

    private Control BuildMenuPage()
    {
        var shared = _mode == ShareMode.Shared;
        var driver = _crewPanel != null && _role == CrewRole.Driver;
        // キーは画面いっぱいに広げず、決まった大きさ（幅 150・高さ 46 の枠）で、上寄せ・左右の真ん中に並べる（圧迫感を出さない）
        var table = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Anchor = AnchorStyles.Top, ColumnCount = 4, RowCount = 3, Margin = Padding.Empty };
        for (var i = 0; i < 4; i++) table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        for (var i = 0; i < 3; i++) table.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));

        // 前からあるキー（押したときの動きは、はじめに決めてある）を、メニューの大きなキーにする
        Control Existing(Button key)
        {
            key.Dock = DockStyle.Fill;
            key.Margin = new Padding(5);
            key.Font = new Font(Font.FontFamily, 11f);
            return key;
        }

        MonitorKey Big(string text, Action click, bool enabled = true)
        {
            var key = new MonitorKey { Text = text, Dock = DockStyle.Fill, Margin = new Padding(5), Font = new Font(Font.FontFamily, 11f), Enabled = enabled };
            key.Click += (_, _) => click();
            return key;
        }

        // その役・モードで使えないものは、場所をあけずに押せない表示にする
        var stateKey = Big("状態監視", () => ShowPage(_statePage), shared);
        var settingsKey = Big("接続設定", () => ShowPage(_settingsPage));
        var keySettings = Big("キー設定", OpenKeySettings, driver);
        var driverSwitch = Big("車掌スイッチ", () => _crewPanel!.ToggleDriverPanel(), driver);
        var buzzerKey = Big("ブザー設定", OpenBuzzerSettings, driver);

        var screenKey = Big("画面設定", () => ShowPage(_screenPage));
        var doorKey = Big("ドア操作", () => ShowPage(_doorPage), driver); // 運転士として乗っているときに使う

        foreach (var (key, i) in new Control[]
                 {
                     stateKey, settingsKey, Existing(_linkButton), keySettings,
                     driverSwitch, doorKey, buzzerKey, screenKey,
                     Existing(_menuButton), Existing(_clockButton), Existing(_backButton)
                 }.Select((c, i) => (c, i)))
            table.Controls.Add(key, i % 4, i / 4);

        var host = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Padding = new Padding(0, 12, 0, 0) };
        host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        host.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        host.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        host.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        host.Controls.Add(table, 1, 0);
        return host;
    }

    private void OpenKeySettings()
    {
        var view = new DriverKeyDialog(_crewPanel!.DriverBuzzerBindings, _crewPanel.DriverKeys);
        view.Embed(result => _crewPanel.SetDriverKeys(new Dictionary<string, string>(result))); // 変えるたびに保存する
        ShowSettingsDetail("キー設定", view, "ゲームで使っているキーやコントローラーのボタンを登録すると、押したときに車掌のゲームでも同じボタンを押します。", "keys");
    }

    private void OpenBuzzerSettings() =>
        ShowSettingsDetail("ブザー設定", BuildBuzzerView(_crewPanel!), "自動車掌の発車合図と停車予告のブザーを選びます。", "buzzer");

    // =====================================================================================
    // 接続設定・メニューの下の画面（通信状況・キー設定・ブザー設定）
    // =====================================================================================

    private readonly Panel _settingsDetailBody = new() { Dock = DockStyle.Fill };
    private string _detailKind = ""; // メニューの下の画面の種類（link・keys・buzzer）。車両モニターの画面の名前にも使う

    private Control BuildSettingsPage()
    {
        var page = new Panel();
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Padding = new Padding(0, 2, 0, 4) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var rowHeight = Font.Height + 14;

        void AddRow(string label, Control control)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, rowHeight));
            layout.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Mon.Caption });
            control.Dock = DockStyle.Fill;
            layout.Controls.Add(control);
        }

        void AddWide(Control control, float height)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            control.Dock = DockStyle.Fill;
            layout.Controls.Add(control);
            layout.SetColumnSpan(control, 2);
        }

        StyleField(_passwordBox);
        _passwordBox.Margin = new Padding(3, 5, 3, 3);
        AddRow("合言葉", _passwordBox); // 列車番号は［運行設定］の画面で入れる

        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 6)); // 合言葉とキーの間
        layout.Controls.Add(new Panel { Margin = Padding.Empty, Height = 6 });
        layout.SetColumnSpan(layout.Controls[^1], 2);

        // 接続のキー（同じ大きさで、中揃え）
        var keyRow = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, Margin = Padding.Empty, Anchor = AnchorStyles.Top };
        foreach (var b in new Control[] { _connectButton, _gameButton })
        {
            b.Size = new Size(170, KeyHeight);
            b.Margin = new Padding(4);
            keyRow.Controls.Add(b);
        }

        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, KeyHeight + 8));
        layout.Controls.Add(keyRow);
        layout.SetColumnSpan(keyRow, 2);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 8));
        layout.Controls.Add(new Panel { Margin = Padding.Empty, Height = 8 });
        layout.SetColumnSpan(layout.Controls[^1], 2);

        foreach (var l in new[] { _modeLabel, _serverLabel, _gameLabel })
        {
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.AutoEllipsis = true;
            AddWide(l, Font.Height + 8);
        }

        var main = new Panel { AutoScroll = true };
        main.Controls.Add(layout);
        return Compose(main, KeyStrip(Row(MakeKey("戻る", () => ShowPage(_menuPage)))));
    }

    /// <summary>端末接続の画面は新しいモニターで表示する。下の画面には案内だけを出す。</summary>
    private Control BuildPairPage() =>
        Compose(new Label { Text = "端末接続は、新しいモニター（画面設定）で使います。\n\n使っていないあいだは、登録した端末も表示・操作できません。\n使う設定に戻すと、登録の期限内なら自動でつなぎ直します。", TextAlign = ContentAlignment.MiddleCenter, ForeColor = Mon.Caption },
            KeyStrip(Row(MakeKey("戻る", () => ShowPage(_menuPage)))));

    private Control BuildDetailPage() =>
        Compose(_settingsDetailBody, KeyStrip(Row(MakeKey("戻る", LeaveSettingsDetail))));

    private void LeaveSettingsDetail()
    {
        CloseSettingsDetail();
        ShowPage(_menuPage);
    }

    /// <summary>メニューの下の画面（通信状況・キー設定・ブザー設定）を出す。［戻る］でメニューへ。</summary>
    private void ShowSettingsDetail(string title, Control content, string help = "", string kind = "")
    {
        CloseSettingsDetail();
        _detailKind = kind;
        _pages[_detailPage].Title = title;
        _pages[_detailPage].Help = help;
        content.Dock = DockStyle.Fill;
        _settingsDetailBody.Controls.Add(content);
        ShowPage(_detailPage);
    }

    private void CloseSettingsDetail()
    {
        foreach (Control c in _settingsDetailBody.Controls.Cast<Control>().ToList()) c.Dispose();
        _settingsDetailBody.Controls.Clear();
        _linkForm = null;
        _detailKind = "";
    }
}
