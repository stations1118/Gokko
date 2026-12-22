using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Gokko.Client;

/// <summary>
/// 新しいモニター（試作）。埋め込んだ monitor.html を WebView2 で仮のホストから開き、ウィンドウの中身全体に重ねる。
/// ・出すのは、［画面設定］が入で、移した画面（<see cref="MonitorScreen"/>）を開いているとき。
///   それ以外と、WebView2 が使えないときは、下にある今の画面がそのまま出る。画面の切り替えは <see cref="ShowPage"/> が正
/// ・ポップ（説明・特発・列車番号確認）は、下の部品の出し入れが正で、ページの中にも重ねて描く
/// ・状態は MainForm.WebMonitor.State.cs で JSON にして送り（変わったときだけ）、
///   操作は MainForm.WebMonitor.Commands.cs で受ける
/// </summary>
public sealed partial class MainForm
{
    // ページと、ページが読むファイル（exe に埋め込んだもの）を返す仮のホスト。.invalid はどこにも解決されない名前
    private const string MonitorOrigin = "https://monitor.gokko.invalid";
    private const string MonitorPageUrl = MonitorOrigin + "/monitor.html";

    // 返すのはこの表にあるファイルだけ（パスは、サーバーの wwwroot と同じ相対パス）
    private static readonly Dictionary<string, string> MonitorFiles = new()
    {
        ["monitor.html"] = "text/html; charset=utf-8",
        ["fonts/DotGothic16-Regular.ttf"] = "font/ttf",
        ["fonts/OFL.txt"] = "text/plain; charset=utf-8"
    };

    private WebView2? _monitorWeb;
    private bool _monitorWebReady, _monitorWebFailed;
    private string _monitorSent = "";
    private float? _previewSpeed; // 見本の画像だけ、見本の速度を入れる

    /// <summary>新しいモニターで表示する設定で、使えないと分かっていない。</summary>
    private bool UseWebMonitor => _config.NewMonitor && !_monitorWebFailed;

    /// <summary>いまの画面の、ページでの名前。まだ移していない画面は null。</summary>
    private string? MonitorScreen()
    {
        var i = _pageIndex;
        if (i < 0) return null;
        return i == _driverPage ? "driver"
            : i == _conductorPage ? "conductor"
            : i == _acPage ? "ac"
            : i == _menuPage ? "menu"
            : i == _statePage ? "state"
            : i == _routePage ? "route"
            : i == _doorPage ? "door"
            : i == _trainPage ? "train"
            : i == _dispPage ? "disp"
            : i == _commPage ? "comm"
            : i == _broadcastPage ? "broadcast"
            : i == _radioPage ? "radio"
            : i == _settingsPage ? "settings"
            : i == _screenPage ? "screen"
            : i == _pairPage ? "pair"
            : i == _detailPage && _detailKind.Length > 0 ? _detailKind
            : null;
    }

    private void SetupWebMonitor()
    {
        // ポップを出したら、下の画面で押しているものと選びかけは取り消し、ページにもすぐ反映する
        foreach (var popup in new[] { _helpPopup, _incidentPopup, _numberCheckPopup })
            popup.VisibleChanged += (_, _) =>
            {
                if (popup.Visible) ReleaseMonitorKeys();
                UpdateWebMonitor();
            };
        ClientSizeChanged += (_, _) =>
        {
            if (_monitorWeb != null) _monitorWeb.Bounds = ClientRectangle;
            // 最小化している間に入・切が変わった分は、元の大きさに戻ったあとでそろえる
            if (_aspectShape != UseWebMonitor && WindowState == FormWindowState.Normal && IsHandleCreated) BeginInvoke(SyncWindowShape);
        };
        Deactivate += (_, _) => ReleaseMonitorKeys(); // ほかのウィンドウに移ったら、押しているものを離す
        // 列番の入力（キーボードでも打てる）は、打つたびに反映する
        void TrainInputChanged() { if (_pageIndex == _trainPage) UpdateWebMonitor(); }
        _trainBox.TextChanged += (_, _) => TrainInputChanged();
        // 入力位置の線も、動かしたとき・入力できなくなったときにすぐ反映する
        _trainBox.KeyUp += (_, _) => TrainInputChanged();
        _trainBox.GotFocus += (_, _) => TrainInputChanged();
        _trainBox.LostFocus += (_, _) => TrainInputChanged();
        SetupMonitorDevices();
    }

    private void UpdateWebMonitor(Snapshot? snap = null)
    {
        SyncWindowShape();
        var want = !_closing && UseWebMonitor && MonitorScreen() != null;
        if (want && _monitorWeb == null) CreateMonitorWeb();
        if (_monitorWeb is not { } web) return;
        var show = want && _monitorWebReady;
        if (show)
        {
            // 接続設定の合言葉はページの入力欄で受ける。下の隠れた入力欄にフォーカスを残さない（打った文字が入らないように）
            if (_passwordBox.Focused) ActiveControl = null;
            SendMonitor(snap ?? BuildSnapshot());
        }
        if (web.Visible == show) return;
        if (!show)
        {
            ReleaseMonitorKeys();
            if (web.ContainsFocus) ActiveControl = null;
        }

        web.Visible = show;
        if (show) web.BringToFront();
    }

