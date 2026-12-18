using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Gokko.Client;

/// <summary>
/// 乗務タブレット（サーバーの tablet.html など）を開く、クライアントの中のウィンドウ（WebView2）。2枚まで開ける（slot: 0・1）。
/// ・縁なし。端をつかんで大きさを変え、上の細い帯をつかんで動かす。✕ はなく、右クリックのメニューから閉じる
/// ・右クリックのメニュー: 最前面・再読み込み・拡大率（小さく・100%に戻す・大きく）・最小化・閉じる（ページの上でも出る）
/// ・枚ごとに、位置と大きさ・拡大率・最前面・最後に開いていたページを覚えておき、次に開くときも同じにする
/// ・WebView2 の閲覧データは2枚で同じ場所（ログインを共有する）
/// ・WebView2 の実行環境（Windows 10/11 の Edge の部品）がなければ、ふつうのブラウザで開く（呼ぶ側で）
/// </summary>
internal sealed class TabletForm : Form
{
    // 運転士の画面なので今風に
    private static readonly Color Bar = Color.FromArgb(0x26, 0x35, 0x4b);
    private static readonly Color Fore = Color.FromArgb(0xe8, 0xee, 0xf6);
    private const int Grip = 6; // 端の、大きさを変えられる幅（この幅は、ページを置かずにあけておく）

    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(0x1b, 0x25, 0x33) };
    private readonly Label _title = new() { AutoSize = false, Dock = DockStyle.Fill, ForeColor = Fore, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true, Padding = new Padding(6, 0, 0, 0) };
    private readonly Label _status = new() { AutoSize = true, Dock = DockStyle.Right, ForeColor = Color.FromArgb(0xf0, 0xb4, 0x6c), TextAlign = ContentAlignment.MiddleRight };
    private readonly ContextMenuStrip _menu = new();
    private readonly ToolStripMenuItem _topMostItem = new("最前面に表示") { CheckOnClick = true };
    private readonly ToolStripMenuItem _zoomItem = new("拡大率 100%");
    private readonly ClientConfig _config;
    private readonly int _slot;
    private readonly string _defaultTitle;
    private string _url;
    private bool _ready;

    public TabletForm(ClientConfig config, string url, int slot = 0)
    {
        _config = config;
        _url = url;
        _slot = slot;
        _defaultTitle = $"乗務タブレット {slot + 1}";
        Text = _defaultTitle;
        FormBorderStyle = FormBorderStyle.None;
        Font = new Font("Yu Gothic UI", 9.5f);
        BackColor = Bar;
        Padding = new Padding(Grip);
        StartPosition = FormStartPosition.Manual;
        MinimumSize = new Size(120, 100);
        ShowInTaskbar = true;

        // 上の細い帯（つかんで動かす所。タイトルだけ出す）
        var bar = new Panel { Dock = DockStyle.Top, Height = 22, BackColor = Bar, Cursor = Cursors.SizeAll };
        _title.Text = _defaultTitle;
        bar.Controls.Add(_title);
        bar.Controls.Add(_status);
        bar.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) BorderlessWindow.BeginMove(this); };
        _title.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) BorderlessWindow.BeginMove(this); };
        _status.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) BorderlessWindow.BeginMove(this); };

        // 右クリックのメニュー
        _topMostItem.Checked = config.TabletTopMostOf(slot);
        _topMostItem.CheckedChanged += (_, _) =>
        {
            TopMost = _topMostItem.Checked;
            _config.SetTabletTopMost(_slot, _topMostItem.Checked);
            _config.Save();
        };
        var reload = new ToolStripMenuItem("再読み込み");
        reload.Click += (_, _) => { if (_ready) _web.CoreWebView2.Reload(); };
        var zoomOut = new ToolStripMenuItem("小さく（－）");
        var zoomReset = new ToolStripMenuItem("100% に戻す");
        var zoomIn = new ToolStripMenuItem("大きく（＋）");
        zoomOut.Click += (_, _) => SetZoom(_web.ZoomFactor - 0.1);
        zoomReset.Click += (_, _) => SetZoom(1.0);
        zoomIn.Click += (_, _) => SetZoom(_web.ZoomFactor + 0.1);
        _zoomItem.DropDownItems.AddRange([zoomOut, zoomReset, zoomIn]);
        var minimize = new ToolStripMenuItem("最小化");
        minimize.Click += (_, _) => WindowState = FormWindowState.Minimized;
        var close = new ToolStripMenuItem("閉じる");
        close.Click += (_, _) => Close();
        _menu.Items.AddRange([_topMostItem, reload, _zoomItem, new ToolStripSeparator(), minimize, close]);
        ContextMenuStrip = _menu;
        bar.ContextMenuStrip = _menu;
        _title.ContextMenuStrip = _menu;
        _status.ContextMenuStrip = _menu;

        _web.ZoomFactorChanged += (_, _) => ShowZoom();
        Controls.Add(_web);
        Controls.Add(bar);
        TopMost = config.TabletTopMostOf(slot);

        // 位置と大きさ（なければ、1枚目は画面の右の半分ほど、2枚目は左の半分ほど）
        var b = config.TabletBoundsOf(slot).Split(',');
        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        var width = Math.Min(900, screen.Width / 2);
        var r = b.Length == 4 && b.All(x => int.TryParse(x, out _))
            ? new Rectangle(int.Parse(b[0]), int.Parse(b[1]), int.Parse(b[2]), int.Parse(b[3]))
            : new Rectangle(slot == 0 ? screen.Right - width : screen.Left, screen.Top, width, screen.Height);
        // 画面の外（外したモニター）なら、見える所へ戻す
        if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r))) r.Location = new Point(screen.Left + 40 + slot * 40, screen.Top + 40);
        Bounds = r;

        Shown += async (_, _) => await StartAsync();
        FormClosing += (_, _) => SaveBounds();
    }

    /// <summary>WebView2 を用意する（使えなければ false を返し、呼ぶ側がふつうのブラウザで開く）。</summary>
    public static bool Available
    {
        get
        {
            try
            {
                return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// WebView2 の実行環境。閲覧データ（タブレットのログインなど）は %LOCALAPPDATA%\GokkoClient\WebView2 に置く（exe の隣に作らない）。
    /// 乗務タブレットの2枚と、メイン画面の「ドア操作」のページで、同じ場所を使う（ログインを共有する）。
    /// </summary>
    internal static Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), SandboxClient.ConfigFolder, "WebView2");
        return CoreWebView2Environment.CreateAsync(null, folder);
    }

    /// <summary>見本の画像用: ページの部品と、右クリックのメニュー。</summary>
    internal WebView2 Web => _web;
    internal ContextMenuStrip Menu => _menu;
    internal bool Ready => _ready;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        BorderlessWindow.RoundCorners(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        if (BorderlessWindow.TryHitTest(this, ref m, Grip)) return;
        base.WndProc(ref m);
    }

    /// <summary>WebView2 を用意して、最初のページを開く。見本の画像では、呼ぶ側が直接呼んで完了を待つ。</summary>
    internal Task StartAsync() => _start ??= StartCoreAsync();

    private Task? _start;

    private async Task StartCoreAsync()
    {
        try
        {
            var env = await CreateEnvironmentAsync();
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _web.CoreWebView2.Settings.IsStatusBarEnabled = false;
            // ページの上の右クリックは、ブラウザのメニューではなく、このウィンドウのメニューを出す
            _web.CoreWebView2.ContextMenuRequested += (_, e) =>
            {
                e.Handled = true;
                var at = new Point((int)e.Location.X, (int)e.Location.Y);
                BeginInvoke(() => _menu.Show(_web, at));
            };
            // タブレットの中のリンクで別のウィンドウを開こうとしたら、このウィンドウの中で開く
            _web.CoreWebView2.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                _web.CoreWebView2.Navigate(e.Uri);
            };
            _web.CoreWebView2.DocumentTitleChanged += (_, _) =>
            {
                var t = _web.CoreWebView2.DocumentTitle is { Length: > 0 } x ? x : _defaultTitle;
                Text = t;
                _title.Text = t;
            };
            _web.CoreWebView2.NavigationCompleted += (_, e) =>
            {
                _status.Text = e.IsSuccess ? "" : "開けませんでした（サーバーにつながっているか確かめてください）";
                if (e.IsSuccess) RememberPage();
            };
            _ready = true;
            SetZoom(_config.TabletZoomOf(_slot));
            _web.CoreWebView2.Navigate(_url);
        }
        catch (Exception)
        {
            _status.Text = "WebView2 を使えません。ふつうのブラウザで開いてください";
        }
    }

    /// <summary>いま開いているページを、最後に開いていたページとして覚える（合い札のある # から後ろは覚えない。http(s) のページだけ）。</summary>
    private void RememberPage()
    {
        try
        {
            if (!Uri.TryCreate(_web.CoreWebView2.Source, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
            var page = uri.GetLeftPart(UriPartial.Path) + uri.Query;
            if (_config.TabletLastUrlOf(_slot) == page) return;
            _config.SetTabletLastUrl(_slot, page);
            _config.Save();
        }
        catch
        {
            // 覚えられなくても動作には影響しない
        }
    }

    /// <summary>手前に出す（最小化していたら戻す）。</summary>
    public void BringUp()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    /// <summary>もう開いているウィンドウで、別の列番（URL）を開き直す。同じなら手前に出すだけ。</summary>
    public void Open(string url)
    {
        BringUp();
        if (url == _url) return;
        _url = url;
        if (_ready) _web.CoreWebView2.Navigate(url);
    }

    /// <summary>手前に出さずに、別の URL を開く（ログインした状態に切り替えるときなど）。まだ用意中なら、用意できたときに開く。</summary>
    public void Navigate(string url)
    {
        _url = url;
        if (_ready) _web.CoreWebView2.Navigate(url);
    }

    /// <summary>拡大率を変える（30%〜200%）。覚えておき、次に開くときも同じにする。</summary>
    private void SetZoom(double zoom)
    {
        zoom = Math.Round(Math.Clamp(zoom, 0.3, 2.0), 2);
        if (!_ready) return;
        if (Math.Abs(_web.ZoomFactor - zoom) > 0.001) _web.ZoomFactor = zoom; // 変わったら ZoomFactorChanged で表示と記憶を合わせる
        ShowZoom();
    }

    private void ShowZoom()
    {
        var z = Math.Round(_web.ZoomFactor, 2);
        _zoomItem.Text = $"拡大率 {Math.Round(z * 100)}%";
        if (Math.Abs(_config.TabletZoomOf(_slot) - z) < 0.001) return;
        _config.SetTabletZoom(_slot, z);
        _config.Save();
    }

    private void SaveBounds()
    {
        var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        _config.SetTabletBounds(_slot, $"{r.X},{r.Y},{r.Width},{r.Height}");
        _config.Save();
    }
}
