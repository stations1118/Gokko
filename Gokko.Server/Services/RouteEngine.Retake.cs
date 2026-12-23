namespace Gokko.Server.Services;

// 進路の取り直し: 自動進路構成がもう取った場内・出発の進路を取り消し、自動進路構成に今の指示（番線・出発順序・走行順）で取り直させる。
// ・司令員が出発順序・走行順を変えて、取った出発のある列車があとになったら、まだ入っていない出発をサーバーが取り消す（RevokeDepartOnOrderChange）
// ・司令用管理画面の「進路の取り直し」の欄から、列車・駅ごとに取り消して自動に任せ直す（Retake）。抑止にはしない
// 番線の変更（自分の列車の進路）は、もとから ApplyTrackChange が取り直す。
// 人が扱う駅（人間卒業モード・信号制御盤で扱う駅）、駅扱いの強制進路・手動進路構成で取った進路は扱わない。
public sealed partial class RouteEngine
{
    /// <summary>走行順で待つか（SingleTrackHold の走行順の部分）。走行順に入っていなければ null、入っていれば待つ理由（待たなければ Wait が null）。</summary>
    private sealed record SectionOrderResult(string? Wait);

    /// <summary>単線区間 st〜next の走行順で、この列車が先の列車を待つか。走行順が決まっていない・この列車が入っていなければ null。</summary>
    /// order: 呼ぶ側で読んだ走行順（省くとここで読む）。
    private SectionOrderResult? SectionOrderWait(TrainRun run, StationRun st, string next, IReadOnlyList<string>? order = null)
    {
        order ??= EffectiveSectionOrder(st.St.Id, next); // ダイヤ運転中は、手で決めていなければダイヤの時刻順
        if (order == null || !order.Contains(run.Train)) return null;
        // 待たない例外（区間を通り終えた・抑止中・同じ番線の後ろ・後ろを走る列車など）は RouteEngine.OrderWaits.cs
        var before = order.TakeWhile(t => t != run.Train)
            .Where(t => RunByTrain(t) is { } p && SectionOrderWaitsFor(run, st, next, p))
            .ToList();
        // 出現前の自動運転列車・まだ乗っていないユーザーの列車（まだ走っていない対向列車）で、走行順が先のもの。出す前・乗る前から待つ
        // （先に区間へ出ると、出てきた列車が対向列車を待つことになる。抑止中・時刻を過ぎても出せていない列車・
        // 発車時刻を AiTrains.UserPendingGiveUp 過ぎても乗っていないユーザーの列車は走行順に入らない）
        var pending = new Dictionary<string, bool>(); // 列番 → まだ乗っていないユーザーの列車か
        foreach (var p in OrderPendingTrains().Where(p => !p.Held && !p.Late)) pending.TryAdd(p.Number, p.User);
        // 同じ向きの列車は、司令員が2本とも走行順に入れて先にしたときだけ待つ
        before.AddRange(order.TakeWhile(t => t != run.Train)
            .Where(t => RunByTrain(t) == null && pending.ContainsKey(t) && TrainInfo(t) is { } ti && !IsLaterPartOf(run, t)
                        && (ti.Dir != run.Dir || PendingAheadByHand(run, st, next, t)) && !FollowCannotCome(run, st, t, order))
            .Select(t => pending[t] ? $"{t}（乗務前）" : $"{t}（出現前）"));
        var nextName = _data.Line.StationName(next);
        return new SectionOrderResult(before.Count > 0 ? $"走行順待ち（{st.St.Name}〜{nextName}: {string.Join("・", before)} が先）" : null);
    }

    /// <summary>
    /// 同じ向きの出現前の列車 number が、司令員が決めた単線区間 st〜next の走行順で run より先か。
    /// 駅 st で run と同じ番線を使うなら、run が出ないと number は番線に入れないので、先とみなさない（SameTrackBehind と同じ）
    /// </summary>
    private bool PendingAheadByHand(TrainRun run, StationRun st, string next, string number)
    {
        if (CentralSectionOrder(st.St.Id, next) is not { } manual || !manual.Contains(run.Train) || !manual.TakeWhile(t => t != run.Train).Contains(number)) return false;
        var track = _central.TrackOverride(number, st.St.Id) ?? _data.DiaOf(number)?.Stops.FirstOrDefault(s => s.StationId == st.St.Id)?.Track;
        return track == null || track != st.Track;
    }

    /// <summary>
    /// number が、走っている列車 run のこの先の列番（途中で変わる列番・折り返して次になる後運用・直接折返の先。いくつ先でも）か。
    /// run の後運用は run が着かないと走れないので、走行順で先でも run は待たない（待つと、お互いに動けない）
    /// </summary>
    private bool IsLaterPartOf(TrainRun run, string number) => IsLaterPartOf(run.Dia, number);

    private bool IsLaterPartOf(DiaTrain? d, string number)
    {
        for (var k = 0; k < 10 && d != null; k++)
        {
            var nextNo = d.Next?.Number ?? _data.Turns.DirectOf(d.Number)?.Next
                         ?? (_data.Turns.TurnOf(d) is { Kind: "折返", Number: { Length: > 0 } tn } ? tn : null);
            if (nextNo == null) return false;
            if (RailData.NormalizeTrain(nextNo) == number) return true;
            d = _data.DiaOf(nextNo);
        }
        return false;
    }

