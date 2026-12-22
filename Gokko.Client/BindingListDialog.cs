namespace Gokko.Client;

/// <summary>
/// 操作ごとにキー・コントローラーのボタンを登録する画面の土台（運転士のキー・放送装置のキー）。
/// 1つの操作に、キーとコントローラーのボタンを1つずつ登録できる（"N|Joy0:5"）。押したものは <see cref="KeyCaptureDialog"/> で決める。
/// </summary>
public abstract class BindingListDialog : Form
{
    /// <summary>決めた割り当て（操作の名前 → 割り当ての文字列。空は使わない）。</summary>
    public Dictionary<string, string> Result { get; } = new();

    private readonly Dictionary<string, Button> _buttons = new();
    private Control? _bottom;
    private TableLayoutPanel? _layout;
    private Action<Dictionary<string, string>>? _onChange;

    /// <param name="title">窓の題</param>
    /// <param name="note">上に出す説明</param>
    /// <param name="noteHeight">説明の高さ</param>
    /// <param name="extraHeight">行のほかの高さ（説明・ボタンの行・余白）</param>
    /// <param name="rows">操作の名前と表示名</param>
    /// <param name="initial">いまの割り当て（操作の名前 → 割り当ての文字列）</param>
    /// <param name="prompt">キーを押す窓に出す文（表示名から作る）</param>
    /// <param name="topMost">ゲームより前に出す（窓もキーを押す窓も）</param>
    protected BindingListDialog(string title, string note, int noteHeight, int extraHeight,
        IReadOnlyList<(string Name, string Label)> rows, Func<string, string> initial, Func<string, string> prompt, bool topMost)
    {
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        if (topMost) TopMost = true;
        Font = new Font("Yu Gothic UI", 10f);
        foreach (var (name, _) in rows) Result[name] = initial(name);

        ClientSize = new Size(520, 32 * rows.Count + extraHeight);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, Padding = new Padding(12) };
        _layout = layout;
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 170));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, noteHeight));
        var noteLabel = new Label { Text = note, Dock = DockStyle.Fill };
        layout.Controls.Add(noteLabel);
        layout.SetColumnSpan(noteLabel, 3);

        foreach (var (name, label) in rows)
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
            layout.Controls.Add(new Label { Text = label, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft });
            var b = new Button { Dock = DockStyle.Fill };
            b.Click += (_, _) =>
            {
                using var dialog = new KeyCaptureDialog(prompt(label));
                if (topMost) dialog.TopMost = true;
                if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Selected is not { } chosen) return;
                Result[name] = Merge(Result[name], chosen);
                ShowKeys();
                _onChange?.Invoke(Result);
            };
            _buttons[name] = b;
            layout.Controls.Add(b);
            var clear = new Button { Text = "なし", Dock = DockStyle.Fill };
            clear.Click += (_, _) => { Result[name] = ""; ShowKeys(); _onChange?.Invoke(Result); };
            layout.Controls.Add(clear);
        }

        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        var ok = new Button { Text = "保存", Size = new Size(100, 30), DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "やめる", Size = new Size(100, 30), DialogResult = DialogResult.Cancel };
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        bottom.Controls.AddRange([cancel, ok]);
        layout.Controls.Add(bottom);
        layout.SetColumnSpan(bottom, 3);
        _bottom = bottom;
        Controls.Add(layout);
        AcceptButton = ok;
        CancelButton = cancel;
        ShowKeys();
    }

    /// <summary>窓にせず、ほかの画面の中に埋め込む（変えるたびに <paramref name="onChange"/> で保存する。保存・やめるのボタンは出さない）。</summary>
    public void Embed(Action<Dictionary<string, string>> onChange)
    {
        _onChange = onChange;
        TopLevel = false;
        FormBorderStyle = FormBorderStyle.None;
        Dock = DockStyle.Fill;
        AutoScroll = true;
        if (_bottom != null) _bottom.Visible = false;
        // 行が多いので、縮めずにスクロールさせる
        if (_layout != null) { _layout.Dock = DockStyle.Top; _layout.AutoSize = true; _layout.AutoSizeMode = AutoSizeMode.GrowAndShrink; }
        EmbedStyle.Apply(this);
        Visible = true;
    }

    private void ShowKeys()
    {
        foreach (var (name, b) in _buttons)
        {
            b.Text = ShownText(Result[name]);
        }
    }

    /// <summary>押したものを加える。キーはキー同士、ボタンはボタン同士で置き換える（両方を1つずつ持てる）。</summary>
    internal static string Merge(string current, string chosen)
    {
        var isJoy = JoystickPoller.IsJoystick(chosen);
        var kept = CrewController.SplitBindings(current).Where(x => JoystickPoller.IsJoystick(x) != isJoy);
        return string.Join("|", kept.Append(chosen));
    }

    /// <summary>割り当ての表示（なければ「（なし）」）。</summary>
    internal static string ShownText(string bindings)
    {
        var parts = CrewController.SplitBindings(bindings).Select(KeyCaptureDialog.BindingText).ToList();
        return parts.Count > 0 ? string.Join(" ／ ", parts) : "（なし）";
    }
}
