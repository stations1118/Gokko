using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 列番の画面（テンキーで列車番号を入れる）。
/// ・表示は列車番号の入力欄そのもの（キーボードでも打てる。Enter で確定、Esc で消す。臨・回・試は日本語入力でも打てる）
/// ・数字のキー・種別の英字のキー・頭に付ける字（臨・回・試）のキー、1字消す・全部消す・確定（SET）
/// 確定したあとの動き（ダイヤにあるか確かめる・ゲームにつなぎ直す）は、これまでの［確定］と同じ。
/// </summary>
public sealed partial class MainForm
{
    /// <summary>種別の英字（ダイヤの列番に出てくるもの）。</summary>
    private static readonly string[] TrainLetters = ["A", "B", "C", "D", "K", "S", "T", "X", "Y", "Z"];

    /// <summary>列番の頭に付ける字（この順に並べる）。</summary>
    private static readonly string[] TrainPrefixes = ["臨", "回", "試"];

    /// <summary>運行設定の説明（［説明］キーで出す）。</summary>
    private const string TrainInputHelp =
        "列車番号を、テンキーと英字のキーで入れて、SET で確定します。\n\n" +
        "臨・回・試は、押すたびに列番の頭に付け外しします。英字は列番の後ろに付ける種別です。\n\n" +
        "← で1字、CLR で全部消します。空欄のまま確定すると、シナリオの列番を使います。\n\n" +
        "確定していない入力があると、欄が黄色くなり、SET が橙に光ります。";

    private readonly Label _trainConfirmedLabel = new();


