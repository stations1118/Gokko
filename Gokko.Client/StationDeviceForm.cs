namespace Gokko.Client;

/// <summary>
/// 駅係員の非常停止ボタン・トランシーバーを1つずつ出す小さなウィンドウ。閉じるボタンでは隠すだけ。
/// 大きさは、端をつかむか右クリックのメニューの拡大率で変える。絵の縦横比は保ち、画面の作業領域に収まる大きさまで。
/// 位置・拡大率・最前面・開いていたかは、呼び出し側が設定に残す。
/// </summary>
internal sealed class StationDeviceForm : Form
{
    private readonly FlowLayoutPanel _panel;
    private readonly Control _picture;
    private readonly Size _pictureSize; // 拡大率 100% の絵の大きさ
    private readonly Padding _pictureMargin;
    private readonly ToolStripMenuItem _zoomItem = new();
    private double _zoom, _shownZoom = 1; // 選んだ拡大率と、画面に収めた実際の拡大率
    private bool _quiet, _loaded, _fitting, _sizing;
    private Point? _dragFrom;
    private double _dragZoom, _zoomBeforeDrag;
    private Size _sizeBeforeDrag;

    /// <summary>閉じるボタンで隠した。</summary>
    public event Action? HiddenByUser;

    /// <summary>移動した。</summary>
    public event Action<Point>? Moved;

    /// <summary>右クリックのメニューを開く（開いている間は、キーを離したことが届かない）。</summary>
    public event Action? MenuOpening;

    /// <summary>拡大率を変えた。</summary>
    public event Action<double>? ZoomChanged;

    /// <summary>このウィンドウが前面のときに押した（true）・離した（false）キー。押したのを扱ったら true を返す。</summary>
    public Func<Keys, bool, bool>? KeyInput;

    public StationDeviceForm(string title, Control content, Control picture, double zoom, bool topMost, Action<bool> topMostChanged)
    {
        Text = title;
        Font = new Font("Yu Gothic UI", 10f);
        BackColor = Color.FromArgb(246, 247, 249);
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        _picture = picture;
        _pictureSize = picture.Size;
        _pictureMargin = picture.Margin;
        _zoom = zoom;
        KeyPreview = true;
        TopMost = topMost;

        var pin = new CheckBox { Text = "最前面に固定", AutoSize = true, Checked = topMost, Margin = new Padding(0, 0, 0, 6) };
        pin.CheckedChanged += (_, _) =>
        {
            TopMost = pin.Checked;
            topMostChanged(pin.Checked);
        };
        _panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(10) };
        _panel.Controls.Add(pin);
        _panel.Controls.Add(content);
        Controls.Add(_panel);
        _panel.SizeChanged += (_, _) => Fit(); // 発報中の一覧が増減したとき

