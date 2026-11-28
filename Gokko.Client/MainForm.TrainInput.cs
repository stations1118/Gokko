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
    private static readonly string[] TrainLetters = ["A", "B", "C", "D", "K", "S", "T", "X"];

    /// <summary>列番の頭に付ける字（この順に並べる）。</summary>
    private static readonly string[] TrainPrefixes = ["臨", "回", "試"];

    private Control BuildTrainInputPage()
    {
        var page = new Panel { AutoScroll = true, AutoScrollMinSize = new Size(0, 300) };
        var gap = 4;

        // 表示（＝入力欄）: 「列車番号」の札と、大きな文字の欄
        var top = new TableLayoutPanel { Dock = DockStyle.Top, Height = 58, ColumnCount = 2, Margin = Padding.Empty, Padding = new Padding(0, 2, 0, 6) };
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
        var pad = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 8, RowCount = 5, Margin = Padding.Empty };
        for (var c = 0; c < 3; c++) pad.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 14));
        pad.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 14)); // テンキーと英字の間
        for (var c = 0; c < 4; c++) pad.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 10.5f));
        for (var r = 0; r < 5; r++) pad.RowStyles.Add(new RowStyle(SizeType.Percent, 20));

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
            pad.Controls.Add(Key(d, () => TypeTrain(d), 18f), c, r + 1);
        }

        pad.Controls.Add(Key("CLR", () => _trainBox.Clear(), 12f), 0, 4);
        pad.Controls.Add(Key("0", () => TypeTrain("0"), 18f), 1, 4);
        // SET は、これまでの［確定］のキー（確定していない入力があると橙に光る）
        _confirmButton.Text = "SET";
        _confirmButton.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _confirmButton.Dock = DockStyle.Fill;
        _confirmButton.Margin = new Padding(gap / 2);
        ((MonitorKey)_confirmButton).TakesFocus = false;
        pad.Controls.Add(_confirmButton, 2, 4);

        // いちばん上の段: 頭の字（押すたびに付ける・外す）と、1字消す
        for (var i = 0; i < TrainPrefixes.Length; i++)
        {
            var p = TrainPrefixes[i];
            pad.Controls.Add(Key(p, () => TogglePrefix(p), 14f), 4 + i, 0);
        }

        pad.Controls.Add(Key("←", BackspaceTrain, 14f), 7, 0); // 1字消す
        var hint = new Label
        {
            Text = "キーボードでも入力できます", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft, ForeColor = Mon.Caption, Margin = Padding.Empty
        };
        pad.Controls.Add(hint, 0, 0);
        pad.SetColumnSpan(hint, 3);

        for (var i = 0; i < TrainLetters.Length; i++)
        {
            var l = TrainLetters[i];
            pad.Controls.Add(Key(l, () => TypeTrain(l), 13f), 4 + i % 4, 1 + i / 4);
        }

        var guide = new Label
        {
            Text = "臨・回・試は、押すたびに付け外しします。\n英字は列番の後ろに付ける種別です。", Dock = DockStyle.Fill, ForeColor = Mon.Dim,
            TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(4, 0, 0, 0)
        };
        pad.Controls.Add(guide, 4, 3);
        pad.SetColumnSpan(guide, 4);
        pad.SetRowSpan(guide, 2);

        var help = new Label
        {
            Dock = DockStyle.Bottom, Height = Font.Height + 6, ForeColor = Mon.Dim, TextAlign = ContentAlignment.MiddleLeft,
            Text = "Enter：確定　Esc：全部消す　空欄のまま確定すると、シナリオの列番を使います"
        };

        page.Controls.Add(pad);
        page.Controls.Add(help);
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
}
