using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// 文字の列車無線（ユーザーが決めた。2026-12-10）。通話に出た文字を見て、ボタンで文を組んで送る（司令員（人）が相手なら手打ちも）。
/// ・運転士・車掌: 上に通話の文字、真ん中に文を組むボタン（報告・返事）、下に組んだ文と手打ちの欄・送る
///   文の頭（「1284C列車運転士です。」）はサーバーが付ける。ボタンで組んだ文は、選んだ運転士の声で無線にも流れる
/// ・司令員: 通話の文字と手打ちの欄だけ（相手が人のとき）
/// ・旧の報告ボタン（自動運転列車への言い回し）も、上のボタンの欄に出せる（<see cref="SetPhraseButtons"/>）
/// ×はしまうだけ。
/// </summary>
public sealed class RadioTextForm : Form
{
    private static readonly Color Back = Color.FromArgb(53, 65, 56);
    private static readonly Color Paper = Color.FromArgb(236, 238, 230);
    private static readonly Color Key = Color.FromArgb(222, 214, 190);
    private static readonly Color KeyOn = Color.FromArgb(240, 196, 92);

    private readonly Label _caption = new() { Dock = DockStyle.Top, AutoSize = false, Height = 44, Padding = new Padding(8, 6, 8, 0), ForeColor = Color.Gainsboro };
    private readonly ListBox _log = new() { Dock = DockStyle.Fill, IntegralHeight = false, BackColor = Paper, BorderStyle = BorderStyle.None, DrawMode = DrawMode.OwnerDrawVariable };
    private readonly FlowLayoutPanel _buttons = new() { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(6, 2, 6, 2), FlowDirection = FlowDirection.LeftToRight };
    private readonly Label _preview = new() { Dock = DockStyle.Top, AutoSize = false, Height = 46, Padding = new Padding(8, 4, 8, 0), ForeColor = Color.White };
    private readonly TextBox _free = new() { Dock = DockStyle.Fill, MaxLength = RadioTextSend.MaxFree, PlaceholderText = "手打ちの文（司令員と話しているときだけ）" };
    private readonly Button _send = new() { Text = "送る", Dock = DockStyle.Right, Width = 72, FlatStyle = FlatStyle.Flat, BackColor = KeyOn };
    private readonly Button _clear = new() { Text = "消す", Dock = DockStyle.Right, Width = 60, FlatStyle = FlatStyle.Flat, BackColor = Key };
    // 司令員: どの通話の文字を見るか（ほかの司令員の通話・個別通話も選べる）
    private readonly ComboBox _calls = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, Visible = false };
    private readonly Panel _bottom = new() { Dock = DockStyle.Bottom, Height = 112, Padding = new Padding(6, 0, 6, 6) };
    private string _callsKey = "";
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterWidth = 5, BackColor = Back };

    private readonly List<RadioTextButton> _chosen = new();
    private string _buttonKey = "";
    private string _logKey = "";
    private string _head = "";
    private bool _phraseMode;

    /// <summary>送る（ボタンの ID の並び・手打ちの文）。</summary>
    public event Func<List<string>, string, Task<bool>>? SendRequested;

    /// <summary>旧の報告ボタン（言い回しの ID）を押した。</summary>
    public event Action<string>? PhrasePressed;

    /// <summary>見る通話を選んだ（通話の番号）。</summary>
    public event Action<long>? CallSelected;

    public RadioTextForm()
    {
        Text = "列車無線 — 文字";
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        ClientSize = new Size(440, 620);
        MinimumSize = new Size(340, 420);
        BackColor = Back;
        Font = new Font("Yu Gothic UI", 10f);

        _log.MeasureItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= _log.Items.Count) return;
            var size = TextRenderer.MeasureText(e.Graphics, _log.Items[e.Index]?.ToString() ?? "", _log.Font,
                new Size(Math.Max(80, _log.ClientSize.Width - 12), 0), TextFormatFlags.WordBreak);
            e.ItemHeight = Math.Min(255, size.Height + 6);
        };
        _log.DrawItem += (_, e) =>
        {
            if (e.Index < 0 || e.Index >= _log.Items.Count) return;
            var line = _log.Items[e.Index] as LogItem;
            using var back = new SolidBrush(line?.FromDispatcher == true ? Color.FromArgb(224, 232, 244) : Paper);
            e.Graphics.FillRectangle(back, e.Bounds);
            var r = new Rectangle(e.Bounds.X + 6, e.Bounds.Y + 3, e.Bounds.Width - 12, e.Bounds.Height - 6);
            TextRenderer.DrawText(e.Graphics, line?.ToString() ?? "", _log.Font, r, Color.Black, TextFormatFlags.WordBreak);
        };
        _log.Resize += (_, _) => { _logKey = ""; };

        var top = new Panel { Dock = DockStyle.Fill, Padding = new Padding(6, 0, 6, 4) };
        top.Controls.Add(_log);
        _split.Panel1.Controls.Add(top);
        _split.Panel2.Controls.Add(_buttons);

        var bottom = _bottom;
        var row = new Panel { Dock = DockStyle.Bottom, Height = 32 };
        row.Controls.Add(_free);
        row.Controls.Add(_clear);
        row.Controls.Add(_send);
        bottom.Controls.Add(row);
        bottom.Controls.Add(_preview);

        Controls.Add(_split);
        Controls.Add(bottom);
        Controls.Add(_caption);
        Controls.Add(_calls);
        _calls.SelectionChangeCommitted += (_, _) => { if (_calls.SelectedItem is CallItem c) CallSelected?.Invoke(c.Id); };
        Shown += (_, _) => { try { _split.SplitterDistance = 180; } catch (InvalidOperationException) { } };

        _clear.Click += (_, _) => { _chosen.Clear(); _free.Clear(); UpdatePreview(); };
        _send.Click += async (_, _) => await SendAsync();
        _free.TextChanged += (_, _) => UpdatePreview();
        _free.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            await SendAsync();
        };
    }

    private sealed record CallItem(long Id, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>選べる通話と、いま表示している通話を入れる。空なら欄を出さない。</summary>
    public void SetCalls(IReadOnlyList<(long Id, string Label)> calls, long shown)
    {
        if (_calls.DroppedDown) return; // 選んでいる途中は作り直さない
        _calls.Visible = calls.Count > 0;
        var key = string.Join("|", calls.Select(c => c.Id + ":" + c.Label));
        if (key != _callsKey)
        {
            _callsKey = key;
            _calls.Items.Clear();
            foreach (var (id, label) in calls) _calls.Items.Add(new CallItem(id, label));
        }
        var index = calls.ToList().FindIndex(c => c.Id == shown);
        if (_calls.SelectedIndex != index) _calls.SelectedIndex = index;
    }

    /// <summary>自分の入っていない通話の文字を見るだけにする（送る欄・ボタンは隠す。組みかけの文は残る）。</summary>
    public void SetViewOnly(string caption, IReadOnlyList<RadioTextLine> lines)
    {
        _caption.Text = caption;
        ShowInput(false);
        SetLog(lines);
    }

    private void ShowInput(bool on)
    {
        _bottom.Visible = on;
        _split.Panel2Collapsed = !on;
    }

    private sealed record LogItem(string Text, bool FromDispatcher)
    {
        public override string ToString() => Text;
    }

    /// <summary>通話の文字・文を組むボタン・文の頭・手打ちの可否を入れる（変わったところだけ作り直す）。</summary>
    public void SetState(string caption, IReadOnlyList<RadioTextLine> lines, IReadOnlyList<RadioTextButton> buttons, string head, bool free)
    {
        ShowInput(true);
        _caption.Text = caption;
        _head = head;
        SetLog(lines);
        _free.Enabled = free;
        if (!free && _free.TextLength > 0) _free.Clear();

        var key = "t|" + string.Join("|", buttons.Select(b => b.Id + ":" + b.Label));
        if (key != _buttonKey)
        {
            _buttonKey = key;
            _phraseMode = false;
            _chosen.RemoveAll(c => buttons.All(b => b.Id != c.Id));
            FillButtons(buttons.GroupBy(b => b.Group).Select(g => (g.Key, g.Select(b => (b.Id, b.Label)).ToList())).ToList(),
                id => { if (buttons.FirstOrDefault(b => b.Id == id) is { } b) { _chosen.Add(b); UpdatePreview(); } });
        }
        UpdatePreview();
    }

    /// <summary>旧の報告ボタン（押したらすぐ送る言い回し）を出す。</summary>
    public void SetPhraseButtons(string caption, IReadOnlyList<RadioTextLine> lines, IReadOnlyList<RadioPhraseButton> buttons)
    {
        ShowInput(true);
        _caption.Text = caption;
        _head = "";
        SetLog(lines);
        _free.Enabled = false;
        var key = "p|" + string.Join("|", buttons.Select(b => b.Id + ":" + b.Label));
        if (key != _buttonKey)
        {
            _buttonKey = key;
            _phraseMode = true;
            _chosen.Clear();
            FillButtons([("言うこと", buttons.Select(b => (b.Id, b.Label)).ToList())], id => PhrasePressed?.Invoke(id));
        }
        UpdatePreview();
    }

    private void SetLog(IReadOnlyList<RadioTextLine> lines)
    {
        var key = string.Join("|", lines.Select(l => l.Id)) + "/" + _log.ClientSize.Width;
        if (key == _logKey) return;
        _logKey = key;
        _log.BeginUpdate();
        _log.Items.Clear();
        foreach (var l in lines)
            _log.Items.Add(new LogItem($"{l.Utc.ToLocalTime():HH:mm:ss} {l.From}\n{l.Text}", l.FromDispatcher));
        _log.EndUpdate();
        if (_log.Items.Count > 0) _log.TopIndex = _log.Items.Count - 1;
    }

    /// <summary>ボタンを作る。字が切れないように、幅いっぱいの行で、字は折り返す。</summary>
    private void FillButtons(List<(string Group, List<(string Id, string Label)> Items)> groups, Action<string> pressed)
    {
        _buttons.SuspendLayout();
        foreach (Control c in _buttons.Controls) c.Dispose();
        _buttons.Controls.Clear();
        var width = Math.Max(160, _buttons.ClientSize.Width - _buttons.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth - 4);
        foreach (var (group, items) in groups)
        {
            var title = new Label { Text = group, AutoSize = false, Width = width, Height = 22, ForeColor = Color.Gainsboro, Margin = new Padding(2, 6, 2, 0) };
            _buttons.Controls.Add(title);
            _buttons.SetFlowBreak(title, true);
            foreach (var (id, label) in items)
            {
                var size = TextRenderer.MeasureText(label, Font, new Size(width - 16, 0), TextFormatFlags.WordBreak);
                var b = new Button
                {
                    Text = label, Width = width, Height = Math.Max(34, size.Height + 14), FlatStyle = FlatStyle.Flat, BackColor = Key,
                    ForeColor = Color.Black, Margin = new Padding(2), TextAlign = ContentAlignment.MiddleLeft, Tag = id
                };
                b.Click += (_, _) => pressed(id);
                _buttons.Controls.Add(b);
                _buttons.SetFlowBreak(b, true);
            }
        }
        _buttons.ResumeLayout();
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        _buttonKey = ""; // 幅に合わせて作り直す（次の状態で）
    }

    private void UpdatePreview()
    {
        if (_phraseMode)
        {
            _preview.Text = "ボタンを押すと、すぐに伝えます。";
            _send.Enabled = _clear.Enabled = false;
            return;
        }
        var body = string.Concat(_chosen.Select(c => c.Label)) + _free.Text.Trim();
        _preview.Text = body.Length == 0 ? "ボタンを押して文を組んでください。" : _head + body;
        _send.Enabled = body.Length > 0;
        _clear.Enabled = true;
    }

    private async Task SendAsync()
    {
        if (_phraseMode || SendRequested == null) return;
        var items = _chosen.Select(c => c.Id).ToList();
        var free = _free.Enabled ? _free.Text.Trim() : "";
        if (items.Count == 0 && free.Length == 0) return;
        _send.Enabled = false;
        try
        {
            if (await SendRequested(items, free))
            {
                _chosen.Clear();
                _free.Clear();
            }
        }
        finally
        {
            UpdatePreview();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // ×はしまうだけ（無線機を閉じるときは本当に閉じる）
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            UserHidden = true;
            return;
        }
        base.OnFormClosing(e);
    }

    /// <summary>×でしまった（自分で開くまで、自動では出さない。業務用携帯電話に切り替わったときは出す）。</summary>
    public bool UserHidden { get; set; }
}
