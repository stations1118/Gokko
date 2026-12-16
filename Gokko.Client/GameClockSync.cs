namespace Gokko.Client;

/// <summary>
/// ダイヤ運転中は、ゲームの時計をロープレ時刻に合わせる（実時間モード ＋ 時刻の補正 = ロープレ時刻 − このPCの今の時刻。0〜24時間のプラスで送る）。
/// 補正が、最後に送った値から2秒以上ずれたとき（管理画面で時刻を変えたときなど）・ゲームにつなぎ直したときに送り直す。
/// ロープレ時刻は秒で切り捨てて届くので、計算した補正は毎回1秒ほどの幅でぶれる。少しのずれで送り直すと、
/// そのたびにゲームの時計が1秒戻ったり進んだりする（24秒→25秒→24秒…）ので、小さいずれでは送らない。
/// フリー運転に戻ったら実時間モードを外す。コマンドは mode_request と mode_req の両方で送る
/// </summary>
public sealed class GameClockSync
{
    private bool _on;         // ゲームの実時間モードをオンにしてある
    private int? _sentOffset; // 最後に送った補正（秒。0〜86399）。null なら次に送り直す

    /// <summary>送った記録を捨てる（ゲームとの接続を張り直したとき。次の周期で送り直す）。</summary>
    public void Reset()
    {
        _on = false;
        _sentOffset = null;
    }

    /// <summary>実時間モードを外す（合わせていなければ何もしない）。</summary>
    public Task StopAsync(GameLink game) => TickAsync(game, false, null);

    public async Task TickAsync(GameLink game, bool dia, string? gameTime)
    {
        if (!game.IsConnected) { Reset(); return; }
        if (!(dia && TimeSpan.TryParse(gameTime, out var roleplay)))
        {
            if (!_on) return;
            Reset();
            try
            {
                await game.SendCommandAsync("mode_req", ["realtimemode_off"]);
                await game.SendCommandAsync("mode_request", ["realtimemode_off"]);
            }
            catch
            {
                _on = true; // 次の周期で送り直す
            }
            return;
        }

        // 補正はいつもプラス（0〜24時間）で送る。マイナスで送ると、ゲームの時計が日付を戻る向きにまたいで、
        // 「-10時」のような表示になる（例: 実際は0時、ロープレは13時台 → −11時間ではなく +13時間で送る）。
        // 届いた時刻は秒で切り捨てなので、本当の時刻はそこから1秒の間のどこか。真ん中（+0.5秒）で見込む
        var offset = roleplay + TimeSpan.FromSeconds(0.5) - DateTime.Now.TimeOfDay;
        var total = (int)Math.Round(offset.TotalSeconds) % 86400;
        if (total < 0) total += 86400;
        if (_on && _sentOffset is { } sent)
        {
            var diff = Math.Abs(total - sent);
            if (Math.Min(diff, 86400 - diff) < 2) return; // 0時をまたいだ差で比べる（23:59:59 と 0:00:00 は1秒差）
        }

        var turnOn = !_on;
        _on = true;
        _sentOffset = total;
        try
        {
            if (turnOn)
            {
                await game.SendCommandAsync("mode_req", ["realtimemode_on"]);
                await game.SendCommandAsync("mode_request", ["realtimemode_on"]);
            }
            await game.SendCommandAsync("realtime_offset", [(total / 3600).ToString(), (total / 60 % 60).ToString(), (total % 60).ToString()]);
        }
        catch
        {
            Reset(); // 次の周期で送り直す
        }
    }
}
