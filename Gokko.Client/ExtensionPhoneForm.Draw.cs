using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace Gokko.Client;

// 描き方・大きさ・マウス。画面に出すものを一覧（_scene）にして、前と変わったときだけ描き直す。座標はすべて画像の画素
public sealed partial class ExtensionPhoneForm
{
    private enum DrawKind { Image, Fill, Ellipse, Text }

    private enum Align { Left, Center, Right }

    private readonly record struct Draw(DrawKind Kind, RectangleF Rect, Color Color, string Text = "", float Size = 0, Align Align = Align.Left,
        bool Bold = false, bool Wrap = false, bool Vertical = false, float Radius = 0, float Scroll = 0);

    /// <summary>押せる所。同じ id が2か所にあってもよい（キーと、液晶の名前）。</summary>
    private readonly record struct Hit(string Id, RectangleF Rect, bool Round = false, string Tip = "");

    private List<Draw> _scene = new(), _building = new();
    private List<Hit> _hits = new(), _buildingHits = new();
    private Hit? _pressed;
    private readonly ToolTip _tip = new();
    private string _tipShown = "";

    /// <summary>画面に出すものを作り直し、変わっていれば描き直す。</summary>
    private void Rebuild()
    {
        if (IsDisposed) return;
        _building = new();
        _buildingHits = new();
        if (_keitai) BuildKeitai();
        else BuildDesk();
        if (_pressed is { } p) // 押しているキーは少し暗くする
        {
            if (p.Round) Disc(p.Rect, Color.FromArgb(55, 0, 0, 0));
            else Fill(p.Rect, Color.FromArgb(55, 0, 0, 0), 4);
        }

        _hits = _buildingHits;
        if (_building.SequenceEqual(_scene)) return;
        _scene = _building;
        Invalidate();
    }

    // ---- 一覧に足す ----

    private void Picture(string name) => _building.Add(new Draw(DrawKind.Image, _face.View, Color.Empty, name));

    private void Fill(RectangleF r, Color color, float radius = 0) => _building.Add(new Draw(DrawKind.Fill, r, color, Radius: radius));

    private void Disc(RectangleF r, Color color) => _building.Add(new Draw(DrawKind.Ellipse, r, color));

    private void Write(RectangleF r, string text, float size, Color color, Align align = Align.Left, bool bold = false, bool wrap = false, bool vertical = false)
    {
        if (text.Length > 0) _building.Add(new Draw(DrawKind.Text, r, color, text, size, align, bold, wrap, vertical));
    }

    // 選んでいる行の文字送り: 選んだ行と、選んだ時刻
    private string _scrollKey = "";
    private long _scrollStart;

    /// <summary>一覧で選んでいる行の文字。欄に入らなければ、1秒たってから横に送り、終わりまで見せたら初めに戻る。</summary>
    private void WriteSelected(RectangleF r, string text, float size, Color color)
    {
        var key = $"{_screen} {_place} {_index} {text}";
        if (key != _scrollKey)
        {
            _scrollKey = key;
            _scrollStart = Environment.TickCount64;
        }

        const float wait = 1f, hold = 1.5f, speed = 25f; // 秒・秒・画素/秒
        var over = Width1(text, size * Zoom) / Zoom + 2 - r.Width;
        var t = (Environment.TickCount64 - _scrollStart) / 1000f;
        if (over > 0) t %= wait + over / speed + hold;
        if (over <= 0 || t < wait) Write(r, text, size, color);
        else _building.Add(new Draw(DrawKind.Text, r, color, text, size, Scroll: Math.Min(over, (t - wait) * speed)));
    }

    /// <summary>折り返して全部入れるのに要る高さ。</summary>
    private float HeightOf(string text, float size, float width)
    {
        var z = Zoom;
        using var format = new StringFormat(StringFormat.GenericTypographic);
        return Measure.MeasureString(text, FontOf(size * z, false), new SizeF(width * z, 10000), format).Height / z;
    }

    private void Target(string id, RectangleF r, bool round = false, string tip = "") => _buildingHits.Add(new Hit(id, r, round, tip));

    private void TargetKeys()
    {
        foreach (var (name, r) in _face.Keys) Target(name, r, _face.Round.Contains(name));
    }

    // ---- 文字 ----

    private static readonly string Family = FontFamily.Families.Any(f => f.Name == "BIZ UDGothic") ? "BIZ UDGothic" : "Yu Gothic UI";
    private static readonly Graphics Measure = Graphics.FromImage(new Bitmap(1, 1));
    private readonly Dictionary<(int Size, bool Bold), Font> _fonts = new();

