namespace Gokko.Server.Services;

// 司令員が出発順序・単線区間の走行順を入れる前に、入れたあとの全体の順で、列車どうしが互いに相手を待つ輪にならないかを確かめる。
// 考え方: 待ちを「出来事の前後」で並べる。出来事は、列車ごとの、この先の駅に着く（Arr）・駅を出る（Dep）。
// ・列車は自分の出来事を順にこなす（着く → 出る → 次の駅に着く …）
// ・単線区間の走行順で p が r より先: r がその区間へ出る（Dep）のは、同じ向きの p がその駅を出てから、対向の p が区間を通り終えて r の駅に着いてから
// ・駅の出発順序で p が r より先: r がその駅を出るのは、p がその駅を出てから
// ・前を走る列車を追い越せない駅（AheadHold）: 後ろの r がその駅を出るのは、前の p がその駅を出てから
// どの待ちも、運転の待ち（SingleTrackHold・OrderHold・AheadHold）と同じ例外（同じ番線の後ろの列車・後ろを走る列車・抑止中・確定していない遠い列車）を除く。
// この前後に輪があれば、輪の列車はどれも先に動けない。輪は「区間ごとに A が先」が食い違うだけではできない:
// 対向の2本は、行き違いの駅を境に前後が入れ替わるのが正しい（下りの A が区間1で先、上りの B が区間2で先でも、
// A が区間1を通ってから区間2を通り、B が区間2を通ってから区間1を通るなら、A は区間2で B を、B は区間1で A を待つだけで、輪にならない）。
// 輪になるのは、A が先に通る区間で B が先、B が先に通る区間で A が先、のように、互いに相手の、自分を待っている出来事を待つとき。
// 並びに入っていない列車（自動の順の位置のまま）も、運転と同じ並び（EffectiveOrder・EffectiveSectionOrder）で入れる。
// 出現前・乗務前の列車は、単線区間の走行順の待ちにだけ入れる（出たあとに、決めた順で互いに待つ並びも知らせる。PendingWaits）。
// 入れる前からある輪（入れる並びと関係ない）は知らせない。入れたことで新しくできた待ち（入れる前の前後になかったもの）を通る輪だけを知らせる。
// 輪になる並びは、司令員が警告を確かめて入れると決めたときだけ入れる（AdminEndpoints の confirmed）。
// 対向の2本が駅で同じ番線を使うときは、番線にいる列車が並びを破って先に出て、輪がほどけることがある（SectionOrderWaitsFor の NextTrackBlocker）。
// それでも、入れた順のとおりには走れず、ほかの列車で駅が埋まって止まることも多いので、除かずに知らせる。
// もう入っている手の並びが、あとから（列車が現れて）輪になったときは、ここではなく「詰まり」の知らせ（RouteEngine.Jams.cs）に任せる
public sealed partial class RouteEngine
{
    /// <summary>待ちの前後の1本（From の出来事のあとでないと To の出来事ができない）。Text は司令員に見せる言い方（To の列車が From の列車を待つ）。</summary>
    private sealed record OrderWait(int From, int To, string Text);

    /// <summary>
    /// 司令員が出発順序（orders）・走行順（sections）を入れる前に確かめる。入れたあとの順で、列車どうしが互いに相手を待つ輪になるなら、
    /// どの列車がどこで互いに待つかを日本語で返す（司令用管理画面にそのまま出す）。ならなければ null。
    /// 並びは使える列車だけにしたもの（出発順序は OnlyRunning、走行順は OnlyInSectionOrder のあと）を渡す。自動に戻す（null）ときは確かめない（待ちが減るだけ）
    /// </summary>
    public string? OrderLoopIfEntered(IEnumerable<(string Station, Dir Dir, IReadOnlyList<string> Trains)> orders,
        IEnumerable<(string A, string B, IReadOnlyList<string> Trains)> sections)
    {
        var w = new WhatIf();
        foreach (var (st, dir, trains) in orders) w.Orders[(st, dir)] = trains;
        foreach (var (a, b, trains) in sections) w.SectionOrders[WhatIf.SectionKey(a, b)] = trains;
        if (w.Orders.Count == 0 && w.SectionOrders.Count == 0) return null;
        var now = DateTime.UtcNow;
        lock (_lock)
        {
            // 入れる前の待ち（本物の指示だけ）と、入れたあとの待ち（仮の指示を重ねる）
            var pending = OrderPendingTrains().Where(p => !p.Held && !p.Late).DistinctBy(p => p.Number).ToList(); // 入れる前と後で、同じ一覧を見る
            var (_, before) = OrderWaits(pending);
            var (nodes, after) = WithWhatIf(w, now, () => OrderWaits(pending));
            var old = before.Select(x => (x.From, x.To)).ToHashSet();
            // 出来事の番号は、どちらも同じ列車・駅の並びで振るので、同じ出来事は同じ番号（OrderWaits）
            var cycle = ShortestLoop(nodes.Count, after, after.Where(x => !old.Contains((x.From, x.To))).ToList());
            if (cycle == null) return null;
            // 輪の待ちを、待つ列車 → 待たれる列車の順に並べる（To が From を待つので、逆にたどる）
            var texts = cycle.Where(x => x.Text.Length > 0).Reverse().Select(x => x.Text).ToList();
            var first = nodes[cycle[^1].To].Train;
            return "この並びにすると、列車が互いに相手を待って動けなくなります（まだ入れていません）。"
                   + string.Join(" → ", texts) + $"（→ {first} に戻る）。"
                   + "行き違い・追い越しの駅で前後が入れ替わるように、並びを見直してください";
        }
    }

