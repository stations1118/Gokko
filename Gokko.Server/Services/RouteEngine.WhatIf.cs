using Gokko.Common;

namespace Gokko.Server.Services;

// 試算（「もしこう整理したら」）の土台。
// ・運転順序の計画（RouteEngine.OrderPlan.cs）と見込みの線（Plan・DiaPlan）は、司令員の指示のうち、出発順序・単線区間の走行順・番線を、
//   ここの CentralOrder・CentralSectionOrder・WhatIfTrack から読む。ふだん（_whatIf が null）は司令員の指示そのもの
// ・試算のときだけ、仮の指示（WhatIf）を本物の指示の上に重ねて、運転順序の計画と見込みの線を作り直す。本物の指示は書き換えない
// ・どれも _lock の中で呼ぶ。試算が終われば、運転順序の計画も元に戻す（進路の判断には効かない）
public sealed partial class RouteEngine
{
    /// <summary>
    /// 仮の指示。本物の指示（CentralControl）の上に重ねる。入っていないものは本物の指示を使う。
    /// 出発順序・走行順は、入れた並びがそのまま「司令員が手で決めた順」になる。番線は、まだ番線が決まっていない駅でも効く
    /// </summary>
    public sealed class WhatIf
    {
        public Dictionary<(string Station, Dir Dir), IReadOnlyList<string>> Orders { get; } = new();
        public Dictionary<(string A, string B), IReadOnlyList<string>> SectionOrders { get; } = new();
        public Dictionary<(string Train, string Station), int> Tracks { get; } = new();

        public static (string, string) SectionKey(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

        public WhatIf Copy()
        {
            var c = new WhatIf();
            foreach (var kv in Orders) c.Orders[kv.Key] = kv.Value;
            foreach (var kv in SectionOrders) c.SectionOrders[kv.Key] = kv.Value;
            foreach (var kv in Tracks) c.Tracks[kv.Key] = kv.Value;
            return c;
        }
    }

    /// <summary>試算中の仮の指示（試算のあいだだけ。ふだんは null）。</summary>
    private WhatIf? _whatIf;

    /// <summary>
    /// 駅の出発順序を手で決めた並び（試算中は仮の指示を重ねる）。司令員がその駅に入れていなければ null。
    /// あとから走行順を変えていれば、その区間へ出る列車どうしの並びは走行順に合わせて返す（入れ物は書きかえない。RouteEngine.cs の MergedOrder）
    /// </summary>
    private IReadOnlyList<string>? CentralOrder(string stationId, Dir dir) => MergedOrder(stationId, dir);

    /// <summary>
    /// 単線区間の走行順を手で決めた並び（試算中は仮の指示を重ねる）。司令員がその区間に入れていなければ null。
    /// あとから両端の駅の出発順序を変えていれば、その並びに合わせて返す（入れ物は書きかえない。RouteEngine.cs の MergedSectionOrder）
    /// </summary>
    private IReadOnlyList<string>? CentralSectionOrder(string a, string b) => MergedSectionOrder(a, b);

    /// <summary>試算で仮に変えた番線（ふだんは null）。</summary>
    private int? WhatIfTrack(TrainRun r, string stationId) =>
        _whatIf != null && _whatIf.Tracks.TryGetValue((r.Train, stationId), out var t) ? t : null;

    /// <summary>
    /// 単線区間の走行順（<see cref="EffectiveSectionOrder"/>）を、画面1回分の計算の間だけキャッシュする。_lock を持ち続けている間だけ使う
    /// （ロックを離すと走行順が変わるので、次の計算には持ち越さない）
    /// </summary>
    private sealed class SectionOrderCache(RouteEngine engine)
    {
        private readonly Dictionary<(string, string), IReadOnlyList<string>?> _orders = new();

        public IReadOnlyList<string>? Of(string a, string b) =>
            _orders.TryGetValue((a, b), out var o) ? o : _orders[(a, b)] = engine.EffectiveSectionOrder(a, b);
    }

