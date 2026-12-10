using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Gokko.Common;
using SherpaOnnx;

namespace Gokko.Client;

/// <summary>
/// 列車無線の聞き取りのモデル Kanaria（Apache 2.0。sherpa-onnx で読む）。
/// ・モデル（約 280MB）は exe に入れず、サーバー（GET /api/radio-asr）から初めて聞き取るときに取ってきて、%LOCALAPPDATA%\Gokko\Kanaria-（版）に置く
///   （取り終えるまでは exe に入れた Vosk で聞き取る。サーバーにモデルがなければ Vosk のまま）
/// ・exe の横に KanariaModel フォルダー（encoder.q8.onnx など）があれば、取りに行かずそれを使う（手元の試し）
/// ・読み込むと約 320MB のメモリを使う。聞き取りが要るまで読まない
/// </summary>
internal sealed class KanariaModel : IDisposable
{
    internal static string Root { get; set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gokko");
    private static readonly string LocalDirectory = Path.Combine(AppContext.BaseDirectory, "KanariaModel");
    private const long BytesPerSecond = 3_000_000; // 取ってくる速さの上限（無線・ゲームの通信を詰まらせない）

    private readonly object _gate = new();
    private Task? _preparing;
    private OfflineRecognizer? _recognizer;
    private bool _disposed;

    /// <summary>読み込み済みで、聞き取りに使える。</summary>
    public bool Ready => _recognizer != null;

    /// <summary>いまの様子（取ってきている・使えないわけ）。無線機のログに出す。</summary>
    public string Status { get; private set; } = "";

    /// <summary>まだなら、取ってきて読み込む（裏で）。何度呼んでもよい。</summary>
    public void Prepare()
    {
        lock (_gate)
        {
            if (_preparing != null || _disposed) return;
            _preparing = Task.Run(PrepareAsync);
        }
    }

    private async Task PrepareAsync()
    {
        try
        {
            var dir = Directory.Exists(LocalDirectory) && File.Exists(Path.Combine(LocalDirectory, "encoder.q8.onnx")) ? LocalDirectory : await DownloadAsync();
            if (dir == null) return;
            Status = "聞き取りのモデルを読み込んでいます";
            var hotwords = Path.Combine(Path.GetTempPath(), "gokko-radio-hotwords.txt");
            await File.WriteAllLinesAsync(hotwords, RadioAsrManifest.Hotwords());
            var cfg = new OfflineRecognizerConfig();
            cfg.FeatConfig.SampleRate = TrainRadioFormat.SampleRate;
            cfg.FeatConfig.FeatureDim = 80;
            cfg.ModelConfig.Transducer.Encoder = Path.Combine(dir, "encoder.q8.onnx");
            cfg.ModelConfig.Transducer.Decoder = Path.Combine(dir, "decoder.onnx");
            cfg.ModelConfig.Transducer.Joiner = Path.Combine(dir, "joiner.onnx");
            cfg.ModelConfig.Tokens = Path.Combine(dir, "tokens.txt");
            cfg.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 4, 1, 2); // ゲームの邪魔をしない
            cfg.ModelConfig.Provider = "cpu";
            cfg.ModelConfig.ModelType = "transducer";
            cfg.ModelConfig.ModelingUnit = "cjkchar";
            cfg.ModelConfig.Debug = 0;
            cfg.DecodingMethod = "modified_beam_search"; // ホットワード（駅名など）を使うため
            cfg.MaxActivePaths = 4;
            cfg.HotwordsFile = hotwords;
            cfg.HotwordsScore = 3;
            var recognizer = new OfflineRecognizer(cfg);
            lock (_gate)
            {
                if (_disposed) { recognizer.Dispose(); return; }
                _recognizer = recognizer;
            }
            Status = "";
        }
        catch (Exception ex)
        {
            Status = "Kanaria を使えません: " + ex.Message; // Vosk のまま聞き取る
        }
    }

    /// <summary>サーバーからモデルを取ってくる（取ってあればそのまま）。サーバーにモデルがなければ null。</summary>
    private async Task<string?> DownloadAsync()
    {
        var server = ServerAddress.Current.TrimEnd('/');
        RadioAsrManifest? manifest;
        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) })
            manifest = await http.GetFromJsonAsync<RadioAsrManifest>(server + RadioAsrManifest.Path, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (manifest is not { Version.Length: > 0 } || manifest.Files.Count == 0) { Status = "サーバーに Kanaria のモデルがありません"; return null; }

        var dir = Path.Combine(Root, "Kanaria-" + manifest.Version);
        if (File.Exists(Path.Combine(dir, "ok"))) return dir;
        var temp = dir + ".part";
        Directory.CreateDirectory(temp);
        using (var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            foreach (var file in manifest.Files.Where(f => RadioAsrManifest.Names.Contains(f.Name)))
            {
                var path = Path.Combine(temp, file.Name);
                if (File.Exists(path) && new FileInfo(path).Length == file.Size && await Sha256Async(path) == file.Sha256) continue; // 前に取り終えた分
                Status = $"聞き取りのモデル（{file.Name}）を取ってきています";
                await DownloadFileAsync(http, $"{server}{RadioAsrManifest.Path}/{Uri.EscapeDataString(file.Name)}", path);
                if (new FileInfo(path).Length != file.Size || await Sha256Async(path) != file.Sha256)
                {
                    File.Delete(path);
                    throw new IOException($"{file.Name} が壊れていました");
                }
            }
        await File.WriteAllTextAsync(Path.Combine(temp, "ok"), manifest.Version);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.Move(temp, dir);
        // 古い版は消す
        foreach (var old in Directory.GetDirectories(Root, "Kanaria-*"))
            if (!string.Equals(old, dir, StringComparison.OrdinalIgnoreCase) && !old.EndsWith(".part", StringComparison.Ordinal))
                try { Directory.Delete(old, true); } catch { }
        return dir;
    }

    private async Task DownloadFileAsync(HttpClient http, string url, string path)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync();
        await using var target = File.Create(path);
        var buffer = new byte[81920];
        var started = Environment.TickCount64;
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer)) > 0)
        {
            if (_disposed) throw new OperationCanceledException();
            await target.WriteAsync(buffer.AsMemory(0, n));
            total += n;
            var ahead = total * 1000 / BytesPerSecond - (Environment.TickCount64 - started);
            if (ahead > 50) await Task.Delay((int)Math.Min(ahead, 1000));
        }
    }

    private static async Task<string> Sha256Async(string path)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s)).ToLowerInvariant();
    }

    /// <summary>区切った声（16kHz・モノラル・16bit）を読む。読み込んでいなければ null。</summary>
    public string? Recognize(short[] samples)
    {
        var recognizer = _recognizer;
        if (recognizer == null) return null;
        var f = new float[samples.Length];
        for (var i = 0; i < samples.Length; i++) f[i] = samples[i] / 32768f;
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(TrainRadioFormat.SampleRate, f);
        recognizer.Decode(stream);
        return stream.Result.Text.Trim();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _recognizer?.Dispose();
            _recognizer = null;
        }
    }
}