    /// <summary>
    /// いまの指示（試算中は仮の指示を重ねたもの）での、出来事（列車・駅・出るか）と待ちの前後。_lock の中で呼ぶ。
    /// 出来事は列車名・駅の順で番号を振る（入れる前と入れたあとで、同じ出来事は同じ番号になる）
    /// </summary>
    private (List<(string Train, string Station, bool Dep)> Nodes, List<OrderWait> Waits) OrderWaits(List<AiTrains.PendingTrain> pending)
    {
        var nodes = new List<(string Train, string Station, bool Dep)>();
        var index = new Dictionary<(string, string, bool), int>();
        var waits = new List<OrderWait>();
        var runs = _runs.Values.Where(r => r.HasPosition && r.Initialized).OrderBy(r => r.Train, StringComparer.Ordinal).ToList();

        // 列車ごとの、まだ済んでいない出来事（着く・出る）と、自分の出来事の前後
        foreach (var r in runs)
        {
            int? prev = null;
            foreach (var s in r.Stations.Where(s => !s.Done && !IsCutOff(r, s)))
            {
                var arrived = s.IsStart || (r.Front - s.Zone) * r.Dir.Step() >= 0;
                if (!arrived) Add(s.St.Id, false);
                if (!s.Terminal && !IsTurnbackTrack(r, s) && !DepartedFrom(r, s)) Add(s.St.Id, true);
            }

            void Add(string station, bool dep)
            {
                var id = nodes.Count;
                nodes.Add((r.Train, station, dep));
                index[(r.Train, station, dep)] = id;
                if (prev is { } p) waits.Add(new OrderWait(p, id, ""));
                prev = id;
            }
        }
        int? Node(TrainRun r, string station, bool dep) => index.TryGetValue((r.Train, station, dep), out var i) ? i : null;
        string Name(string id) => _data.Line.StationName(id);

        // 単線区間の走行順（運転と同じ並び。SingleTrackHold と同じ例外）
        foreach (var (a, b) in _data.SingleTrackSections)
        {
            if (EffectiveSectionOrder(a, b) is not { Count: >= 2 } order) continue;
            var list = order.Select(RunByTrain).OfType<TrainRun>().Where(p => p.HasPosition && !SectionCleared(p, a, b)).ToList();
            for (var j = 1; j < list.Count; j++)
            {
                var r = list[j];
                var st = r.Stations.FirstOrDefault(s => !s.Done && (s.St.Id == a || s.St.Id == b) && NextControlStation(r, s) is { } nx
                                                        && (nx == a || nx == b) && nx != s.St.Id);
                if (st == null || Node(r, st.St.Id, true) is not { } mine) continue;
                var next = st.St.Id == a ? b : a;
                for (var i = 0; i < j; i++)
                {
                    var p = list[i];
                    if (!SectionOrderWaitsFor(r, st, next, p)) continue; // 待たない例外は運転と同じ（RouteEngine.OrderWaits.cs）
                    // 同じ向きは、p がこの駅を出たら。対向は、p が区間を通り終えてこの駅に着いたら
                    if (Node(p, st.St.Id, p.Dir == r.Dir) is not { } theirs) continue;
                    waits.Add(new OrderWait(theirs, mine, p.Dir == r.Dir
                        ? $"{r.Train} は {Name(a)}〜{Name(b)} の走行順で {p.Train} が先に{st.St.Name}を出るのを待つ"
                        : $"{r.Train} は {Name(a)}〜{Name(b)} の走行順で {p.Train} が区間を通り終えるのを待つ"));
                }
            }
        }

        PendingWaits(pending, nodes, index, waits);

        // 駅の出発順序（運転と同じ並び。OrderHold と同じ例外）
        foreach (var station in _data.ControlStations)
        foreach (var dir in new[] { Dir.Down, Dir.Up })
        {
            if (EffectiveOrder(station.Id, dir) is not { Count: >= 2 } order) continue;
            var list = order.Select(RunByTrain).OfType<TrainRun>().ToList();
            for (var j = 1; j < list.Count; j++)
            {
                var r = list[j];
                if (r.Stations.FirstOrDefault(s => s.St.Id == station.Id && !s.Done) is not { } st || Node(r, station.Id, true) is not { } mine) continue;
                // 出発の進路がまだ決まっていなければ、進路の重なりは見ない（重なるとみなす）
                var path = st.DepartPath.Count == 0 ? null : Circuits(st.DepartPath).ToHashSet();
                for (var i = 0; i < j; i++)
                {
                    var p = list[i];
                    if (OrderWaitsFor(r, st, p, path) == null) continue; // 待たない例外は運転と同じ（RouteEngine.OrderWaits.cs）
                    if (Node(p, station.Id, true) is not { } theirs) continue;
                    waits.Add(new OrderWait(theirs, mine, $"{r.Train} は {station.Name}の出発順序で {p.Train} が先に出るのを待つ"));
                }
            }
        }

        // 前を走る列車を追い越せない（AheadHold）: 同じ向きで前の p がまだ出ていない駅を、後ろの r は p より先に出ない
        foreach (var r in runs)
        foreach (var p in runs.Where(p => IsAheadOf(p, r)))
        {
            // r のこの先の駅のうち、p もまだ出ていない最初の駅だけ（その先で追い越すかは、その駅での並びで決まる）
            var st = r.Stations.FirstOrDefault(s => !s.Done && Node(r, s.St.Id, true) != null && Node(p, s.St.Id, true) != null);
            if (st == null || MayOvertake(r, p, st)) continue;
            waits.Add(new OrderWait(Node(p, st.St.Id, true)!.Value, Node(r, st.St.Id, true)!.Value,
                $"{r.Train} は {st.St.Name}で前を走る {p.Train} を追い越せず、{p.Train} が出るのを待つ"));
        }

        return (nodes, waits);
    }

