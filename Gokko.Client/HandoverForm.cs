using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 駅での交代の小さなウィンドウ（交代ボタン・追従を終えるボタン）。ゲームを操作していても見えるよう最前面に出し、フォーカスは取らない。
/// </summary>
internal sealed class HandoverForm : Form
{
    private static readonly Color Back = Color.FromArgb(0x1f, 0x26, 0x33);
    private static readonly Color Accent = Color.FromArgb(0x2f, 0x81, 0xf7);
    private static readonly Color Muted = Color.FromArgb(0x3a, 0x44, 0x55);

    private readonly Label _title = new() { AutoSize = true, MaximumSize = new Size(340, 0), Margin = new Padding(0, 0, 0, 6) };
    private readonly Label _detail = new() { AutoSize = true, MaximumSize = new Size(340, 0), Margin = new Padding(0, 0, 0, 12), ForeColor = Color.FromArgb(0xb8, 0xc2, 0xd0) };
    private readonly Button _button = new()
    {
        AutoSize = true, MinimumSize = new Size(140, 40), FlatStyle = FlatStyle.Flat, ForeColor = Color.White, Cursor = Cursors.Hand, Anchor = AnchorStyles.Right, Margin = Padding.Empty
    };
    private HandoverState? _state;

    /// <summary>交代ボタン（true で押す、false で取り消す）。</summary>
    public event Action<bool>? Pressed;

    public event Action? EndFollow;

    protected override bool ShowWithoutActivation => true;

    public HandoverForm()
    {
        Text = "乗務員の交代";
        TopMost = true;
        ShowInTaskbar = true;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Back;
        ForeColor = Color.FromArgb(0xec, 0xf0, 0xf6);
        Font = new Font("Yu Gothic UI", 10.5f);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(18, 14, 18, 14);
        _title.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _button.FlatAppearance.BorderSize = 0;
        _button.Click += (_, _) =>
        {
            if (_state is { FollowTrain: not null }) EndFollow?.Invoke();
            else if (_state != null) Pressed?.Invoke(!_state.Pressed);
        };
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, MinimumSize = new Size(340, 0) };
        layout.Controls.Add(_title);
        layout.Controls.Add(_detail);
        layout.Controls.Add(_button);
        Controls.Add(layout);
    }

    /// <summary>× では閉じずに最小化する（交代ボタン・追従を終えるボタンを、出し直せるように）。</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            WindowState = FormWindowState.Minimized;
        }
        base.OnFormClosing(e);
    }

    /// <summary>このウィンドウで扱うものがあるか。</summary>
    public static bool Has(HandoverState? h) => h is { Partner.Length: > 0 } or { FollowTrain.Length: > 0 };

    public void ShowState(HandoverState h)
    {
        if ((_state?.FollowTrain != null) != (h.FollowTrain != null)) WindowState = FormWindowState.Normal; // 交代した
        _state = h;
        if (h.FollowTrain is { } train)
        {
            Set(_title, $"列番 {train} に追従しています");
            Set(_detail, "交代した運転士の操作に合わせて、自分のゲームの列車を動かしています。シナリオを終えると追従も終わります。");
            Set(_button, "追従を終える");
            _button.BackColor = Muted;
            return;
        }

        Set(_title, $"交代の相手: {h.Partner}");
        Set(_detail, h is { Pressed: true, PartnerPressed: true } ? h.Blocked.Length > 0 ? h.Blocked : "交代しています…"
            : h.Pressed ? "相手が交代ボタンを押すのを待っています"
            : (h.PartnerPressed ? "相手は交代ボタンを押しました。" : "双方が押すと交代します。") + h.Blocked);
        Set(_button, h.Pressed ? "取り消す" : "交代する");
        _button.BackColor = h.Pressed ? Muted : Accent;
    }

    private static void Set(Control c, string text)
    {
        if (c.Text != text) c.Text = text;
    }

    /// <summary>開発用: 状態ごとの見本を縦に並べて PNG に保存する。</summary>
    internal static void SavePreview(string path)
    {
        var shots = new List<Bitmap>();
        foreach (var h in new HandoverState[]
                 {
                     new() { Partner = "運転士　山田", Blocked = "列車が停車すると交代できます" }, new() { Partner = "運転士　山田", PartnerPressed = true },
                     new() { Partner = "運転士　山田", Pressed = true }, new() { FollowTrain = "1284C" }
                 })
        {
            using var f = new HandoverForm();
            f.ShowState(h);
            f.Show();
            Application.DoEvents();
            var bmp = new Bitmap(f.Width, f.Height);
            f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
            shots.Add(bmp);
        }

        using var all = new Bitmap(shots.Max(b => b.Width), shots.Sum(b => b.Height + 8));
        using (var g = Graphics.FromImage(all))
        {
            var y = 0;
            foreach (var b in shots)
            {
                g.DrawImage(b, 0, y);
                y += b.Height + 8;
                b.Dispose();
            }
        }

        all.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
}
