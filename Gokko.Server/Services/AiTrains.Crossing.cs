namespace Gokko.Server.Services;

/// <summary>
/// 自動運転列車と踏切の特発（特殊発光信号機の作動。<see cref="IncidentManager"/>）。
///
/// ・道筋の先に、特発が出ている踏切があり、踏切まで <see cref="CrossingSight"/> 以内なら、特発を見たとして踏切の <see cref="CrossingMargin"/> 手前で止まる。
///   踏切の位置は、踏切の手前で最後に通る信号機の区間の始まり＋その信号機から踏切までの距離（Data/CrossingStops.csv。<see cref="CrossingStops"/>）。
/// ・ふつうのブレーキで止まりきれない近さで見えたら、強めのブレーキ（<see cref="CrossingEmergencyDecel"/> まで）で止まる。それでも踏切の手前で止まりきれなければ、
///   止まれる所で止まる。先頭がもう踏切を過ぎていれば止まらない。
/// ・止まっている間は特発が復帰するのを待ち、復帰したら <see cref="CrossingConfirmSeconds"/> 確かめてから動き出す。
///   止まりきる前に復帰した（一瞬の作動）ときも、いったん止まってから確かめる（ユーザーが決めた。2026-12-05）。
/// ・駅に止まっている・入換中の列車は見ない。踏切より手前に止まる駅があれば、その駅を出てから見る（踏切が番線のすぐ先なら、番線を出たところで止まる）。
/// ・止まっている・確かめている間は、防護無線と同じく遅れに数えない（司令員不在で10分遅れたら消す決まりで消さない）。
///
/// 深刻な特発で防護無線を出す・司令へ知らせるのは、あとで <see cref="OnCrossingSeen"/> と <see cref="OnCrossingCleared"/> に足す。
/// </summary>
public sealed partial class AiTrains
{
    private const double CrossingSight = 800;           // 特発が見える距離（m。踏切まで）
    private const double CrossingMargin = 20;           // 踏切の何 m 手前で止まるか
    private const double CrossingEmergencyDecel = 1.25; // m/s²（踏切の特発が近くで見えたときのブレーキ。約 4.5km/h/s）
    private const double CrossingConfirmSeconds = 20;   // 復帰してから動き出すまで（ロープレ時刻の秒）
    private const double CrossingApproachSpeed = 45 / 3.6; // 特発が出ている間に、踏切の手前の止まる所へ近づく速さの上限

    private readonly CrossingStops _crossingStops;
    private Dictionary<string, Incident> _activeCrossings = new(); // 作動中の特発（踏切名 → 特発）。周期ごとに写す

    /// <summary>
    /// 踏切の特発で止まる所を決め、止まっている列車は復帰を確かめる（周期ごとに Step から。dt はロープレ時刻の秒）。
    /// 止まる所・ブレーキは <see cref="Train.CrossingStopX"/>・<see cref="Train.CrossingDecel"/> に入れ、走らせる所で使う。
    /// stationStopX は次に止まる駅の停止位置（道筋の上。分からなければ null）。
    /// </summary>
    private void UpdateCrossingHold(Train t, double dt, double? stationStopX)
    {
        // 駅に着いた・入換を始めた: 止まる所は捨てる（駅を出るときに、また見る）
        if (t.Dwelling || t.Shunting)
        {
            t.CrossingHold = null;
            return;
        }

        if (t.CrossingHold is { } held)
        {
            if (_activeCrossings.ContainsKey(held)) t.CrossingConfirmLeft = CrossingConfirmSeconds;
            else if (t.Speed <= 0)
            {
                // 復帰した: 止まってから確かめて、動き出す（止まりきるまではブレーキを続ける）
                t.CrossingConfirmLeft -= dt;
                if (t.CrossingConfirmLeft <= 0)
                {
                    t.CrossingHold = null;
                    OnCrossingCleared(t, held);
                }
            }
            if (t.CrossingHold != null) return;
        }

        if (_activeCrossings.Count == 0 || CrossingAhead(t) is not { } ahead) return;
        // 踏切より手前の駅に止まる: 駅に止まってから（駅を出るときに）見る
        if (stationStopX is { } sx && sx <= ahead.X - CrossingMargin) return;

        var stopX = ahead.X - CrossingMargin;
        var room = stopX - t.Head;
        var v = t.Speed;
        double decel;
        var short_ = false;
        if (room >= v * v / (2 * Decel)) decel = Decel;
        else if (room > 0 && room >= v * v / (2 * CrossingEmergencyDecel)) decel = v * v / (2 * room);
        else
        {
            // 踏切の手前の止まる所では止まりきれない（止まっていれば、その場で止まったまま）
            decel = v > 0 ? CrossingEmergencyDecel : Decel;
            stopX = t.Head + v * v / (2 * CrossingEmergencyDecel);
            short_ = v > 0 && stopX > ahead.X;
        }

        t.CrossingHold = ahead.Crossing;
        t.CrossingStopX = stopX;
        t.CrossingDecel = Math.Max(Decel, decel);
        t.CrossingConfirmLeft = CrossingConfirmSeconds;
        OnCrossingSeen(t, _activeCrossings[ahead.Crossing], ahead.X - t.Head, short_);
    }

    /// <summary>道筋の先で、特発が出ていて見える所にある、いちばん近い踏切（踏切名と道筋の上の位置）。なければ null。</summary>
    private (string Crossing, double X)? CrossingAhead(Train t)
    {
        (string Crossing, double X)? best = null;
        foreach (var seg in t.Path)
        {
            if (seg.Signal is not { } signal) continue;
            foreach (var g in _crossingStops.After(signal))
            {
                if (!_activeCrossings.ContainsKey(g.Crossing)) continue;
                var x = seg.Start + g.Meters;
                // 先頭がもう踏切を過ぎた・まだ見えない
                if (x < t.Head || x - t.Head > CrossingSight) continue;
                if (best == null || x < best.Value.X) best = (g.Crossing, x);
            }
        }
        return best;
    }

    /// <summary>踏切の特発で止まっている・止まろうとしている列車の状態の文（画面の「状態」）。そうでなければ null。</summary>
    private string? CrossingStatus(Train t)
    {
        if (t.CrossingHold is not { } c) return null;
        if (t.Speed > 0) return $"{c} の特発を見て停止中（制動中）";
        return _activeCrossings.ContainsKey(c)
            ? $"{c} の特発により停車中"
            : $"{c} の特発の復帰を確認中"; // 残りの秒数は書かない（状態が変わるたびに状態の記録に1行書くので、毎秒書くことになる）
    }

    /// <summary>
    /// 特発を見て止まり始めたとき。いまは記録に出すだけ。
    /// 深刻な特発で防護無線を出す・司令へ知らせるときは、ここに足す（incident に理由がある）。
    /// </summary>
    private void OnCrossingSeen(Train t, Incident incident, double distance, bool overrun)
    {
        _log.Note(overrun
            ? $"にぎやかし: {t.Number} は {incident.Crossing} の特発を {distance:0}m 手前で見て、非常停止します（踏切の手前では止まりきれません）"
            : $"にぎやかし: {t.Number} は {incident.Crossing} の特発を {distance:0}m 手前で見て、踏切の手前で停止します");
    }

    /// <summary>特発の復帰を確かめて動き出すとき。いまは記録に出すだけ（司令へ知らせるときは、ここに足す）。</summary>
    private void OnCrossingCleared(Train t, string crossing) =>
        _log.Note($"にぎやかし: {t.Number} は {crossing} の特発の復帰を確かめて、運転を再開します");
}