    /// <summary>
    /// 出現前・乗務前の列車の出来事（始発駅を出る・その先の駅に着く・出る）と、単線区間の走行順で、どちらかがその列車である2本の待ちを足す。
    /// 待たない例外は運転（SectionOrderWait）と同じ: 同じ向きの2本は、司令員が2本とも走行順に入れたときだけ。自分の後運用は待たない
    /// </summary>
    private void PendingWaits(List<AiTrains.PendingTrain> pending, List<(string Train, string Station, bool Dep)> nodes,
        Dictionary<(string, string, bool), int> index, List<OrderWait> waits)
    {
        var info = new Dictionary<string, (DiaTrain Dia, Dir Dir, List<string> Stations)>();
        foreach (var p in pending)
        {
            if (PendingShift(p) is not { } ps || TrainInfo(p.Number) is not { } ti) continue;
            var ctrl = ps.Dia.Stops.Skip(ps.From).Where(x => x.StationId is { } id && _data.Stations.TryGetValue(id, out var sd) && sd.RouteControl).ToList();
            if (ctrl.Count < 2) continue;
            info[p.Number] = (ps.Dia, ti.Dir, ctrl.Select(x => x.StationId!).ToList());
            int? prev = null;
            for (var k = 0; k < ctrl.Count; k++)
            {
                if (k > 0) Add(false);
                if (ctrl[k] != ps.Dia.Stops[^1]) Add(true);

                void Add(bool dep)
                {
                    var id = nodes.Count;
                    nodes.Add((p.Number, ctrl[k].StationId!, dep));
                    index[(p.Number, ctrl[k].StationId!, dep)] = id;
                    if (prev is { } v) waits.Add(new OrderWait(v, id, ""));
                    prev = id;
                }
            }
        }
        if (info.Count == 0) return;
        // 後運用は、前の列車がその駅に着いてから出る
        foreach (var p in pending)
            if (p.After is { } prev && index.TryGetValue((FollowedRun(prev)?.Train ?? prev, p.Station, false), out var arrive) && index.TryGetValue((p.Number, p.Station, true), out var leave))
                waits.Add(new OrderWait(arrive, leave, ""));

        foreach (var (a, b) in _data.SingleTrackSections)
        {
            if (EffectiveSectionOrder(a, b) is not { Count: >= 2 } order) continue;
            var manual = CentralSectionOrder(a, b);
            for (var j = 1; j < order.Count; j++)
            {
                var (mine, run) = (order[j], RunByTrain(order[j]));
                var isPending = info.TryGetValue(mine, out var my);
                if (run == null && !isPending) continue;
                var (dir, dia) = run != null ? (run.Dir, run.Dia) : (my.Dir, my.Dia);
                // 区間へ出る駅（下りは手前の駅、上りは先の駅）
                var entry = (_data.Line.ZoneOfStation(a) < _data.Line.ZoneOfStation(b)) == (dir == Dir.Down) ? a : b;
                if (!index.TryGetValue((mine, entry, true), out var to)) continue;
                for (var i = 0; i < j; i++)
                {
                    var (name, other) = (order[i], RunByTrain(order[i]));
                    if (!isPending && !info.ContainsKey(name)) continue; // 走っている2本は OrderWaits で見た
                    if (other == null && !info.ContainsKey(name) || IsLaterPartOf(dia, name)) continue;
                    var same = (other?.Dir ?? info[name].Dir) == dir;
                    if (same && !(manual != null && manual.Contains(mine) && manual.Contains(name))) continue;
                    if (same && run != null && run.Stations.FirstOrDefault(s => s.St.Id == entry) is { } st && !PendingAheadByHand(run, st, entry == a ? b : a, name)) continue;
                    if (other != null && (SectionCleared(other, a, b) || StalledUser(other) || HeldBeforeSection(other, same ? entry : entry == a ? b : a))) continue;
                    if (run != null && run.Stations.FirstOrDefault(s => s.St.Id == entry) is { } es && FollowCannotCome(run, es, name, order)) continue;
                    if (!index.TryGetValue((name, entry, same), out var from)) continue;
                    var place = $"{_data.Line.StationName(a)}〜{_data.Line.StationName(b)}";
                    waits.Add(new OrderWait(from, to, same
                        ? $"{mine} は {place} の走行順で {name} が先に{_data.Line.StationName(entry)}を出るのを待つ"
                        : $"{mine} は {place} の走行順で {name} が区間を通り終えるのを待つ"));
                }
            }
        }
    }

