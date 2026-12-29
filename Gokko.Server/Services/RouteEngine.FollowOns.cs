namespace Gokko.Server.Services;

// 後運用の列車（走っている・出現前の自動運転列車が、着いてから続けて・折り返して走る列番。AiTrains.FollowPending）を、単線区間の走行順に入れる決まり。
// 走行順はダイヤの時刻で並べるので、前の列車が着いて列番が変わる前から、後運用も対向列車より先か後かを決めておく。
// 後運用は前の列車（PendingTrain.After）が着かないと走れない。前の列車が、待つ列車にふさがれて来られないときは待たない（待つとお互いに動けない）
public sealed partial class RouteEngine
{
    /// <summary>自動運転列車の後運用。AiTrains が作る。走行順にだけ入れる（OrderPendingTrains）。</summary>
    public Func<IReadOnlyList<AiTrains.PendingTrain>> FollowPendingTrains { get; set; } = () => [];

    /// <summary>受け持つ車両がないので出さない列番（AiTrains.SkippedTrains）。出発順序の予定に入れない。</summary>
    public Func<IReadOnlySet<string>> SkippedTrains { get; set; } = () => new HashSet<string>();

    /// <summary>
    /// 後運用 number を、駅 st から単線区間へ出る run が待っても、来られないか（待たない例外。運転・見込みの線・並びの確かめで同じ）。
    /// ・前の列車が run の後ろを同じ向きに走っていて、駅 st で run を追い越さない（run が出ないと着けない）
    /// ・前の列車が着く番線に、走行順で run よりあとの列車（かその前の列車）がいる（その列車は run を待っているので、番線が空かない）
    /// ・前の列車が、止まったままのユーザーの列車、後運用の始発駅までに抑止されている列車、時刻を過ぎても出せていない出現前の列車
    /// 後運用でなければ false
    /// </summary>
    private bool FollowCannotCome(TrainRun run, StationRun st, string number, IReadOnlyList<string> order)
    {
        if (!FollowPendingTrains().Any(x => x.Number == number)) return false;
        var all = OrderPendingTrains().DistinctBy(p => p.Number).ToDictionary(p => p.Number);
        if (!all.TryGetValue(number, out var p) || p.After == null) return false;
        // 走行順で run よりあとの列車。後運用なら、それを走らせる今の列車
        var later = order.SkipWhile(t => t != run.Train).Skip(1).Select(t => RunByTrain(t) ?? RootRun(t, all)).OfType<TrainRun>().ToHashSet();
        for (var k = 0; k < 10 && p.After is { } prev; k++)
        {
            var before = FollowedRun(prev);
            // 着く番線は、前の列車の今の番線（司令員が変えていることがある）。まだ走っていなければ指示かダイヤの番線
            var into = before?.Stations.FirstOrDefault(s => s.St.Id == p.Station)?.Track ?? _central.TrackOverride(prev, p.Station) ?? p.Track;
            if (into is { } track && _data.Stations.TryGetValue(p.Station, out var sd) && sd.TrackCircuit.TryGetValue(track, out var circuit)
                && _runs.Values.Any(o => o != before && (o == run || later.Contains(o)) && o.HasPosition && o.Player.TrackCircuits.Contains(circuit))) return true;
            if (before != null)
                return StalledUser(before) || HeldOnTheWay(before, p.Station)
                       || before.Dir == run.Dir && IsAheadOf(run, before) && Passes(before.Dia, st.St.Id) && (SameTrackBehind(run, st, before) || !MayOvertake(before, run, st));
            if (!all.TryGetValue(prev, out var q) || q.Held || q.Late || (_central.Hold(prev, p.Station) & HoldKind.Arrive) != 0) return true;
            // 前の列車もまだ走っていない: run の後ろの駅から出て、駅 st を通るなら、run が先
            if (TrainInfo(prev) is { } info && info.Dir == run.Dir && q.Station != st.St.Id && Passes(_data.DiaOf(prev), st.St.Id)) return true;
            p = q;
        }
        return false;

        static bool Passes(DiaTrain? dia, string station) => dia == null || dia.Stops.Any(s => s.StationId == station);
    }

    /// <summary>前の列車の列番 number（AiTrains での列番）で、いま走っている列車。途中駅で次の列番に読み替えた列車は、読み替える前の列番でも見つける。</summary>
    private TrainRun? FollowedRun(string number) => RunByTrain(number) ?? _runs.Values.FirstOrDefault(r => r.Player.TrainNumber == number);

    /// <summary>駅 station に着くまでの駅（station は場内だけ）で抑止されていて、まだそこを出て（station には着いて）いない列車か。</summary>
    private bool HeldOnTheWay(TrainRun p, string station)
    {
        foreach (var s in p.Stations)
        {
            if (!s.Done && (HeldBeforeArrival(p, s) || s.St.Id != station && (_central.Hold(p.Train, s.St.Id) & HoldKind.Depart) != 0 && !DepartedFrom(p, s))) return true;
            if (s.St.Id == station) break;
        }
        return false;
    }

    /// <summary>後運用 number につながる、いま走っている列車（走っていなければ null）。</summary>
    private TrainRun? RootRun(string number, IReadOnlyDictionary<string, AiTrains.PendingTrain> all)
    {
        for (var k = 0; k < 10 && all.TryGetValue(number, out var p) && p.After is { } prev; k++)
        {
            if (FollowedRun(prev) is { } run) return run;
            number = prev;
        }
        return null;
    }

    /// <summary>
    /// 後運用 p が始発駅を出る時刻（NearNow の秒）。ダイヤの発車時刻だが、前の列車が（司令員の手直しで）それよりあとに着く計画なら、着く時刻のあと。
    /// ここで前の列車を追い越すと、前の列車が待つ列車を、後運用の方が先に通すことになり、お互いに動けない。いまの遅れは入れない（遅れだけでは走行順を変えない）
    /// </summary>
    private double FollowLeave(AiTrains.PendingTrain p)
    {
        var due = NearNow(DiaTime.DaySec(p.Due.TotalSeconds));
        return p.After is { } prev && _orderPlan?.Times.GetValueOrDefault((FollowedRun(prev)?.Train ?? prev, p.Station)) is { } t ? Math.Max(due, t.Arr + 1) : due;
    }
}