    /// <summary>
    /// 見込みの線（ダイヤグラムの点線）の、列車ごとの着・発。1回目はスジずらし（発車時刻）だけを入れ、2回目から、
    /// 走行順・出発順序の先の列車を待つ時間と、先の列車に詰まる分（駅間で追いつかない・同じ番線は先の列車が出てから）を足す。
    /// 先の列車が詰まれば後ろの列車も詰まるので、変わらなくなるまで（4回まで）。
    /// why・bends は、線を遅らせた理由と遅らせた分（最後の回のもの。渡さなければ集めない）。_lock の中で呼ぶ
    /// </summary>
    private Dictionary<TrainRun, PlanResult> ForecastPlans(DateTime now, List<TrainRun> runs,
        Dictionary<(TrainRun, int, bool), string>? why = null, Dictionary<TrainRun, List<(int Z, bool Dep, double Sec)>>? bends = null,
        SectionOrderCache? sectionOrders = null)
    {
        why ??= new();
        // 走行順・出発順序は、この計算の間は変わらないので、区間・駅ごとに1回だけ出す
        sectionOrders ??= new SectionOrderCache(this);
        var stationOrders = new Dictionary<(string, Dir), IReadOnlyList<string>?>();
        var basePlans = runs.ToDictionary(r => r, r => Plan(r, now, z => SlideDepart(r, z)));
        var plans = basePlans;
        for (var pass = 0; pass < 4; pass++)
        {
            var prev = plans;
            basePlans = prev;
            why.Clear();
            bends?.Clear();
            plans = runs.ToDictionary(r => r, r => Plan(r, now, z => MinDepart(r, z),
                DiaMode ? z => MinArrive(prev, r, z, w => why[(r, z, false)] = w, now) : null,
                bends == null ? null : (z, dep, sec) => (bends.TryGetValue(r, out var l) ? l : bends[r] = new()).Add((z, dep, sec))));
            if (runs.All(r => SameTimes(prev[r], plans[r]))) break;
        }
        return plans;

        IReadOnlyList<string>? StationOrderOf(string sid, Dir dir) =>
            stationOrders.TryGetValue((sid, dir), out var o) ? o : stationOrders[(sid, dir)] = EffectiveOrder(sid, dir);
        DateTime? MinDepart(TrainRun r, int z)
        {
            DateTime? m = SlideDepart(r, z);
            if (m != null) why[(r, z, true)] = "◆をずらした発車時刻";
            void Max(DateTime? t, string w) { if (t != null && (m == null || t > m)) { m = t; why[(r, z, true)] = w; } }
            if (_data.Line.StationAtZone(z) is not { } sid || r.Stations.FirstOrDefault(s => s.St.Id == sid && !s.Done) is not { } st) return m;

            // 単線区間の走行順: 先の列車が区間を通り終えるまで（同じ向きなら先の列車がこの駅を出たあと、逆向きなら先の列車がこの駅に着いたあと）。
            // 手で決めていなければ、運転と同じ自動の走行順（EffectiveSectionOrder）で。単線区間に同じ時刻に2本いる線にしない
            if (NextControlStation(r, st) is { } nx && _data.IsSingleTrack(sid, nx) && sectionOrders.Of(sid, nx) is { } so && so.Contains(r.Train))
                foreach (var name in so.TakeWhile(t => t != r.Train))
                    // 待たない例外は運転の SingleTrackHold と同じ（RouteEngine.OrderWaits.cs）
                    if (RunByTrain(name) is { } p && basePlans.TryGetValue(p, out var pp) && SectionOrderWaitsFor(r, st, nx, p))
                        Max(p.Dir == r.Dir ? pp.DepAt.TryGetValue(z, out var d1) ? d1 : null : pp.ArrAt.TryGetValue(z, out var a1) ? a1 : null,
                            $"単線区間の走行順（{name} が先）");
                    // 出現前の自動運転列車が先なら、その列車のダイヤ（出す時刻のずれの分ずらす）の着・発のあと
                    else if (RunByTrain(name) == null && TrainInfo(name) is { } ni && !IsLaterPartOf(r, name) && !FollowCannotCome(r, st, name, so))
                        Max(PendingTimeAt(name, z, depart: ni.Dir == r.Dir, now),
                            $"単線区間の走行順（{name}（{(UserPendingTrains().Any(p => p.Number == name) ? "乗務前" : "出現前")}）が先）");

            // 駅の出発順序: 先の列車がこの駅を出たあと。待たない例外は運転の OrderHold と同じ（RouteEngine.OrderWaits.cs）。
            // 出発の進路がまだ決まっていなければ、進路の重なりは見ない（重なるとみなす）
            if (StationOrderOf(sid, r.Dir) is { } order && order.Contains(r.Train))
            {
                var mine = st.DepartPath.Count == 0 ? null : Circuits(st.DepartPath).ToHashSet();
                foreach (var name in order.TakeWhile(t => t != r.Train))
                    if (RunByTrain(name) is { } p && OrderWaitsFor(r, st, p, mine) != null
                        && basePlans.TryGetValue(p, out var pp) && pp.DepAt.TryGetValue(z, out var d2))
                        Max(d2, $"出発順序（{name} が先）");
            }
            // まだ乗っていないユーザーの列車で、この駅から先に出る始発（運転の OrderHold と同じ。RouteEngine.UserStarts.cs）
            foreach (var name in UserStartsBeforeDepart(r, st, st.DepartPath.Count == 0 ? null : Circuits(st.DepartPath).ToHashSet()))
                Max(PendingTimeAt(name, z, depart: true, now), $"出発順序（{name}（乗務前）が先）");
            return m;
        }
    }

    /// <summary>
    /// 仮の指示を重ねて、運転順序の計画と見込みの線を作り直し、列車ごとの着・発を返す（runs は DiagramView と同じ、在線を共有している列車）。
    /// 終われば、仮の指示と運転順序の計画を元に戻す。whatIf が null なら、本物の指示だけで作り直す。_lock の中で呼ぶ
    /// </summary>
    private Dictionary<TrainRun, PlanResult> ForecastWith(WhatIf? whatIf, DateTime now, List<TrainRun> runs) =>
        WithWhatIf(whatIf, now, () => ForecastPlans(now, runs));

    /// <summary>仮の指示を重ねて（運転順序の計画も作り直して）f を呼ぶ。終われば元に戻す。_lock の中で呼ぶ。</summary>
    private T WithWhatIf<T>(WhatIf? whatIf, DateTime now, Func<T> f)
    {
        var (savedWhatIf, savedPlan) = (_whatIf, _orderPlan);
        _whatIf = whatIf;
        try
        {
            if (DiaMode) _orderPlan = BuildOrderPlan(now);
            return f();
        }
        finally
        {
            _whatIf = savedWhatIf;
            _orderPlan = savedPlan;
        }
    }

    /// <summary>見込みの線に入れる列車（ダイヤグラムと同じ。在線を共有している列車）。_lock の中で呼ぶ。</summary>
    private List<TrainRun> ForecastRuns() =>
        _runs.Values.Where(r => r.HasPosition && r.Player.Mode == ShareMode.Shared).OrderBy(r => r.Train).ToList();
}
