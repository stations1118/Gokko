using System.Text;

namespace Gokko.Client;

/// <summary>
/// 乗降促進のボタンをゲームへ送る。呼ぶ側は「鳴らす・止める」だけを伝え、ゲームの「乗降促進ボタン動作」の違いはここで吸収する。
/// ・Alternate 以外: 鳴らす間、押したままにする
/// ・Alternate（1回押すと鳴り続け、もう1回押すと止まる）: 鳴らし始めと止めるときに、1回ずつ押して離す
/// Alternate では余分に押すと逆に鳴り始めるので、止める押下は自分が鳴らした分だけ送る。
/// ゲームのキーで直接押された分は分からない（鳴動状態を TrainCrewInput で読めないため）。
/// </summary>
public sealed class JoukouPush(Func<bool, bool> send, Func<bool> isAlternate)
{
    /// <summary>1回の押下の長さと、次に押すまでの間隔（ms）。</summary>
    public const int PulseMs = 100, GapMs = 100;

    private bool _alternate; // 鳴らし始めたときの動作。途中でゲームの設定が変わっても、止めるまで変えない
    private bool _want, _ringing, _down, _paused;
    private long _nextMs;    // この時刻までは、離さない・次を押さない

    /// <summary>まだ送っていない押下・離しがない。</summary>
    public bool Idle => !_down && (!_alternate || _want == _ringing);

    public void Set(bool on, long now)
    {
        if (on && !_want && !_ringing && !_down) _alternate = isAlternate();
        _want = on;
        if (_alternate) Step(now);
        else send(on);
    }

    /// <summary>毎周期呼ぶ。ポーズ中の押下はゲームに効かないおそれがあるので、再開まで待つ。</summary>
    public void Tick(bool inGame, bool paused, long now)
    {
        _paused = paused;
        if (!_alternate) return;
        if (!inGame)
        {
            // 運転画面を出たら音も終わっている。次のシナリオで余分に押さないように忘れる
            _want = _ringing = false;
            if (_down) { send(false); _down = false; }
            return;
        }
        Step(now);
    }

    private void Step(long now)
    {
        if (now < _nextMs) return;
        if (_down)
        {
            send(false);
            _down = false;
            _nextMs = now + GapMs;
        }
        else if (_want != _ringing && !_paused && send(true))
        {
            _down = true;
            _ringing = _want;
            _nextMs = now + PulseMs;
        }
    }
}

/// <summary>ゲームの設定ファイル（SystemSettings.sav）の「乗降促進ボタン動作」。通勤車（jousokuPush）と特急車（jousokuPushLtd）で別に設定されている。</summary>
public sealed record JoukouGameSetting(bool Commuter, bool LimitedExpress)
{
    public static string FilePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "AppData", "LocalLow", "MizotsukiRail_Acty", "TrainCrew", "SystemSettings.sav");

    /// <summary>Alternate か。車両の形式で通勤車・特急車を分ける（特急車は 50000形）。</summary>
    public bool IsAlternate(IEnumerable<string> carModels) =>
        carModels.Any(m => m.StartsWith("50000", StringComparison.Ordinal)) ? LimitedExpress : Commuter;

    /// <summary>設定ファイルを読む。読めなければ null。</summary>
    public static JoukouGameSetting? Load(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(file);
            return Parse(reader.ReadToEnd());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>中身は、先頭の1文字のあとに「キー=値」の行を base64 にしたもの。乗降促進の行がなければ null。</summary>
    public static JoukouGameSetting? Parse(string text)
    {
        if (text.Length < 2) return null;
        string[] lines;
        try { lines = Encoding.UTF8.GetString(Convert.FromBase64String(text[1..])).Split('\n', StringSplitOptions.TrimEntries); }
        catch (FormatException) { return null; }
        string? Value(string key) => lines.FirstOrDefault(l => l.StartsWith(key + "=", StringComparison.Ordinal))?[(key.Length + 1)..];
        var commuter = Value("jousokuPush");
        return commuter == null ? null : new(commuter == "Alternate", (Value("jousokuPushLtd") ?? commuter) == "Alternate");
    }
}
