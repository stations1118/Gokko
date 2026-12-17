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
    // 種別設定・行先設定（行先表示。編成ごとに、サーバーが覚える）
    // =====================================================================================

    private const string TypePageHelp =
        "行先表示の種別を選びます。押すとすぐ変わります（点灯しているのが、いまの種別）。\n\n" +
        "列番を入れると、ダイヤの種別が自動で入ります。遅れなどで変わったときは、ここで直せます。\n\n" +
        "回送・試運転は、行先を出しません。非表示は、何も出しません。\n\n" +
        "添乗は見るだけです。";

    private const string DestPageHelp =
        "行先表示の行先を、駅番号の順に並べています。押すとすぐ変わります（点灯しているのが、いまの行先）。\n\n" +
        "列番を入れると、ダイヤの行先が自動で入ります。遅れなどで変わったときは、ここで直せます。\n\n" +
        "添乗は見るだけです。";

    private int _typePage = -1, _destPage = -1;
    private readonly Dictionary<string, MonitorKey> _typeKeys = new();
    private readonly Dictionary<string, MonitorKey> _destKeys = new();
    private MonitorKey _typeOpenKey = null!, _destOpenKey = null!;
    private (string Type, string Dest)? _previewDisp; // 見本の画像だけ、見本の値を入れる

    private bool DispCanOperate => !_previewMode && _server.IsJoined && _server.MonitorSupported && _role != CrewRole.Rider;

    /// <summary>いまの行先表示（種別・行先）。サーバーが古い・まだ分からなければ空。</summary>
    private (string Type, string Dest) DispNow()
    {
        if (_previewDisp is { } p) return p;
        var mon = _server.IsJoined && _server.MonitorSupported ? _server.State?.Monitor : null;
        return mon == null ? ("", "") : (mon.Type, mon.Dest);
    }

    /// <summary>［運行設定］の画面の下の段: ［種別設定］［行先設定］。</summary>
    private Control BuildTrainInputPageWithStrip()
    {
        _typeOpenKey = MakeKey("種別設定", () => ShowPage(_typePage));
        _destOpenKey = MakeKey("行先設定", () => ShowPage(_destPage));
        return Compose(BuildTrainInputPage(), KeyStrip(Row(_typeOpenKey, _destOpenKey)));
    }

    /// <summary>種別の画面: 9つのキー（3×3）。</summary>
    private Control BuildTypePage()
    {
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 3, Margin = Padding.Empty };
        for (var c = 0; c < 3; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
        for (var r = 0; r < 3; r++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / 3));
        for (var i = 0; i < TrainDisplay.Types.Length; i++)
        {
            var type = TrainDisplay.Types[i];
            var key = MakeKey(type, () => _ = SendDisplayAsync(new DisplayCommand { Type = type }));
            key.Dock = DockStyle.Fill;
            key.Margin = new Padding(6);
            key.Font = new Font(Font.FontFamily, 16f);
            _typeKeys[type] = key;
            grid.Controls.Add(key, i % 3, i / 3);
        }

        return Compose(grid, KeyStrip(Row(MakeKey("戻る", () => ShowPage(_trainPage)))));
    }

    /// <summary>行先の画面: 19のキーを、駅番号の順に格子（5列）に並べる。</summary>
    private Control BuildDestPage()
    {
        const int cols = 5;
        var rows = (TrainDisplay.Dests.Length + cols - 1) / cols;
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = cols, RowCount = rows, Margin = Padding.Empty };
        for (var c = 0; c < cols; c++) grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / cols));
        for (var r = 0; r < rows; r++) grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows));
        for (var i = 0; i < TrainDisplay.Dests.Length; i++)
        {
            var (name, code) = TrainDisplay.Dests[i];
            var key = MakeKey($"{name}\n{code}", () => _ = SendDisplayAsync(new DisplayCommand { Dest = name }));
            key.Dock = DockStyle.Fill;
            key.Margin = new Padding(4);
            key.Font = new Font(Font.FontFamily, 11f);
            _destKeys[name] = key;
            grid.Controls.Add(key, i % cols, i / cols);
        }

        return Compose(grid, KeyStrip(Row(MakeKey("戻る", () => ShowPage(_trainPage)))));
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

    /// <summary>運行設定・種別設定・行先設定の画面のキーを、いまの値に合わせる（いまの値のキーは光る。添乗・古いサーバーは押せない）。</summary>
    private void UpdateDispPages()
    {
        var (type, dest) = DispNow();
        var can = DispCanOperate || _previewMode && _role != CrewRole.Rider;
        if (_typeOpenKey != null)
            foreach (var k in new[] { _typeOpenKey, _destOpenKey }) if (k.Enabled != can) k.Enabled = can;
        void Paint(Dictionary<string, MonitorKey> keys, string now)
        {
            foreach (var (name, key) in keys)
            {
                var lit = name == now;
                var back = lit ? Mon.KeyLit : Mon.Key;
                var fore = lit ? Mon.KeyLitText : Mon.Text;
                if (key.BackColor != back) key.BackColor = back;
                if (key.ForeColor != fore) key.ForeColor = fore;
                if (key.Enabled != can) key.Enabled = can;
            }
        }

        Paint(_typeKeys, type);
        Paint(_destKeys, dest);
    }
}
