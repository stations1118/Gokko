using System.Diagnostics;
using System.Net.Http.Json;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Gokko.Client;

/// <summary>
/// サンドボックス（新機能を本番に載せる前に試すサーバー）用のクライアント。
/// ソースは本番用と同じで、ビルドのときに -p:GokkoSandbox=名前 を渡したものだけがサンドボックス用になる（exe は GokkoSandbox.exe）。
/// 本番用との違い:
/// ・接続先は ServerAddress.Sandbox.cs（git には上げない。なければビルドを止める）
/// ・設定とログインは %APPDATA%\GokkoSandbox に分ける（本番のログインを上書きしない・サンドボックスに送らない）
/// ・自動更新を見に行かない（本番の版に入れ替わらない）
/// ・ウィンドウの題の頭と、題の帯・ふちの色でサンドボックスと分かるようにする。本番に戻る10分前に知らせる
/// ・本番用と同時には起動できない（同じゲームを両方が動かしてしまうため）
/// </summary>
internal static class SandboxClient
{
    /// <summary>試している機能の名前（例: route-ui）。本番用のクライアントでは空。</summary>
    internal static string Name { get; } =
        typeof(SandboxClient).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GokkoSandbox")?.Value ?? "";

    internal static bool Enabled => Name.Length > 0;

    /// <summary>サーバーに名乗る「名前/版」。サンドボックスのサーバーは、決めた版でなければ参加を断る。本番用は空。</summary>
    internal static string Build => Enabled ? Name + "/" + (ClientUpdate.Current.Length > 0 ? ClientUpdate.Current : "dev") : "";

    /// <summary>%APPDATA% の下の、設定を置くフォルダの名前。</summary>
    internal static string ConfigFolder => Enabled ? "GokkoSandbox" : "GokkoClient";

    private const string TitleMark = "【サンドボックス】";
    private static readonly Color Orange = Color.FromArgb(0xf0, 0x8c, 0x00);
    private static readonly Color Ink = Color.FromArgb(0x1a, 0x12, 0x00);

    private static Mutex? _running; // 終わるまで持っておく
    private static Icon? _icon;
    private static bool _noticed;

    /// <summary>もう片方（本番用・サンドボックス用）のクライアントが動いていれば、知らせて true を返す。</summary>
    internal static bool OtherIsRunning()
    {
        const string main = "Gokko.Client.Main", sandbox = "Gokko.Client.Sandbox";
        _running = new Mutex(false, Enabled ? sandbox : main);
        var other = Mutex.TryOpenExisting(Enabled ? main : sandbox, out var m);
        m?.Dispose();
        // 前に配った本番用は名乗らないので、exe の名前でも見る
        if (Enabled && !other) other = Process.GetProcessesByName("GokkoClient").Length > 0;
        if (!other) return false;

        MessageBox.Show(Enabled
            ? "本番用の Gokko クライアントが動いています。終わらせてから、サンドボックス用を起動してください。"
            : "サンドボックス用の Gokko クライアントが動いています。終わらせてから、本番用を起動してください。", "Gokko", MessageBoxButtons.OK);
        return true;
    }