    /// <summary>駅 st の出発順序と、その先の単線区間の走行順を、司令員が最後に変えた印（変えるたびに大きくなる）。</summary>
    private long OrderStampOf(TrainRun run, StationRun st)
    {
        var stamp = _central.OrderStamp(st.St.Id, run.Dir);
        if (NextControlStation(run, st) is { } next && _data.IsSingleTrack(st.St.Id, next))
            stamp = Math.Max(stamp, _central.SectionStamp(st.St.Id, next));
        return stamp;
    }

    /// <summary>
    /// 出発の進路を取ったあとで、司令員が出発順序・走行順を変え、この列車があとになった（順序待ち・走行順待ちになる）なら、
    /// まだ入っていない出発の進路を取り消して「まだ」に戻す。順番が来たら、自動進路構成がふつうに取り直す（2026-12-07 ユーザーの決定）。
    /// 列車が接近していて取り消せない（CanCancelQuietly）ときは取り消さず、記録に残す（抑止と同じ）。確かめるのは順序が変わったときだけ。
    /// 人が扱う駅・駅扱い・手動進路構成で取った出発は取り消さない。
    /// </summary>
    private void RevokeDepartOnOrderChange(TrainRun run, StationRun st, DateTime now)
    {
        if (st.Depart != GroupState.Requested || st.DepartPath.Count == 0) return;
        var stamp = OrderStampOf(run, st);
        if (stamp == st.DepartOrderStamp) return;
        st.DepartOrderStamp = stamp;
        if (st.ManualUsed || PanelControlled(run, st) || _central.IsForced(run.Train, st.St.Id) || HandledByPerson(st.St.Id)) return;

        var open = OpenRequests(run, st).Where(r => r.Departure && !r.Manual).ToList();
        if (open.Count == 0 || open.Any(r => r.Entered || r.Def.Circuits.Any(run.Player.TrackCircuits.Contains))) return;
        var wait = OrderHold(run, st, st.DepartPath)
                   ?? (NextControlStation(run, st) is { } next && _data.IsSingleTrack(st.St.Id, next) ? SectionOrderWait(run, st, next)?.Wait : null);
        if (wait == null) return;

        var names = string.Join("・", open.Select(r => r.Def.Name));
        if (open.Any(r => !CanCancelQuietly(run, st, r.Def)))
        {
            _log.Note($"順序の変更: {run.Train} {st.St.Name} の出発 {names} は、列車が接近しているため取り消しません（{wait}）");
            return;
        }

        foreach (var r in open) r.CancelledUtc = now;
        (st.Depart, st.DepartWait) = (GroupState.None, "");
        _log.Note($"順序の変更: {run.Train} {st.St.Name} の出発 {names} を取消（{wait}。順番が来たら取り直します）");
    }

    /// <summary>人が扱う駅（人間卒業モードが動いている・司令員不在の駅扱いの開放で自動の進路を止めている）。</summary>
    private bool HandledByPerson(string stationId) => _central.GraduateActive(stationId) || _central.IsReleaseHeld(stationId);

    /// <summary>取り直しの結果。NeedConfirm: 列車が接近しているので、司令員の確かめ（通告は完了したか）が要る。</summary>
    public sealed record RetakeResult(bool Ok, bool NeedConfirm, string Message);

