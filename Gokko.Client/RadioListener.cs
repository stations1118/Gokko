using System.Text.Json;
using System.Threading.Channels;
using Gokko.Common;
using Vosk;

namespace Gokko.Client;

/// <summary>
/// 列車無線の聞き取り（Kanaria・Vosk）。自動の相手（自動運転列車・自動の司令）と話しているあいだ、自分が話した声を文字にしてサーバーへ送る。
/// ・Kanaria（<see cref="KanariaModel"/>）: サーバーから取ってきたモデルで読む。声は <see cref="RadioSpeechSegmenter"/> でひとことずつに区切って読む。
///   Vosk より聞き取りがよい（2026-12-11 の試しで、司令員の言い方 184 文が 86% → 98%）。取り終えて読み込むまでは、下の Vosk で聞き取る
/// ・モデルは exe に埋め込んだ zip（vosk-model-small-ja-0.22）。初めて聞き取るときに AppData へ取り出す。なければ <see cref="Available"/> が false になり、無線機は報告ボタンを出す
/// ・モデルは初めて聞き取るときに読む（約 100MB のメモリ。使わない人には読まない）
/// ・声はノイズゲートが開いているあいだのひとこと分。ゲートが閉じたら1回分として結果を出す（<see cref="Heard"/>）。
///   ゲートが開いたままでも、Vosk が息つぎを見つけたらそこで1回分として出す（送話が開きっぱなしの人のため）
/// ・文は自由に聞き取り（位置・列番など決まっていない部分を含むので、言葉を一覧に絞らない）、言い回しの一覧（<see cref="RadioPhrases"/>）と照らして ID を付ける
/// ・司令機は、駅名だけに絞った聞き取り（StationListener）も並べてかけ、抑止の駅を Station に入れる（館浜電鉄の駅名はモデルの語彙にないため）
/// ・音の処理は音の流れとは別のスレッドで行う（マイクの 40ms ごとの処理を止めない）
/// </summary>
public sealed class RadioListener : IDisposable
{
    private const string ModelResource = "VoskModel.zip";
    private static readonly long ModelResourceLength = ResourceLength();

    /// <summary>
    /// モデルの場所。exe に埋め込んだ zip（<see cref="ModelResource"/>）があれば、%LOCALAPPDATA%\Gokko\VoskModel-（zip の大きさ）へ取り出して使う
    /// （exe の横には出さない。モデルを替えれば大きさが変わり、別のフォルダーに取り出し直す）。埋め込みがなければ exe の横の VoskModel（手元の試し）。
    /// </summary>
    private static readonly string ModelDirectory = ModelResourceLength > 0
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gokko", $"VoskModel-{ModelResourceLength}")
        : Path.Combine(AppContext.BaseDirectory, "VoskModel");

