namespace Gokko.Client;

/// <summary>
/// 駅係員の非常停止ボタン・トランシーバーを1つずつ出す小さなウィンドウ。閉じるボタンでは隠すだけ。
/// 位置・最前面・開いていたかは、呼び出し側が設定に残す。
/// </summary>
internal sealed class StationDeviceForm : Form
{
    private bool _quiet;

    /// <summary>閉じるボタンで隠した。</summary>
    public event Action? HiddenByUser;

    /// <summary>移動した。</summary>
    public event Action<Point>? Moved;

    /// <summary>このウィンドウが前面のときに押した（true）・離した（false）キー。押したのを扱ったら true を返す。</summary>
    public Func<Keys, bool, bool>? KeyInput;

    public StationDeviceForm(string title, Control content, bool topMost, Action<bool> topMostChanged)
    {
        Text = title;
        Font = new Font("Yu Gothic UI", 10f);
        BackColor = Color.FromArgb(246, 247, 249);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        MinimumSize = new Size(240, 0); // 題が切れない幅
        KeyPreview = true;
        TopMost = topMost;

        var pin = new CheckBox { Text = "最前面に固定", AutoSize = true, Checked = topMost, Margin = new Padding(0, 0, 0, 6) };
        pin.CheckedChanged += (_, _) =>
        {
            TopMost = pin.Checked;
            topMostChanged(pin.Checked);
        };
        var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(10) };
        panel.Controls.Add(pin);
        panel.Controls.Add(content);
        Controls.Add(panel);
        KeyUp += (_, e) => KeyInput?.Invoke(e.KeyCode, false);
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
