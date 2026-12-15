using System.Text.RegularExpressions;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// ユーザークライアントの画面。
/// ・合言葉と列車番号を入れて接続する。接続のモード（特発だけ／在線を共有＝集中モード）を選ぶ
/// ・サーバーと TRAIN CREW の接続状態、ロープレ時刻、現在地を表示する
/// ・「特発」タブ: 自分のいる区間で特発が作動しているときだけ、理由と復帰ボタンを表示する
/// ・「進路」タブ（在線共有のみ）: この先の駅ごとの番線（選べる）と状態、出発要求ボタン
/// 0.5秒ごとに「ゲームの状態をサーバーへ送る → サーバーの指示をゲームへ反映する」を繰り返す。
/// </summary>
public sealed partial class MainForm : Form
{
    private static readonly Color Ok = Mon.Ok;
    private static readonly Color Wait = Mon.Wait;
    private static readonly Color Ng = Mon.Ng;

    private readonly ClientConfig _config;

    /// <summary>起動時に選んだモード（変えるときは［モード選択へ］で、モードを選ぶ画面に戻る）。</summary>
    private readonly ShareMode _mode;

    /// <summary>乗務の役割（起動時に選ぶ）。車掌は在線共有のモードで、同じ列番の運転士の列車に乗る。</summary>
    private readonly CrewRole _role;

    /// <summary>乗務の中継（在線共有のモードだけ）。運転士と車掌の間のノッチ・ドアなど。車掌なら車掌用操作盤を出す（本体には出さない）。</summary>
    private readonly CrewController? _crewPanel;
    private readonly GameLink _game = new();
    private readonly ServerLink _server = new();
    private readonly EmergencyLightSync _lights = new();
    private readonly RouteApplier _routes = new();
    private readonly SignalApplier _signals = new();
    private readonly OtherRouteApplier _otherRoutes = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private readonly Dictionary<string, int> _trackChoices = new();
    /// <summary>「◯番線（打ち切り・入換）」を選んだ駅（駅ID → 番線）。</summary>
    private readonly Dictionary<string, int> _endChoices = new();

    /// <summary>番線を選んだときの列車番号（列車が替わったら、選んだ番線を捨てる）。</summary>
    private string _choicesTrain = "";

    private readonly TextBox _passwordBox = new() { UseSystemPasswordChar = true };
    private readonly TextBox _trainBox = new() { PlaceholderText = "空欄ならシナリオの列番" };
    private readonly Button _confirmButton = new MonitorKey { Text = "確定" };
    private readonly Button _connectButton = new MonitorKey { Text = "接続" };
    private readonly Button _gameButton = new MonitorKey { Text = "ゲーム切断" };
    private readonly Button _tabletButton = new MonitorKey { Text = "乗務タブレット" };
    private readonly Button _menuButton = new MonitorKey { Text = "ブラウザメニュー" }; // 乗務メニューを、ふつうのブラウザで開く
    private readonly Button _clockButton = new MonitorKey { Text = "デジタル時計" }; // ロープレ時刻の時計を、別の小さな窓で開く・閉じる
    private readonly Button _backButton = new MonitorKey { Text = "モード選択へ" };

    /// <summary>通信状況（自分と、同じ列番の相手）。悪くなったら記録し、途切れたらお知らせする。</summary>
    private readonly LinkMonitor _link;
    private readonly Button _linkButton = new MonitorKey { Text = "通信状況" };
    private LinkStatusForm? _linkForm;

    /// <summary>［モード選択へ］で閉じたか（閉じたあと、ログインしたまま、モードを選ぶ画面に戻る）。</summary>
    public bool ReturnToStart { get; private set; }

    /// <summary>確定した列車番号（空ならシナリオの列番）。入力欄を書き換えただけでは変わらない。</summary>
    private string _confirmedTrain = "";

    /// <summary>ダイヤにあるか、サーバーに確かめた列車番号（同じ番号は1回だけ確かめる）。</summary>
    private string _checkedTrain = "";
    private bool _checking;
    private readonly Label _modeLabel = new();
    private readonly Label _serverLabel = new();
    private readonly Label _gameLabel = new();
    private readonly Label _infoLabel = new();
    private readonly Label _incidentLabel = new();
    private readonly Button _restoreButton = new MonitorKey { Text = "復帰" };
    private readonly Label _messageLabel = new();
    private readonly Panel _routeTab = new(); // 進路の画面（下の［進路］キーで出す）
    private readonly DataGridView _planGrid = new();
    private readonly Button _departButton = new MonitorKey { Text = "出発要求" };

    // 入換で動かす（X線入換・E線入換）: X線に止まっていると「X線入換」、ゲームの中だけで走っている間は「X線停車中」（E線も同じ）。サーバーが出すときだけ見せる
    private readonly Button _shuntButton = new MonitorKey { Text = "X線入換", Visible = false };

    // 入換で動かしている途中（X線入換を押してから、つなぎ直すまで）だけ出す、取り消しのボタン
    private readonly Button _shuntCancelButton = new MonitorKey { Text = "取消", Visible = false };
    /// <summary>在線の報告を受け付けていないとき（ワープの疑い・交代前）、運転士がそのまま続けるボタン。</summary>
    private readonly Button _ignoreAppearButton = new MonitorKey { Text = "確認", Visible = false }; // 押すと、続けるか「はい・いいえ」で確かめる

    // 進路タブの下のボタンの段（入換の2行の表示が入るよう、高さを変える）
    private readonly RowStyle _routeBottomRow = new(SizeType.Absolute, 44);

    // 進路の画面のいちばん上の、お知らせの段（受け付けていない理由を赤字で出すときは2行にする）
    private readonly RowStyle _routeMessageRow = new(SizeType.Absolute, 26);


    // 継続乗務: 押している間に運転画面を出ると、サーバーが最後の在線位置を5分間残す（同じ番線から次のシナリオを始めると、その列番で続ける）
    private readonly CheckBox _continueButton = new MonitorToggle { Text = "継続乗務" };
    // 自動車掌（自動ツーマン）: 車掌がいない列車で、クライアントがドアを扱う。運転士の一任で入・切（運転士の画面の出発要求の左）
    private readonly CheckBox _autoTwomanButton = new MonitorToggle { Text = "自動車掌" };
    private readonly ColumnStyle _autoTwomanColumn = new(SizeType.Absolute, 160);
    private readonly CheckBox _allowConductorButton = new MonitorToggle { Text = "車掌乗務を許可" };

    private readonly Dictionary<string, CrewPromptForm> _requestForms = new(); // 運転士: 車掌の申し込みの窓（申し込みの番号ごと）
    private readonly Label _routeMessage = new();

    private IReadOnlyList<string>? _syncedCrossings;
    private bool _busy;
    private bool _closing;
    private bool _wasGameConnected;
    private string _lastScreen = "";
    private bool _inScenario; // シナリオ中（運転画面・一時停止・読み込み）。ゲームとの接続が切れても、メニューなどを見るまでは true のまま
    private DateTime? _gameLostAt; // ゲームとの接続が切れた時刻（つながっていれば null）
    private bool _lostRestarted; // 切れている間に、見張りで張り直したか
    private DateTime _nextGameWatch = DateTime.MinValue; // 見張りで次につなぎ直してよい時刻
    private ShareMode? _modeApplied; // ゲームに送ったモード（他列車の表示・進路の手動）
    private DateTime _messageUntil = DateTime.MinValue;
    private string _planKey = "";
    private bool _updatingPlan; // 画面の更新で番線を書き換えている間は、ユーザーの選択として扱わない
    private readonly CrewSession _crew; // ログインしている乗務員（社員番号と合い札）

    public MainForm(ClientConfig config, ShareMode mode, CrewSession crew, CrewRole role = CrewRole.Driver)
    {
        _config = config;
        _mode = mode;
        _crew = crew;
        _role = mode == ShareMode.Shared ? role : CrewRole.Driver;
        if (mode == ShareMode.Shared)
        {
            _crewPanel = new CrewController(_role, _game, _config);
            _crewPanel.Message += ShowMessage;
            _crewPanel.RunRecorded += curve => _ = _server.UploadRunCurveAsync(curve);
            _crewPanel.ConductorRequested += r => BeginInvoke(() => ShowConductorRequest(r));
            _crewPanel.RequestCancelled += id => BeginInvoke(() => CancelConductorRequest(id));
            _crewPanel.ApprovalReceived += a => BeginInvoke(() => ShowApproval(a));
        }

        Text = (_role == CrewRole.Conductor ? "特発共有クライアント（車掌）" : _role == CrewRole.Rider ? "特発共有クライアント（添乗）" : mode == ShareMode.Shared ? "特発共有クライアント（在線共有）" : "特発共有クライアント（特発のみ）") + $"  ID:{crew.Id}";
        // 運転台のモニターのような横長の1画面（中身はスクロールせず、全部この中に収める）
        ClientSize = new Size(660, 480);
        MinimumSize = SizeFromClientSize(new Size(660, 480));
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font(PreviewFont ?? "Yu Gothic UI", 10f);

        _passwordBox.Text = _config.Password;
        _trainBox.Text = _config.TrainNumber;
        _confirmedTrain = _config.TrainNumber.Trim();

        _connectButton.Click += async (_, _) => await ToggleConnectionAsync();
        _gameButton.Click += async (_, _) => await ToggleGameAsync();
        _tabletButton.Click += (_, _) => OpenTablet();
        _menuButton.Click += (_, _) => OpenMenuInBrowser();
        _clockButton.Click += (_, _) => ToggleClock();
        _link = new LinkMonitor(_role, _crewPanel != null);
        _link.Notice += ShowMessage;
        _linkButton.Click += (_, _) => OpenLinkStatus();
        _backButton.Click += (_, _) => ReturnToModeSelect();
        _confirmButton.Click += async (_, _) => await ConfirmTrainAsync();
        _trainBox.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await ConfirmTrainAsync();
        };
        _trainBox.TextChanged += (_, _) => UpdateTrainBoxColor();

        _incidentLabel.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
        _incidentLabel.TextAlign = ContentAlignment.MiddleLeft;
        _incidentLabel.Dock = DockStyle.Fill;

        _restoreButton.Font = new Font(Font.FontFamily, 22f, FontStyle.Bold);
        _restoreButton.FlatStyle = FlatStyle.Flat;
        _restoreButton.Dock = DockStyle.Fill;
        _restoreButton.Click += async (_, _) => await RestoreAsync();

        _departButton.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _departButton.Click += async (_, _) =>
        {
            _departButton.Enabled = false;
            ShowMessage(await _server.RequestDepartureAsync());
        };

        _shuntButton.Font = new Font(Font.FontFamily, 11f, FontStyle.Bold);
        _shuntButton.Click += async (_, _) =>
        {
            _shuntButton.Enabled = false;
            ShowMessage(await _server.ShuntMoveAsync());
        };

