using Gokko.Common;

namespace Gokko.Client;

/// <summary>
/// サーバーが求めた信号の現示（他の参加者の在線で落とす分）を、自分のゲームに反映する（在線共有モード）。
/// ・SetSignalPhases [信号名, 現示, ...] で、変わったものだけ送る。指示がなくなった信号は None（ゲームの現示に戻す）を送る
/// ・ゲームのシナリオの読み込みなどで現示が戻ることがあるので、3秒ごとに全部送り直す
/// ・ゲームは「今より低い現示」しか受け付けないので、ゲーム自身の判断（進路など）と低い方が表示される
/// ・運転画面の外にいる間・シナリオを閉じた・ゲームとつなぎ直したときは、停止を送っていた信号機を覚えておき、
///   運転画面に戻ったら、そのとき指示のない信号機に None を送る（送らないと、ゲームの中で停止のまま残る。
///   12/7 本番: 運転画面を出ている間に4番線の自動運転列車が出ていき、大道寺下り場内12L が約28分開かなかった）
/// </summary>
public sealed class SignalApplier
{
    private static readonly TimeSpan ResendAll = TimeSpan.FromSeconds(3);

    private Dictionary<string, string> _sent = new();
    private DateTime _lastFullUtc = DateTime.MinValue;

    /// <summary>送った記録を捨てたときに停止などを送っていた信号機。運転画面に戻ったら、指示がなければ None を送る。</summary>
    private readonly HashSet<string> _stale = new();

    /// <summary>送った現示の記録を捨てる（シナリオを閉じた・ゲームとつなぎ直したとき。次の周期で全部送り直す）。</summary>
    public void Reset()
    {
        Forget();
        _lastFullUtc = DateTime.MinValue;
    }

    /// <summary>送った記録を捨てる。None 以外を送っていた信号機は、あとで None を送るために覚えておく。</summary>
    private void Forget()
    {
        foreach (var (name, phase) in _sent)
            if (phase != "None") _stale.Add(name);
        _sent.Clear();
    }

    public async Task TickAsync(GameLink link, ClientState? state)
    {
        if (!link.IsConnected || link.Latest is not { InGame: true })
        {
            Forget();
            return;
        }

        var desired = (state?.Signals ?? new List<SignalCommand>()).ToDictionary(s => s.Name, s => s.Phase);
        var now = DateTime.UtcNow;
        var full = now - _lastFullUtc >= ResendAll;

        var args = new List<string>();
        foreach (var (name, phase) in desired)
            if (full || !_sent.TryGetValue(name, out var p) || p != phase) args.AddRange([name, phase]);
        foreach (var name in _sent.Keys.Where(n => !desired.ContainsKey(n))) args.AddRange([name, "None"]);
        // 運転画面の外にいた間などに停止を送っていて、今は指示のない信号機: ゲームの中に残った停止を解く
        var stale = _stale.Where(n => !desired.ContainsKey(n) && !_sent.ContainsKey(n)).ToList();
        foreach (var name in stale) args.AddRange([name, "None"]);

        if (args.Count == 0)
        {
            _stale.Clear();
            if (full) _lastFullUtc = now;
            return;
        }

        try
        {
            await link.SendCommandAsync("SetSignalPhases", args.ToArray());
            _sent = desired;
            _stale.Clear(); // 指示のあるものは desired で送った。ないものは None を送った
            if (full) _lastFullUtc = now;
        }
        catch
        {
            // 次の周期で送り直す
        }
    }

    /// <summary>落としていた信号をすべてゲームの現示に戻す（在線共有モードをやめるとき・終了時）。</summary>
    public async Task ClearAllAsync(GameLink link)
    {
        var names = _sent.Keys.Concat(_stale).Distinct().ToList();
        if (names.Count == 0 || !link.IsConnected) return;
        try
        {
            await link.SendCommandAsync("SetSignalPhases", names.SelectMany(n => new[] { n, "None" }).ToArray());
        }
        catch
        {
            // 接続が切れていれば送れない
        }

        _sent.Clear();
        _stale.Clear();
    }
}