    /// <summary>
    /// 待ちの前後 waits のうち、fresh のどれかを通る輪で、いちばん短いもの（輪の待ちを、たどる順に）。なければ null。
    /// fresh の1本 From → To を通る輪は、To から From へ戻る道があるときにできる（幅優先で探す）
    /// </summary>
    private static List<OrderWait>? ShortestLoop(int count, List<OrderWait> waits, List<OrderWait> fresh)
    {
        if (fresh.Count == 0) return null;
        var outs = new List<OrderWait>[count];
        for (var i = 0; i < count; i++) outs[i] = new();
        foreach (var w in waits) outs[w.From].Add(w);
        List<OrderWait>? best = null;
        foreach (var f in fresh)
        {
            // To から From まで
            var back = new OrderWait?[count];
            var seen = new bool[count];
            var q = new Queue<int>();
            q.Enqueue(f.To);
            seen[f.To] = true;
            while (q.Count > 0 && !seen[f.From])
            {
                var u = q.Dequeue();
                foreach (var e in outs[u])
                {
                    if (seen[e.To]) continue;
                    seen[e.To] = true;
                    back[e.To] = e;
                    q.Enqueue(e.To);
                }
            }
            if (!seen[f.From]) continue;
            var path = new List<OrderWait>();
            for (var v = f.From; v != f.To; v = back[v]!.From) path.Add(back[v]!);
            path.Reverse();
            path.Insert(0, f);
            if (best == null || path.Count < best.Count) best = path;
        }
        return best;
    }
}