        _shuntCancelButton.Font = new Font(Font.FontFamily, 9.5f, FontStyle.Bold);
        _shuntCancelButton.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, "入換をやめますか？\n残した在線は、ふつうの継続乗務の在線に戻ります。", "入換の取消",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _shuntCancelButton.Enabled = false;
            ShowMessage(await _server.ShuntCancelAsync());
            _shuntCancelButton.Enabled = true;
        };

        _ignoreAppearButton.Font = new Font(Font.FontFamily, 9.5f, FontStyle.Bold);
        _ignoreAppearButton.BackColor = Mon.Orange;
        _ignoreAppearButton.ForeColor = Color.Black;
        _ignoreAppearButton.Click += async (_, _) =>
        {
            if (MessageBox.Show(this, $"{_routeMessage.Text}\n\nこのまま続けますか？\n続けると、同じ列車が2本になったり、在線が飛んだりして、進路が乱れることがあります。",
                    "確認", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            _ignoreAppearButton.Enabled = false;
            ShowMessage(await _server.IgnoreAppearCheckAsync());
            _ignoreAppearButton.Enabled = true;
        };

        Controls.Add(BuildLayout());
        if (_role != CrewRole.Driver) _continueButton.Enabled = false; // 継続乗務は運転士が扱う
        if (_role == CrewRole.Driver && _crewPanel != null)
        {
            var autoTimer = new System.Windows.Forms.Timer { Interval = 500 };
            autoTimer.Tick += (_, _) => SyncAutoTwoman();
            autoTimer.Start();
            FormClosed += (_, _) => autoTimer.Dispose();
        }

        // ゲームからの返事（SetRoute の結果）はサーバーへ知らせる
        _game.ApiMessage += (title, message) =>
        {
            if (title == "SetRouteState" && _server.Mode == ShareMode.Shared) _server.SendRouteResult(message);
        };

        _timer.Tick += OnTick;
        _timer.Start();
        StartProtectionRadio();
        StartTrainRadio();
        StartOnboard();
        _game.Start();
        UpdateView(null);
        if (_config.ClockOpen) Shown += (_, _) => ShowClock(); // 前に開いていたら、ロープレ時計も開く

        // 開発用: 環境変数 GOKKO_AUTOCONNECT=1 なら、起動時にそのまま接続する（GOKKO_PASSWORD。モードは GOKKO_MODE）
        if (Environment.GetEnvironmentVariable("GOKKO_AUTOCONNECT") == "1")
        {
            if (Environment.GetEnvironmentVariable("GOKKO_PASSWORD") is { } pw) _passwordBox.Text = pw;
            Shown += async (_, _) => await ToggleConnectionAsync();
        }
    }

    // ---- モニターの画面（上の段・見出しの帯・中身・切替キー）。横長の1画面に全部収める（スクロールしない） ----
    private readonly Label _trainTitle = new() { AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Bottom, Cursor = Cursors.Hand };
    private readonly Label _clockTitle = new() { AutoSize = true, Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
    private readonly MonitorLamp _serverLamp = new() { Text = "サーバー" };
    private readonly MonitorLamp _gameLamp = new() { Text = "ゲーム" };
    private readonly MonitorLamp _linkLamp = new() { Text = "通信", Cursor = Cursors.Hand };
    private readonly Label _pageTitle = new();
    private readonly Panel _pageHost = new() { Dock = DockStyle.Fill };
    private readonly List<(MonitorKey Key, Control Page, string Title, string Help)> _pages = new();
    private int _pageIndex = -1;
    private int _trainPage, _routePage, _settingsPage;
    private bool _blink;

    // 特発のポップ（画面の上に重ねて出す）、上の段の「特発」ランプ、閉じたあとにまた開く［特発］キー
    private readonly Panel _incidentPopup = new() { Visible = false, BackColor = Mon.Red, Padding = new Padding(3) };
    private readonly MonitorLamp _incidentLamp = new() { Text = "特発", Cursor = Cursors.Hand };
    private readonly MonitorKey _incidentKey = new() { Text = "特発", Visible = false };
    private string _incidentDismissed = ""; // ［閉じる］で閉じた特発（同じ特発のあいだは、ひとりでには出さない）

    // 説明のポップ（［説明］キーで、いま出している画面の説明を重ねて出す）
    private readonly Panel _helpPopup = new() { Visible = false, BackColor = Mon.Line, Padding = new Padding(2) };
    private readonly Label _helpTitle = new();
    private readonly Label _helpText = new();

    private bool _messageShown; // お知らせを見出しの帯に出しているか
    private bool _wasJoined;
    private readonly ToolTip _tips = new();

    private int KeyHeight => Font.Height + 16;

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

        screen.Controls.Add(BuildHeader(), 0, 0);

        _pageTitle.Dock = DockStyle.Fill;
        _pageTitle.BackColor = Mon.Bar;
        _pageTitle.ForeColor = Mon.Text;
        _pageTitle.Font = new Font(Font.FontFamily, 13f);
        _pageTitle.TextAlign = ContentAlignment.MiddleCenter;
        _pageTitle.AutoEllipsis = true;
        _pageTitle.Margin = new Padding(0, 2, 0, 6);
        _pageTitle.Padding = new Padding(0, 0, 4, 0);
        screen.Controls.Add(_pageTitle, 0, 1);
        // 見出しの帯の右端: 小さな［i］（説明）と、特発のポップを閉じたあとにまた開く［特発］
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

        // 中身の画面と、それを出す切替キー（説明は見出しの帯の［i］で出す）
        // 並び: 運行設定・運転士（進路）・車掌（放送装置。在線共有のときだけ）・列車無線・設定
        _trainPage = AddPage("運行設定", "運行設定", BuildTrainInputPage(), TrainInputHelp);
        _routePage = AddPage("運転士", "運転士", BuildRoutePage(),
            "この先の駅ごとの番線と状態です。黄色の番線は、手前の駅を通過するまで選べます。\n\n" +
            "出発要求: 出発信号機の進路を要求します。\n\n" +
            "継続乗務: 入れたまま運転画面を出ると、在線位置を5分間残します。同じ番線から次のシナリオを始めると、この列番で続けます。\n\n" +
            "在線の報告を受け付けていないときは、理由を赤字で出します。［確認］が出たら、押すと、そのまま続けるかを選べます。");
        if (_mode == ShareMode.Shared) // 列車ごとの放送装置（在線共有のときだけ。同じ列番の中で使う）
            AddPage("車掌", "車掌", BuildOnboardTab(), (_role is CrewRole.Driver or CrewRole.Conductor ? OnboardTexts.CrewHelp : OnboardTexts.RiderHelp)
                + (_crewPanel != null && _role == CrewRole.Driver ? "\n\n車掌乗務を許可: 入れているときだけ、車掌の乗務の申し込みが届きます。\n車掌スイッチ: 運転台からドア・ブザーを扱う窓を開きます（ワンマンなど）。" : ""));
        _radioPage = AddPage("列車無線", "列車無線", BuildTrainRadioTab(), TrainRadioHelp);
        _settingsPage = AddPage("設定", "接続設定", BuildSettingsPage(),
            "接続: 合言葉を入れて、サーバーにつなぎます。\n\n" +
            "ゲーム接続・切断: TRAIN CREW とのつなぎを、手で切ったりつなぎ直したりします。\n\n" +
            "左下の［タブレット］は乗務タブレットをクライアントの中の窓で、ブラウザメニューはふつうのブラウザで開きます。\n\n" +
            "モード選択へ: クライアントを起動し直さずに、運転士・車掌・司令などを選び直します。");
        BuildIncidentPopup(); // 特発は、どの画面の上にも重ねて出す
        BuildNumberCheckPopup(); // 列車番号確認も、どの画面の上にも重ねて出す
        BuildHelpPopup();

        // 切替キー: 右に寄せて並べる。運転士の画面の［継続乗務］は右の2つ（列車無線・設定）と、［出発要求］はその左と区切りをそろえる
        // 左下には［タブレット］（乗務タブレットの窓を開く）
        var keyRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Margin = new Padding(10, 4, 10, 0) };
        keyRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        keyRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        _tabletButton.Text = "タブレット";
        _tabletButton.Size = new Size(Math.Max(78, TextRenderer.MeasureText(_tabletButton.Text, _tabletButton.Font).Width + 22), KeyHeight);
        _tabletButton.Margin = Padding.Empty;
        keyRow.Controls.Add(_tabletButton, 0, 0);
        var pageKeys = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, WrapContents = false, Margin = Padding.Empty };
        for (var i = _pages.Count - 1; i >= 0; i--) pageKeys.Controls.Add(_pages[i].Key); // 右から積むので、逆の順に足す
        keyRow.Controls.Add(pageKeys, 1, 0);
        screen.Controls.Add(keyRow, 0, 3);
        _continueColumn.Width = _pages[^1].Key.Width + KeyGap + _pages[^2].Key.Width;
        _autoTwomanColumn.Width = _role == CrewRole.Driver && _crewPanel != null ? _continueColumn.Width + KeyGap : 0; // 自動車掌は継続乗務と同じ大きさ（運転士だけ）
        // 出発要求は左端から（継続乗務だけ右の2つのキーにそろえる）

        ShowPage(_settingsPage); // 最初は接続の画面（接続したら、進路の画面などに切り替える）
        return screen;
    }

    /// <summary>項目ごとに1つ選ぶ小さな窓。OK なら選んだ番号（項目の順）、取り消しなら null。</summary>
    private int[]? ChooseDialog(string title, (string Label, string[] Options, int Selected)[] items)
    {
        using var form = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Font = Font
        };
        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Padding = new Padding(12), Dock = DockStyle.Fill };
        var boxes = new List<ComboBox>();
        foreach (var (label, options, selected) in items)
        {
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 12, 6) });
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
            box.Items.AddRange(options);
            box.SelectedIndex = Math.Clamp(selected, 0, options.Length - 1);
            table.Controls.Add(box);
            boxes.Add(box);
        }
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 8, 0, 0) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
        var ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        table.Controls.Add(buttons);
        table.SetColumnSpan(buttons, 2);
        form.Controls.Add(table);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? boxes.Select(b => b.SelectedIndex).ToArray() : null;
    }

    /// <summary>自動車掌のキーの色（入は緑）。</summary>
    private void PaintAutoTwoman()
    {
        _autoTwomanButton.BackColor = _autoTwomanButton.Checked ? Mon.Green : Mon.Key;
        _autoTwomanButton.ForeColor = Mon.Text;
    }

    /// <summary>自動車掌の入・切を、ブラウザの車掌盤で変えたときに合わせる（0.5 秒ごと）。</summary>
    private void SyncAutoTwoman()
    {
        if (_crewPanel == null || _role != CrewRole.Driver) return;
        if (_autoTwomanButton.Checked != _crewPanel.AutoTwoman) _autoTwomanButton.Checked = _crewPanel.AutoTwoman;
    }

    private const int KeyGap = 5; // 切替キーの間（運転士の画面の下の段も、同じ間をあける）

    /// <summary>運転士の画面の下の段で、［継続乗務］の欄の幅（右の2つの切替キーと同じ幅にする）。</summary>
    private readonly ColumnStyle _continueColumn = new(SizeType.Absolute, 160);

    private int AddPage(string key, string title, Control page, string help)
    {
        var index = _pages.Count;
        var button = new MonitorKey { Text = key, Height = KeyHeight, Margin = new Padding(KeyGap, 0, 0, 0) };
        button.Width = Math.Max(78, TextRenderer.MeasureText(key, button.Font).Width + 22);
        button.Click += (_, _) => ShowPage(index);
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        _pageHost.Controls.Add(page);
        _pages.Add((button, page, title, help));
        return index;
    }

    private void ShowPage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        if (index != _pageIndex)
        {
            _pageIndex = index;
            for (var i = 0; i < _pages.Count; i++) _pages[i].Page.Visible = i == index;
            if (_helpPopup.Visible) ShowHelp(true); // 説明を出していれば、その画面の説明に替える
        }

        UpdateBar();
        UpdateKeyColors();
    }

    /// <summary>見出しの帯: ふだんは画面の名前。お知らせがあるあいだ（5秒）は、緑の帯でお知らせを出す。</summary>
    private void UpdateBar()
    {
        if (_messageShown)
        {
            _pageTitle.BackColor = Color.FromArgb(0, 96, 48);
            _pageTitle.TextAlign = ContentAlignment.MiddleLeft;
            _pageTitle.Font = new Font(Font.FontFamily, 10.5f);
            _pageTitle.Text = "▶ " + _messageLabel.Text;
        }
        else if (_pageIndex >= 0)
        {
            _pageTitle.BackColor = Mon.Bar;
            _pageTitle.TextAlign = ContentAlignment.MiddleCenter;
            _pageTitle.Font = new Font(Font.FontFamily, 13f);
            _pageTitle.Text = "◆　" + string.Join(" ", _pages[_pageIndex].Title.ToCharArray());
        }
    }

    /// <summary>切替キーの色: 選んでいる画面は水色。</summary>
    private void UpdateKeyColors()
    {
        for (var i = 0; i < _pages.Count; i++)
        {
            var key = _pages[i].Key;
            var lit = i == _pageIndex;
            var back = lit ? Mon.KeyLit : Mon.Key;
            var fore = lit ? Mon.KeyLitText : Mon.Text;
            if (key.BackColor != back) key.BackColor = back;
            if (key.ForeColor != fore) key.ForeColor = fore;
        }
    }

    /// <summary>説明のポップ: いま出している画面の説明を、画面の上に重ねて出す。</summary>
    private void BuildHelpPopup()
    {
        _helpTitle.Dock = DockStyle.Top;
        _helpTitle.Height = Font.Height + 12;
        _helpTitle.BackColor = Mon.Bar;
        _helpTitle.ForeColor = Mon.Text;
        _helpTitle.TextAlign = ContentAlignment.MiddleCenter;
        var inner = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Mon.Screen, ColumnCount = 2, RowCount = 2, Padding = new Padding(12, 8, 12, 10) };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        inner.RowStyles.Add(new RowStyle(SizeType.Absolute, KeyHeight));
        // 文が長くて入りきらないとき（列車無線の声のクレジットを添えたときなど）は、スクロールして読む
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Margin = Padding.Empty };
        _helpText.AutoSize = true;
        _helpText.ForeColor = Mon.Text;
        _helpText.Margin = Padding.Empty;
        _helpText.Location = Point.Empty;
        scroll.Resize += (_, _) => _helpText.MaximumSize = new Size(Math.Max(50, scroll.ClientSize.Width - SystemInformation.VerticalScrollBarWidth), 0);
        scroll.Controls.Add(_helpText);
        inner.Controls.Add(scroll, 0, 0);
        inner.SetColumnSpan(scroll, 2);
        var close = new MonitorKey { Text = "閉じる", Dock = DockStyle.Fill, Margin = Padding.Empty };
        close.Click += (_, _) => ShowHelp(false);
        inner.Controls.Add(close, 1, 1);
        _helpPopup.Controls.Add(inner);
        _helpPopup.Controls.Add(_helpTitle);
        _pageHost.Controls.Add(_helpPopup);
        _pageHost.Resize += (_, _) => { if (_helpPopup.Visible) _helpPopup.Bounds = PopupBounds(); };
    }

    private void ShowHelp(bool show)
    {
        if (show && _pageIndex >= 0)
        {
            _helpTitle.Text = "説明　―　" + _pages[_pageIndex].Title;
            _helpText.Text = HelpTextOf(_pageIndex);
            if (_helpText.Parent is ScrollableControl scroll) scroll.AutoScrollPosition = Point.Empty; // 開くたびに頭から
            _helpPopup.Bounds = PopupBounds();
            _helpPopup.BringToFront();
            if (_incidentPopup.Visible) _incidentPopup.BringToFront(); // 特発は説明より手前
        }

        _helpPopup.Visible = show;
    }

    /// <summary>重ねて出すポップの場所（中身の欄の中に、少し余白をとって）。</summary>
    private Rectangle PopupBounds()
    {
        var host = _pageHost.ClientSize;
        var w = Math.Max(200, host.Width - 16);
        var h = Math.Max(150, host.Height - 12);
        return new Rectangle((host.Width - w) / 2, Math.Max(0, (host.Height - h) / 2), w, h);
    }

    /// <summary>閉じた特発のポップを、また出す（上の段の「特発」ランプ・下の［特発］キー）。</summary>
    private void ReopenIncident()
    {
        if (_incidentLamp.LampColor == Mon.Ng) { ShowMessage("この区間に、作動中の特発はありません"); return; }
        _incidentDismissed = "";
        ShowIncidentPopup(true);
        _incidentKey.Visible = false;
    }

    /// <summary>上の段: 左に列番と現在地、右に時刻とランプ（サーバー・TRAIN CREW・通信）。</summary>
    private Control BuildHeader()
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Margin = Padding.Empty, Padding = new Padding(12, 6, 12, 2)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.Absolute, Font.Height + 8));

        _trainTitle.Font = new Font(Font.FontFamily, 14f);
        _trainTitle.Margin = new Padding(0, 0, 8, 0);
        _trainTitle.Click += (_, _) => ShowTrainInput();
        _tips.SetToolTip(_trainTitle, "押すと、列車番号を入れる画面を出します");
        _clockTitle.Font = new Font(Font.FontFamily, 18f);
        _clockTitle.Margin = Padding.Empty;
        header.Controls.Add(_trainTitle, 0, 0);
        header.Controls.Add(_clockTitle, 1, 0);

        _infoLabel.Dock = DockStyle.Fill;
        _infoLabel.TextAlign = ContentAlignment.MiddleLeft;
        _infoLabel.AutoEllipsis = true;
        _infoLabel.Margin = Padding.Empty;
        header.Controls.Add(_infoLabel, 0, 1);

        var lamps = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.LeftToRight, WrapContents = false, Margin = Padding.Empty, Anchor = AnchorStyles.Right };
        // ランプはサーバー（通信状況もまとめる）とゲームの2つ。特発のランプは出さない（ポップと［特発］キーで知らせる）
        _serverLamp.Cursor = Cursors.Hand;
        foreach (var lamp in new[] { _serverLamp, _gameLamp })
        {
            lamp.Font = Font;
            lamp.Size = new Size(lamp.PreferredWidth, Font.Height + 4);
            lamp.Margin = new Padding(10, 2, 0, 0);
            lamps.Controls.Add(lamp);
        }

        _serverLamp.Click += (_, _) => OpenLinkStatus();
        header.Controls.Add(lamps, 1, 1);
        return header;
    }

    /// <summary>上の段の列番を押したとき: 列番の画面を出して、列車番号の入力欄にカーソルを置く。</summary>
    private void ShowTrainInput()
    {
        ShowPage(_trainPage);
        _trainBox.Focus();
        _trainBox.SelectAll();
    }

    private static void StyleField(TextBox box)
    {
        box.BackColor = Mon.Field;
        box.ForeColor = Mon.Text;
        box.BorderStyle = BorderStyle.FixedSingle;
    }

    /// <summary>接続設定: 合言葉・接続、ほかの窓を開くキー、モード、サーバーと TRAIN CREW の詳しい状態。</summary>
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

        // キーの段: どのキーも同じ大きさにして、段ごとに中揃え（3つの段は列もそろう）
        void AddKeyRow(Control[] keys, int width)
        {
            var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, WrapContents = false, AutoSize = true, Margin = Padding.Empty, Anchor = AnchorStyles.Top };
            foreach (var b in keys)
            {
                b.Size = new Size(width, KeyHeight);
                b.Margin = new Padding(4, 4, 4, 4);
                row.Controls.Add(b);
            }

            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, KeyHeight + 8));
            layout.Controls.Add(row);
            layout.SetColumnSpan(row, 2);
        }

        StyleField(_passwordBox);
        _passwordBox.Margin = new Padding(3, 5, 3, 3);
        AddRow("合言葉", _passwordBox); // 列車番号は［列番］の画面で入れる

        // 接続のキー。運転士（在線共有）は、運転士のキーと車掌スイッチも
        var connectKeys = new List<Button> { _connectButton, _gameButton };
        if (_crewPanel != null && _role == CrewRole.Driver)
        {
            // ゲームで使っているキー（ブザー・勾配起動など）。押すと、乗っている車掌のゲームでも同じボタンを押す
            var driverKeys = new MonitorKey { Text = "運転士のキー" };
            driverKeys.Click += (_, _) =>
            {
                var view = new DriverKeyDialog(_crewPanel.DriverBuzzerBindings, _crewPanel.DriverKeys);
                view.Embed(result => _crewPanel.SetDriverKeys(new Dictionary<string, string>(result))); // 変えるたびに保存する
                ShowSettingsDetail("運転士のキー", view);
            };
            connectKeys.Add(driverKeys); // 車掌スイッチは［車掌］の画面

            // 自動車掌のブザー（発車合図・停車予告を別に選ぶ）。性格は乗るたびにランダム
            var crew = _crewPanel;
            var buzzerKey = new MonitorKey { Text = "ブザー設定" };
            buzzerKey.Click += (_, _) => ShowSettingsDetail("ブザー設定（自動車掌）", BuildBuzzerView(crew));
            connectKeys.Add(buzzerKey);
        }

        // 段: 接続と通信状況 ／ 運転士の扱い（運転士のキー・車掌スイッチ・車掌乗務を許可） ／ ほかの窓 ／ モードを選ぶ画面に戻る
        // 運転士（在線共有）: 「車掌乗務を許可」を入れているときだけ、車掌の乗務の申し込みが届く（車掌・特発のみのモードでは出さない）
        // 乗務タブレットはクライアントの中の窓、ブラウザメニューはふつうのブラウザ。［モード選択へ］はクライアントを起動し直さずに選び直す
        // 横長の画面に収まるよう、1段に5つずつ並べる
        // 1段に3つずつ、ゆったり並べる（車掌乗務を許可は［車掌］の画面）
        var all = new List<Control> { _connectButton, _gameButton, _linkButton };
        all.AddRange(connectKeys.Skip(2));

        all.AddRange([_menuButton, _clockButton, _backButton]); // タブレットは左下のキー

        var rows = all.Chunk(3).ToList();
        const int keyWidth = 170;


        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 6)); // 合言葉とキーの間
        layout.Controls.Add(new Panel { Margin = Padding.Empty, Height = 6 });
        layout.SetColumnSpan(layout.Controls[^1], 2);
        foreach (var r in rows) AddKeyRow(r, keyWidth);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 8));
        layout.Controls.Add(new Panel { Margin = Padding.Empty, Height = 8 });
        layout.SetColumnSpan(layout.Controls[^1], 2);


        foreach (var l in new[] { _modeLabel, _serverLabel, _gameLabel })
        {
            l.TextAlign = ContentAlignment.MiddleLeft;
            l.AutoEllipsis = true;
            AddWide(l, Font.Height + 8);
        }

        // 通信状況・運転士のキー・ブザー設定は、窓を出さずにこの画面の中に出す（上の［戻る］で戻る）
        _settingsMain.Dock = DockStyle.Fill;
        _settingsMain.AutoScroll = true;
        _settingsMain.Controls.Add(layout);
        page.Controls.Add(_settingsMain);
        page.Controls.Add(BuildSettingsDetail());
        return page;
    }

    private readonly Panel _settingsMain = new();
    private readonly Panel _settingsDetail = new() { Dock = DockStyle.Fill, Visible = false };
    private readonly Panel _settingsDetailBody = new() { Dock = DockStyle.Fill };
    private readonly Label _settingsDetailTitle = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Mon.Caption };

    private Control BuildSettingsDetail()
    {
        var back = new MonitorKey { Text = "戻る", Dock = DockStyle.Right, Width = 120, Margin = Padding.Empty };
        back.Click += (_, _) => CloseSettingsDetail();
        var head = new Panel { Dock = DockStyle.Top, Height = KeyHeight + 8, Padding = new Padding(0, 4, 4, 4) };
        head.Controls.Add(_settingsDetailTitle);
        head.Controls.Add(back);
        _settingsDetail.Controls.Add(_settingsDetailBody);
        _settingsDetail.Controls.Add(head);
        return _settingsDetail;
    }

    /// <summary>設定の画面の中に、通信状況などを出す（設定の画面にして、ほかの中身と入れ替える）。</summary>
    private void ShowSettingsDetail(string title, Control content)
    {
        CloseSettingsDetail();
        _settingsDetailTitle.Text = title;
        content.Dock = DockStyle.Fill;
        _settingsDetailBody.Controls.Add(content);
        _settingsMain.Visible = false;
        _settingsDetail.Visible = true;
        ShowPage(_settingsPage);
    }

    private void CloseSettingsDetail()
    {
        foreach (Control c in _settingsDetailBody.Controls.Cast<Control>().ToList()) c.Dispose();
        _settingsDetailBody.Controls.Clear();
        _linkForm = null;
        _settingsDetail.Visible = false;
        _settingsMain.Visible = true;
    }

    /// <summary>ブザー設定: 発車合図と停車予告を、選んだらすぐ保存する。</summary>
    private Control BuildBuzzerView(CrewController crew)
    {
        string[] names = ["Long", "ShortLong", "ShortShort", "None"];
        string[] texts = ["－（長く1回）", "・－", "・・", "鳴らさない"];
        var table = new TableLayoutPanel { ColumnCount = 2, Padding = new Padding(8), AutoSize = true, Dock = DockStyle.Top };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 110));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 260));
        ComboBox Add(string label, string current)
        {
            table.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = Mon.Caption, Margin = new Padding(0, 8, 8, 8) });
            var box = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, BackColor = Mon.Field, ForeColor = Mon.Text, FlatStyle = FlatStyle.Flat, Margin = new Padding(0, 4, 0, 4) };
            box.Items.AddRange(texts);
            box.SelectedIndex = Math.Max(0, Array.IndexOf(names, current));
            table.Controls.Add(box);
            return box;
        }
        var depart = Add("発車合図", _config.AutoConductorDepartBuzzer);
        var stop = Add("停車予告", _config.AutoConductorStopBuzzer);
        var note = new Label { Text = $"停車予告は、止まる駅の停目の {AutoConductor.NoticeDistance:0}m 手前で1回鳴らします。", AutoSize = true, ForeColor = Mon.Dim, Margin = new Padding(0, 8, 0, 0) };
        table.Controls.Add(note);
        table.SetColumnSpan(note, 2);
        void Save(object? _, EventArgs __) => crew.SetAutoConductorStyle(names[depart.SelectedIndex], names[stop.SelectedIndex]);
        depart.SelectedIndexChanged += Save;
        stop.SelectedIndexChanged += Save;
        var host = new Panel { BackColor = Mon.Screen };
        host.Controls.Add(table);
        return host;
    }

    /// <summary>
    /// 特発のポップ: 当該区間に入ると、どの画面の上にも重ねて、理由と［復帰］を出す。
    /// ［閉じる］で閉じると同じ特発のあいだは出さない（上の段の「特発」を押すと、また出る）。
    /// </summary>
    private void BuildIncidentPopup()
    {
        var title = new Label
        {
            Text = "▲　特 発 作 動 中", Dock = DockStyle.Top, Height = Font.Height + 14, BackColor = Mon.Red, ForeColor = Mon.Text,
            Font = new Font(Font.FontFamily, 14f), TextAlign = ContentAlignment.MiddleCenter
        };
        var inner = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Mon.Screen, ColumnCount = 2, RowCount = 2, Padding = new Padding(12, 8, 12, 12) };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        inner.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        inner.RowStyles.Add(new RowStyle(SizeType.Absolute, 2 * KeyHeight + 8));
        inner.Controls.Add(_incidentLabel, 0, 0);
        inner.SetColumnSpan(_incidentLabel, 2);
        _restoreButton.Margin = new Padding(0, 0, 6, 0);
        inner.Controls.Add(_restoreButton, 0, 1);
        var close = new MonitorKey { Text = "閉じる", Dock = DockStyle.Fill, Margin = new Padding(6, 0, 0, 0) };
        close.Click += (_, _) =>
        {
            _incidentDismissed = IncidentKey(_server.State?.VisibleIncidents);
            ShowIncidentPopup(false);
        };
        inner.Controls.Add(close, 1, 1);
        _incidentPopup.Controls.Add(inner);
        _incidentPopup.Controls.Add(title);
        _pageHost.Controls.Add(_incidentPopup);
        _pageHost.Resize += (_, _) => PlaceIncidentPopup();
    }

    private void PlaceIncidentPopup()
    {
        var host = _pageHost.ClientSize;
        var w = Math.Max(200, host.Width - 24);
        var h = Math.Min(Math.Max(180, host.Height - 24), 300);
        _incidentPopup.Bounds = new Rectangle((host.Width - w) / 2, Math.Max(0, (host.Height - h) / 2), w, h);
    }

    private void ShowIncidentPopup(bool show)
    {
        if (show)
        {
            PlaceIncidentPopup();
            _incidentPopup.BringToFront();
        }

        _incidentPopup.Visible = show;
    }

    /// <summary>今出ている特発をまとめた文字（変わったら、閉じていたポップをまた出す）。</summary>
    private static string IncidentKey(IEnumerable<IncidentView>? visible) =>
        string.Join("|", (visible ?? []).Select(v => $"{v.Crossing}/{v.Reason}/{v.StartedGameTime}"));

    /// <summary>進路: この先の駅ごとの番線（選べる）と状態、出発要求・入換・車掌乗務の許可・継続乗務。</summary>
    private Control BuildRoutePage()
    {
        var routeLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
        _routeMessageRow.Height = Font.Height + 8;
        routeLayout.RowStyles.Add(_routeMessageRow);
        routeLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        routeLayout.RowStyles.Add(_routeBottomRow);
        _routeMessage.Dock = DockStyle.Fill;
        _routeMessage.TextAlign = ContentAlignment.MiddleLeft;
        _routeMessage.AutoEllipsis = true;
        _routeMessage.ForeColor = Mon.Caption;
        routeLayout.Controls.Add(_routeMessage);
        BuildPlanGrid();
        routeLayout.Controls.Add(_planGrid);
        _departButton.Dock = DockStyle.Fill;
        _continueButton.Dock = DockStyle.Fill;
        _continueButton.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold);
        _continueButton.CheckedChanged += (_, _) =>
        {
            _continueButton.BackColor = _continueButton.Checked ? Mon.Orange : Mon.Key;
            _continueButton.ForeColor = _continueButton.Checked ? Color.Black : Mon.Text;
            ShowMessage(_continueButton.Checked
                ? "継続乗務: このまま運転画面を出ると、在線位置を5分間残します。同じ番線から次のシナリオを始めると、この列番で続けます"
                : "継続乗務を取り消しました");
        };
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        // 行の高さを決めておく（決めていないと、ボタンが欄より高く（100px）なり、真ん中に描く文字が欄の外に出て見えなくなっていた）
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        // 運転士: 「車掌乗務を許可」を入れているときだけ、車掌の乗務の申し込みが届く（車掌・特発のみのモードでは出さない）
        _allowConductorButton.Font = new Font(Font.FontFamily, 9.5f, FontStyle.Bold);
        _allowConductorButton.CheckedChanged += (_, _) =>
        {
            _allowConductorButton.BackColor = _allowConductorButton.Checked ? Mon.Green : Mon.Key;
            _allowConductorButton.ForeColor = Mon.Text;
            _crewPanel?.SetAllowConductor(_allowConductorButton.Checked);
            ShowMessage(_allowConductorButton.Checked
                ? "車掌乗務を許可: 車掌が乗務を申し込むと、乗せてよいか確かめる窓が出ます"
                : "車掌乗務の許可を切りました（新しい申し込みは届きません。乗っている車掌はそのまま）");
        };
        // 車掌乗務の許可のキーは、接続設定の画面に置く
        // 下の切替キーと区切りをそろえる: 継続乗務は右の2つのキーと同じ幅（BuildLayout で決める）、出発要求は残り
        bottom.ColumnStyles.Add(_autoTwomanColumn); // 自動車掌（運転士だけ。継続乗務と同じ幅）
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); // 出発要求（と、その右に並ぶ確認・入換）は左端から
        bottom.ColumnStyles.Add(_continueColumn);
        // 出発要求の欄の右に、入換で動かすボタン（出すときだけ）
        var departCell = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 3, KeyGap, 3) };
        _continueButton.Margin = new Padding(0, 3, 0, 3);

        _shuntButton.Dock = DockStyle.Right;
        _shuntButton.Width = 130;
        departCell.Controls.Add(_departButton);
        departCell.Controls.Add(_shuntButton);
        _shuntCancelButton.Dock = DockStyle.Right;
        _shuntCancelButton.Width = 64;
        departCell.Controls.Add(_shuntCancelButton); // 後に足したものから右に寄せるので、取消がいちばん右
        _ignoreAppearButton.Dock = DockStyle.Right;
        _ignoreAppearButton.Width = 130;
        departCell.Controls.Add(_ignoreAppearButton);
        _autoTwomanButton.Dock = DockStyle.Fill;
        _autoTwomanButton.Margin = new Padding(0, 3, KeyGap, 3);
        _autoTwomanButton.Font = new Font(Font.FontFamily, 10f, FontStyle.Bold);
        _autoTwomanButton.Visible = _role == CrewRole.Driver && _crewPanel != null;
        _autoTwomanButton.Checked = _crewPanel?.AutoTwoman == true;
        PaintAutoTwoman();
        _autoTwomanButton.CheckedChanged += (_, _) =>
        {
            PaintAutoTwoman();
            _crewPanel?.SetAutoTwoman(_autoTwomanButton.Checked);
        };
        bottom.Controls.Add(_autoTwomanButton, 0, 0);
        bottom.Controls.Add(departCell, 1, 0);
        bottom.Controls.Add(_continueButton, 2, 0);
        // 出発要求の右に並ぶキー（確認・X線入換・取消）は、左にすき間をあけて描く
        ((MonitorKey)_ignoreAppearButton).LeadingGap = KeyGap;
        ((MonitorKey)_shuntCancelButton).LeadingGap = KeyGap;
        ((MonitorKey)_shuntButton).LeadingGap = KeyGap;


        routeLayout.Controls.Add(bottom);
        _routeTab.Controls.Add(routeLayout);
        // 窓が低くて入りきらないときは、スクロールする（進路の表と下のボタンがつぶれない高さを残す）。
        // 最小の窓でも下のボタン（出発要求・X線入換・継続乗務）が見えるよう、表のほうを縮める
        return _routeTab;
    }

    /// <summary>
    /// 進路の欄に出す文。在線の報告を受け付けていないとき（「出現待ち: ワープの疑い: …」など）は、
    /// 頭の「出現待ち」と見出し（ワープの疑い・交代前・踏みつぶし・鎖錠中・入換中など）を外して、後ろの文だけにする。
    /// </summary>
    private static string? RouteMessageText(string? raw)
    {
        const string waiting = "出現待ち: ";
        if (raw == null || !raw.StartsWith(waiting, StringComparison.Ordinal)) return raw;
        var text = raw[waiting.Length..];
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        return colon is > 0 and <= 12 ? text[(colon + 2)..] : text;
    }


    private void BuildPlanGrid()
    {
        _planGrid.Dock = DockStyle.Fill;
        _planGrid.AllowUserToAddRows = false;
        _planGrid.AllowUserToDeleteRows = false;
        _planGrid.AllowUserToResizeRows = false;
        _planGrid.RowHeadersVisible = false;
        _planGrid.SelectionMode = DataGridViewSelectionMode.CellSelect;
        _planGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        _planGrid.EditMode = DataGridViewEditMode.EditOnEnter;
        // モニター風: 黒い地に白い罫線、見出しは水色の文字
        _planGrid.BackgroundColor = Mon.Screen;
        _planGrid.BorderStyle = BorderStyle.None;
        _planGrid.GridColor = Mon.Line;
        _planGrid.EnableHeadersVisualStyles = false;
        _planGrid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        _planGrid.ColumnHeadersDefaultCellStyle.BackColor = Mon.Screen;
        _planGrid.ColumnHeadersDefaultCellStyle.ForeColor = Mon.Caption;
        _planGrid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Mon.Screen;
        _planGrid.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        _planGrid.DefaultCellStyle.BackColor = Mon.Screen;
        _planGrid.DefaultCellStyle.ForeColor = Mon.Text;
        _planGrid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(20, 40, 120);
        _planGrid.DefaultCellStyle.SelectionForeColor = Mon.Text;
        _planGrid.RowTemplate.Height = Font.Height + 12;
        _planGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Station", HeaderText = "駅", ReadOnly = true, FillWeight = 22 });
        _planGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Stop", HeaderText = "停車", ReadOnly = true, FillWeight = 14 });
        _planGrid.Columns.Add(new DataGridViewComboBoxColumn { Name = "Track", HeaderText = "番線", FillWeight = 18, FlatStyle = FlatStyle.Flat });
        _planGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Source", HeaderText = "決め方", ReadOnly = true, FillWeight = 14 });
        _planGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Status", HeaderText = "状態", ReadOnly = true, FillWeight = 50 });
        _planGrid.DataError += (_, e) => e.ThrowException = false;
        _planGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_planGrid.IsCurrentCellDirty) _planGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
        };
        // 番線の欄の上でマウスのホイールを回しても、番線が変わらないようにする
        // （クリックして選択中になった欄は、ホイールで値が変わり、そのまま「選んだ番線」として送られてしまうため）
        _planGrid.EditingControlShowing += (_, e) =>
        {
            if (e.Control is not ComboBox combo) return;
            combo.BackColor = Mon.Field;
            combo.ForeColor = Mon.Text;
            combo.MouseWheel -= IgnoreWheel;
            combo.MouseWheel += IgnoreWheel;
        };
        _planGrid.CellValueChanged += (_, e) =>
        {
            if (_updatingPlan || e.RowIndex < 0 || _planGrid.Columns[e.ColumnIndex].Name != "Track") return;
            var row = _planGrid.Rows[e.RowIndex];
            if (row.Tag is not string stationId || row.Cells["Track"].Value is not string text) return;
            if (text == "通過")
            {
                _trackChoices.Remove(stationId);
                _endChoices.Remove(stationId);
            }
            else if (Regex.Match(text, @"^(\d+)番線") is { Success: true } m && int.TryParse(m.Groups[1].Value, out var t))
            {
                _trackChoices[stationId] = t;
                // 「◯番線（打ち切り・入換）」: この駅で打ち切って、入りきったら入換（引上げ）を要求できるようにする
                if (text.Contains(EndShuntSuffix)) _endChoices[stationId] = t;
                else _endChoices.Remove(stationId);
            }
        };
    }

    // =====================================================================================
    // 接続・モード
    // =====================================================================================

    private async Task ToggleConnectionAsync()
    {
        _connectButton.Enabled = false;
        try
        {
            if (_server.Status == ServerStatus.Stopped || _server.Status == ServerStatus.Rejected)
            {
                _config.Password = _passwordBox.Text;
                _confirmedTrain = _trainBox.Text.Trim(); // 接続するときは、入力欄の列番で確定する
                _config.TrainNumber = _confirmedTrain;
                _config.Save();
                _checkedTrain = "";
                UpdateTrainBoxColor();
                _routes.Reset();
                _trackChoices.Clear();
                _endChoices.Clear();
                _server.Passenger = _role == CrewRole.Rider && _config.Passenger;
                _server.Start(ServerAddress.Current, _config.Password, _mode, _crew.Token, _role);
                _crewPanel?.Start(ServerAddress.Current, _config.Password, _crew.Token);
            }
            else
            {
                // 運転会から抜けたら、特発・進路・信号を戻す（他列車の非表示と進路の手動は、アプリを閉じるまで続ける）
                _voiceConsole?.StopForDisconnect();
                _extPhone?.StopForDisconnect();
                _onboardAudio?.Suspend();
                await _server.StopAsync();
                foreach (var f in _requestForms.Values.ToList()) f.CloseSilently(); // 抜けたら、届いていた申し込みの窓も閉じる
                _requestForms.Clear();
                if (_crewPanel != null) await _crewPanel.StopAsync();
                await ClearSharedStateAsync();
            }
        }
        finally
        {
            _connectButton.Enabled = true;
        }
    }

    /// <summary>
    /// 在線共有モードの間は、「他列車の非表示」と「進路の手動」、頭打ち照査（運転士だけ）と館浜の過走を戻さない指定を常に入れる
    /// （TRAIN CREW に接続したとき、メニュー・読み込み画面に入ったとき、読み込みが終わって運転画面に入ったときに送る）。
    /// </summary>
    private async Task ApplyGameModesAsync(GameState? game, bool connected)
    {
        // サーバーへの接続を待たない（シナリオを始める前に他列車を消すため）
        var shared = _mode == ShareMode.Shared;
        var screen = connected ? game?.Screen ?? "" : "";
        // メニュー・読み込み画面に入ったときと、そこから運転画面に入ったとき（シナリオの読み込みが終わったとき）に送る。
        // シナリオを読み込むと、ゲームが進路の自動に戻っていることがあるため。
        // 一時停止からの再開では送らない。route_manual を送り直すと、ゲームは設定済みの進路を消すため
        var screenChanged = screen != _lastScreen
                            && (screen is "Menu" or "MainGame_Loading"
                                || screen == "MainGame" && _lastScreen is not ("MainGame_Pause" or ""));
        var reconnected = connected && !_wasGameConnected;
        // シナリオを閉じた（運転画面からメニュー・タイトル・結果画面へ）: ゲームとの接続を張り直し、送った進路・信号の記録を捨てる。
        // ゲーム側に溜まった要求や古い進路の記録で、必要な進路が送られなくなるのを防ぐ（次のシナリオでは、まっさらな状態から始める）
        var closedScenario = _lastScreen is "MainGame" or "MainGame_Pause" && screen is "Menu" or "Title" or "Result";
        if (closedScenario) _game.Reconnect();
        if (closedScenario || reconnected)
        {
            _routes.Reset();
            _signals.Reset();
            _otherRoutes.Reset();
        }
        _wasGameConnected = connected;
        _lastScreen = screen;
        if (!connected)
        {
            _modeApplied = null;
            _onemanApplied = false;
            return;
        }

        try
        {
            // ワンマン運転の強制（共有のモードによらず）。ユーザーの設定漏れがあっても、ゲームをワンマンにする
            if (!_onemanApplied || screenChanged || reconnected)
            {
                await SendOnemanAsync(true);
                _onemanApplied = true;
            }

            if (shared && (_modeApplied != ShareMode.Shared || screenChanged || reconnected))
            {
                await _game.SetRunRulesAsync(_role == CrewRole.Driver);
                await _game.SendCommandAsync("mode_req", ["hide_other"]);
                await _game.SendCommandAsync("mode_req", ["route_manual"]);
                _modeApplied = ShareMode.Shared;
            }
        }
        catch
        {
            // 次の周期で送り直す
        }
    }

    /// <summary>切断したとき: 作動させた特発、自列車の進路、落とした信号を戻す。</summary>
    private async Task ClearSharedStateAsync()
    {
        await _lights.ClearAllAsync(_game);
        if (_mode != ShareMode.Shared) return;
        await _routes.ClearAllAsync(_game, EffectiveTrainNumber(_game.Latest));
        await _signals.ClearAllAsync(_game);
        await _otherRoutes.ClearAllAsync(_game);
    }

    private bool _onemanApplied;

    /// <summary>
    /// ワンマン運転の強制指定（ゲームの API の mode 要求 forceoneman_on / forceoneman_off）。
    /// mode_request と mode_req の両方で送る（どちらか片方が効けばよい）。
    /// </summary>
    private async Task SendOnemanAsync(bool on)
    {
        var arg = on ? "forceoneman_on" : "forceoneman_off";
        await _game.SendCommandAsync("mode_req", [arg]);
        await _game.SendCommandAsync("mode_request", [arg]);
    }

    /// <summary>在線共有モードで変えたゲームの設定を元に戻す（進路・信号・他列車の表示・進路の自動・頭打ち照査・館浜の過走）。</summary>
    private async Task LeaveGameModesAsync()
    {
        await ClearSharedStateAsync();
        if (_modeApplied != ShareMode.Shared) return;
        try
        {
            if (_game.IsConnected)
            {
                await _game.SendCommandAsync("mode_req", ["route_auto"]);
                await _game.SendCommandAsync("mode_req", ["show_other"]);
                await _game.ClearRunRulesAsync();
            }
        }
        catch
        {
            // 接続が切れていれば送れない
        }

        _modeApplied = null;
    }

    /// <summary>
    /// TRAIN CREW との接続を手で切る・つなぎ直す。切るときは、このソフトが変えたゲームの設定（進路・信号・他列車の表示・進路の自動・ワンマン）を戻してから切る。
    /// つなぎ直すと、まっさらな状態から送り直す
    /// </summary>
    private async Task ToggleGameAsync()
    {
        _gameButton.Enabled = false;
        try
        {
            // ボタンの表示（つながっていれば「ゲーム切断」）に合わせる。
            // つながっていないとき（自動でつなぎ直している途中も）は、いちから張り直す
            if (_game.IsConnected)
            {
                await _otherRoutes.ClearAllAsync(_game);
                await LeaveGameModesAsync();
                if (_onemanApplied && _game.IsConnected)
                    try { await SendOnemanAsync(false); } catch { }
                _game.Stop();
                _onemanApplied = false;
                _routes.Reset();
                _signals.Reset();
                _otherRoutes.Reset();
                ShowMessage("TRAIN CREW との接続を切りました（ゲームの設定は元に戻しました）");
            }
            else
            {
                RestartGame();
                ShowMessage("TRAIN CREW につなぎ直します");
            }
        }
        finally
        {
            _gameButton.Enabled = true;
            UpdateGameButton();
        }
    }

    /// <summary>ゲームとの接続を、いちから張り直す（手で切っていても）。送った進路・信号の記録は捨てて、まっさらな状態から送り直す</summary>
    private void RestartGame()
    {
        _routes.Reset();
        _signals.Reset();
        _otherRoutes.Reset();
        _gameLostAt = null;
        _game.Restart();
    }

    /// <summary>「ゲーム切断」ボタンの文字を、実際の接続の状態に合わせる（つながっていれば「ゲーム切断」、そうでなければ「ゲーム接続」）。</summary>
    private void UpdateGameButton()
    {
        if (!_gameButton.Enabled) return; // 切る・つなぐ処理の途中
        _gameButton.Text = _game.IsConnected ? "ゲーム切断" : "ゲーム接続";
    }

    /// <summary>
    /// シナリオ中の見張り: ゲームとの接続が切れたまま（10秒）か、つながっているのにデータが来ない（10秒）なら、自動でつなぎ直す。
    /// 手で「ゲーム切断」を押したあとは、つなぎ直さない。
    /// </summary>
    private void WatchGame(GameState? game, bool connected)
    {
        if (connected && game != null)
        {
            if (game.Screen is "MainGame" or "MainGame_Pause" or "MainGame_Loading") _inScenario = true;
            else if (game.Screen.Length > 0) _inScenario = false; // メニュー・タイトル・結果画面など
        }

        if (connected)
        {
            _gameLostAt = null;
            _lostRestarted = false;
        }
        else _gameLostAt ??= DateTime.UtcNow;

        if (!_inScenario || _game.Stopped || DateTime.UtcNow < _nextGameWatch) return;
        // 切れたままのときは、1回だけ張り直す（そのあとも 3秒おきに自動でつなぎに行く。ゲームを閉じたときに、知らせを出し続けないように）
        var lost = !connected && !_lostRestarted && DateTime.UtcNow - _gameLostAt > TimeSpan.FromSeconds(10);
        // 運転画面では 0.1 秒おきに届く。読み込み中は数秒あくことがあるので、見ない
        var silent = connected && game?.Screen != "MainGame_Loading" && _game.SecondsSinceData > 10;
        if (!lost && !silent) return;

        _nextGameWatch = DateTime.UtcNow.AddSeconds(15); // つなぎ直しの途中で、また張り直さないように
        RestartGame();
        if (lost) _lostRestarted = true;
        ShowMessage(silent
            ? "TRAIN CREW からデータが届かないため、つなぎ直します"
            : "TRAIN CREW との接続が切れていたため、つなぎ直します");
    }

    /// <summary>［ブラウザメニュー］: 乗務メニュー（menu.html）を、ふつうのブラウザで開く（クライアントのログインのまま）。</summary>
    private void OpenMenuInBrowser()
    {
        try
        {
            CrewApi.OpenBrowser(CrewApi.MenuUrl(WebCrew));
            if (WebCrew == null) ShowMessage("サーバーに接続してから押すと、ログインしたまま開きます（今はログインせずに開きました）");
        }
        catch
        {
            ShowMessage("ブラウザを開けませんでした");
        }
    }

    private TabletForm? _tabletForm;
    private RoleplayClockForm? _clockForm;
    private bool _closingClock; // メイン画面を閉じるので時計も閉じる（開いていたことは覚えたまま）

    /// <summary>［ロープレ時計］: 開いていなければ開き、開いていれば閉じる。</summary>
    private void ToggleClock()
    {
        if (_clockForm is { IsDisposed: false })
        {
            _clockForm.Close();
            return;
        }

        ShowClock();
        ShowMessage("ロープレ時計を開きました（つかんで移動・右下の角で大きさ・右クリックで最前面の入・切）");
    }

    private void ShowClock()
    {
        if (_clockForm is { IsDisposed: false }) { _clockForm.BringUp(); return; }
        _clockForm = new RoleplayClockForm(_config, () => _server.HasFreshState, () => _server.State?.GameTime);
        _clockForm.FormClosed += (_, _) =>
        {
            _clockForm = null;
            if (_closingClock) return;
            _config.ClockOpen = false;
            _config.Save();
        };
        _clockForm.Show();
        _config.ClockOpen = true;
        _config.Save();
    }

    // クライアントのログインの合い札は、合言葉を入れてサーバーに接続できるまでは「仮」で、タブレット・メニューでは使えない。
    // 接続できたら本物になるので、それまでに開いた乗務タブレットの窓は、接続できた時にログインした状態で開き直す
    private bool _tokenConfirmed;
    private bool _tabletNeedsLogin;

    /// <summary>タブレット・メニューに渡すログイン（まだ接続していなければ null）。</summary>
    private CrewSession? WebCrew => _tokenConfirmed || _server.IsJoined ? _crew : null;

    /// <summary>接続できたら（合い札が本物になったら）、ログインせずに開いていた乗務タブレットの窓を、ログインした状態で開き直す。</summary>
    private void CheckTabletLogin()
    {
        if (_tokenConfirmed || !_server.IsJoined) return;
        _tokenConfirmed = true;
        if (_tabletNeedsLogin && _tabletForm is { IsDisposed: false })
            _tabletForm.Navigate(CrewApi.TabletUrl(EffectiveTrainNumber(_game.Latest), _crew, remember: true));
        _tabletNeedsLogin = false;
    }

    /// <summary>
    /// 乗務タブレット（サーバーの tablet.html）を、自分の列番を付けて開く。列番がなければ、列車を選ぶ画面を開く。
    /// クライアントの中の窓（WebView2。最前面にできる）で開く。WebView2 が使えなければ、ふつうのブラウザで開く。
    /// </summary>
    private void OpenTablet()
    {
        var train = EffectiveTrainNumber(_game.Latest);
        var url = CrewApi.TabletUrl(train, WebCrew, remember: true); // ログインしたまま開く（窓の中でメニューに行っても入り直さなくてよい）
        if (WebCrew == null)
        {
            _tabletNeedsLogin = true;
            ShowMessage("まだサーバーに接続していないので、ログインせずに開きました（接続できたら、ログインした状態に切り替わります）");
        }
        try
        {
            if (TabletForm.Available)
            {
                if (_tabletForm is { IsDisposed: false })
                {
                    _tabletForm.Open(url);
                }
                else
                {
                    _tabletForm = new TabletForm(_config, url);
                    _tabletForm.FormClosed += (_, _) => _tabletForm = null;
                    _tabletForm.Show();
                }

                return;
            }

            CrewApi.OpenBrowser(url);
            ShowMessage("WebView2 が見つからないので、ふつうのブラウザで開きました（最前面にはできません）");
        }
        catch
        {
            ShowMessage("ブラウザを開けませんでした");
        }
    }

    /// <summary>［モード選択へ］: 今のモードで開いているものを閉じて、モードを選ぶ画面に戻る（ログインはそのまま）。</summary>
    private void ReturnToModeSelect()
    {
        if (_closing) return;
        if (_server.Status is ServerStatus.Connecting or ServerStatus.Connected
            && MessageBox.Show(this,
                "サーバーとの接続を切って、モードを選ぶ画面に戻りますか？\n（作動させた特発・進路・信号は元に戻します。ログインはそのままです）",
                "モード選択へ", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;
        ReturnToStart = true;
        Close();
    }

    private async Task RestoreAsync()
    {
        _restoreButton.Enabled = false;
        var result = await _server.RestoreAsync();
        ShowMessage(result.Message);
    }

    // =====================================================================================
    // 毎周期の処理
    // =====================================================================================

    private string _tickErrorMessage = "";
    private long _tickErrorMs;

    private async void OnTick(object? sender, EventArgs e)
    {
        if (_busy || _closing || _previewMode) return;
        _busy = true;

        try
        {
            var game = _game.Latest;
            var gameConnected = _game.IsConnected;
            _game.PlayerTrainNumber = _confirmedTrain;
            var trainNumber = EffectiveTrainNumber(game);
            var shared = _mode == ShareMode.Shared;

            // 列車が替わった・運転画面を出た（シナリオを開き直した）ら、前の列車で選んだ番線は捨てる
            // （残っていると、次の列車の番線がダイヤや所定ではなく、前の選択になってしまう）
            var driving = gameConnected && game?.InGame == true;
            if (trainNumber != _choicesTrain || !driving)
            {
                _choicesTrain = trainNumber;
                _trackChoices.Clear();
                _endChoices.Clear();
            }

            // 使う列番（確定した列番、空ならシナリオの列番）が変わったら、ダイヤにあるか確かめる
            if (shared && _server.IsJoined && trainNumber.Length > 0 && trainNumber != _checkedTrain && !_checking)
                _ = CheckTrainAsync(trainNumber, quietWhenFound: true);

            WatchGame(game, gameConnected);
            await ApplyGameModesAsync(game, gameConnected);

            // ゲームの状態をサーバーへ（応答は待たない）
            if (_server.IsJoined)
            {
                _crewPanel?.SetTrain(trainNumber);
                _ = _server.ReportAsync(CreateReport(game, gameConnected, trainNumber));
            }

            // サーバーの指示をゲームへ
            var state = _server.State;
            if (!ReferenceEquals(_syncedCrossings, _server.Crossings))
            {
                _syncedCrossings = _server.Crossings;
                _lights.SetCrossings(_syncedCrossings);
            }

            await _lights.TickAsync(_game, state == null ? null : new HashSet<string>(state.ActiveCrossings));
            if (shared && _server.IsJoined && _modeApplied == ShareMode.Shared)
            {
                await _routes.TickAsync(_game, state, trainNumber, _otherRoutes.Mirrored);
                await _signals.TickAsync(_game, state);
                await _otherRoutes.TickAsync(_game, state);
            }

            _link.Update(_server, _game, _crewPanel, state);
            UpdateView(state);
            UpdateLinkView();
        }
        catch (Exception ex)
        {
            // async void なので、ここで受けないとソフトごと落ちる。記録に残し、お知らせは同じものを続けて出さない（周期は0.5秒）
            Program.LogError("毎周期の処理", ex);
            var now = Environment.TickCount64;
            if (ex.Message != _tickErrorMessage || now - _tickErrorMs > 30_000)
            {
                _tickErrorMessage = ex.Message;
                _tickErrorMs = now;
                if (!_closing) ShowMessage("内部のエラー（処理は続けます）: " + ex.Message);
            }
        }
        finally
        {
            _busy = false;
        }
    }

    // =====================================================================================
    // 通信状況
    // =====================================================================================

    private void OpenLinkStatus()
    {
        // 窓を出さずに、設定の画面の中に出す
        var view = new LinkStatusForm();
        view.Embed();
        view.ShowItems(_link.Items, _link.LogPath);
        ShowSettingsDetail("通信状況", view);
        _linkForm = view;
    }

    private void UpdateLinkView()
    {
        _linkLamp.LampColor = Mon.OnBlack(LinkStatusForm.ColorOf(_link.Worst));
        if (_linkForm is { IsDisposed: false }) _linkForm.ShowItems(_link.Items, _link.LogPath);
    }

    private string EffectiveTrainNumber(GameState? game)
    {
        return _confirmedTrain.Length > 0 ? _confirmedTrain : game?.DiaName ?? "";
    }

    // ---- 車掌の乗務の許可 ----

    /// <summary>運転士: 車掌の乗務の申し込み。「○○さんが乗務します。よろしいですか？」と確かめる。</summary>
    private void ShowConductorRequest(ConductorRequest r)
    {
        if (_closing || _requestForms.ContainsKey(r.RequestId)) return;
        var who = r.Name.Length > 0 ? $"{r.Name}さん" : $"ID:{r.CrewId} さん";
        var form = new CrewPromptForm($"車掌乗務 {r.TrainNumber}", $"{who}が、列番 {r.TrainNumber} に車掌として乗務します。よろしいですか？", yesNo: true);
        _requestForms[r.RequestId] = form;
        form.Answered += accept =>
        {
            _requestForms.Remove(r.RequestId);
            _crewPanel?.AnswerConductor(r.RequestId, accept);
            ShowMessage(accept ? $"{who}の車掌乗務を許可しました" : $"{who}の車掌乗務を断りました");
        };
        form.Show();
        KeyBeep.Notice();
    }

    /// <summary>運転士: 申し込みが取り消された（車掌が抜けた・列番を変えた）。</summary>
    private void CancelConductorRequest(string requestId)
    {
        if (!_requestForms.Remove(requestId, out var form)) return;
        form.CloseSilently();
        ShowMessage("車掌の乗務の申し込みが取り消されました");
    }

    private ApprovalState? _lastApproval;

    /// <summary>車掌: 乗務の許可の状態。断られたら窓で知らせる。</summary>
    private void ShowApproval(CrewApproval a)
    {
        if (_closing) return;
        ShowMessage(a.Message);
        if (a.State == ApprovalState.Declined && _lastApproval != ApprovalState.Declined)
        {
            new CrewPromptForm("車掌乗務", a.Message, yesNo: false).Show();
            KeyBeep.Warn();
        }

        _lastApproval = a.State;
    }

    /// <summary>「確定」ボタン: 入力欄の列番を使う列番にする（空ならシナリオの列番）。ダイヤになければ知らせる。</summary>
    private async Task ConfirmTrainAsync()
    {
        _confirmedTrain = _trainBox.Text.Trim();
        _config.TrainNumber = _confirmedTrain;
        _config.Save();
        UpdateTrainBoxColor();
        if (_role == CrewRole.Conductor) _crewPanel?.Reconfirm(); // 断られていたら、また運転士に申し込む

        // ゲームにつながっていなければ、つなぎ直す（手で切っていても。列番を決めたら、すぐ運転に入れるように）
        var reconnecting = !_game.IsConnected;
        if (reconnecting)
        {
            RestartGame();
            UpdateGameButton();
        }

        var note = reconnecting ? "。TRAIN CREW につなぎ直します" : "";
        var train = EffectiveTrainNumber(_game.Latest);
        if (train.Length == 0)
        {
            ShowMessage("列番を確定しました（シナリオの列番を使います。ゲームに接続すると分かります）" + note);
            return;
        }

        if (_mode != ShareMode.Shared || !_server.IsJoined)
        {
            ShowMessage($"列番を {train} に確定しました" + (_mode == ShareMode.Shared ? "（サーバーに接続すると、ダイヤにあるか確かめます）" : "") + note);
            _checkedTrain = "";
            return;
        }

        if (reconnecting) ShowMessage("TRAIN CREW につなぎ直します");
        await CheckTrainAsync(train, quietWhenFound: false);
    }

    /// <summary>ダイヤにある列番か、サーバーに確かめる。なければ「種別進路で構成します」と知らせる。</summary>
    private async Task CheckTrainAsync(string train, bool quietWhenFound)
    {
        _checking = true;
        try
        {
            var result = await _server.CheckTrainAsync(train);
            if (result == null) return; // 送れなければ、次の周期で確かめ直す
            _checkedTrain = train;
            if (result.Found)
            {
                if (!quietWhenFound) ShowMessage(result.Message);
                return;
            }

            ShowMessage(result.Message);
            BeginInvoke(() => MessageBox.Show(this, result.Message, "列車番号", MessageBoxButtons.OK, MessageBoxIcon.Warning));
        }
        finally
        {
            _checking = false;
        }
    }

    /// <summary>入力欄を書き換えて、まだ確定していなければ色を付ける。</summary>
    private void UpdateTrainBoxColor()
    {
        var pending = _trainBox.Text.Trim() != _confirmedTrain;
        _trainBox.BackColor = pending ? Mon.FieldPending : Mon.Field;
        _confirmButton.BackColor = pending ? Mon.Orange : Mon.Key;
        _confirmButton.ForeColor = pending ? Color.Black : Mon.Text;
        _trainConfirmedLabel.Text = "確定中　" + (_confirmedTrain.Length > 0 ? _confirmedTrain : "（シナリオの列番）");
    }

    // =====================================================================================
    // 表示
    // =====================================================================================

    /// <summary>
    /// 入換で動かすボタン（X線入換・X線停車中など）と取消ボタンを出す。label が null なら出さない。
    /// 入換の途中（cancel）は、出発要求を隠してボタンを欄いっぱいに広げ、2行の表示（「X線入換中」と次にすること）を出す。押せないときは灰色。
    /// </summary>
    private void ApplyShunt(string? label, bool enabled, bool cancel)
    {
        var busy = label != null && cancel;
        _shuntButton.Visible = label != null;
        _shuntCancelButton.Visible = busy;
        _departButton.Visible = !busy;
        var twoLines = label?.Contains('\n') == true;
        if (label == null)
        {
            _routeBottomRow.Height = 44;
            return;
        }

        var size = Font.Size * (twoLines ? 0.85f : 1.1f);
        if (Math.Abs(_shuntButton.Font.Size - size) > 0.01f) _shuntButton.Font = new Font(Font.FontFamily, size, FontStyle.Bold);
        _routeBottomRow.Height = twoLines ? Math.Max(44, 2 * _shuntButton.Font.Height + 22) : 44; // 2行が入る高さ（高 DPI では文字が大きくなる）
        if (busy) _shuntCancelButton.Width = Math.Max(48, TextRenderer.MeasureText(_shuntCancelButton.Text, _shuntCancelButton.Font).Width + 12);
        _shuntButton.Text = label;
        _shuntButton.Dock = busy ? DockStyle.Fill : DockStyle.Right;
        ((MonitorKey)_shuntButton).LeadingGap = busy ? 0 : KeyGap; // 欄いっぱいのときは、左端を出発要求とそろえる

        if (!busy)
        {
            // 文字が入りきる幅にする（高 DPI で文字が大きいと 130 に入らないことがある）。出発要求のぶん（60）は残す
            var width = Math.Max(130, TextRenderer.MeasureText(label, _shuntButton.Font).Width + 20);
            _shuntButton.Width = Math.Min(width, Math.Max(130, (_shuntButton.Parent?.Width ?? width + 60) - 60));
        }

        _shuntButton.Enabled = enabled;
        _shuntButton.BackColor = enabled ? Mon.Orange : Mon.Key;
        _shuntButton.ForeColor = enabled ? Color.Black : Mon.Dim;
    }

    private void UpdateView(ClientState? state)
    {
        CheckTabletLogin();
        var running = _server.Status is ServerStatus.Connecting or ServerStatus.Connected;
        _connectButton.Text = running ? "切断" : "接続";
        _passwordBox.Enabled = !running;
        (_modeLabel.Text, _modeLabel.ForeColor) = _role == CrewRole.Conductor
            ? ("モード: 車掌として乗る（在線共有）", Color.FromArgb(90, 220, 120))
            : _role == CrewRole.Rider
            ? (_config.Passenger ? "モード: 添乗（乗客として乗る）" : "モード: 添乗（在線共有）", Color.FromArgb(190, 160, 255))
            : _mode == ShareMode.Shared
            ? ("モード: 在線を共有（集中モード）", Color.FromArgb(255, 120, 110))
            : ("モード: 特発だけを共有", Color.FromArgb(120, 180, 255));

        (_serverLabel.Text, _serverLabel.ForeColor) = _server.Status switch
        {
            ServerStatus.Connected when _server.StateAgeMs > 2000 =>
                ($"● サーバー: 接続済み（配信が {_server.StateAgeMs / 1000.0:0.0}秒 届いていません）", Wait),
            ServerStatus.Connected => ($"● サーバー: 接続済み（{state?.PlayerCount ?? 0}人）" + (_server.RttMs >= 0 ? $"　往復 {_server.RttMs} ms" : ""),
                _server.RttMs > 300 ? Wait : Ok),
            ServerStatus.Connecting => ("● サーバー: 接続中…" + (_server.Message.Length > 0 ? $"（{_server.Message}）" : ""), Wait),
            ServerStatus.Rejected => ($"● サーバー: 拒否されました（{_server.Message}）", Mon.Red),
            _ => ("● サーバー: 未接続", Ng)
        };

        UpdateGameButton();
        var game = _game.Latest;
        if (_game.Stopped)
            (_gameLabel.Text, _gameLabel.ForeColor) = ("● TRAIN CREW: 切断中（「ゲーム接続」でつなぎ直します）", Ng);
        else if (!_game.IsConnected)
            (_gameLabel.Text, _gameLabel.ForeColor) = ("● TRAIN CREW: 未接続（自動でつなぎ直しています）", Ng);
        else if (_game.SecondsSinceData > 2)
            (_gameLabel.Text, _gameLabel.ForeColor) = ($"● TRAIN CREW: 接続済み（データが {_game.SecondsSinceData:0.0}秒 届いていません）", Wait);
        else if (game?.InGame == true)
            (_gameLabel.Text, _gameLabel.ForeColor) = ($"● TRAIN CREW: 接続済み（運転中 {EffectiveTrainNumber(game)}）", Ok);
        else
            (_gameLabel.Text, _gameLabel.ForeColor) = ("● TRAIN CREW: 接続済み（運転画面の外）", Wait);

        // 上の段: 列番・時刻・現在地と、サーバー・TRAIN CREW のランプ（詳しい状態は接続設定の画面と、ランプの吹き出し）
        var train = EffectiveTrainNumber(game);
        SetText(_trainTitle, "列車番号　" + (train.Length > 0 ? train : "―"));

        SetText(_clockTitle, $"時刻　{state?.GameTime ?? "--:--:--"}");
        SetLamp(_serverLamp, _serverLabel);
        // 通信状況（自分と、同じ列番の相手）もサーバーのランプにまとめる。つながっていれば、悪いほうの色にする
        if (_serverLamp.LampColor != Ng && LampRank(_linkLamp.LampColor) > LampRank(_serverLamp.LampColor)) _serverLamp.LampColor = _linkLamp.LampColor;
        SetLamp(_gameLamp, _gameLabel);
        var sending = state?.ProtectionRadioSending == true;
        _crewPanel?.SetConductorPersona(state?.ConductorPersona); // 自動車掌の性格（サーバーが行路ごとに決めたもの）
        var info =$"現在地　{state?.Position ?? "不明"}" + (_crewPanel?.Summary ?? "") + (sending ? "　◆防護無線 発報中（F5 で解除）" : "");
        SetText(_infoLabel, info);
        _infoLabel.ForeColor = sending ? Mon.Red : Mon.Text;
        if (_tips.GetToolTip(_infoLabel) != info) _tips.SetToolTip(_infoLabel, info);

        // 接続したら、進路（在線共有）か特発の画面に切り替える
        if (_server.IsJoined && !_wasJoined) ShowPage(_mode == ShareMode.Shared ? _routePage : _trainPage);
        _wasJoined = _server.IsJoined;

        // 特発
        var visible = state?.VisibleIncidents ?? new List<IncidentView>();
        if (visible.Count > 0)
        {
            _incidentLabel.ForeColor = Mon.Red;
            _incidentLabel.Text = string.Join("\n", visible.Select(v =>
                $"◆ {v.Crossing}\n　{v.Reason}" + (v.StartedGameTime != null ? $"（{v.StartedGameTime}）" : "")));
        }
        else
        {
            _incidentLabel.ForeColor = Mon.Dim;
            _incidentLabel.Text = "この区間に、作動中の特発はありません";
        }

        var canRestore = visible.Count > 0 && _server.IsJoined;
        _restoreButton.Enabled = canRestore;
        _restoreButton.BackColor = canRestore ? Mon.Red : Mon.Key;
        _restoreButton.ForeColor = Mon.Text;
        // 特発のポップ: 出ていれば重ねて出す（［閉じる］で閉じた同じ特発は出さない）。上の段の「特発」ランプは赤く点滅
        _blink = !_blink;
        var incidentKey = IncidentKey(visible);
        if (visible.Count == 0) _incidentDismissed = "";
        var showPopup = visible.Count > 0 && incidentKey != _incidentDismissed;
        if (showPopup != _incidentPopup.Visible) ShowIncidentPopup(showPopup);
        _incidentKey.Visible = visible.Count > 0 && !_incidentPopup.Visible; // 閉じたあとも、ここからまた開ける
        if (_incidentKey.Visible) _incidentKey.BackColor = _blink ? Mon.Red : Color.FromArgb(110, 20, 20);
        _incidentLamp.LampColor = visible.Count == 0 ? Mon.Ng : _blink ? Mon.Red : Color.FromArgb(110, 20, 20);

        // 進路
        var shared = _server.IsJoined && _server.Mode == ShareMode.Shared;
        UpdateNumberCheck(state, shared);
        _routeTab.Enabled = shared;
        if (!shared)
        {
            _routeMessage.Text = "進路は、在線を共有するモードで接続したときに使えます";
            _routeMessage.ForeColor = Mon.Caption;
            _routeMessageRow.Height = Font.Height + 8;
            _planGrid.Rows.Clear();
            _planKey = "";
            _departButton.Enabled = false;
            ApplyShunt(null, false, false);
            _ignoreAppearButton.Visible = false;
        }
        else
        {
            // ダイヤ運転中は、列車から進路に触れない（番線はダイヤどおり。選んだ番線も送らない）
            _diaLock = state?.DiaMode == true;
            if (_diaLock) { _trackChoices.Clear(); _endChoices.Clear(); }
            _routeMessage.Text = RouteMessageText(state?.RouteMessage) ?? (_diaLock ? "ダイヤ運転中は、番線・進路はダイヤどおりに自動で扱います（列車からは変えられません）"
                : state?.Plan.Count > 0 ? "番線は、手前の駅を通過するまで選べます" : "この先に、進路を扱う駅はありません");
            UpdatePlan(state?.Plan ?? new List<StationPlanView>());
            _crewPanel?.SetPlan(state?.Plan ?? new List<StationPlanView>(), state?.DiaMode == true, state?.DiaDeps); // 自動ツーマンの車掌が、臨時停車・発車時刻・出発抑止を見る
            // 出発要求は運転士が出す（車掌でも、自動運転の間はサーバーが運転士と同じに数えているので出せる）
            _departButton.Enabled = state?.CanRequestDeparture == true && (_role == CrewRole.Driver || (_role == CrewRole.Conductor && _crewPanel?.AutoDriving == true));
            _departButton.Text = state?.DepartureLabel ?? "出発要求";
            _departButton.BackColor = _departButton.Enabled ? Mon.Green : Mon.Key;
            _departButton.ForeColor = Mon.Text;
            // 入換で動かすのは運転士が扱う
            ApplyShunt(_role == CrewRole.Driver ? state?.ShuntButtonLabel : null, state?.ShuntButtonEnabled == true, state?.ShuntCancelVisible == true);
            // 在線の報告を受け付けていない（ワープの疑い・交代前）: 理由は進路の欄に出し、運転士は無視して続けられる
            var ignorable = _role == CrewRole.Driver && state?.AppearIgnorable == true;
            if (ignorable && !_ignoreAppearButton.Visible)
                _ignoreAppearButton.Width = Math.Max(130, TextRenderer.MeasureText(_ignoreAppearButton.Text, _ignoreAppearButton.Font).Width + 20);
            _ignoreAppearButton.Visible = ignorable;
            // 受け付けていない理由（赤字）は長いことがあるので、2行の高さにする
            var rejected = state?.RouteMessage?.StartsWith("出現待ち", StringComparison.Ordinal) == true;
            _routeMessage.ForeColor = rejected ? Mon.Red : Mon.Caption;
            _routeMessageRow.Height = rejected ? 2 * Font.Height + 10 : Font.Height + 8;

        }

        // ダイヤ運転中は継続乗務を常に入（ボタンは押せない）。フリー運転に戻ったら、元の入・切に戻す
        var dia = shared && state?.DiaMode == true;
        _ = SyncGameClockAsync(dia, state?.GameTime);
        if (dia != _diaShown)
        {
            _diaShown = dia;
            if (dia) { _continueBefore = _continueButton.Checked; _continueButton.Checked = true; }
            else _continueButton.Checked = _continueBefore;
            _continueButton.Enabled = !dia && _role == CrewRole.Driver;
        }

        if (DateTime.UtcNow > _messageUntil && _messageShown)
        {
            _messageLabel.Text = "";
            _messageShown = false;
            UpdateBar();
        }
    }

    private static void SetText(Control c, string text)
    {
        if (c.Text != text) c.Text = text;
    }

    private static int LampRank(Color c) => c == Mon.Red ? 3 : c == Mon.Wait ? 2 : c == Mon.Ok ? 1 : 0;

    private void SetLamp(MonitorLamp lamp, Label detail)
    {
        lamp.LampColor = detail.ForeColor;
        if (_tips.GetToolTip(lamp) != detail.Text) _tips.SetToolTip(lamp, detail.Text);
    }

    private bool _diaShown;
    private bool _diaLock; // ダイヤ運転中（番線を選べない）
    private bool _continueBefore;
    private bool _clockOn;            // ゲームの実時間モードをオンにしてある
    private int? _clockSentOffset;    // 最後に送った補正（秒。0〜86399）。null なら次に送り直す

    /// <summary>
    /// ダイヤ運転中は、ゲームの時計をロープレ時刻に合わせる（実時間モード ＋ 時刻の補正 = ロープレ時刻 − このPCの今の時刻。0〜24時間のプラスで送る）。
    /// 補正が、最後に送った値から2秒以上ずれたとき（管理画面で時刻を変えたときなど）・ゲームにつなぎ直したときに送り直す。
    /// ロープレ時刻は秒で切り捨てて届くので、計算した補正は毎回1秒ほどの幅でぶれる。少しのずれで送り直すと、
    /// そのたびにゲームの時計が1秒戻ったり進んだりする（24秒→25秒→24秒…）ので、小さいずれでは送らない。
    /// フリー運転に戻ったら実時間モードを外す。コマンドは mode_request と mode_req の両方で送る
    /// </summary>
    private async Task SyncGameClockAsync(bool dia, string? gameTime)
    {
        if (!_game.IsConnected) { _clockOn = false; _clockSentOffset = null; return; }
        if (!(dia && TimeSpan.TryParse(gameTime, out var roleplay)))
        {
            if (!_clockOn) return;
            _clockOn = false;
            _clockSentOffset = null;
            try
            {
                await _game.SendCommandAsync("mode_req", ["realtimemode_off"]);
                await _game.SendCommandAsync("mode_request", ["realtimemode_off"]);
            }
            catch
            {
                _clockOn = true; // 次の周期で送り直す
            }
            return;
        }

        // 補正はいつもプラス（0〜24時間）で送る。マイナスで送ると、ゲームの時計が日付を戻る向きにまたいで、
        // 「-10時」のような表示になる（例: 実際は0時、ロープレは13時台 → −11時間ではなく +13時間で送る）。
        // 届いた時刻は秒で切り捨てなので、本当の時刻はそこから1秒の間のどこか。真ん中（+0.5秒）で見込む
        var offset = roleplay + TimeSpan.FromSeconds(0.5) - DateTime.Now.TimeOfDay;
        var total = (int)Math.Round(offset.TotalSeconds) % 86400;
        if (total < 0) total += 86400;
        if (_clockOn && _clockSentOffset is { } sent)
        {
            var diff = Math.Abs(total - sent);
            if (Math.Min(diff, 86400 - diff) < 2) return; // 0時をまたいだ差で比べる（23:59:59 と 0:00:00 は1秒差）
        }

        var turnOn = !_clockOn;
        _clockOn = true;
        _clockSentOffset = total;
        try
        {
            if (turnOn)
            {
                await _game.SendCommandAsync("mode_req", ["realtimemode_on"]);
                await _game.SendCommandAsync("mode_request", ["realtimemode_on"]);
            }
            await _game.SendCommandAsync("realtime_offset", [(total / 3600).ToString(), (total / 60 % 60).ToString(), (total % 60).ToString()]);
        }
        catch
        {
            _clockOn = false; // 次の周期で送り直す
            _clockSentOffset = null;
        }
    }

    private static void IgnoreWheel(object? sender, MouseEventArgs e)
    {
        if (e is HandledMouseEventArgs h) h.Handled = true;
    }

    private void UpdatePlan(List<StationPlanView> plan)
    {
        _updatingPlan = true;
        try
        {
            UpdatePlanCore(plan);
        }
        finally
        {
            _updatingPlan = false;
        }
    }

    private void UpdatePlanCore(List<StationPlanView> plan)
    {
        var key = (_diaLock ? "dia|" : "") + string.Join("|", plan.Select(p => $"{p.StationId}:{string.Join(",", p.TrackOptions)}:{string.Join(",", p.EndOptions)}:{string.Join(",", p.TurnbackTracks)}:{p.CanPass}:{p.Locked}:{p.Track == null}"));
        if (key != _planKey)
        {
            _planKey = key;
            _planGrid.Rows.Clear();
            foreach (var p in plan)
            {
                var row = new DataGridViewRow { Tag = p.StationId };
                row.CreateCells(_planGrid);
                var cell = (DataGridViewComboBoxCell)row.Cells[_planGrid.Columns["Track"]!.Index];
                if (p.Track == null || p.CanPass) cell.Items.Add("通過");
                foreach (var t in p.TrackOptions) cell.Items.Add(TrackText(p, t, end: false));
                foreach (var t in p.EndOptions) cell.Items.Add(TrackText(p, t, end: true));
                row.Cells[_planGrid.Columns["Track"]!.Index].ReadOnly = _diaLock || p.Locked || p.TrackOptions.Count == 0
                    || p.Track == null && !p.CanPass; // 通過の駅は選べない（江ノ原信号場のように、通過と入庫を選べる駅だけ選べる）
                if (!cell.ReadOnly) cell.Style.ForeColor = Mon.Yellow; // 選べる番線は黄色
                _planGrid.Rows.Add(row);
            }

            // 作り直したあとは、どの欄も選択中にしない（選択中の欄が残ると、その欄にサーバーの番線を表示できず、
            // 空のままの欄から意図しない番線が送られることがある）
            _planGrid.CurrentCell = null;
        }

        for (var i = 0; i < plan.Count && i < _planGrid.Rows.Count; i++)
        {
            var p = plan[i];
            var row = _planGrid.Rows[i];
            row.Cells["Station"].Value = p.Name;
            row.Cells["Stop"].Value = p.StopType;
            row.Cells["Source"].Value = p.TrackSource + (p.Locked ? "・確定" : "");
            row.Cells["Status"].Value = p.Status;
            var trackText = p.Track is { } pt ? TrackText(p, pt, p.EndHere) : "通過";
            var trackCell = row.Cells["Track"];
            if (!(_planGrid.CurrentCell == trackCell && _planGrid.IsCurrentCellInEditMode) && !Equals(trackCell.Value, trackText))
                trackCell.Value = trackText;
            row.Cells["Status"].Style.ForeColor = p.Status.Contains("待") ? Mon.Yellow
                : p.Status.Contains("開通") || p.Status == "進路確定" ? Mon.Ok : Mon.Text;
        }
    }

    private const string EndShuntSuffix = "（打ち切り・入換）";

    /// <summary>番線の欄の文字: 「◯番線」、行き止まりなら「◯番線（打ち切り）」、打ち切って入換するなら「◯番線（打ち切り・入換）」。</summary>
    private static string TrackText(StationPlanView p, int track, bool end) =>
        end ? $"{track}番線{EndShuntSuffix}" : p.TurnbackTracks.Contains(track) ? $"{track}番線（打ち切り）" : $"{track}番線";

    private void ShowMessage(string message)
    {
        _messageLabel.Text = message;
        _messageUntil = DateTime.UtcNow.AddSeconds(5);
        _messageShown = message.Length > 0;
        UpdateBar();
    }

    /// <summary>サーバーへ送る自分の状態（毎周期の報告と、防護無線の発報で使う）。</summary>
    private ClientReport CreateReport(GameState? game, bool gameConnected, string trainNumber)
    {
        var shared = _mode == ShareMode.Shared;
        var report = new ClientReport
        {
            TrainNumber = trainNumber,
            TrainCrewConnected = gameConnected,
            InGame = gameConnected && game?.InGame == true,
            TrackCircuits = gameConnected && game != null ? game.TrackCircuits : new List<string>(),
            ContinueDuty = shared && _continueButton.Checked,
            TrainNumberTyped = _confirmedTrain.Length > 0, // 入力欄の列番か（ダイヤ運転中は手入力が要る）
            Passenger = _role == CrewRole.Rider && _config.Passenger,
            AutoDriving = _role == CrewRole.Conductor && _crewPanel?.AutoDriving == true,
            Link = _link.Health
        };
        if (shared && gameConnected && game != null)
        {
            if (game.InGame && _role == CrewRole.Driver)
            {
                report.CarModels = _crewPanel?.CarModels.ToArray() ?? []; // 列車走行位置の編成
                report.AverageOccupancy = _crewPanel?.AverageOccupancyPercent(); // 列車走行位置の乗車率
            }
            else if (game.InGame && _role == CrewRole.Conductor && _crewPanel?.AutoDriving == true)
            {
                report.CarModels = _crewPanel.CarModels.ToArray(); // 自動運転の車掌: 両数（駅係員の放送の範囲で、最後尾の位置を出す）
            }

            // 駅係員の放送の範囲: 近づいている駅と、先頭から6両停目までの残り（運転士と、自動運転の車掌）
            if (game.InGame && _crewPanel?.Platform is { } platform && (_role == CrewRole.Driver || _crewPanel.AutoDriving))
            {
                report.PlatformStation = platform.Station;
                report.PlatformDir = platform.Dir;
                report.PlatformTrack = platform.Track;
                report.PlatformRemaining = (float)platform.Remaining;
                report.DoorsOpen = _crewPanel.DoorsClosed == false;
            }
            report.Stops = game.Stops;
            report.TraveledDistance = game.TraveledDistance;
            report.NextStationDistance = game.NextStationDistance;
            report.Speed = game.Speed;
            report.GameRoutes = (game.Routes ?? new()).Select(r => new RouteKey { Interlocking = r.Interlock, RouteName = r.Route }).ToList();
            report.TrackChoices = new Dictionary<string, int>(_trackChoices);
            report.EndChoices = new Dictionary<string, int>(_endChoices);
        }

        return report;
    }

    // =====================================================================================
    // 防護無線（F5 で発報・解除。受信範囲にいる間は警報音を繰り返し鳴らす）
    // =====================================================================================

    private ProtectionRadioAudio? _radioAudio;
    private readonly System.Windows.Forms.Timer _radioAudioTimer = new() { Interval = 100 };
    private bool _radioToggling;
    private bool _radioHotKeyRegistered;

    private void StartProtectionRadio()
    {
        try { _radioAudio = new ProtectionRadioAudio(); }
        catch { ShowMessage("防護無線の警報音を読み込めませんでした（警報は鳴りません）"); }
        _radioAudioTimer.Tick += (_, _) => UpdateRadioAudio();
        _radioAudioTimer.Start();
        Shown += (_, _) =>
        {
            if (!_radioHotKeyRegistered)
                ShowMessage("防護無線の F5 キーを登録できません。F5 を使う他のアプリ（別の共有クライアントなど）を閉じて起動し直してください");
        };
    }

    // サーバー確定の発報・受報状態で音を選び、切断や配信停止時は止める。
    private void UpdateRadioAudio()
    {
        var state = !_closing && _server.IsJoined && _server.HasFreshState && _game.IsConnected
                    && _game.Latest?.InGame == true ? _server.State : null;
        _radioAudio?.Update(receiving: state?.ProtectionRadioReceiving == true,
                            sending: state?.ProtectionRadioSending == true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _radioHotKeyRegistered = ProtectionRadioHotKey.Register(Handle);
        _trainRadioHotKeyRegistered = TrainRadioHotKey.Register(Handle);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (_radioHotKeyRegistered) ProtectionRadioHotKey.Unregister(Handle);
        if (_trainRadioHotKeyRegistered) TrainRadioHotKey.Unregister(Handle);
        _trainRadioHotKeyRegistered = false;
        _radioHotKeyRegistered = false;
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == ProtectionRadioHotKey.Message && m.WParam.ToInt32() == ProtectionRadioHotKey.Id)
        {
            _ = ToggleProtectionRadioAsync();
            return;
        }

        if (m.Msg == TrainRadioHotKey.Message && m.WParam.ToInt32() == TrainRadioHotKey.Id)
        {
            if (_role == CrewRole.Rider) ShowMessage("添乗は列車無線を聞くだけです（司令は呼び出せません）");
            else if (_voiceConsole != null && !_closing) _ = _voiceConsole.CallFromKeyAsync(this);
            return;
        }

        base.WndProc(ref m);
    }

    // =====================================================================================
    // 列車無線（F6 で司令を呼び出す。司令員が応答したら、通話を終えるまでマイクが開く）
    // =====================================================================================

    private TrainRadioConsole? _voiceConsole;
    private ExtensionPhoneForm? _extPhone; // 内線電話（携帯）。駅・司令・ほかの列車とかけ合う（停車中だけ。車掌はいつでも）
    private bool _trainRadioHotKeyRegistered;

    private void StartTrainRadio()
    {
        try
        {
            _voiceConsole = new TrainRadioConsole(_server, _config.Radio, _config.Save,
                () => !_closing && _server.HasFreshState && _game.IsConnected && _game.Latest?.InGame == true && _server.State?.ProtectionRadioReceiving == true,
                dispatcher: false);
        }
        catch (Exception ex)
        {
            ShowMessage("列車無線を使えません: " + ex.Message);
        }

        try
        {
            if (_role != CrewRole.Rider) _extPhone = new ExtensionPhoneForm(_server, _config.Radio, keitai: true); // 添乗には内線電話はない
        }
        catch (Exception ex)
        {
            ShowMessage("内線電話を使えません: " + ex.Message);
        }

        Shown += (_, _) =>
        {
            if (_radioHotKeyRegistered && !_trainRadioHotKeyRegistered)
                ShowMessage("列車無線の F6 キーを登録できません。F6 を使う他のアプリを閉じるか、無線機の［呼出］を押してください");
        };
    }

    private Panel BuildTrainRadioTab()
    {
        var page = new Panel { Padding = new Padding(2, 2, 2, 8) };
        // 無線機と内線電話のキーを横に並べる（説明は［説明］キー）
        var openRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = 2 * KeyHeight, ColumnCount = 2, Margin = Padding.Empty };
        openRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        openRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        var open = new MonitorKey { Text = "無線機を開く", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 5, 0), Font = new Font(Font.FontFamily, 13f) };
        open.Click += (_, _) => _voiceConsole?.OpenConsole(this);
        var phone = new MonitorKey { Text = "業務用携帯を開く", Dock = DockStyle.Fill, Margin = new Padding(5, 0, 0, 0), Font = new Font(Font.FontFamily, 12f) };
        phone.Click += (_, _) => _extPhone?.OpenPhone();
        openRow.Controls.Add(open, 0, 0);
        openRow.Controls.Add(phone, 1, 0);

        // 列車無線の音量: 話しているとき（無線機のつまみ・［音の設定］と同じ値）と、聞いているだけのとき
        var volumeRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = 104, ColumnCount = 3, RowCount = 2, Padding = new Padding(0, 8, 0, 0), BackColor = Mon.Screen };
        volumeRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        volumeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        volumeRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 52));
        volumeRow.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        volumeRow.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        void VolumeBar(int row, string title, Func<float> get, Action<float> set)
        {
            var label = new Label { Text = title, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 8, 0), ForeColor = Mon.Caption };
            var bar = new TrackBar
            {
                Minimum = 0, Maximum = 100, TickFrequency = 10, SmallChange = 5, LargeChange = 10, Dock = DockStyle.Fill,
                Value = (int)Math.Round(Math.Clamp(get(), 0, 1) * 100), AccessibleName = "列車無線の" + title
            };
            var shown = new Label { Text = $"{bar.Value}%", AutoSize = true, Anchor = AnchorStyles.Left };
            bar.ValueChanged += (_, _) =>
            {
                shown.Text = $"{bar.Value}%";
                var v = bar.Value / 100f;
                if (Math.Abs(get() - v) < 0.001f) return;
                set(v);
                _config.Save();
            };
            // 無線機のつまみや［音の設定］で変えたら、こちらも合わせる
            _radioAudioTimer.Tick += (_, _) =>
            {
                if (bar.Capture) return;
                var v = (int)Math.Round(Math.Clamp(get(), 0, 1) * 100);
                if (v != bar.Value) bar.Value = v;
            };
            volumeRow.Controls.Add(label, 0, row);
            volumeRow.Controls.Add(bar, 1, row);
            volumeRow.Controls.Add(shown, 2, row);
        }

        VolumeBar(0, "話しているとき", () => _config.Radio.Volume, v => _config.Radio.Volume = v);
        VolumeBar(1, "聞いているだけのとき", () => _config.Radio.ListenVolume, v => _config.Radio.ListenVolume = v);

        // テキスト交信設定（ユーザーが決めた。2026-12-10）: 聞き専と、ボタンで組んだ文を流す声
        var textRow = new TableLayoutPanel { Dock = DockStyle.Top, Height = 74, ColumnCount = 3, RowCount = 2, Padding = new Padding(0, 6, 0, 0), BackColor = Mon.Screen };
        textRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        textRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        textRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 230));
        var textTitle = new Label { Text = "テキスト交信設定", AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = Mon.Caption, Margin = new Padding(0, 0, 8, 0) };
        var listenOnly = new CheckBox { Text = "聞き専（声を出さず、ボタンと文字で話す）", AutoSize = true, Anchor = AnchorStyles.Left, Checked = _config.Radio.ListenOnly, ForeColor = Mon.Caption };
        var voiceTitle = new Label { Text = "応答する声", AutoSize = true, Anchor = AnchorStyles.Right, ForeColor = Mon.Caption, Margin = new Padding(0, 0, 8, 0) };
        var voicePick = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill, AccessibleName = "テキスト交信で応答する声" };
        var voiceKey = "";
        void FillVoices()
        {
            var voices = _server.TrainRadio?.TextVoices ?? new();
            if (voices.Count == 0 && _config.Radio.TextVoice.Length > 0) voices = [_config.Radio.TextVoice]; // つながる前も、選んだ声を出しておく
            var key = string.Join("|", voices);
            if (key == voiceKey) return;
            voiceKey = key;
            voicePick.BeginUpdate();
            voicePick.Items.Clear();
            voicePick.Items.Add("おまかせ（列番で決まる声）");
            foreach (var v in voices) voicePick.Items.Add(v);
            var i = voices.IndexOf(_config.Radio.TextVoice);
            voicePick.SelectedIndex = i >= 0 ? i + 1 : 0;
            voicePick.EndUpdate();
        }
        FillVoices();
        voicePick.SelectedIndexChanged += (_, _) =>
        {
            var v = voicePick.SelectedIndex <= 0 ? "" : voicePick.SelectedItem?.ToString() ?? "";
            if (v == _config.Radio.TextVoice) return;
            _config.Radio.TextVoice = v;
            _config.Save();
        };
        listenOnly.CheckedChanged += (_, _) =>
        {
            if (_config.Radio.ListenOnly == listenOnly.Checked) return;
            _config.Radio.ListenOnly = listenOnly.Checked;
            _config.Save();
        };
        _radioAudioTimer.Tick += (_, _) => FillVoices();
        textRow.Controls.Add(textTitle, 0, 0);
        textRow.Controls.Add(listenOnly, 1, 0);
        textRow.SetColumnSpan(listenOnly, 2);
        textRow.Controls.Add(voiceTitle, 1, 1);
        textRow.Controls.Add(voicePick, 2, 1);
        page.Controls.Add(textRow);
        page.Controls.Add(volumeRow);
        page.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 10 }); // キーと音量の間
        page.Controls.Add(openRow);
        return page;
    }

    /// <summary>列車無線の説明（［説明］キーで出す）。</summary>
    private const string TrainRadioHelp =
        "F6：司令を呼び出す（送話キーではありません）。無線機も開きます。\n" +
        "司令員が応答すると、通話を終えるまでマイクが開きます。受話器を戻すか［終了］で終えます。\n\n" +
        "共通通話は全員に、個別通話は当事者だけに聞こえます。司令からの一斉通告は全員に届きます。" +
        "無線機を閉じていても、聞こえる通話・一斉通告・呼出音は流れます。\n\n" +
        "音量: 「話しているとき」は自分が通話に入っているときの相手の声、「聞いているだけのとき」はほかの人の通話や、応答していない一斉通告の声です。\n\n" +
        "マイクの感度・エコー除去・無線風の音・人ごとの音量は、無線機の［音の設定］で変えられます。";

    private int _radioPage = -1;

    /// <summary>
    /// 説明の文。列車無線の画面では、声（VOICEVOX）のクレジットを終わりに添える（サーバーに声の部品があるときだけ）。
    /// </summary>
    private string HelpTextOf(int index)
    {
        var help = _pages[index].Help;
        if (index != _radioPage) return help;
        var credits = VoiceCredits.Parse(_server.TrainRadio?.VoiceCredit);
        return credits.Length == 0 ? help : help + "\n\n" + VoiceCredits.HelpLine(credits);
    }


    private async Task ToggleProtectionRadioAsync()
    {
        if (_closing || _radioToggling || !_server.IsJoined || _role == CrewRole.Rider) return; // 添乗は防護無線を扱わない
        _radioToggling = true;
        try
        {
            // 押した時点の位置を一緒に送る。解除は、ゲームから外れていてもできる
            var game = _game.Latest;
            var report = CreateReport(game, _game.IsConnected, EffectiveTrainNumber(game));
            if (!await _server.ToggleProtectionRadioAsync(report))
            {
                KeyBeep.Error();
                ShowMessage("防護無線を発報できませんでした（運転画面で、路線の上にいるときに押してください）");
            }
        }
        finally
        {
            _radioToggling = false;
        }
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closing)
        {
            // async void なので、どこかで例外が出ても残りの片づけを続け、最後に必ず閉じる（途中で止まると窓が閉じられなくなる）
            void Step(string what, Action action)
            {
                try { action(); }
                catch (Exception ex) { Program.LogError("終了: " + what, ex); }
            }

            async Task StepAsync(string what, Func<Task> action)
            {
                try { await action(); }
                catch (Exception ex) { Program.LogError("終了: " + what, ex); }
            }

            e.Cancel = true;
            _closing = true;
            Step("窓・音", () =>
            {
                _backButton.Enabled = _connectButton.Enabled = false;
                _radioAudioTimer.Stop();
                _tabletForm?.Close(); // 乗務タブレットの窓も閉じる（位置と大きさを覚える）
                _closingClock = true;
                _clockForm?.Close(); // ロープレ時計も閉じる（位置と大きさを覚え、開いていたことも覚えたまま）
                _radioAudio?.Update(false);
            });
            Step("列車無線", () => _voiceConsole?.Shutdown());
            Step("内線電話", () => _extPhone?.Shutdown());
            Step("放送装置", () =>
            {
                _onboardTimer.Stop();
                CloseOnboardPopup();
                _onboardAudio?.Dispose();
            });
            Step("申し込みの窓", () =>
            {
                foreach (var f in _requestForms.Values.ToList()) f.CloseSilently(); // 届いていた申し込みの窓も閉じる
                _requestForms.Clear();
            });
            Step("通信状況", () =>
            {
                _linkForm?.Close();
                _link.Dispose();
            });
            // 作動させた特発・進路・信号・他列車の表示を戻してから閉じる
            _timer.Stop();
            _config.TrainNumber = _confirmedTrain;
            _config.Save();
            await StepAsync("サーバー", () => _server.StopAsync());
            await StepAsync("ほかの列車の進路", () => _otherRoutes.ClearAllAsync(_game));
            if (_crewPanel != null) await StepAsync("乗務", () => _crewPanel.StopAsync());
            Step("乗務", () => _crewPanel?.Shutdown());
            await StepAsync("ゲームの設定", LeaveGameModesAsync);
            // ワンマンの強制も外す（このソフトを使わずに遊ぶときは、ゲームの設定どおりに）
            if (_onemanApplied && _game.IsConnected)
                await StepAsync("ワンマン", () => SendOnemanAsync(false));
            Step("ゲーム", () => _game.Stop());
            // モードを選ぶ画面に戻ったあとも音や窓が残らないように、ここで捨てる
            Step("後片づけ", () =>
            {
                _radioAudio?.Dispose();
                _radioAudio = null;
                _voiceConsole?.Dispose();
                _extPhone?.Dispose();
                _timer.Dispose();
                _radioAudioTimer.Dispose();
            });
            Close();
            return;
        }

        base.OnFormClosing(e);
    }
}
