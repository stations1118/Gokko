using Gokko.Common;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Gokko.Client;

/// <summary>
/// ドア操作のページ（conductor.html を、運転士の画面だけの埋め込み表示で、クライアントの中に出す）と、［画面設定］のページ。
/// ・ドア操作: 運転士として乗っているときに使う。WebView2 で サーバーのアドレス/conductor.html?embed=1 を開く（ログインしたまま）。WebView2 がなければ「開けません」
/// ・自動の切り替え（［画面設定］の「停車でドア操作に切り替える」が入のとき）:
///   運転士の画面を出していて速度が 3km/h を下回ったらドア操作へ、ドア操作を出していて 5km/h を上回ったら運転士の画面へ。
///   ほかのページを手で開いているときは切り替えない
/// ・［画面設定］: 項目名＋入・切のキーの行を、表（ScreenSetting）から作る。行を足すときは、表に1行足すだけ
/// </summary>
public sealed partial class MainForm
{
    private const float DoorBelowKmh = 3f;  // これを下回ったらドア操作のページへ
    private const float DoorAboveKmh = 5f;  // これを上回ったら運転士のページへ

    private int _doorPage = -1, _screenPage = -1;
    private readonly Panel _doorHost = new() { BackColor = Mon.Screen };
    private readonly Label _doorMessage = new() { Dock = DockStyle.Top, Height = 0, ForeColor = Mon.Orange, TextAlign = ContentAlignment.MiddleCenter, Visible = false };
    private WebView2? _doorWeb;
    private bool _doorLoggedIn;
    private bool _doorAutoShowing; // 停車で自動に切り替えている最中（このときは、ほかの画面から車掌盤を取り戻さない）

    /// <summary>見本の画像用: ドア操作のページを読み終えたか。</summary>
    internal bool DoorNavigated;

    /// <summary>見本の画像用: ドア操作のページに、サーバーでなく見本の値のページ（ローカルの conductor.html）を出すときの URL。</summary>
    internal static string? PreviewDoorUrl;

    private Control BuildDoorPage()
    {
        _doorMessage.Font = Font;
        _doorHost.Controls.Add(_doorMessage);
        return _doorHost;
    }

