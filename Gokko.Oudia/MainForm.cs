namespace Gokko.Oudia;

/// <summary>書き出しと変換のウィンドウ。.oud2 を開くと差分の一覧を出し、運休などを確認してから JSON を保存する。</summary>
public sealed class MainForm : Form
{
    /// <summary>比較元の所定ダイヤ。Path が空なら内蔵のもの。</summary>
    private sealed record BaseChoice(string Path, BaseDia? Dia)
    {
        public override string ToString() => Dia == null ? "ファイルを選ぶ..." : $"{(Path.Length > 0 ? System.IO.Path.GetFileName(Path) : "内蔵の所定ダイヤ")}（バージョン {Dia.Hash}）";
    }

    private static readonly string Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GokkoOudia", "base.txt");
    private readonly ComboBox _bases = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 420, AccessibleName = "ベース", Margin = new(3, 4, 3, 3) };
    private BaseChoice _base = new("", BaseDia.Embedded());
    private BaseDia Dia => _base.Dia!;
    private readonly Label _file = new() { AutoSize = true, Text = "編集した .oud2 をここにドロップするか、［開く］で選びます", Anchor = AnchorStyles.Left, Margin = new(8, 0, 3, 0) };
    private readonly ComboBox _dias = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180, Visible = false, AccessibleName = "ダイヤ", Margin = new(8, 4, 3, 3) };
    private readonly ListView _list = new() { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill, ShowItemToolTips = true, HideSelection = false };
    private readonly ListBox _notes = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Panel2Collapsed = true, FixedPanel = FixedPanel.Panel2 };
    private readonly CheckBox _confirm = new() { AutoSize = true, Visible = false, Anchor = AnchorStyles.Left };
    private readonly Button _save = Button("JSON を保存...");
    private Oud2Node? _root;
    private string _path = "";
    private DiffResult? _result;

    private static Button Button(string text) => new() { Text = text, AutoSize = true, Padding = new(8, 2, 8, 2) };

    public MainForm(string? path)
    {
        Text = "運転課ダイヤ変換";
        Font = new Font("Yu Gothic UI", 9.75f);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1000, 640);
        MinimumSize = new Size(640, 400);
        StartPosition = FormStartPosition.CenterScreen;
        AllowDrop = true;

        var export = Button("所定ダイヤを書き出す...");
        var open = Button("開く...");
        var top = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        top.Controls.AddRange([open, _dias, _file]);
        var from = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, WrapContents = false };
        from.Controls.AddRange([new Label { Text = "ベース:", AutoSize = true, Anchor = AnchorStyles.Left }, _bases, export]);
        _bases.Items.AddRange([_base, new BaseChoice("", null)]);
        _bases.SelectedIndex = 0;
        _list.Columns.Add("種類", 90);
        _list.Columns.Add("列番", 110);
        _list.Columns.Add("内容", 480);
        _list.Columns.Add("推測したこと・注意", 280);
        _split.Panel1.Controls.Add(_list);
        _split.Panel2.Controls.Add(_notes);
        var bottom = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, WrapContents = false };
        bottom.Controls.AddRange([_save, _confirm]);
        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, Padding = new(8) };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        root.Controls.Add(from, 0, 0);
        root.Controls.Add(top, 0, 1);
        root.Controls.Add(_split, 0, 2);
        root.Controls.Add(bottom, 0, 3);
        Controls.Add(root);
        _save.Enabled = false;

        export.Click += (_, _) => Export();
        open.Click += (_, _) =>
        {
            using var d = new OpenFileDialog { Filter = "OuDiaSecond (*.oud2)|*.oud2" };
            if (d.ShowDialog(this) == DialogResult.OK) Open(d.FileName);
        };
        _bases.SelectionChangeCommitted += (_, _) => PickBase();
        _dias.SelectedIndexChanged += (_, _) => Convert();
        _confirm.CheckedChanged += (_, _) => UpdateSave();
        _save.Click += (_, _) => Save();
        DragEnter += (_, e) => e.Effect = Dropped(e) != null ? DragDropEffects.Copy : DragDropEffects.None;
        DragDrop += (_, e) => { if (Dropped(e) is { } f) BeginInvoke(() => Open(f)); };
        Resize += (_, _) => FitColumns();
        Shown += (_, _) => { FitColumns(); RestoreBase(); if (path != null) Open(path); };
    }

    private static string? Dropped(DragEventArgs e) => e.Data?.GetData(DataFormats.FileDrop) is string[] { Length: 1 } f && f[0].EndsWith(".oud2", StringComparison.OrdinalIgnoreCase) ? f[0] : null;

    private void FitColumns()
    {
        var rest = _list.ClientSize.Width - _list.Columns[0].Width - _list.Columns[1].Width - SystemInformation.VerticalScrollBarWidth;
        if (rest < 200) return;
        _list.Columns[2].Width = rest * 6 / 10;
        _list.Columns[3].Width = rest - _list.Columns[2].Width;
    }

    private void Fail(string message) => MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);

    // ---- ベース ----

    private void PickBase()
    {
        if (_bases.SelectedItem is not BaseChoice c || ReferenceEquals(c, _base)) return;
        if (c.Dia != null) { SetBase(c); return; }
        _bases.SelectedItem = _base; // 選ぶまでは今のベースのまま
        using var d = new OpenFileDialog { Filter = "ベース (*.oud2;Timetable.json)|*.oud2;Timetable.json", Title = "ベースを選ぶ" };
        if (d.ShowDialog(this) == DialogResult.OK) LoadBase(d.FileName);
    }

    private void LoadBase(string path)
    {
        UseWaitCursor = true;
        try { SetBase(new BaseChoice(path, BaseDia.Load(path))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { Fail($"ベース {Path.GetFileName(path)}: {e.Message}"); }
        finally { UseWaitCursor = false; }
    }

    private void SetBase(BaseChoice c)
    {
        _base = c;
        // 選んだファイルは1つだけ並べる（内蔵のもの・選んだファイル・ファイルを選ぶ）
        if (c.Path.Length > 0)
        {
            if (_bases.Items.Count > 2) _bases.Items.RemoveAt(1);
            _bases.Items.Insert(1, c);
        }
        _bases.SelectedItem = c;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
            File.WriteAllText(Settings, c.Path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 保存できなくても、次の起動時に選び直せばよい
        if (_root != null) Convert();
    }

    private void RestoreBase()
    {
        string path;
        try { path = File.Exists(Settings) ? File.ReadAllText(Settings).Trim() : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        if (path.Length > 0) LoadBase(path);
    }

    private void Export()
    {
        using var d = new SaveFileDialog { Filter = "OuDiaSecond (*.oud2)|*.oud2", FileName = $"所定ダイヤ_{Dia.Hash}.oud2" };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try { Oud2Export.Save(Dia, d.FileName); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail($"書き出せませんでした: {e.Message}"); }
    }

    private void Open(string path)
    {
        try { _root = Oud2Node.Load(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException) { Fail($"{Path.GetFileName(path)}: {e.Message}"); return; }
        _path = path;
        _file.Text = Path.GetFileName(path);
        // ダイヤが2つ以上あれば選ぶ（所定ダイヤを複製して編集したファイル。最初は、書き出したままの名前でない最後のもの）
        var names = Oud2Sheet.DiaNames(_root);
        _dias.Items.Clear();
        _dias.Items.AddRange([.. names]);
        _dias.Visible = names.Count > 1;
        if (names.Count == 0) { Fail($"{Path.GetFileName(path)}: ダイヤがありません"); Clear(); return; }
        _dias.SelectedIndex = names.FindLastIndex(n => n != Oud2Export.DiaName) is var i and >= 0 ? i : names.Count - 1;
    }

    private void Clear()
    {
        _result = null;
        _list.Items.Clear();
        _notes.Items.Clear();
        _confirm.Visible = false;
        UpdateSave();
    }

    private void Convert()
    {
        Clear();
        if (_root == null || _dias.SelectedIndex < 0) return;
        try { _result = Converter.Run(_root, Dia, _dias.SelectedIndex, Path.GetFileNameWithoutExtension(_path)); }
        catch (FormatException e) { Fail($"{Path.GetFileName(_path)}: {e.Message}"); return; }
        _list.BeginUpdate();
        foreach (var i in _result.Items)
        {
            var item = new ListViewItem([i.Category, i.Number, i.Detail, i.Guess]) { ToolTipText = i.Guess.Length > 0 ? $"{i.Detail}\n{i.Guess}" : i.Detail };
            if (i.Category == Converter.Cancel) item.ForeColor = Color.Firebrick;
            _list.Items.Add(item);
        }
        if (_result.Items.Count == 0 && _result.Errors.Count == 0) _list.Items.Add(new ListViewItem(["", "", "ベースとの差分はありません", ""]));
        _list.EndUpdate();
        foreach (var e in _result.Errors) _notes.Items.Add("✖ " + e);
        foreach (var w in _result.Warnings) _notes.Items.Add("⚠ " + w);
        _split.Panel2Collapsed = _notes.Items.Count == 0;
        if (!_split.Panel2Collapsed) _split.SplitterDistance = Math.Max(100, _split.Height - Math.Min(200, 24 + _notes.Items.Count * _notes.ItemHeight));
        _confirm.Checked = false;
        // 注意があると反映されない変更があるので、運休と同じように確認を求める
        var checks = new List<string>();
        if (_result.Cancelled > 0) checks.Add($"運休になる{_result.Cancelled}本");
        if (_result.Warnings.Count > 0) checks.Add($"注意{_result.Warnings.Count}件");
        _confirm.Visible = checks.Count > 0 && _result.Errors.Count == 0 && _result.File.Trains.Count > 0;
        _confirm.Text = string.Join("と", checks) + "を確認しました";
        UpdateSave();
    }

    private void UpdateSave() => _save.Enabled = _result is { Errors.Count: 0, File.Trains.Count: > 0 } r && (r.Cancelled == 0 && r.Warnings.Count == 0 || _confirm.Checked);

    private void Save()
    {
        if (_result == null) return;
        using var d = new SaveFileDialog { Filter = "JSON (*.json)|*.json", FileName = Path.GetFileNameWithoutExtension(_path) + ".json", InitialDirectory = Path.GetDirectoryName(_path) };
        if (d.ShowDialog(this) != DialogResult.OK) return;
        try { File.WriteAllText(d.FileName, _result.File.ToJson()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail($"保存できませんでした: {e.Message}"); }
    }
}