    private Control BuildTrainInputPage()
    {
        var page = new Panel();
        var gap = 4;

        // 表示（＝入力欄）: 「列車番号」の札と、大きな文字の欄
        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 52, ColumnCount = 2, Margin = Padding.Empty, Padding = new Padding(0, 0, 0, 6) };
        top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var tag = new Label
        {
            Text = "列車番号", AutoSize = false, Width = 96, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Mon.Bar, ForeColor = Mon.Text, Font = new Font(Font.FontFamily, 12f), Margin = new Padding(0, 0, 8, 0)
        };
        _trainBox.Font = new Font(Font.FontFamily, 22f);
        _trainBox.TextAlign = HorizontalAlignment.Center;
        _trainBox.CharacterCasing = CharacterCasing.Upper; // 種別の英字は大文字
        _trainBox.Dock = DockStyle.Fill;
        _trainBox.Margin = Padding.Empty;
        StyleField(_trainBox);
        _trainBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            e.SuppressKeyPress = true;
            _trainBox.Clear();
        };
        top.Controls.Add(tag, 0, 0);
        top.Controls.Add(_trainBox, 1, 0);

        // キー: 左にテンキー（7 8 9 / 4 5 6 / 1 2 3 / CLR 0 SET）、右に頭の字と英字
        var pad = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 9, RowCount = 4, Margin = Padding.Empty };
        for (var c = 0; c < 3; c++) pad.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 14));
        pad.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 14)); // テンキーと英字の間
        for (var c = 0; c < 5; c++) pad.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 11.6f));
        for (var r = 0; r < 4; r++) pad.RowStyles.Add(new RowStyle(SizeType.Percent, 25)); // 左右のキーは同じ段・同じ高さ

        MonitorKey Key(string text, Action click, float size = 14f)
        {
            var key = new MonitorKey { Text = text, Dock = DockStyle.Fill, Margin = new Padding(gap / 2), Font = new Font(Font.FontFamily, size), TakesFocus = false };
            key.Click += (_, _) =>
            {
                click();
                _trainBox.Focus(); // 押したあとも、キーボードで続けて打てるように
            };
            return key;
        }

        string[][] digits = [["7", "8", "9"], ["4", "5", "6"], ["1", "2", "3"]];
        for (var r = 0; r < 3; r++)
        for (var c = 0; c < 3; c++)
        {
            var d = digits[r][c];
            pad.Controls.Add(Key(d, () => TypeTrain(d), 18f), c, r);
        }

        pad.Controls.Add(Key("CLR", () => _trainBox.Clear(), 12f), 0, 3);
        pad.Controls.Add(Key("0", () => TypeTrain("0"), 18f), 1, 3);
        // SET は、これまでの［確定］のキー（確定していない入力があると橙に光る）
        _confirmButton.Text = "SET";
        _confirmButton.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _confirmButton.Dock = DockStyle.Fill;
        _confirmButton.Margin = new Padding(gap / 2);
        ((MonitorKey)_confirmButton).TakesFocus = false;
        pad.Controls.Add(_confirmButton, 2, 3);

        // いちばん上の段: 頭の字（押すたびに付ける・外す）と、1字消す
        for (var i = 0; i < TrainPrefixes.Length; i++)
        {
            var p = TrainPrefixes[i];
            pad.Controls.Add(Key(p, () => TogglePrefix(p), 14f), 4 + i, 0);
        }

        var back = Key("←", BackspaceTrain, 14f); // 1字消す
        pad.Controls.Add(back, 7, 0);
        pad.SetColumnSpan(back, 2);

        for (var i = 0; i < TrainLetters.Length; i++)
        {
            var l = TrainLetters[i];
            pad.Controls.Add(Key(l, () => TypeTrain(l), 13f), 4 + i % 5, 1 + i / 5);
        }

        // 右下: いま確定している列車番号（SET で確定すると変わる）
        _trainConfirmedLabel.Dock = DockStyle.Fill;
        _trainConfirmedLabel.TextAlign = ContentAlignment.MiddleCenter;
        _trainConfirmedLabel.ForeColor = Mon.Caption;
        _trainConfirmedLabel.Font = new Font(Font.FontFamily, 12f);
        _trainConfirmedLabel.Margin = new Padding(gap / 2);
        pad.Controls.Add(_trainConfirmedLabel, 4, 3);
        pad.SetColumnSpan(_trainConfirmedLabel, 5);

        page.Controls.Add(pad);
        page.Controls.Add(top);
        page.VisibleChanged += (_, _) =>
        {
            if (!page.Visible) return;
            _trainBox.Focus();
            _trainBox.SelectionStart = _trainBox.TextLength; // 続けて打てるよう、いちばん後ろに
        };
        return page;
    }

    /// <summary>カーソルの位置に文字を入れる（選んでいる文字があれば置き換える）。</summary>
    private void TypeTrain(string text)
    {
        if (_trainBox.SelectionLength == 0 && _trainBox.TextLength >= _trainBox.MaxLength) return;
        _trainBox.SelectedText = text;
    }

    private void BackspaceTrain()
    {
        if (_trainBox.SelectionLength > 0)
        {
            _trainBox.SelectedText = "";
            return;
        }

        var at = _trainBox.SelectionStart;
        if (at <= 0) return;
        _trainBox.Text = _trainBox.Text.Remove(at - 1, 1);
        _trainBox.SelectionStart = at - 1;
    }

    /// <summary>頭の字（臨・回・試）を付ける・外す。付けるときは 臨→回→試 の順に並べる。</summary>
    private void TogglePrefix(string prefix)
    {
        var text = _trainBox.Text;
        var present = new List<string>();
        while (text.Length > 0 && TrainPrefixes.Contains(text[..1]))
        {
            present.Add(text[..1]);
            text = text[1..];
        }

        if (!present.Remove(prefix)) present.Add(prefix);
        _trainBox.Text = string.Concat(TrainPrefixes.Where(present.Contains)) + text;
        _trainBox.SelectionStart = _trainBox.TextLength;
    }


    // =====================================================================================
    // 行先・種別設定（行先表示。編成ごとに、サーバーが覚える）
    // =====================================================================================

    private const string DispPageHelp =
        "行先表示の種別・行先を選びます。キーを押すと点滅します（点灯しているのが、いまの値）。点滅したまま［起動］を押すと、変わります。\n\n" +
        "左の［種別］［行先］で、変える項目を選びます。\n\n" +
        "列番を入れると、ダイヤの種別・行先が自動で入ります。遅れなどで変わったときは、ここで直せます。\n\n" +
        "種別の非表示は、何も出しません。回送・試運転のときも、行先を選べます。\n\n" +
        "添乗は見るだけです。";

    private const int DispCols = 4, DispRows = 4, DispPerPage = 14; // 選ぶキーの格子（行先の28は、14ずつ2ページ。1ページに収めると、長い行先が切れる）

    private int _dispPage = -1;
    private bool _dispDestMode; // false: 種別を選ぶ／true: 行先を選ぶ
    private string? _dispPendType, _dispPendDest; // 選んで点滅しているもの（［起動］で送る。null は選んでいない）
    private int _dispDestPage; // 行先のページ（0・1）
    private MonitorKey _dispPrevKey = null!, _dispNextKey = null!;
    private readonly Label _dispPageLabel = new();
    private MonitorKey _dispOpenKey = null!, _dispTypeKey = null!, _dispDestKey = null!, _dispGoKey = null!;
    private readonly MonitorKey[] _dispCells = new MonitorKey[DispCols * DispRows];
    private readonly Label _dispTrainValue = new(), _dispTypeValue = new(), _dispDestValue = new();
    private (string Type, string Dest)? _previewDisp; // 見本の画像だけ、見本の値を入れる

    private bool DispCanOperate => !_previewMode && _server.IsJoined && _server.MonitorSupported && _role != CrewRole.Rider;

    /// <summary>いまの行先表示（種別・行先）。サーバーが古い・まだ分からなければ空。</summary>
    private (string Type, string Dest) DispNow()
    {
        if (_previewDisp is { } p) return p;
        var mon = _server.IsJoined && _server.MonitorSupported ? _server.State?.Monitor : null;
        return mon == null ? ("", "") : (mon.Type, mon.Dest);
    }

    /// <summary>［運行設定］の画面の下の段: ［行先・種別設定］。</summary>
    private Control BuildTrainInputPageWithStrip()
    {
        _dispOpenKey = MakeKey("行先・種別設定", OpenDispPage);
        return Compose(BuildTrainInputPage(), KeyStrip(new KeyRow(KeyHeight + 6, 3, _dispOpenKey))); // 文字が長いので、キーの幅を広く
    }

    private void OpenDispPage()
    {
        ClearDispPending();
        _dispDestPage = Math.Max(0, Array.FindIndex(TrainDisplay.Dests, d => d.Name == DispNow().Dest)) / DispPerPage; // いまの行先があるページ
        ShowPage(_dispPage);
    }

    /// <summary>行先・種別設定の画面: 左に細い列（項目のキー・いまの値の表）、右に広い列（グループのキー・選ぶキーの格子）。</summary>
    private Control BuildDispPage()
    {
        const int keyH = 54;
        var font = new Font(Font.FontFamily, 12f);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = Padding.Empty };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 70));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        // 左: 項目のキー、その下に、いまの値の表
        var left = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0) };
        _dispTypeKey = MakeKey("種別", () => { _dispDestMode = false; UpdateDispPages(); });
        _dispDestKey = MakeKey("行先", () => { _dispDestMode = true; UpdateDispPages(); });
        var itemKeys = new TableLayoutPanel { Dock = DockStyle.Top, Height = keyH * 2, ColumnCount = 1, RowCount = 2, Margin = Padding.Empty };
        itemKeys.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        itemKeys.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        foreach (var k in new[] { _dispTypeKey, _dispDestKey })
        {
            k.Dock = DockStyle.Fill;
            k.Font = font;
            k.Margin = new Padding(0, 0, 0, 4);
        }

        itemKeys.Controls.Add(_dispTypeKey, 0, 0);
        itemKeys.Controls.Add(_dispDestKey, 0, 1);

        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, Height = 3 * 44 + 4, ColumnCount = 2, RowCount = 3, BackColor = Mon.Line, Padding = new Padding(1),
            Margin = Padding.Empty
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 46));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 54));
        for (var r = 0; r < 3; r++) table.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 3));
        string[] names = ["列車番号", "種別", "行先"];
        Label[] values = [_dispTrainValue, _dispTypeValue, _dispDestValue];
        for (var r = 0; r < 3; r++)
        {
            var name = new Label
            {
                Text = names[r], Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter, BackColor = Mon.Screen, ForeColor = Mon.Text,
                Font = new Font(Font.FontFamily, 10.5f), Margin = new Padding(1)
            };
            var v = values[r];
            v.Dock = DockStyle.Fill;
            v.TextAlign = ContentAlignment.MiddleCenter;
            v.BackColor = Mon.Key;
            v.ForeColor = Mon.Text;
            v.Font = new Font(Font.FontFamily, 10.5f);
            v.AutoEllipsis = false;
            v.Margin = new Padding(1);
            table.Controls.Add(name, 0, r);
            table.Controls.Add(v, 1, r);
        }

        // Top に積むので、先に足したものが下になる（上から: 項目のキー・間・表）
        left.Controls.Add(table);
        left.Controls.Add(new Panel { Dock = DockStyle.Top, Height = 14 });
        left.Controls.Add(itemKeys);

        // 右: 選ぶキーの格子（種別は9、行先は28）
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = DispCols, RowCount = DispRows, Margin = Padding.Empty };
        for (var c = 0; c < DispCols; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / DispCols));
        for (var r = 0; r < DispRows; r++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / DispRows));
        for (var i = 0; i < _dispCells.Length; i++)
        {
            var cell = i;
            var key = MakeKey("", () => OnDispCell(cell));
            key.Dock = DockStyle.Fill;
            key.Margin = new Padding(0, 0, 4, 4);
            key.Font = new Font(Font.FontFamily, 11f);
            _dispCells[i] = key;
            grid.Controls.Add(key, i % DispCols, i / DispCols);
        }

        // 行先のページ送り: 右下の、正方形のキーに横向きの三角（図形で描く）
        const int arrow = 54;
        var pager = new Panel { Dock = DockStyle.Bottom, Height = arrow + 4, Margin = Padding.Empty };
        MonitorKey Arrow(bool left, int x)
        {
            var key = MakeKey("", () => { _dispDestPage = Math.Clamp(_dispDestPage + (left ? -1 : 1), 0, DispPages - 1); UpdateDispPages(); });
            key.SetBounds(x, 4, arrow, arrow);
            key.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            key.Overlay = (g, c) =>
            {
                var cx = c.X + c.Width / 2f;
                var cy = c.Y + c.Height / 2f;
                var s = c.Width * 0.22f;
                var dx = left ? -1 : 1;
                PointF[] tri = [new(cx + dx * s, cy), new(cx - dx * s, cy - s * 1.2f), new(cx - dx * s, cy + s * 1.2f)];
                using var br = new SolidBrush(key.Enabled ? key.ForeColor : Mon.Dim);
                g.FillPolygon(br, tri);
            };
            return key;
        }

        _dispNextKey = Arrow(false, 0);
        _dispPrevKey = Arrow(true, 0);
        _dispPageLabel.SetBounds(0, 4, 56, arrow);
        _dispPageLabel.TextAlign = ContentAlignment.MiddleCenter;
        _dispPageLabel.ForeColor = Mon.Text;
        _dispPageLabel.Font = new Font(Font.FontFamily, 11f);
        _dispPageLabel.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        pager.Controls.AddRange([_dispPrevKey, _dispPageLabel, _dispNextKey]);
        pager.Resize += (_, _) =>
        {
            // 右寄せ: ◀ 1/2 ▶
            _dispNextKey.Left = pager.Width - 4 - arrow;
            _dispPageLabel.Left = _dispNextKey.Left - 4 - _dispPageLabel.Width;
            _dispPrevKey.Left = _dispPageLabel.Left - 4 - arrow;
        };
        var right = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        right.Controls.Add(grid);
        right.Controls.Add(pager);
        root.Controls.Add(left, 0, 0);
        root.Controls.Add(right, 1, 0);
        _dispGoKey = MakeKey("起動", () => OnDispGo());
        return Compose(root, KeyStrip(Row(MakeKey("戻る", () => ShowPage(_trainPage)), _dispGoKey)));
    }

    /// <summary>いま格子に出している値（種別、または選んだグループの行先）。</summary>
    private string[] DispCellValues() => DispCellValues(_dispDestMode, _dispDestPage);

    private static string[] DispCellValues(bool destMode, int page) =>
        destMode ? TrainDisplay.Dests.Skip(page * DispPerPage).Take(DispPerPage).Select(d => d.Name).ToArray() : TrainDisplay.Types;

    private const int DispPages = 2;

    /// <summary>画面に出す形（長い「↔」の行先は、↔の前で折り返す）。</summary>
    private static string Wrap(string s) => s.Replace("↔", "\n↔");

    private void OnDispCell(int cell)
    {
        var values = DispCellValues();
        if (cell >= values.Length) return;
        // すぐには送らない。選んだものが点滅し、［起動］で変わる（同じキーをもう一度押すと、選びなおし）
        if (_dispDestMode) _dispPendDest = _dispPendDest == values[cell] ? null : values[cell];
        else _dispPendType = _dispPendType == values[cell] ? null : values[cell];
        UpdateDispPages();
    }

    private void ClearDispPending() => _dispPendType = _dispPendDest = null;

    /// <summary>［起動］: 選んだ種別・行先をまとめて送る（選んでいない方は変えない）。</summary>
    private void OnDispGo()
    {
        if (_dispPendType == null && _dispPendDest == null) return;
        var cmd = new DisplayCommand { Type = _dispPendType, Dest = _dispPendDest };
        ClearDispPending();
        UpdateDispPages();
        _ = SendDisplayAsync(cmd);
    }

    /// <summary>行先表示の操作を送る。断られた訳はお知らせに出す。</summary>
    private async Task SendDisplayAsync(DisplayCommand command)
    {
        if (!DispCanOperate) return;
        var reason = await _server.SetTrainDisplayAsync(command);
        if (reason.Length > 0)
        {
            ShowMessage(reason);
            KeyBeep.Error();
        }
    }

    /// <summary>運行設定・行先・種別設定の画面を、いまの値に合わせる（いまの値のキーは光る。添乗・古いサーバーは押せない）。</summary>
    private void UpdateDispPages()
    {
        if (_dispOpenKey == null) return;
        var (type, dest) = DispNow();
        var can = DispCanOperate || _previewMode && _role != CrewRole.Rider;
        if (_dispOpenKey.Enabled != can) _dispOpenKey.Enabled = can;

        void Lit(MonitorKey key, bool lit, bool enabled)
        {
            var back = lit ? Mon.KeyLit : Mon.Key;
            var fore = lit ? Mon.KeyLitText : Mon.Text;
            if (key.BackColor != back) key.BackColor = back;
            if (key.ForeColor != fore) key.ForeColor = fore;
            if (key.Enabled != enabled) key.Enabled = enabled;
        }

        void Set(Label l, string text) { if (l.Text != text) l.Text = text; }

        foreach (Control k in new Control[] { _dispPrevKey, _dispNextKey, _dispPageLabel })
            if (k.Visible != _dispDestMode) k.Visible = _dispDestMode;
        Set(_dispPageLabel, $"{_dispDestPage + 1}/{DispPages}");
        if (_dispPrevKey.Enabled != (_dispDestPage > 0)) _dispPrevKey.Enabled = _dispDestPage > 0;
        if (_dispNextKey.Enabled != (_dispDestPage < DispPages - 1)) _dispNextKey.Enabled = _dispDestPage < DispPages - 1;
        Lit(_dispTypeKey, !_dispDestMode, true);
        Lit(_dispDestKey, _dispDestMode, true);
        Set(_dispTrainValue, _previewMode ? "1215A" : EffectiveTrainNumber(_game.Latest));
        // 選んで未確定のものは、点滅（白と青。空調設定と同じ）
        var blink = Blink;
        void Value(Label l, string now, string? pend)
        {
            Set(l, Wrap(pend ?? now));
            var on = pend != null && blink;
            var back = on ? Color.White : Mon.Key;
            var fore = on ? Color.Black : Mon.Text;
            if (l.BackColor != back) l.BackColor = back;
            if (l.ForeColor != fore) l.ForeColor = fore;
        }

        Value(_dispTypeValue, type, _dispPendType);
        Value(_dispDestValue, dest, _dispPendDest);
        var go = (_dispPendType != null || _dispPendDest != null) && can;
        if (_dispGoKey.Enabled != go) _dispGoKey.Enabled = go;

        var values = DispCellValues();
        var now = _dispDestMode ? dest : type;
        var pend = _dispDestMode ? _dispPendDest : _dispPendType;
        for (var i = 0; i < _dispCells.Length; i++)
        {
            var has = i < values.Length;
            var text = has ? Wrap(values[i]) : "";
            if (_dispCells[i].Text != text) _dispCells[i].Text = text;
            if (has && values[i] == pend && blink)
            {
                // 選んで点滅しているキーが優先（いまの値の光り方より）
                if (_dispCells[i].BackColor != Color.White) _dispCells[i].BackColor = Color.White;
                if (_dispCells[i].ForeColor != Color.Black) _dispCells[i].ForeColor = Color.Black;
                if (_dispCells[i].Enabled != can) _dispCells[i].Enabled = can;
            }
            else Lit(_dispCells[i], has && values[i] == now, has && can);
        }
    }
}