    private Font FontOf(float pixels, bool bold)
    {
        var key = ((int)Math.Round(pixels * 10), bold);
        if (!_fonts.TryGetValue(key, out var font))
            _fonts[key] = font = new Font(Family, Math.Max(1, key.Item1) / 10f, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        return font;
    }

    /// <summary>画像の画素の大きさで書いたときの幅。</summary>
    private float Width1(string text, float size) => Measure.MeasureString(text, FontOf(size, false), int.MaxValue, StringFormat.GenericTypographic).Width;

    // ---- 描く ----

    private readonly Dictionary<string, Bitmap> _sources = new(), _scaled = new();

    private static Stream Resource(string name) =>
        typeof(ExtensionPhoneForm).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " が exe にありません");

    private Bitmap Source(string name)
    {
        if (_sources.TryGetValue(name, out var bitmap)) return bitmap;
        using var stream = Resource("Gokko.Client.Phone." + name);
        using var image = Image.FromStream(stream);
        return _sources[name] = new Bitmap(image);
    }

    /// <summary>画像の view の範囲を、ウィンドウの大きさに縮小・拡大したもの（大きさが変わるまで使い回す）。</summary>
    private Bitmap Scaled(string name)
    {
        if (_scaled.TryGetValue(name, out var bitmap) && bitmap.Size == ClientSize) return bitmap;
        bitmap?.Dispose();
        bitmap = new Bitmap(Math.Max(1, ClientSize.Width), Math.Max(1, ClientSize.Height), PixelFormat.Format32bppPArgb);
        var z = Zoom;
        var v = _face.View;
        using (var g = Graphics.FromImage(bitmap))
        using (var wrap = new ImageAttributes())
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            wrap.SetWrapMode(WrapMode.TileFlipXY);
            var dest = new Rectangle(0, 0, (int)Math.Round(v.Width * z), (int)Math.Round(v.Height * z));
            var source = Source(name);
            var k = source.Width / _face.Size.Width; // 座標表の1に当たる画像の画素数
            g.DrawImage(source, dest, v.X * k, v.Y * k, v.Width * k, v.Height * k, GraphicsUnit.Pixel, wrap);
        }

