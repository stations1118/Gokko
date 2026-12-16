using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Gokko.Client;

/// <summary>
/// クライアントの自動更新。
/// ・起動したとき（ログインの前）だけ、GitHub のリリース（タグ GokkoClientYYMMDD_NN）を見て、この exe より新しい版があれば聞く。
///   乗務中・モードを選んだあとは何もしない（取りにも行かない）
/// ・［更新する］なら zip を取ってきて、GitHub が付けている sha256 と比べ、中の exe 1つを exe のフォルダに GokkoClient.exe.new として出す。
///   動いている exe は上書きできないが名前は変えられるので、今の exe を *.old に変え、新しい方を GokkoClient.exe にして起動し直す。
///   *.old は次の起動で消す。crew-logs と設定（%APPDATA%\GokkoClient）はそのまま
/// ・版はリリースのビルドで -p:GokkoRelease=YYMMDD_NN を渡したときだけ埋め込まれる。埋め込みのない手元のビルドは見に行かない
/// </summary>
internal static class ClientUpdate
{
    /// <summary>配る exe の名前（日付は付けない）。</summary>
    internal const string ExeName = "GokkoClient.exe";

    private const string ReleasesApi = "https://api.github.com/repos/stations1118/Gokko/releases?per_page=20";
    private const string DownloadPrefix = "https://github.com/stations1118/Gokko/releases/download/";
    private const string ReleasesPage = "https://github.com/stations1118/Gokko/releases/latest";
    private static readonly Regex TagPattern = new(@"^GokkoClient(\d{6}_\d{2})$", RegexOptions.CultureInvariant);

    /// <summary>この exe の版（例: 261214_01）。手元のビルドなら空。</summary>
    internal static string Current { get; } =
        typeof(ClientUpdate).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GokkoRelease")?.Value ?? "";

    /// <summary>ログインの画面に出す版（例: ver261214_01）。手元のビルドなら空。</summary>
    internal static string VersionText => SandboxClient.Enabled ? "サンドボックス " + SandboxClient.Build : Current.Length > 0 ? "ver" + Current : "";

    private static string UpdateDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gokko", "update");

    internal sealed record Release(string Version, string Tag, string ZipUrl, string Sha256, long Size, string Notes);

    /// <summary>起動時に呼ぶ。新しい版に入れ替えて起動し直したら true（呼んだ側はそのまま終わる）。</summary>
    internal static bool Run()
    {
        if (SandboxClient.Enabled) return false; // サンドボックス用は本番のリリースを見ない（本番の版に入れ替わらないように）
        CleanupLeftovers();
        if (Current.Length == 0 || Environment.GetEnvironmentVariable("GOKKO_NO_UPDATE") is { Length: > 0 }) return false;

        Release? latest;
        try
        {
            latest = FindLatestAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Program.LogError("更新の確認", ex); // 見に行けなくても今の版で続ける
            return false;
        }
        if (latest == null || string.CompareOrdinal(latest.Version, Current) <= 0) return false;

        var notes = latest.Notes.Trim();
        if (notes.Length > 600) notes = notes[..600] + "…";
        var ask = $"新しいクライアント（版 {latest.Version}）があります。今の版は {Current} です。\n" +
                  $"更新しますか？（約 {latest.Size / 1_000_000}MB を取ってきて、入れ替えて起動し直します）" +
                  (notes.Length > 0 ? $"\n\n{notes}" : "");
        if (MessageBox.Show(ask, "Gokko（更新）", MessageBoxButtons.YesNo) != DialogResult.Yes) return false;

        try
        {
            using var form = new UpdateProgressForm(latest);
            form.ShowDialog();
            if (form.Error is { } error) throw error;
            if (form.Result is not { } fresh) return false; // 取りやめた
            SwapAndRestart(fresh);
            return true;
        }
        catch (Exception ex)
        {
            Program.LogError("更新", ex);
            if (MessageBox.Show($"更新できませんでした（今の版で続けます）。\n{ex.Message}\n\nリリースのページを開いて、手で入れ替えますか？",
                    "Gokko（更新）", MessageBoxButtons.YesNo) == DialogResult.Yes)
                try { Process.Start(new ProcessStartInfo(ReleasesPage) { UseShellExecute = true }); } catch { }
            return false;
        }
    }

