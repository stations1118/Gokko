namespace Gokko.Server.Services;

// まだ乗っていないユーザーの列車（AiTrains.UserPending: 折り返して次になる後運用・行路の列車・ユーザーの運行番号のこの先の列車）を、
// その始発駅の出発順序・場内（入換）の順にも、ダイヤの時刻（◆で決めた発車時刻）で入れる。単線区間の走行順（OrderPendingTrains）と同じ決まり:
// ・司令員が出発順序に2本とも入れていれば、その順が先。抑止中（出発抑止・◆の抑止）は入れない。走っている列車は、自分の後運用（この先の列番）を待たない
// ・発車時刻から AiTrains.UserPendingGiveUp（10分）過ぎてもユーザーが乗らなければ、一覧から外れる（ずっと待たせない）
// 「まだ近づいていない遠い列車は待たない」決まり（OrderLocked）とは、こう両立させる: 入れるのは、その列車の始発駅で、番線から発車する始発
// （ダイヤにその駅の着がなく、入換で入る列車でもない）だけ。番線で発車を待つ始発列車は OrderLocked で「もう近づいている」と同じ扱いで、
// まだ乗っていなくても、ダイヤではもうその番線にいる列車。その先の駅では遠い列車なので入れない
public sealed partial class RouteEngine
{
    /// <summary>まだ乗っていないユーザーの列車のうち、駅 stationId の番線から発車する始発（向きと、発車時刻（NearNow の秒））。抑止中は除く。</summary>
    private IEnumerable<(AiTrains.PendingTrain P, Dir Dir, double Dep)> UserStartsAt(string stationId)
    {
        if (!DiaMode) yield break;
        foreach (var p in UserPendingTrains())
        {
            if (p.Station != stationId || p.Held || RunByTrain(p.Number) != null) continue;
            if (TrainInfo(p.Number) is not { } info || _data.DiaOf(p.Number) is not { } dia) continue;
            // 番線から発車する始発だけ（着のある駅は線区の外から入ってくる列車、入換の時刻があれば入換で入る列車。どちらもまだ近づいていない）
            if (dia.Stops.FirstOrDefault(s => s.StationId == stationId) is not { Arr: null } || ShuntSec(p.Number) != null) continue;
            if ((_central.Hold(p.Number, stationId) & HoldKind.Depart) != 0) continue;
            yield return (p, info.Dir, NearNow(DiaTime.DaySec(p.Due.TotalSeconds)));
        }
    }

    /// <summary>まだ乗っていないユーザーの列車の、始発駅の出発の進路（番線が分からなければ空）。</summary>
    private List<RouteDef> UserStartPath(AiTrains.PendingTrain p, Dir dir) =>
        p.Track is { } t && _data.Stations.TryGetValue(p.Station, out var sd) && sd.Routes[dir].Depart.TryGetValue(t, out var d) ? d : new();

    /// <summary>
    /// 駅 st の出発順序で、run より先に出るまだ乗っていないユーザーの列車（同じ向き・その駅の始発）。mine は run の出発の進路の回路
    /// （重ならなければ待たない。null なら重なるとみなす）。ダイヤのない列車 run は入れない（ダイヤの列車の発の順だけで並べる）。
    /// 先かどうかは、司令員が出発順序に2本とも入れていればその順、なければ発の順（run は調整したダイヤの発）。
    /// run がいる番線から出る列車は待たない（run が出ないと、その列車は出られない）
    /// </summary>
    private List<string> UserStartsBeforeDepart(TrainRun run, StationRun st, HashSet<string>? mine)
    {
        var list = new List<string>();
        if (!DiaMode || run.Dia == null) return list;
        if ((_orderPlan?.Times.GetValueOrDefault((run.Train, st.St.Id))?.Dep ?? DiaSec(run, st.St.Id, depart: true)) is not { } my) return list;
        var manual = CentralOrder(st.St.Id, run.Dir)?.ToList();
        foreach (var (p, dir, dep) in UserStartsAt(st.St.Id))
        {
            if (dir != run.Dir || IsLaterPartOf(run, p.Number)) continue;
            if (st.Track is { } t && p.Track == t) continue;
            var first = manual != null && manual.Contains(p.Number) && manual.Contains(run.Train)
                ? manual.IndexOf(p.Number) < manual.IndexOf(run.Train)
                : dep < my;
            if (!first) continue;
            if (mine != null && !Circuits(UserStartPath(p, dir)).Any(mine.Contains)) continue;
            list.Add(p.Number);
        }
        return list;
    }

    /// <summary>
    /// 駅 st に入る（着く・通る）run より先に、ダイヤでその駅を発車するまだ乗っていないユーザーの始発列車（どちらの向きも）。
    /// 先に発車するのは、その列車の発車時刻が mine（run のその駅の着・入換の時刻）より前（orEqual なら同じ時刻も）。
    /// その列車の番線に入る（track）か、その列車の出発の進路と run の進路（path）の回路が重なるときだけ。run の後運用は除く。
    /// 司令員が出発順序に2本とも入れて run を先にしていれば待たない（手で決めた順が先）
    /// </summary>
    private string? UserStartFirst(TrainRun run, StationRun st, double mine, HashSet<string> path, int? track, bool orEqual = false)
    {
        foreach (var (p, dir, dep) in UserStartsAt(st.St.Id))
        {
            if ((orEqual ? dep > mine : dep >= mine) || IsLaterPartOf(run, p.Number)) continue;
            if (CentralOrder(st.St.Id, dir)?.ToList() is { } manual && manual.IndexOf(run.Train) is >= 0 and var ri
                && manual.IndexOf(p.Number) is >= 0 and var pi && ri < pi) continue;
            if (!(track is { } t && p.Track == t) && !Circuits(UserStartPath(p, dir)).Any(path.Contains)) continue;
            return p.Number;
        }
        return null;
    }
}
