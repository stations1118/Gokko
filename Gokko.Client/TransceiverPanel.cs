using System.Drawing.Drawing2D;

namespace Gokko.Client;

/// <summary>
/// 駅係員の携帯無線機の絵と操作。［送信］は押している間だけ。△▽は音量、［📖］のあとの△▽はチャンネル
/// （もう一度📖か、数秒操作がなければ音量に戻る）。
/// </summary>
internal sealed class TransceiverPanel : Control
{
    private const int ChannelModeMs = 5000, VolumeSteps = 10;

    private static readonly Rectangle DownKey = new(22, 238, 42, 34), BookKey = new(69, 238, 42, 34), UpKey = new(116, 238, 42, 34);
    private static readonly Rectangle TalkKey = new(22, 282, 136, 50);

    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private long _channelModeAt;
    private bool _talkByMouse;
    private int _channel = 1, _volume = 5;
    private bool _sending, _receiving, _busy;

    /// <summary>［送信］を押した（true）・離した（false）。</summary>
    public event Action<bool>? Talk;

    public event Action<int>? ChannelChanged;

    /// <summary>音量（0〜1）が変わった。</summary>
    public event Action<float>? VolumeChanged;

    public int Channel
    {
        get => _channel;
        set { if (_channel == value) return; _channel = value; Invalidate(); }
    }

    /// <summary>受話音量（0〜1）。</summary>
    /// <summary>マウスで［送信］を押している。</summary>
    public bool MouseTalking => _talkByMouse;

    public float Volume
    {
        get => _volume / (float)VolumeSteps;
        set { _volume = (int)Math.Round(Math.Clamp(value, 0, 1) * VolumeSteps); Invalidate(); }
    }

    private bool ChannelMode => _channelModeAt != 0 && Environment.TickCount64 - _channelModeAt < ChannelModeMs;

    public TransceiverPanel()
    {
        Size = new Size(180, 420);
        DoubleBuffered = true;
        TabStop = false;
        AccessibleName = "トランシーバー";
        _timer.Tick += (_, _) =>
        {
            if (_channelModeAt == 0 || ChannelMode) return;
            _channelModeAt = 0;
            Invalidate();
        };
        _timer.Start();
    }

    /// <summary>送信・受信・使用中のランプ。</summary>
    public void SetLamps(bool sending, bool receiving, bool busy)
    {
        if ((_sending, _receiving, _busy) == (sending, receiving, busy)) return;
        (_sending, _receiving, _busy) = (sending, receiving, busy);
        Invalidate();
    }

    public void PressBook()
    {
        if (!Enabled) return;
        _channelModeAt = ChannelMode ? 0 : Environment.TickCount64;
        Invalidate();
    }