    /// <summary>
    /// 司令用管理画面の「進路の取り直し」: 自動進路構成が取った、列車 train の駅 stationId の場内・出発（kind = arrive・depart・both）の進路を取り消し、
    /// 場内・出発を「まだ」に戻す。抑止にはしないので、自動進路構成が今の指示（番線・出発順序・走行順）でまた取る。
    /// 列車がもう進路に入っていれば断る。接近鎖錠の区間にいる（CanCancelQuietly でない）ときは、confirmed（司令員が通告を済ませた）でなければ確かめを求める。
    /// 人が扱う駅・駅扱いの強制進路・手動進路構成で取った進路は扱わない。
    /// </summary>
    public RetakeResult Retake(string train, string stationId, string kind, bool confirmed)
    {
        lock (_lock)
        {
            var run = _runs.Values.FirstOrDefault(r => r.Train == train);
            if (run == null) return new(false, false, $"{train} は走っていません");
            var st = run.Stations.FirstOrDefault(s => s.St.Id == stationId && !s.Done);
            if (st == null) return new(false, false, $"{train}: この駅はもう通り過ぎたか、通らない駅です");
            var name = st.St.Name;
            if (HandledByPerson(st.St.Id) || PanelControlled(run, st)) return new(false, false, $"{train}: {name}は人が扱う駅なので、取り直しません");
            if (_central.IsForced(run.Train, st.St.Id))
                return new(false, false, $"{train}: {name}は開通指示の駅なので、取り直しません");

            var (arrive, depart) = kind switch { "arrive" => (true, false), "depart" => (false, true), _ => (true, true) };
            var open = OpenRequests(run, st).Where(r => !r.Manual && (r.Departure ? depart : arrive)).ToList();
            // 駅扱いを指示したが、連動が通らずまだ進路を取れていない（待っている）ときも、指示を取り消せる
            if (open.Count == 0 && (arrive && st.ForceArrive || depart && st.ForceDepart))
            {
                if (arrive) st.ForceArrive = false;
                if (depart) st.ForceDepart = false;
                _central.SetHold(run.Train, st.St.Id, true, InstructionSource.ManualRouteCancel, arrive && depart ? HoldKind.Both : depart ? HoldKind.Depart : HoldKind.Arrive);
                _log.Note($"駅扱いの取消: {train} {name} の{KindLabel(arrive, depart)}（まだ取れていない指示。抑止にしました）");
                return new(true, false, $"{train}: {name}の駅扱いの指示を取り消しました（抑止にしました。抑止を解くと、自動進路構成が今の指示で取ります）");
            }
            if (open.Count == 0) return new(false, false, $"{train}: {name}で自動進路構成が取った{KindLabel(arrive, depart)}の進路はありません");
            var names = string.Join("・", open.Select(r => r.Def.Name));
            if (open.Any(r => r.Entered || r.Def.Circuits.Any(run.Player.TrackCircuits.Contains)))
                return new(false, false, $"{train}: 列車がもう {names} の進路に入っているため、取り消せません");
            if (!confirmed && open.Any(r => !CanCancelQuietly(run, st, r.Def)))
                return new(false, true, $"{train} が {name}の {names} に接近しています。取り消すと、運転士の目の前で信号が変わります");

            var now = DateTime.UtcNow;
            foreach (var r in open) r.CancelledUtc = now;
            // 駅扱いで取った進路: 取り消したあと、自動進路構成が同じ番線の進路をすぐ取り直さないよう、抑止にして駅扱いの印を外す
            // （駅扱いの取消は、手動進路構成の取消と同じく抑止になる。取り直したいときは抑止を解く）
            var byStation = st.ManualUsed || st.ForceArrive || st.ForceDepart;
            if (byStation)
            {
                (st.ManualUsed, st.ForceArrive, st.ForceDepart) = (false, false, false);
                var hk = open.Any(r => r.Departure) && open.Any(r => !r.Departure) ? HoldKind.Both : open.Any(r => r.Departure) ? HoldKind.Depart : HoldKind.Arrive;
                _central.SetHold(run.Train, st.St.Id, true, InstructionSource.ManualRouteCancel, hk);
            }
            if (open.Any(r => !r.Departure))
            {
                (st.Arrive, st.ArriveWait) = (GroupState.None, "");
                if (st.IsStart && st.ShuntFrom != null && st.Shunt == GroupState.Requested) st.Shunt = GroupState.None;
            }
            if (open.Any(r => r.Departure)) (st.Depart, st.DepartWait) = (GroupState.None, "");
            st.HoldKept = "";

            _log.Note($"進路の取り直し: {train} {name} の {names} を取消（司令員。自動進路構成が今の指示で取り直します）");
            var held = byStation ? "駅扱いの取消なので抑止にしました（抑止を解くと、自動進路構成が今の指示で取り直します）"
                : _central.Hold(run.Train, st.St.Id) != HoldKind.None ? "抑止中なので、抑止を外すまで取りません" : "自動進路構成が今の指示で取り直します";
            return new(true, false, $"{train}: {name}の {names} を取り消しました。{held}");
        }
    }

    private static string KindLabel(bool arrive, bool depart) => arrive && depart ? "場内・出発" : arrive ? "場内" : "出発";

    /// <summary>「進路の取り直し」の欄に出す、自動進路構成が取っている進路（列車・駅ごと。手動進路構成・駅扱いで取ったものは除く）。</summary>
    public object RetakeView()
    {
        lock (_lock)
        {
            var rows = new List<object>();
            foreach (var run in _runs.Values.OrderBy(r => r.Train, StringComparer.Ordinal))
            foreach (var st in run.Stations.Where(s => !s.Done))
            {
                var open = OpenRequests(run, st).Where(r => !r.Manual).ToList();
                if (open.Count == 0) continue;
                var person = HandledByPerson(st.St.Id) || PanelControlled(run, st);
                var manual = _central.IsForced(run.Train, st.St.Id);
                object Group(bool departure)
                {
                    var g = open.Where(r => r.Departure == departure).ToList();
                    return new
                    {
                        routes = g.Select(r => r.Def.Name).ToList(),
                        entered = g.Any(r => r.Entered || r.Def.Circuits.Any(run.Player.TrackCircuits.Contains)),
                        near = g.Any(r => !CanCancelQuietly(run, st, r.Def))
                    };
                }

                rows.Add(new
                {
                    train = run.Train,
                    direction = run.Dir.Label(),
                    stationId = st.St.Id,
                    station = st.St.Name,
                    track = st.Track,
                    arrive = Group(false),
                    depart = Group(true),
                    held = _central.Hold(run.Train, st.St.Id) != HoldKind.None,
                    blocked = person ? "人が扱う駅" : manual ? "開通指示" : null
                });
            }

            return new { rows };
        }
    }
}
