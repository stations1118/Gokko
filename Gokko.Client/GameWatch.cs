namespace Gokko.Client;

/// <summary>
/// シナリオ中の見張り: ゲームとの接続が切れたまま（10秒）か、つながっているのにデータが来ない（10秒）なら、つなぎ直しどきと知らせる。
/// 手で「ゲーム切断」を押したあとは知らせない。つなぎ直すのは呼ぶ側。
/// </summary>
public sealed class GameWatch
{
    private bool _inScenario; // シナリオ中（運転画面・一時停止・読み込み）。ゲームとの接続が切れても、メニューなどを見るまでは true のまま
    private DateTime? _lostAt; // ゲームとの接続が切れた時刻（つながっていれば null）
    private bool _lostRestarted; // 切れている間に、見張りで張り直したか
    private DateTime _next = DateTime.MinValue; // 次につなぎ直してよい時刻

    /// <summary>接続を張り直した（切れてからの時間を数え直す）。</summary>
    public void Restarted() => _lostAt = null;

    /// <summary>毎周期: つなぎ直すなら、その知らせの文を返す（要らなければ null）。</summary>
    public string? Check(GameLink link)
    {
        var connected = link.IsConnected;
        var game = link.Latest;
        if (connected && game != null)
        {
            if (game.Screen is "MainGame" or "MainGame_Pause" or "MainGame_Loading") _inScenario = true;
            else if (game.Screen.Length > 0) _inScenario = false; // メニュー・タイトル・結果画面など
        }

        if (connected)
        {
            _lostAt = null;
            _lostRestarted = false;
        }
        else _lostAt ??= DateTime.UtcNow;

        if (!_inScenario || link.Stopped || DateTime.UtcNow < _next) return null;
        // 切れたままのときは、1回だけ張り直す（そのあとも 3秒おきに自動でつなぎに行く。ゲームを閉じたときに、知らせを出し続けないように）
        var lost = !connected && !_lostRestarted && DateTime.UtcNow - _lostAt > TimeSpan.FromSeconds(10);
        // 運転画面では 0.1 秒おきに届く。読み込み中は数秒あくことがあるので、見ない
        var silent = connected && game?.Screen != "MainGame_Loading" && link.SecondsSinceData > 10;
        if (!lost && !silent) return null;

        _next = DateTime.UtcNow.AddSeconds(15); // つなぎ直しの途中で、また張り直さないように
        if (lost) _lostRestarted = true;
        return silent
            ? "TRAIN CREW からデータが届かないため、つなぎ直します"
            : "TRAIN CREW との接続が切れていたため、つなぎ直します";
    }
}