        // 拡大率（本体・乗務タブレットの右クリックのメニューと同じ並び・言葉）
        var zoomOut = new ToolStripMenuItem("小さく（－）");
        var zoomReset = new ToolStripMenuItem("100% に戻す");
        var zoomIn = new ToolStripMenuItem("大きく（＋）");
        zoomOut.Click += (_, _) => SetZoom(Math.Round(_shownZoom - 0.1, 1));
        zoomReset.Click += (_, _) => SetZoom(1);
        zoomIn.Click += (_, _) => SetZoom(Math.Round(_shownZoom + 0.1, 1));
        _zoomItem.DropDownItems.AddRange([zoomOut, zoomReset, zoomIn]);
        ContextMenuStrip = new ContextMenuStrip();
        ContextMenuStrip.Items.Add(_zoomItem);
        ContextMenuStrip.Opening += (_, _) => MenuOpening?.Invoke();
        KeyUp += (_, e) => KeyInput?.Invoke(e.KeyCode, false);
    }

    private void SetZoom(double zoom)
    {
        _zoom = Limit(zoom);
        Fit(keepOnScreen: true);
        ZoomChanged?.Invoke(_zoom);
        if (WindowState == FormWindowState.Normal) Moved?.Invoke(Location);
    }

    /// <summary>ウィンドウの縁の分（ウィンドウとクライアント領域の差）。</summary>
    private Size Frame => SizeFromClientSize(Size.Empty);

    private double Limit(double zoom)
    {
        var other = new Size(Frame.Width + _panel.Padding.Horizontal + _pictureMargin.Horizontal, Frame.Height + _panel.PreferredSize.Height - _picture.Height);
        return StationDeviceSize.Limit(zoom, _pictureSize, other, Screen.FromControl(this).WorkingArea.Size);
    }

    /// <summary>絵を拡大率に合わせ、それが入るウィンドウの大きさを返す。</summary>
    private Size LayoutPicture()
    {
        _shownZoom = Limit(_zoom);
        _zoomItem.Text = $"拡大率 {Math.Round(_shownZoom * 100)}%";
        var width = LogicalToDeviceUnits(240) - Frame.Width; // 題が切れない幅
        var size = StationDeviceSize.Picture(_pictureSize, _shownZoom);
        var side = Math.Max(0, (width - _panel.Padding.Horizontal - size.Width) / 2); // 小さい絵は中央に置く
        _picture.Margin = new Padding(Math.Max(_pictureMargin.Left, side), _pictureMargin.Top, _pictureMargin.Right, _pictureMargin.Bottom);
        _picture.Size = size;
        var content = _panel.PreferredSize;
        return SizeFromClientSize(new Size(Math.Max(width, content.Width), content.Height));
    }

    /// <summary>ウィンドウを中身に合わせる。大きくなったときは、画面の外にはみ出さないように動かす。</summary>
    private void Fit(bool keepOnScreen = false)
    {
        if (!_loaded || _fitting || _sizing || WindowState != FormWindowState.Normal) return;
        _fitting = true;
        try
        {
            var size = LayoutPicture();
            keepOnScreen |= size.Height > Height;
            Size = size;
            if (!keepOnScreen) return;
            // 縁の見えない部分は、画面の外に出ていてよい（端にぴったり寄せた位置を動かさない）
            Location = StationDeviceSize.KeepInside(Bounds, Screen.FromControl(this).WorkingArea, Frame.Width / 2);
        }
        finally
        {
            _fitting = false;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        _loaded = true;
        Fit(keepOnScreen: true); // 前より狭い画面でも、押せる所が外に出ないように
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        Fit(); // 最小化から戻したとき・Windows が大きさを変えたとき
    }

    private const int WM_NCLBUTTONDOWN = 0xA1, WM_SIZING = 0x0214;

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCLBUTTONDOWN)
        {
            _dragFrom = Cursor.Position;
            base.WndProc(ref m); // 大きさを変え終わるまで戻らない
            _dragFrom = null;
            return;
        }

        if (m.Msg == WM_SIZING)
        {
            KeepPictureAspect(ref m);
            return;
        }

        base.WndProc(ref m);
    }

    /// <summary>端・角をつかんで大きさを変えている間、絵の縦横比を保つ。</summary>
    private void KeepPictureAspect(ref Message m)
    {
        if (!_sizing)
        {
            _sizing = true;
            _dragZoom = _shownZoom;
            _zoomBeforeDrag = _zoom;
            _sizeBeforeDrag = Size;
            _dragFrom ??= Cursor.Position; // キーボードで大きさを変えるとき
        }

        var edge = m.WParam.ToInt32();
        var (from, to) = (_dragFrom!.Value, Cursor.Position);
        _zoom = Limit(StationDeviceSize.Drag(_dragZoom, _pictureSize, edge, to.X - from.X, to.Y - from.Y));
        var r = StationDeviceSize.Anchor(Bounds, edge, LayoutPicture());
        System.Runtime.InteropServices.Marshal.Copy(new[] { r.Left, r.Top, r.Right, r.Bottom }, 0, m.LParam, 4);
        m.Result = 1;
    }

    /// <summary>出す。<paramref name="activate"/> が false なら、ほかのウィンドウの操作を奪わない。</summary>
    public void Open(bool activate)
    {
        _quiet = !activate;
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized)
        {
            if (activate) WindowState = FormWindowState.Normal;
            else ShowWindow(Handle, ShowNoActivate); // WindowState で戻すと、ゲームからフォーカスを奪う
        }

        if (activate) Activate();
    }

    private const int ShowNoActivate = 4; // SW_SHOWNOACTIVATE

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    protected override bool ShowWithoutActivation => _quiet;

    // 矢印キー・Enter・Tab も割り当てられるように、ダイアログのキーより先に拾う
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData) =>
        KeyInput?.Invoke(keyData & Keys.KeyCode, true) == true || base.ProcessCmdKey(ref msg, keyData);

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        var sized = _sizing && Size != _sizeBeforeDrag;
        if (_sizing && !sized) _zoom = _zoomBeforeDrag; // Esc で取り消すと、Windows が元の大きさに戻す
        _sizing = false;
        _dragFrom = null;
        Fit(keepOnScreen: sized); // 別のモニターへ移したときも、その画面に収める
        if (sized) ZoomChanged?.Invoke(_zoom);
        if (WindowState == FormWindowState.Normal) Moved?.Invoke(Location);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason != CloseReason.UserClosing) return;
        e.Cancel = true;
        Hide();
        HiddenByUser?.Invoke();
    }
}
