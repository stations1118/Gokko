namespace Gokko.Server.Services;

// 手動進路の取消で入る抑止（出所「自動（手動進路の取消）」）を、司令員不在で、その列車をほかの列車が待っているときだけ外す。
public sealed partial class RouteEngine
{
    /// <summary>手動進路の取消の抑止で止まっている列車（列番・駅）を、ほかの列車が待ち始めた時刻（UTC）。待つ列車がいなくなったら消す。</summary>
    private readonly Dictionary<(string Train, string Station), DateTime> _cancelHoldWaitSince = new();

    /// <summary>
    /// 手動進路の取消で入れた抑止のために、互いに待つ形になっていれば、その抑止を外す候補に挙げる（外すのは ResolveJams。司令員が出勤していないときだけ。理由つきで記録に出す）。
    /// 互いに待つ形（いちばん狭く見る。どちらも確かに止まっているときだけ）:
    /// ・この列車（抑止中）を、ほかの列車が待っている（その列車の場内か出発が「在線（この列車）」「前方在線（この列車）」「対向列車（この列車）」で待っている）
    /// ・その列車が、この列車の抑止している進路（場内抑止なら場内、出発抑止なら出発）の回路にいるか、そこへ進路を取っている（抑止を外しても、その列車が動かないと先が開かない）
    /// 外すのは、出所が「手動進路の取消」の抑止だけ（人が入れた抑止や、人の抑止に足した分は人のものなので触らない）。出勤中は何もしない（司令員が見て決める）。
    /// 抑止を外すと、この列車の待ちの理由が抑止から相手の列車に変わり、ほかの詰まりのほどき（番線の取消など）からも見えるようになる。
    /// 互いに待つ形でなくても、この列車を後ろ・向かいの列車が待ち続けて30秒たてば外す（ユーザーが決めた。2026-11-30。
    /// 後ろに続く列車が「在線（この列車）」で待ち、抑止は自動では外れないので、司令員が戻るまで線区が止まっていた）。
    /// </summary>
    private void UndoStuckManualHold(TrainRun run, StationRun st)
    {
        var key = (run.Train, st.St.Id);
        var hold = _central.Hold(run.Train, st.St.Id);
        // 抑止が外れた（人の手・ロープレ時刻の設定など）・人の抑止に変わったら、待ち始めの時刻も忘れる
        // （残すと、次にこの駅で手動進路の取消の抑止が入ったとき、30秒待たずに外す候補にしてしまう）
        if (hold == HoldKind.None) { _cancelHoldWaitSince.Remove(key); return; }
        var mark = _central.HoldMark(run.Train, st.St.Id);
        if (!AutoInstructionRule.Owns(InstructionSource.ManualRouteCancel, mark)) { _cancelHoldWaitSince.Remove(key); return; } // 人の抑止は外さない

        // この列車を待っている、ほかの列車
        // （「在線（この列車）」「対向列車（この列車）」の待ち。待ちの種類と相手の列番は、待ちの文に添えたもの。RouteEngine.WaitTags.cs）
        bool WaitsForMe(string wait) => TagOf(wait) is { Kind: WaitKind.Occupied or WaitKind.Opposing } t && t.Train == run.Train;
        var mine = new HashSet<string>();
        if ((hold & HoldKind.Arrive) != 0) mine.UnionWith(Circuits(st.ArrivePath));
        if ((hold & HoldKind.Depart) != 0) mine.UnionWith(Circuits(st.DepartPath));
        if (mine.Count == 0) { _cancelHoldWaitSince.Remove(key); return; }
        var other = _runs.Values.FirstOrDefault(o => o != run
            && o.Stations.Any(s => !s.Done && (s.Arrive == GroupState.Waiting && WaitsForMe(s.ArriveWait) || s.Depart == GroupState.Waiting && WaitsForMe(s.DepartWait)))
            // その列車が、抑止している進路にいるか、そこへ進路を取っている
            && (o.Player.TrackCircuits.Any(mine.Contains)
                || o.Requests.Any(r => !r.Released && r.CancelledUtc == null && r.Def.Circuits.Any(mine.Contains))));
        var mutual = other != null;
        if (other == null)
        {
            // 互いでなくても、この列車を待っている列車（待ちの理由にこの列車が出ている）が、30秒続けて待っている
            var behind = _runs.Values.FirstOrDefault(o => o != run && CurrentWaits(o).Any(w => NamedIn(w, run.Train)));
            if (behind == null) { _cancelHoldWaitSince.Remove(key); return; }
            var since = _cancelHoldWaitSince.TryGetValue(key, out var t0) ? t0 : _cancelHoldWaitSince[key] = DateTime.UtcNow;
            if (DateTime.UtcNow - since < JamAfter) return;
            other = behind;
        }

        // ここでは候補に挙げるだけ（RouteEngine.Jams の入口）。外すのは周期の終わりの ResolveJams で、同じ輪のほかの手当てが先に効いていなければ。
        // 自分の抑止なので決まり（AutoInstructionRule.MayChange）の上はいつでも外せるが、手動進路の取消は人の操作から入るものなので、
        // 指示の扱い（JamRules の CancelHold）。司令員の出勤中は外さない（ユーザーの決まり: 出勤中はサーバーが指示を自動で変えない）
        var src = InstructionSource.ManualRouteCancel;
        var waiter = other;
        OfferJamFix(JamWait.CancelHold, $"{run.Train}|{st.St.Id}", run.Train, waiter.Train, () =>
        {
            var cur = _central.Hold(run.Train, st.St.Id);
            var mk = _central.HoldMark(run.Train, st.St.Id);
            if (cur == HoldKind.None || !AutoInstructionRule.Owns(src, mk) || !AutoInstructionRule.MayChange(src, mk, _crew, untangle: true)) return [];
            _central.SetHold(run.Train, st.St.Id, false, src);
            _cancelHoldWaitSince.Remove(key);
            var what = cur switch { HoldKind.Arrive => "場内抑止", HoldKind.Depart => "出発抑止", _ => "抑止" };
            return [new JamDone($"抑止: {run.Train} {st.St.Name} の{what}（手動進路の取消で入れたもの）を自動で外しました",
                mutual ? $"{waiter.Train} がこの列車を待ち、この列車の先にも {waiter.Train} がいて、どちらも動けないため"
                       : $"{waiter.Train} がこの列車を待ち続けていて、抑止は自動では外れないため")];
        });
    }
}