    /// <summary>モニターで押しているものを離し、ページの押下と選択も取り消す。</summary>
    private void ReleaseMonitorKeys()
    {
        _crewPanel?.ReleaseMonitorHeld();
        if (!_monitorWebReady || _monitorWeb is not { IsDisposed: false } web) return;
        try
        {
            web.CoreWebView2?.PostWebMessageAsJson("""{"type":"reset"}""");
        }
        catch (InvalidOperationException)
        {
            // 終了の途中・異常終了のあとは送れない（押下は上で離してある）
        }
    }

    private void CreateMonitorWeb()
    {
        if (!TabletForm.Available)
        {
            FailMonitorWeb();
            return;
        }

        _monitorWeb = new WebView2 { Visible = false, TabStop = false, DefaultBackgroundColor = Color.Black, Bounds = ClientRectangle };
        Controls.Add(_monitorWeb);
        _ = StartMonitorWebAsync(_monitorWeb);
    }

    private async Task StartMonitorWebAsync(WebView2 web)
    {
        try
        {
            foreach (var name in MonitorFiles.Keys)
                if (typeof(MainForm).Assembly.GetManifestResourceInfo(name) == null)
                    throw new InvalidOperationException($"{name} が埋め込まれていません");
            var env = await TabletForm.CreateEnvironmentAsync();
            _ = web.Handle; // 隠したまま用意する
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2;
            var s = core.Settings;
            s.AreDevToolsEnabled = false;
            s.IsStatusBarEnabled = false;
            s.AreDefaultContextMenusEnabled = false;
            s.IsZoomControlEnabled = false;
            s.IsPinchZoomEnabled = false;
            s.IsSwipeNavigationEnabled = false;
            s.AreBrowserAcceleratorKeysEnabled = false; // F5 などでページが再読み込みされないように
            // 要求はすべてここで受ける。埋め込んだファイルのほかは 403 で、ネットワークには接続しない
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) => e.Response = MonitorResponse(env, e.Request.Uri);
            var opened = false;
            core.NavigationStarting += (_, e) => { e.Cancel = opened || e.Uri != MonitorPageUrl; opened = true; }; // 埋め込んだページのほかへは遷移しない
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.NavigationCompleted += (_, e) =>
            {
                if (_monitorWebReady) return; // 止めた遷移の完了
                if (!e.IsSuccess)
                {
                    FailMonitorWeb();
                    return;
                }

                _monitorWebReady = true;
                _monitorSent = "";
                SendMonitor(BuildSnapshot()); // 隠れていても1回は送る
                UpdateWebMonitor();
            };
            // GPU などの補助プロセスの異常終了は WebView2 が自動で復旧するので、表示できなくなるものだけを見る
            core.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                    BeginInvoke(FailMonitorWeb);
            };
            // ウィンドウの移動やメニューは、この通知の処理を抜けてから行う
            core.WebMessageReceived += (_, e) =>
            {
                if (!e.Source.StartsWith(MonitorOrigin + "/", StringComparison.Ordinal)) return;
                var json = e.WebMessageAsJson;
                BeginInvoke(() => OnMonitorMessage(json));
            };
            core.Navigate(MonitorPageUrl);
        }
        catch (Exception ex)
        {
            Program.LogError("新しいモニター", ex);
            FailMonitorWeb();
        }
    }

    private static CoreWebView2WebResourceResponse MonitorResponse(CoreWebView2Environment env, string url)
    {
        if (url.StartsWith(MonitorOrigin + "/", StringComparison.Ordinal)
            && url[(MonitorOrigin.Length + 1)..] is var name && MonitorFiles.TryGetValue(name, out var type)
            && typeof(MainForm).Assembly.GetManifestResourceStream(name) is { } stream)
            return env.CreateWebResourceResponse(stream, 200, "OK", "Content-Type: " + type);
        return env.CreateWebResourceResponse(null, 403, "Forbidden", "");
    }

    /// <summary>使えなくなったら、今の画面に戻す（起動し直すまで使わない）。</summary>
    private void FailMonitorWeb()
    {
        _monitorWebFailed = true;
        _crewPanel?.ReleaseMonitorHeld();
        _monitorWebReady = false;
        if (IsDisposed) return;
        UpdateWebMonitor();
        if (_pageIndex >= 0 && _pageIndex == _doorPage) EnsureDoorWeb(); // ドア操作は、今の画面のページを開く
    }

    private void SendMonitor(Snapshot snap)
    {
        if (_monitorWeb?.CoreWebView2 is not { } core) return;
        var json = MonitorJson(snap);
        if (json == _monitorSent) return;
        core.PostWebMessageAsJson(json);
        _monitorSent = json;
    }
}