    /// <summary>GitHub のリリースから、いちばん新しいクライアントの版を探す（下書き・試しの版は除く）。</summary>
    internal static async Task<Release?> FindLatestAsync()
    {
        using var http = NewHttp(TimeSpan.FromSeconds(6));
        var list = JsonNode.Parse(await http.GetStringAsync(ReleasesApi)) as JsonArray;
        Release? best = null;
        foreach (var r in list ?? new JsonArray())
        {
            if (r is null || r["draft"]?.GetValue<bool>() == true || r["prerelease"]?.GetValue<bool>() == true) continue;
            var tag = r["tag_name"]?.GetValue<string>() ?? "";
            var m = TagPattern.Match(tag);
            if (!m.Success) continue;
            var version = m.Groups[1].Value;
            if (best != null && string.CompareOrdinal(version, best.Version) <= 0) continue;
            foreach (var a in r["assets"] as JsonArray ?? new JsonArray())
            {
                var name = a?["name"]?.GetValue<string>() ?? "";
                var url = a?["browser_download_url"]?.GetValue<string>() ?? "";
                var digest = a?["digest"]?.GetValue<string>() ?? "";
                if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || !url.StartsWith(DownloadPrefix, StringComparison.Ordinal)) continue;
                if (!digest.StartsWith("sha256:", StringComparison.Ordinal)) continue; // 確かめられないものは入れない
                best = new Release(version, tag, url, digest["sha256:".Length..].ToLowerInvariant(), a?["size"]?.GetValue<long>() ?? 0, r["body"]?.GetValue<string>() ?? "");
                break;
            }
        }
        return best;
    }

    /// <summary>zip を取ってきて確かめ、exe のフォルダに GokkoClient.exe.new を出す。出したパスを返す。</summary>
    internal static async Task<string> DownloadAsync(Release release, IProgress<long> progress, CancellationToken ct)
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var fresh = Path.Combine(exeDir, ExeName + ".new");
        // 先に exe のフォルダに書けるかを見る（書けなければ取ってくる前にわかる）
        File.WriteAllBytes(fresh, Array.Empty<byte>());

        Directory.CreateDirectory(UpdateDir);
        var zip = Path.Combine(UpdateDir, release.Tag + ".zip");
        try
        {
            using (var http = NewHttp(Timeout.InfiniteTimeSpan))
            using (var response = await http.GetAsync(release.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(zip);
                var buffer = new byte[81920];
                long total = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct);
                    total += n;
                    progress.Report(total);
                }
            }

            string hash;
            await using (var s = File.OpenRead(zip))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
            if (hash != release.Sha256) throw new IOException("取ってきたファイルが壊れていました（sha256 が合いません）");

            using (var archive = ZipFile.OpenRead(zip))
            {
                var files = archive.Entries.Where(e => e.Name.Length > 0).ToList();
                if (files.Count != 1 || !files[0].Name.EndsWith(ExeName, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("zip の中身が GokkoClient の exe 1つではありません");
                files[0].ExtractToFile(fresh, overwrite: true);
            }
            return fresh;
        }
        catch
        {
            TryDelete(fresh);
            throw;
        }
        finally
        {
            TryDelete(zip);
        }
    }

    /// <summary>今の exe を *.old に変え、新しい exe を GokkoClient.exe にして起動する。</summary>
    private static void SwapAndRestart(string fresh)
    {
        var current = Environment.ProcessPath ?? throw new IOException("今の exe の場所がわかりません");
        var dir = Path.GetDirectoryName(current)!;
        var target = Path.Combine(dir, ExeName);
        var old = current + ".old";
        TryDelete(old);
        File.Move(current, old);
        try
        {
            if (File.Exists(target))
            {
                // 日付つきの名前で動いていて、別に GokkoClient.exe も置いてあった
                var stale = target + ".old";
                TryDelete(stale);
                File.Move(target, stale);
            }
            File.Move(fresh, target);
        }
        catch
        {
            if (!File.Exists(current)) File.Move(old, current);
            throw;
        }
        Process.Start(new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = dir });
    }

    /// <summary>前の更新で残った *.old（前の版の exe）を消す。前の版がまだ終わりきっていなければ、少し待って何度か試す。</summary>
    private static void CleanupLeftovers()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        if (dir == null) return;
        string[] olds;
        try
        {
            olds = Directory.GetFiles(dir, "*GokkoClient.exe.old");
        }
        catch
        {
            return;
        }
        if (olds.Length == 0) return;
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < 20 && olds.Any(File.Exists); i++)
            {
                foreach (var f in olds) TryDelete(f);
                await Task.Delay(500);
            }
        });
    }

    private static HttpClient NewHttp(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GokkoClient/" + (Current.Length > 0 ? Current : "dev"));
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 消せなければ次の機会に
        }
    }
}

/// <summary>更新の zip を取ってくるあいだの小さな窓（取りやめられる）。</summary>
internal sealed class UpdateProgressForm : Form
{
    private readonly ClientUpdate.Release _release;
    private readonly CancellationTokenSource _cancel = new();
    private readonly ProgressBar _bar = new() { Dock = DockStyle.Top, Height = 22, Maximum = 1000 };
    private readonly Label _label = new() { Dock = DockStyle.Top, Height = 28, TextAlign = ContentAlignment.MiddleLeft };

    public string? Result { get; private set; }
    public Exception? Error { get; private set; }

    public UpdateProgressForm(ClientUpdate.Release release)
    {
        _release = release;
        Text = $"Gokko（更新 {release.Version}）";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = MinimizeBox = false;
        ClientSize = new Size(420, 100);
        Padding = new Padding(12);
        var cancel = new Button { Text = "取りやめる", Dock = DockStyle.Bottom, Height = 30 };
        cancel.Click += (_, _) => _cancel.Cancel();
        Controls.Add(cancel);
        Controls.Add(_bar);
        Controls.Add(_label);
        _label.Text = "新しいクライアントを取ってきています…";
        Shown += async (_, _) => await RunAsync();
        FormClosing += (_, _) => _cancel.Cancel();
    }

    private async Task RunAsync()
    {
        var progress = new Progress<long>(done =>
        {
            if (_release.Size > 0) _bar.Value = (int)Math.Clamp(done * 1000 / _release.Size, 0, 1000);
            _label.Text = $"新しいクライアントを取ってきています… {done / 1_000_000} / {_release.Size / 1_000_000}MB";
        });
        try
        {
            Result = await ClientUpdate.DownloadAsync(_release, progress, _cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // 取りやめた
        }
        catch (Exception ex)
        {
            Error = ex;
        }
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cancel.Dispose();
        base.Dispose(disposing);
    }
}