    /// <summary>ドア操作のページを出すとき、ページ（WebView2）を用意して開く。ログインの状態が変わっていれば、開き直す。</summary>
    private void EnsureDoorWeb()
    {
        if (_doorWeb != null)
        {
            if (PreviewDoorUrl == null && _doorLoggedIn != (WebCrew != null)) NavigateDoor();
            else if (!_doorAutoShowing && _doorWeb.CoreWebView2 != null)
                _ = _doorWeb.CoreWebView2.ExecuteScriptAsync("window.gokkoReclaim && window.gokkoReclaim()"); // ほかの画面で開いて外されていたら、こちらで開き直す（手で開いたときだけ）
            return;
        }

        if (!TabletForm.Available)
        {
            ShowDoorMessage("開けません（WebView2 が見つかりません）");
            return;
        }

        _doorWeb = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x0e, 0x21, 0x47) };
        _doorHost.Controls.Add(_doorWeb);
        _doorWeb.BringToFront();
        _ = StartDoorAsync(_doorWeb);
    }

    private async Task StartDoorAsync(WebView2 web)
    {
        try
        {
            var env = await TabletForm.CreateEnvironmentAsync();
            await web.EnsureCoreWebView2Async(env);
            var s = web.CoreWebView2.Settings;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            s.AreDefaultContextMenusEnabled = false;
            s.IsZoomControlEnabled = false;
            web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
            web.ZoomFactor = Zoom; // 本体の拡大率に合わせる
            web.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess) { HideDoorMessage(); DoorNavigated = true; }
                else ShowDoorMessage("開けません（サーバーにつながっているか確かめてください）");
            };
            NavigateDoor();
        }
        catch (Exception)
        {
            ShowDoorMessage("開けません（WebView2 を使えません）");
        }
    }

    private void NavigateDoor()
    {
        if (_doorWeb?.CoreWebView2 == null) return;
        _doorLoggedIn = WebCrew != null;
        _doorWeb.CoreWebView2.Navigate(PreviewDoorUrl ?? CrewApi.ConductorUrl(WebCrew));
    }

    private void ShowDoorMessage(string text)
    {
        _doorMessage.Text = text;
        _doorMessage.Height = Font.Height + 10;
        _doorMessage.Visible = true;
    }

    private void HideDoorMessage()
    {
        _doorMessage.Visible = false;
        _doorMessage.Height = 0;
    }

    /// <summary>
    /// 停車でドア操作に切り替える（画面設定が入のとき）。運転士として乗っていて、運転士かドア操作のページを出しているときだけ。
    /// 速度は、ゲームから届いている自分の列車の速度。
    /// </summary>
    private void AutoSwitchDoorPage(GameState? game, bool gameConnected)
    {
        if (!_config.AutoDoorSwitch || _role != CrewRole.Driver || _crewPanel == null || _doorPage < 0 || _driverPage < 0) return;
        if (!gameConnected || game is not { InGame: true }) return;
        var speed = Math.Abs(game.Speed);
        if (_pageIndex == _driverPage && speed < DoorBelowKmh)
        {
            _doorAutoShowing = true;
            try { ShowPage(_doorPage); }
            finally { _doorAutoShowing = false; }
        }
        else if (_pageIndex == _doorPage && speed > DoorAboveKmh) ShowPage(_driverPage);
    }

    // =====================================================================================
    // 画面設定（項目名＋入・切のキー。行は ScreenSettings の表から作る）
    // =====================================================================================

    /// <summary>画面設定の1行（項目名・説明・今の値・変える）。</summary>
    private sealed record ScreenSetting(string Name, string Description, Func<bool> Get, Action<bool> Set);

    /// <summary>画面設定の表。項目を足すときは、ここに1行足す（画面は表から作る）。</summary>
    private IReadOnlyList<ScreenSetting> ScreenSettings =>
    [
        new("停車でドア操作に切り替える",
            "運転士のとき、速度が一定以下になったらドア操作の画面へ、走り出したら運転士の画面に自動で戻します。運転士かドア操作の画面を出しているときだけ切り替わります。",
            () => _config.AutoDoorSwitch,
            on => { _config.AutoDoorSwitch = on; _config.Save(); }),
        new("最前面に表示する",
            "このウィンドウを、ゲームやほかのウィンドウより常に手前に出します。",
            () => _config.MainTopMost,
            on => { _config.MainTopMost = on; _config.Save(); TopMost = on; }),
        new("新しいモニターで表示する（試作）",
            "運転士・車掌・進路・ドア操作などの画面を、車両のモニター風の新しい画面で表示します。切にすると今までの画面に戻ります。",
            () => _config.NewMonitor,
            on => { _config.NewMonitor = on; _config.Save(); UpdateWebMonitor(); })
    ];

    private const string ScreenSettingsHelp =
        "画面の動きに関する設定です。項目ごとに、右のキーで入・切を切り替えます（押すとすぐ保存します）。\n\n" +
        "停車でドア操作に切り替える: 運転士で乗っているとき、速度が一定以下になったらドア操作の画面を、走り出したら運転士の画面を出します。" +
        "運転士かドア操作の画面を出しているときだけ切り替わり、ほかの画面を開いているときは何もしません。\n\n" +
        "最前面に表示する: クライアントのウィンドウを、ゲームやほかのウィンドウより常に手前に出します。次に起動したときも同じです。\n\n" +
        "新しいモニターで表示する（試作）: 運転士・車掌・進路・ドア操作などの画面を、車両のモニター風の新しい画面にします。";

    private const string DoorHelp =
        "運転台のドアの扱いの画面です（運転士として乗っているときに使います）。閉・開を押すと点滅し、設定を押すと動きます（もう一度押すと取り消し）。\n\n" +
        "再開閉・乗降促進・ブザーは、押している間だけ動きます。\n\n" +
        "［画面設定］の「停車でドア操作に切り替える」を入れると、止まったときにこの画面へ、走り出したときに運転士の画面へ自動で切り替わります。";

    private readonly List<(ScreenSetting Setting, CheckBox Toggle)> _screenToggles = new(); // 車両モニターからも同じキーを切り替える

    private Control BuildScreenSettingsPage()
    {
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, Padding = new Padding(10, 6, 10, 6)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));
        var nameHeight = Font.Height + 8;
        var descHeight = Font.Height * 3 + 6;
        foreach (var setting in ScreenSettings)
        {
            var name = new Label
            {
                Text = setting.Name, Dock = DockStyle.Fill, TextAlign = ContentAlignment.BottomLeft, Font = new Font(Font.FontFamily, 12f), ForeColor = Mon.Text, Margin = Padding.Empty
            };
            var description = new Label
            {
                Text = setting.Description, Dock = DockStyle.Fill, TextAlign = ContentAlignment.TopLeft, Font = new Font(Font.FontFamily, 9f), ForeColor = Mon.Dim, Margin = new Padding(0, 0, 8, 0)
            };
            var toggle = new MonitorToggle { Dock = DockStyle.Fill, Margin = new Padding(4, 4, 0, 4), Font = new Font(Font.FontFamily, 13f, FontStyle.Bold) };
            toggle.Checked = setting.Get();
            void Paint()
            {
                toggle.Text = toggle.Checked ? "入" : "切";
                PaintLit(toggle);
            }

            Paint();
            toggle.CheckedChanged += (_, _) =>
            {
                Paint();
                setting.Set(toggle.Checked);
            };
            _screenToggles.Add((setting, toggle));
            var row = table.RowCount;
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, nameHeight));
            table.RowStyles.Add(new RowStyle(SizeType.Absolute, descHeight));
            table.RowCount += 2;
            table.Controls.Add(name, 0, row);
            table.Controls.Add(description, 0, row + 1);
            table.Controls.Add(toggle, 1, row);
            table.SetRowSpan(toggle, 2);
        }

        var main = new Panel { AutoScroll = true };
        main.Controls.Add(table);
        return Compose(main, KeyStrip(Row(MakeKey("戻る", () => ShowPage(_menuPage)))));
    }
}