        return _scaled[name] = bitmap;
    }

    private void DisposeDrawing()
    {
        foreach (var b in _sources.Values.Concat(_scaled.Values)) b.Dispose();
        _sources.Clear();
        _scaled.Clear();
        foreach (var f in _fonts.Values) f.Dispose();
        _fonts.Clear();
        _tip.Dispose();
    }

    private float Zoom => ClientSize.Width / _face.View.Width;

    private RectangleF ToClient(RectangleF r)
    {
        var z = Zoom;
        return new RectangleF((r.X - _face.View.X) * z, (r.Y - _face.View.Y) * z, r.Width * z, r.Height * z);
    }

    protected override void OnPaint(PaintEventArgs e) => Render(e.Graphics);

    private void Render(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        var z = Zoom;
        foreach (var d in _scene)
        {
            var r = ToClient(d.Rect);
            switch (d.Kind)
            {
                case DrawKind.Image:
                    g.DrawImageUnscaled(Scaled(d.Text), 0, 0);
                    break;
                case DrawKind.Fill when d.Radius > 0:
                    using (var brush = new SolidBrush(d.Color))
                    using (var path = Rounded(r, d.Radius * z)) g.FillPath(brush, path);
                    break;
                case DrawKind.Fill:
                    using (var brush = new SolidBrush(d.Color)) g.FillRectangle(brush, r);
                    break;
                case DrawKind.Ellipse:
                    using (var brush = new SolidBrush(d.Color)) g.FillEllipse(brush, r);
                    break;
                default:
                    using (var brush = new SolidBrush(d.Color))
                    using (var format = new StringFormat(StringFormat.GenericTypographic))
                    {
                        format.Alignment = d.Align == Align.Center ? StringAlignment.Center : d.Align == Align.Right ? StringAlignment.Far : StringAlignment.Near;
                        format.LineAlignment = d.Wrap ? StringAlignment.Near : StringAlignment.Center;
                        format.Trimming = StringTrimming.EllipsisCharacter;
                        format.FormatFlags = d.Wrap ? StringFormatFlags.LineLimit : StringFormatFlags.NoWrap;
                        if (d.Vertical)
                        {
                            format.FormatFlags |= StringFormatFlags.DirectionVertical;
                            format.Alignment = StringAlignment.Center;
                            format.LineAlignment = StringAlignment.Center;
                        }

                        if (d.Scroll > 0)
                        {
                            var clip = g.Save();
                            g.IntersectClip(r);
                            format.Trimming = StringTrimming.None;
                            g.DrawString(d.Text, FontOf(d.Size * z, d.Bold), brush, new RectangleF(r.X - d.Scroll * z, r.Y, r.Width + 4000, r.Height), format);
                            g.Restore(clip);
                        }
                        else g.DrawString(d.Text, FontOf(d.Size * z, d.Bold), brush, r, format);
                    }

                    break;
            }
        }
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        var d = Math.Max(1f, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    // ---- マウス ----

    private Hit? HitAt(Point point)
    {
        foreach (var hit in _hits)
        {
            var r = ToClient(hit.Rect);
            if (!r.Contains(point)) continue;
            if (hit.Round)
            {
                var x = (point.X - r.X - r.Width / 2) / (r.Width / 2);
                var y = (point.Y - r.Y - r.Height / 2) / (r.Height / 2);
                if (x * x + y * y > 1) continue;
            }

            return hit;
        }

        return null;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var hit = HitAt(e.Location);
        Cursor = hit != null ? Cursors.Hand : Cursors.Default;
        var tip = hit?.Tip ?? "";
        if (tip == _tipShown) return;
        _tipShown = tip;
        _tip.SetToolTip(this, tip);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || HitAt(e.Location) is not { } hit) return;
        _pressed = hit;
        Rebuild();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left || _pressed is not { } pressed) return;
        _pressed = null;
        if (HitAt(e.Location)?.Id == pressed.Id) Push(pressed.Id);
        else Rebuild();
    }

    // ---- 大きさ ----

    private const float MinScale = 0.6f, MaxScale = 2f;
    private Size _resizeFrom;

    /// <summary>倍率 1 のときの大きさ（画像の view に掛ける）。</summary>
    private float BaseZoom => _keitai ? 1.25f : 0.7f;

    private Size SizeAt(float scale) => new((int)Math.Round(_face.View.Width * BaseZoom * scale), (int)Math.Round(_face.View.Height * BaseZoom * scale));

    /// <summary>覚えている大きさで開く。画面に入らないときは縮める（覚えている値はそのまま）。</summary>
    private void InitializeSize()
    {
        var saved = _keitai ? _settings.ExtPhoneScaleKeitai : _settings.ExtPhoneScaleDesk;
        var scale = saved > 0 ? Math.Clamp(saved, MinScale, MaxScale) : 1f;
        FormBorderStyle = FormBorderStyle.Sizable;
        var frame = new Size(SystemInformation.FrameBorderSize.Width * 2 + SystemInformation.BorderSize.Width * 8,
            SystemInformation.CaptionHeight + SystemInformation.FrameBorderSize.Height * 2 + SystemInformation.BorderSize.Height * 8);
        var area = System.Windows.Forms.Screen.FromPoint(Cursor.Position).WorkingArea;
        var one = SizeAt(1);
        var fit = Math.Min((area.Width - frame.Width) / (float)one.Width, (area.Height - frame.Height) / (float)one.Height);
        ClientSize = SizeAt(Math.Max(0.4f, Math.Min(scale, fit)));
    }

    protected override void OnClientSizeChanged(EventArgs e)
    {
        base.OnClientSizeChanged(e);
        Invalidate();
    }

    protected override void OnResizeBegin(EventArgs e)
    {
        base.OnResizeBegin(e);
        _resizeFrom = ClientSize;
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (_face == null || ClientSize == _resizeFrom || WindowState != FormWindowState.Normal) return; // 動かしただけのときは保存しない
        // 文字の大きさはウィンドウの大きさで変わるので、途中の大きさのフォントを捨てる
        foreach (var f in _fonts.Values) f.Dispose();
        _fonts.Clear();
        var scale = ClientSize.Width / (_face.View.Width * BaseZoom);
        if (_keitai) _settings.ExtPhoneScaleKeitai = scale;
        else _settings.ExtPhoneScaleDesk = scale;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    // 端を引っぱっているあいだ、縦横の比をそろえる
    protected override void WndProc(ref Message m)
    {
        const int WmSizing = 0x0214;
        if (m.Msg == WmSizing && _face != null)
        {
            var r = Marshal.PtrToStructure<Rect>(m.LParam);
            var extraW = Width - ClientSize.Width;
            var extraH = Height - ClientSize.Height;
            var edge = m.WParam.ToInt32(); // 1 左 2 右 3 上 4 左上 5 右上 6 下 7 左下 8 右下
            var aspect = _face.View.Height / _face.View.Width;
            var w = r.Right - r.Left - extraW;
            if (edge is 3 or 6) w = (int)Math.Round((r.Bottom - r.Top - extraH) / aspect);
            w = Math.Clamp(w, SizeAt(MinScale).Width, SizeAt(MaxScale).Width);
            var h = (int)Math.Round(w * aspect);
            if (edge is 1 or 4 or 7) r.Left = r.Right - w - extraW; else r.Right = r.Left + w + extraW;
            if (edge is 3 or 4 or 5) r.Top = r.Bottom - h - extraH; else r.Bottom = r.Top + h + extraH;
            Marshal.StructureToPtr(r, m.LParam, false);
            m.Result = 1;
        }

        base.WndProc(ref m);
    }
}
