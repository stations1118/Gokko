namespace Gokko.Server.Services;

// 出発順序・単線区間の走行順で、後ろの列車が先の列車を待つかどうかの決まり（待たない例外）。
// 運転の待ち（OrderHold・SingleTrackHold）、見込みの線（RouteEngine.WhatIf.cs の ForecastPlans）、
// 司令員の並びの確かめ（RouteEngine.OrderCheck.cs の OrderWaits）の3か所が、同じ決まりで待つようにここから読む。
// 例外を足す・変えるときはここだけを直す
public sealed partial class RouteEngine
{
    /// <summary>
    /// 駅 st の出発順序で、順が先の列車 p を run が待つか。待つなら p のその駅（まだ済んでいない駅）を返し、待たなければ null。
    /// mine は run の出発の進路の回路（p のこれからの進路と重ならなければ待たない）。null なら重なりは見ない（重なるとみなす）。
    /// 待たないのは: 位置が分からない・もう駅を抜けた・出発抑止中・止まったままのユーザーの列車・その駅を通らない・
    /// 場内抑止でまだ来ていない・もう出発信号機を過ぎた・（ダイヤ運転の自動の順で）まだ近づいていない遠い列車・
    /// ダイヤの列車から見たダイヤのない列車・同じ番線の後ろの列車・後ろを走る列車（決めた追い越しでなく、run がこの駅の始発でもない）・
    /// 進路が重ならない列車
    /// </summary>
    private StationRun? OrderWaitsFor(TrainRun run, StationRun st, TrainRun p, HashSet<string>? mine)
    {
        if (!p.HasPosition || HasPassed(p, st)) return null;
        if ((_central.Hold(p.Train, st.St.Id) & HoldKind.Depart) != 0) return null; // 出発抑止中の列車は待たない（ほかの列車を先に出す）
        if (StalledUser(p)) return null; // 運転画面にいるのに10分動かないユーザーの列車は待たない（動いたら元に戻る。RouteEngine.Stalled.cs）
        if (p.Stations.FirstOrDefault(s => s.St.Id == st.St.Id && !s.Done) is not { } ps || IsCutOff(p, ps)) return null; // その駅を通らない
        if (HeldBeforeArrival(p, ps)) return null; // 場内抑止で、まだ駅に来ていない列車も待たない（来られない）
        if (DepartedFrom(p, ps)) return null; // 先の列車はもう出発信号機を過ぎた（最後尾が構内に残っていても、順番は済んでいる）
        // ダイヤ運転の自動の順（手で決めていない）では、まだ駅に近づいていない遠い列車は待たない。出発順序には計画の順で並ぶが、
        // 待つのは近づいてから（遅れた・止まったままの遠い列車を、始発の列車がずっと待つ形にしない。OrderLocked）
        // ただし、ダイヤで run がこの駅で p の通過を待つ（待避）なら、p が遅れて遠くにいても通過するまで待つ
        if (DiaMode && CentralOrder(st.St.Id, run.Dir) == null && !OrderLocked(p, ps) && !WaitsForDiaPass(run, st, p, ps)) return null;
        if (DiaSkipsNoDia(run, p, st.St.Id)) return null; // ダイヤの列車は、ダイヤのない列車を順序では待たない
        if (SameTrackBehind(run, st, p)) return null; // 同じ番線の後ろの列車は追い越させられない
        // 後ろを走る列車は、ダイヤ・司令員が決めた追い越しでなければ待たない（遅れで順序が入れ替わっていても、前の列車が先。
        // 後ろの列車は AheadHold で前の列車を待つので、ここで待つとお互いに動けなくなる）
        // ただし自分がこの駅の始発（番線で発車を待っている）なら、前を走っているわけではないので、ダイヤの順で先の列車を待つ
        // （新野崎4番線・駒野5・6番線の始発が、遅れて来る先の列車より先に出て、そのあとの駅でも前をふさいでいた。2026-11-29 平地線）
        // （先の列車は AheadHold で、ダイヤで先なら始発列車を待たない。ダイヤのない列車どうしは今までどおり待たない＝お互いに待たないように）
        var startWaits = st.IsStart && run.Dia != null && p.Dia != null;
        if (p.Dir == run.Dir && !startWaits && IsAheadOf(run, p) && !MayOvertake(p, run, st)) return null;
        if (mine != null && !Circuits(PendingPaths(p, ps)).Any(mine.Contains)) return null; // 競合しない
        return ps;
    }

    /// <summary>
    /// ダイヤで、run が駅 st で p に追い越される（待避する）ことになっていて、p がこれから来るか。p の遅れ・距離では打ち切らない。
    /// 待たないのは: p がこの駅まで来ない（運休・打ち切り）・この駅の始発・run より先に出られない別の列車が、
    /// 後ろの駅間でもう p の前をふさいでいる（run が出ないとその列車も p も進めず、互いに待って止まる）
    /// </summary>
    private bool WaitsForDiaPass(TrainRun run, StationRun st, TrainRun p, StationRun ps) =>
        !ps.IsStart && DiaOvertakes(p, run, st.St.Id)
        && !_data.IsCancelledAt(p.Train, st.St.Id, departure: false) && !_data.IsCancelledAt(p.Train, st.St.Id, departure: true)
        && !_runs.Values.Any(q => q != run && q != p && IsAheadOf(run, q) && IsAheadOf(q, p)
                                  && q.Stations.FirstOrDefault(s => s.St.Id == st.St.Id && !s.Done) is { } qs && !IsCutOff(q, qs) && !qs.Terminal
                                  && OrderLocked(q, qs) && !MayOvertake(q, run, st));

    /// <summary>
    /// 単線区間 st〜next の走行順で、順が先の列車 p を run が待つか。
    /// 待たないのは: もう区間を通り終えた・（同じ向きで）もう区間に入った・区間へ出る駅で抑止中でまだ区間に入っていない・
    /// 止まったままのユーザーの列車・同じ番線の後ろの列車・後ろを走る同じ向きの列車（決めた追い越しでない）・
    /// この駅で run のいる番線に入れずに待っている対向列車
    /// </summary>
    private bool SectionOrderWaitsFor(TrainRun run, StationRun st, string next, TrainRun p) =>
        // 逆向きの列車は、区間を通り終えるまで待つ。同じ向きの列車は、この駅を出て区間に入れば続けて出てよい
        // （単線区間は続行運転ができる。間隔は閉塞信号機と前方在線で守る）
        !SectionCleared(p, st.St.Id, next) && !(p.Dir == run.Dir && EnteredSection(p, st))
        // 区間へ出る駅で抑止中（まだ区間に入っていない）の列車は待たない。抑止は自動で外れないので、待つとずっと動けない
        && !HeldBeforeSection(p, p.Dir == run.Dir ? st.St.Id : next)
        && !StalledUser(p) // 運転画面にいるのに10分動かないユーザーの列車は待たない（動いたら元に戻る。RouteEngine.Stalled.cs）
        // 同じ番線で後ろにいる同じ向きの列車も待たない（追い越せないので、順が先でも実際には後から出る。待つとお互いに動けなくなる）
        && !SameTrackBehind(run, st, p)
        // 後ろを走る同じ向きの列車は、ダイヤ・司令員が決めた追い越しでなければ待たない（後ろの列車は AheadHold で自分を待つ）
        && !(p.Dir == run.Dir && IsAheadOf(run, p) && !MayOvertake(p, run, st))
        // 先の対向列車が、この駅で自分のいる番線に入れずに待っているなら、自分が先（待つとお互いに動けない）
        && !(p.Dir != run.Dir && NextTrackBlocker(p, st.St.Id)?.Run == run);
}