    /// <summary>△（+1）・▽（-1）。</summary>
    public void Step(int delta)
    {
        if (!Enabled) return;
        if (ChannelMode)
        {
            _channelModeAt = Environment.TickCount64;
            _channel = (_channel - 1 + delta + 76) % 76 + 1;
            ChannelChanged?.Invoke(_channel);
        }
        else
        {
            _volume = Math.Clamp(_volume + delta, 0, VolumeSteps);
            VolumeChanged?.Invoke(Volume);
        }

        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled || e.Button != MouseButtons.Left) return;
        if (TalkKey.Contains(e.Location)) { _talkByMouse = true; Talk?.Invoke(true); }
        else if (UpKey.Contains(e.Location)) Step(1);
        else if (DownKey.Contains(e.Location)) Step(-1);
        else if (BookKey.Contains(e.Location)) PressBook();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) ReleaseMouse();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        ReleaseMouse(); // 押したまま別のウィンドウへ移っても、送りっぱなしにしない
    }

    private void ReleaseMouse()
    {
        if (!_talkByMouse) return;
        _talkByMouse = false;
        Talk?.Invoke(false);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor = TalkKey.Contains(e.Location) || UpKey.Contains(e.Location) || DownKey.Contains(e.Location) || BookKey.Contains(e.Location)
            ? Cursors.Hand : Cursors.Default;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }

    internal static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var body = new SolidBrush(Color.FromArgb(34, 36, 40));
        using var key = new SolidBrush(Color.FromArgb(62, 66, 73));
        using var edge = new Pen(Color.FromArgb(90, 95, 104));
        using var white = new SolidBrush(Color.White);
        using var ink = new SolidBrush(Color.FromArgb(24, 40, 52));
        using var font = new Font("Yu Gothic UI", 9f, FontStyle.Bold);
        using var big = new Font("Yu Gothic UI", 15f, FontStyle.Bold);
        using var small = new Font("Yu Gothic UI", 7.5f);
        using var symbol = new Font("Segoe UI Symbol", 11f); // 📖（游ゴシックにはない）

        void Shape(Rectangle r, int radius, Brush fill)
        {
            using var path = Rounded(r, radius);
            g.FillPath(fill, path);
            g.DrawPath(edge, path);
        }

        // アンテナ・つまみ・本体・側面の張り出し
        Shape(new Rectangle(34, 2, 18, 66), 8, body);
        Shape(new Rectangle(118, 30, 26, 36), 5, key);
        Shape(new Rectangle(4, 100, 12, 90), 4, key);
        Shape(new Rectangle(10, 56, 160, 360), 20, body);

        // 画面
        var lcd = new Rectangle(24, 74, 132, 96);
        using (var back = new SolidBrush(Color.FromArgb(188, 218, 232))) Shape(lcd, 4, back);
        g.DrawString($"デジタル {_channel:00}", big, ink, new Rectangle(lcd.X, lcd.Y + 14, lcd.Width, 36), center);
        if (ChannelMode)
        {
            g.DrawString("📖", symbol, ink, new Rectangle(lcd.X + 10, lcd.Y + 58, 26, 24), center);
            g.DrawString("チャンネル", font, ink, new Rectangle(lcd.X + 20, lcd.Y + 58, lcd.Width - 20, 24), center);
        }
        else
        {
            g.DrawString("音量", small, ink, lcd.X + 8, lcd.Y + 64);
            for (var i = 0; i < VolumeSteps; i++)
            {
                var bar = new Rectangle(lcd.X + 38 + i * 9, lcd.Y + 76 - (i + 4), 6, i + 4);
                if (i < _volume) g.FillRectangle(ink, bar);
                else g.DrawRectangle(Pens.SlateGray, bar);
            }
        }

        // ランプ
        void Lamp(int x, bool on, Color color, string text)
        {
            using var lamp = new SolidBrush(on ? color : Color.FromArgb(70, 74, 80));
            g.FillEllipse(lamp, x + 17, 180, 12, 12);
            g.DrawString(text, small, white, new Rectangle(x, 196, 46, 16), center);
        }

        Lamp(20, _sending, Color.FromArgb(240, 60, 50), "送信");
        Lamp(67, _receiving, Color.LimeGreen, "受信");
        Lamp(114, _busy, Color.Orange, "使用中");

        foreach (var (r, text) in new[] { (DownKey, "▽"), (BookKey, "📖"), (UpKey, "△") })
        {
            Shape(r, 6, key);
            g.DrawString(text, r == BookKey ? symbol : font, white, r, center);
        }

        using (var talk = new SolidBrush(_sending ? Color.FromArgb(214, 70, 50) : Color.FromArgb(232, 126, 40))) Shape(TalkKey, 10, talk);
        g.DrawString("送信（押している間）", font, white, TalkKey, center);

        // スピーカー
        using (var slot = new Pen(Color.FromArgb(14, 15, 17), 4) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            for (var y = 350; y <= 398; y += 12) g.DrawLine(slot, 46, y, 134, y);

        if (!Enabled)
            using (var veil = new SolidBrush(Color.FromArgb(120, 246, 247, 249))) g.FillRectangle(veil, ClientRectangle);
    }
}