    /// <summary>
    /// はじめて起動したとき、本番用の設定を写す（キーの割り当て・音の設定などをやり直さなくて済むように）。
    /// 合言葉・ログインの合い札・パスワードは写さない。
    /// </summary>
    internal static void CopySettingsOnce()
    {
        if (!Enabled) return;
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var from = Path.Combine(appData, "GokkoClient");
            var to = Path.Combine(appData, ConfigFolder);
            if (Directory.Exists(to) || !File.Exists(Path.Combine(from, "client.json"))) return;

            if (System.Text.Json.JsonSerializer.Deserialize<ClientConfig>(File.ReadAllText(Path.Combine(from, "client.json"))) is not { } config) return;
            config.Password = "";
            config.TrainNumber = "";
            config.CrewPasswordProtected = "";
            config.CrewTokenProtected = "";
            config.Save(); // サンドボックス用のフォルダに書く
            var keys = Path.Combine(from, "radio-keys.json");
            if (File.Exists(keys)) File.Copy(keys, Path.Combine(to, "radio-keys.json"));
        }
        catch (Exception ex)
        {
            Program.LogError("サンドボックス: 設定の写し", ex); // 写せなければ、はじめの設定で始める
        }
    }

    /// <summary>開くウィンドウすべてに印を付け始める。画面ごとのコードは変えない（新しい画面を足しても印が付く）。</summary>
    internal static void MarkWindows()
    {
        if (!Enabled) return;
        try { _icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { /* 絵がなくても続ける */ }
        var marked = new HashSet<Form>();
        Application.Idle += (_, _) =>
        {
            foreach (var form in Application.OpenForms.Cast<Form>().ToList())
            {
                if (!marked.Add(form)) continue;
                form.FormClosed += (_, _) => marked.Remove(form);
                form.TextChanged += (_, _) => MarkTitle(form);
                form.HandleCreated += (_, _) => Paint(form);
                MarkTitle(form);
                Paint(form);
                if (_icon != null && form.ShowIcon) form.Icon = _icon;
            }
        };

        // 本番に戻る10分前に知らせる（30秒ごとに残り時間を見る）
        var timer = new System.Windows.Forms.Timer { Interval = 30_000 };
        timer.Tick += async (_, _) => await CheckTimeAsync();
        timer.Start();
    }

    private static void MarkTitle(Form form)
    {
        if (form.Text.Length > 0 && !form.Text.StartsWith(TitleMark, StringComparison.Ordinal)) form.Text = TitleMark + form.Text;
    }

    /// <summary>題の帯とふちを橙色にする（Windows 11 だけ。10 では何も起きない）。</summary>
    private static void Paint(Form form)
    {
        if (!form.IsHandleCreated) return;
        Set(34, Orange); // ふち
        Set(35, Orange); // 題の帯
        Set(36, Ink);    // 題の文字

        void Set(int what, Color c)
        {
            var value = ColorTranslator.ToWin32(c);
            try { _ = DwmSetWindowAttribute(form.Handle, what, ref value, sizeof(int)); } catch { /* 色が付かないだけ */ }
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private sealed record Info(bool Enabled, int? SecondsLeft);

    private static async Task CheckTimeAsync()
    {
        int? left;
        try
        {
            left = (await Http.GetFromJsonAsync<Info>(ServerAddress.Current.TrimEnd('/') + "/api/sandbox"))?.SecondsLeft;
        }
        catch
        {
            return; // つながらない間は見ない
        }

        if (left is null or > 600)
        {
            _noticed = false; // 延ばしたら、また10分前に知らせる
            return;
        }

        if (_noticed) return;
        _noticed = true;
        new SandboxNotice($"あと {Math.Max(1, (int)Math.Ceiling(left.Value / 60.0))}分で、サンドボックスを終わって本番に戻ります").Show();
    }

    /// <summary>画面の上のまん中に、20秒だけ出す知らせ。運転のじゃまをしないように、選ばれたウィンドウは変えず、クリックで消せる。</summary>
    private sealed class SandboxNotice : Form
    {
        protected override bool ShowWithoutActivation => true;

        protected override CreateParams CreateParams
        {
            get
            {
                var p = base.CreateParams;
                p.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE・WS_EX_TOOLWINDOW
                return p;
            }
        }

        public SandboxNotice(string text)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            ShowInTaskbar = false;
            BackColor = Orange;
            ForeColor = Ink;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            var label = new Label { Text = text, AutoSize = true, Padding = new Padding(18, 12, 18, 12), Font = new Font(Font.FontFamily, 13, FontStyle.Bold) };
            label.Click += (_, _) => Close();
            Controls.Add(label);
            var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
            Load += (_, _) => Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + 24);
            var timer = new System.Windows.Forms.Timer { Interval = 20_000 };
            timer.Tick += (_, _) => Close();
            FormClosed += (_, _) => timer.Dispose();
            timer.Start();
        }
    }
}