    private static long ResourceLength()
    {
        try
        {
            using var s = typeof(RadioListener).Assembly.GetManifestResourceStream(ModelResource);
            return s?.Length ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>埋め込みのモデルをまだ取り出していなければ取り出す（途中で止まっても半端なフォルダーを使わないよう、別名に出してから名前を替える）。</summary>
    private static void ExtractModel()
    {
        if (ModelResourceLength == 0 || File.Exists(Path.Combine(ModelDirectory, "README"))) return;
        var temp = ModelDirectory + ".part";
        if (Directory.Exists(temp)) Directory.Delete(temp, true);
        using (var s = typeof(RadioListener).Assembly.GetManifestResourceStream(ModelResource)!)
            System.IO.Compression.ZipFile.ExtractToDirectory(s, temp);
        if (Directory.Exists(ModelDirectory)) Directory.Delete(ModelDirectory, true);
        Directory.Move(temp, ModelDirectory);
        // 古い版のモデル（大きさ違い）は消す
        foreach (var old in Directory.GetDirectories(Path.GetDirectoryName(ModelDirectory)!, "VoskModel-*"))
            if (!string.Equals(old, ModelDirectory, StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(old, true); } catch { }
    }

    private readonly Channel<(long CallId, short[]? Samples)> _frames = Channel.CreateUnbounded<(long, short[]?)>(new() { SingleReader = true });
    private readonly RadioPhraseTo _to;
    private readonly CancellationTokenSource _stop = new();
    private Model? _model;
    private VoskRecognizer? _recognizer;
    private StationListener? _stations; // 司令機だけ: 駅名だけに絞った聞き取り（抑止の駅）
    private readonly KanariaModel _kanaria = new();
    private readonly RadioSpeechSegmenter _segmenter = new();
    private bool? _useKanaria; // いまのひとことを Kanaria で読むか（ひとことの初めに決める。null は未定）
    private long _activeCall; // 聞いているひとことの通話（0 なら聞いていない）
    private volatile bool _failed;

    /// <summary>聞き取った（ひとこと分）。音のスレッドではない所から呼ぶ。</summary>
    public event Action<RadioHeard>? Heard;

    /// <param name="to">言い回しの向き（司令機は自動運転列車へ、運転士・車掌は自動の司令へ）。</param>
    public RadioListener(RadioPhraseTo to)
    {
        _to = to;
        _ = Task.Run(RunAsync);
    }

    /// <summary>聞き取りが使えるか（モデルがあり、読めなかったことがない）。</summary>
    public bool Available => _kanaria.Ready || (!_failed && (ModelResourceLength > 0 || File.Exists(Path.Combine(ModelDirectory, "README"))));

    /// <summary>使えないときのわけ（無線機に出す）。</summary>
    public string Problem { get; private set; } = "";

    /// <summary>話している声 40ms 分（16kHz・モノラル・16bit）。音のスレッドから呼ぶ。</summary>
    public void Feed(long callId, short[] samples)
    {
        if (!Available) return;
        _activeCall = callId;
        _frames.Writer.TryWrite((callId, samples));
    }

    /// <summary>ひとことが終わった（ゲートが閉じた・相手が人に替わった）。聞いていなければ何もしない。</summary>
    public void End()
    {
        if (_activeCall == 0) return;
        _frames.Writer.TryWrite((_activeCall, null));
        _activeCall = 0;
    }

    private async Task RunAsync()
    {
        try
        {
            var samplesInUtterance = 0;
            await foreach (var (callId, samples) in _frames.Reader.ReadAllAsync(_stop.Token))
            {
                _kanaria.Prepare(); // 初めて聞き取るときに、Kanaria のモデルを取ってきて読み込む（裏で）
                if (samples == null && _useKanaria == null) { samplesInUtterance = 0; continue; } // 聞いている途中のひとことがない
                if (samples != null && _useKanaria == null)
                {
                    _useKanaria = _kanaria.Ready;
                    if (_useKanaria == true) DropVosk(); // 以後は Kanaria だけ（Vosk の約 100MB を空ける）
                }
                if (_useKanaria == true)
                {
                    if (samples != null)
                    {
                        foreach (var piece in _segmenter.Push(samples)) EmitKanaria(piece, callId);
                        continue;
                    }
                    if (_segmenter.Flush() is { } rest) EmitKanaria(rest, callId);
                    _useKanaria = null;
                    continue;
                }

                if (!EnsureModel()) continue;
                string json;
                if (samples != null)
                {
                    var ended = _recognizer!.AcceptWaveform(samples, samples.Length);
                    _stations?.Feed(samples);
                    samplesInUtterance += samples.Length;
                    // Vosk が息つぎ（無音）を見つけたら、ゲートが開いたままでもそこで1回分として送る。
                    // ノイズゲートが閉じない（送話が開きっぱなし）と、通話を切るまで何も送れず、切ったあとに送っても通話が終わっていて捨てられていた（本番 2026-12-10）
                    if (!ended) continue;
                    json = _recognizer.Result();
                }
                else
                {
                    json = _recognizer!.FinalResult();
                    _recognizer.Reset();
                }
                _useKanaria = null; // 区切れたので、次のひとことは Kanaria が使えればそちらで
                var station = _stations?.End();
                var enough = samplesInUtterance >= TrainRadioFormat.SampleRate / 4; // 0.25 秒より短い音（咳・物音）は送らない
                samplesInUtterance = 0;
                if (enough && Parse(json, callId, station) is { } heard) Heard?.Invoke(heard);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Fail("聞き取りが止まりました: " + ex.Message);
        }
    }

    private bool EnsureModel()
    {
        if (_recognizer != null) return true;
        if (_failed) return false;
        try
        {
            ExtractModel();
            Vosk.Vosk.SetLogLevel(-1);
            _model = new Model(ModelDirectory);
            _recognizer = new VoskRecognizer(_model, TrainRadioFormat.SampleRate);
            _recognizer.SetMaxAlternatives(RadioHeard.MaxAlternatives);
            if (_to == RadioPhraseTo.Train) _stations = StationListener.TryCreate(_model);
            return true;
        }
        catch (Exception ex)
        {
            Fail("聞き取りのモデルを読めませんでした: " + ex.Message);
            return false;
        }
    }

    /// <summary>区切ったひとことを Kanaria で読んで送る。</summary>
    private void EmitKanaria(short[] samples, long callId)
    {
        string? text;
        try
        {
            text = _kanaria.Recognize(samples);
        }
        catch (Exception)
        {
            return; // 1回分を捨てるだけ（聞き取りは止めない）
        }
        if (string.IsNullOrWhiteSpace(text)) return;
        Heard?.Invoke(new RadioHeard
        {
            CallId = callId,
            Text = Cut(text),
            Phrase = RadioPhrases.Match(text, _to)?.Id,
            Source = RadioHeard.SourceKanaria
        });
    }

    /// <summary>Kanaria に替えたので、Vosk を捨てる。</summary>
    private void DropVosk()
    {
        _stations?.Dispose();
        _stations = null;
        _recognizer?.Dispose();
        _recognizer = null;
        _model?.Dispose();
        _model = null;
    }

    private void Fail(string problem)
    {
        _failed = true;
        Problem = problem;
    }

    /// <summary>Vosk の結果（{"alternatives":[{"text":…,"confidence":…}]} か {"text":…}）を、送る形にする。文が空なら null。</summary>
    private RadioHeard? Parse(string json, long callId, string? station)
    {
        var list = new List<(string Text, double Confidence)>();
        using (var doc = JsonDocument.Parse(json))
        {
            if (doc.RootElement.TryGetProperty("alternatives", out var alts))
                foreach (var a in alts.EnumerateArray())
                    list.Add((a.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "", a.TryGetProperty("confidence", out var c) && c.TryGetDouble(out var d) ? d : -1));
            else if (doc.RootElement.TryGetProperty("text", out var text))
                list.Add((text.GetString() ?? "", -1));
        }
        list = list.Where(x => x.Text.Trim().Length > 0).ToList();
        if (list.Count == 0) return null;

        var texts = list.Select(x => x.Text.Trim()).ToList();
        var phrase = texts.Select(t => RadioPhrases.Match(t, _to)).FirstOrDefault(p => p != null);
        return new RadioHeard
        {
            CallId = callId,
            Text = Cut(texts[0]),
            Alternatives = texts.Skip(1).Select(Cut).Distinct().Take(RadioHeard.MaxAlternatives).ToList(),
            Phrase = phrase?.Id,
            Station = station,
            Confidence = -1, // Vosk の候補の値は確からしさ（0〜1）ではないので送らない
            Source = RadioHeard.SourceVosk
        };
    }

    private static string Cut(string s) => s.Length > RadioHeard.MaxText ? s[..RadioHeard.MaxText] : s;

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        _frames.Writer.TryComplete();
        _stations?.Dispose();
        _recognizer?.Dispose();
        _model?.Dispose();
        _kanaria.Dispose();
    }
}
