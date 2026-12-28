using System.Drawing.Drawing2D;

namespace Gokko.Client;

/// <summary>
/// 駅係員の携帯無線機の絵と操作。［送信］（絵の下の帯か、本体の左の側面）は押している間だけ。△▽は音量、［📖］のあとの△▽はチャンネル
/// （もう一度📖か、数秒操作がなければ音量に戻る）。
/// </summary>
internal sealed class TransceiverPanel : Control
{
    private const int ChannelModeMs = 5000, VolumeShownMs = 1500, VolumeSteps = 10;

    // 絵（377×976）を縮めて出す。押せる所と画面の位置は、もとの絵の座標。Base の定数は拡大率 100% の大きさで、実際はこの部品の大きさに合わせる
    private const float ImageWidth = 377, ImageHeight = 976;
    private const int BaseWidth = 216, BasePictureHeight = 560, BaseTalkTop = 566, BaseHeight = 606;
    private static readonly RectangleF UpKey = new(137, 597, 108, 60), BookKey = new(137, 694, 108, 60), DownKey = new(137, 790, 108, 60);
    private static readonly RectangleF SideKey = new(0, 340, 55, 250), ChannelArea = new(108, 318, 164, 36), BusyArea = new(140, 297, 70, 22);

    private readonly Bitmap _wait = StationAssets.Image("transceiver_wait"), _speak = StationAssets.Image("transceiver_speak"),
        _listen = StationAssets.Image("transceiver_listen");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 250 };
    private long _channelModeAt, _volumeShownAt;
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

    private float PictureHeight => Height * (float)BasePictureHeight / BaseHeight;

    private Rectangle TalkKey => Rectangle.FromLTRB(0, (int)Math.Round(Height * (double)BaseTalkTop / BaseHeight), Width, Height);

    private bool ChannelMode => _channelModeAt != 0 && Environment.TickCount64 - _channelModeAt < ChannelModeMs;

    public TransceiverPanel()
    {
        Size = new Size(BaseWidth, BaseHeight);
        DoubleBuffered = ResizeRedraw = true;
        TabStop = false;
        AccessibleName = "トランシーバー";
        _timer.Tick += (_, _) =>
        {
            var redraw = false;
            if (_channelModeAt != 0 && !ChannelMode) { _channelModeAt = 0; redraw = true; }
            if (_volumeShownAt != 0 && Environment.TickCount64 - _volumeShownAt >= VolumeShownMs) { _volumeShownAt = 0; redraw = true; }
            if (redraw || ChannelMode) Invalidate(); // チャンネルを変えている間は点滅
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
            _volumeShownAt = Environment.TickCount64;
            VolumeChanged?.Invoke(Volume);
        }

        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Enabled || e.Button != MouseButtons.Left) return;
        var p = ToImage(e.Location);
        if (IsTalkKey(e.Location)) { _talkByMouse = true; Talk?.Invoke(true); }
        else if (UpKey.Contains(p)) Step(1);
        else if (DownKey.Contains(p)) Step(-1);
        else if (BookKey.Contains(p)) PressBook();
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
        var p = ToImage(e.Location);
        Cursor = IsTalkKey(e.Location) || UpKey.Contains(p) || DownKey.Contains(p) || BookKey.Contains(p) ? Cursors.Hand : Cursors.Default;
    }

    private PointF ToImage(Point p) => new(p.X * ImageWidth / Width, p.Y * ImageHeight / PictureHeight);

    private bool IsTalkKey(Point p) => TalkKey.Contains(p) || SideKey.Contains(ToImage(p));

    private RectangleF ToScreen(RectangleF r) => new(r.X * Width / ImageWidth, r.Y * PictureHeight / ImageHeight,
        r.Width * Width / ImageWidth, r.Height * PictureHeight / ImageHeight);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _wait.Dispose();
            _speak.Dispose();
            _listen.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality; // 縮めたときに、絵の端がずれたり薄くなったりしないように
        g.DrawImage(_sending ? _speak : _receiving ? _listen : _wait, new RectangleF(0, 0, Width, PictureHeight));

        using var center = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
        using var ink = new SolidBrush(Color.FromArgb(29, 42, 32));
        // 文字は絵に対する大きさで決める（Windows の表示スケールで、文字だけ大きくならないように）
        var scale = Height / (float)BaseHeight;
        using var font = new Font("Yu Gothic UI", 12f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var small = new Font("Yu Gothic UI", 9.33f * scale, GraphicsUnit.Pixel);

        var line = ToScreen(ChannelArea);
        if (_volumeShownAt != 0) g.DrawString($"音量 {_volume}", font, ink, line, center);
        // チャンネルを変えている間は点滅（押した直後は出す）
        else if (!ChannelMode || (Environment.TickCount64 - _channelModeAt) % 500 < 250) g.DrawString($"デジタル {_channel:00}", font, ink, line, center);
        if (_busy && !_sending) g.DrawString("使用中", small, ink, ToScreen(BusyArea), center);

        using (var fill = new SolidBrush(_sending ? Color.FromArgb(214, 70, 50) : Color.FromArgb(232, 126, 40))) g.FillRectangle(fill, TalkKey);
        using var white = new SolidBrush(Color.White);
        g.DrawString("送信（押している間）", font, white, TalkKey, center);

        if (!Enabled)
            using (var veil = new SolidBrush(Color.FromArgb(120, 246, 247, 249))) g.FillRectangle(veil, ClientRectangle);
    }
}
