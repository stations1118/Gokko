namespace Gokko.Server.Services;

// 手動進路の取消で入る抑止（出所「自動（手動進路の取消）」）を、司令員不在の詰まりのときだけ外す。
public sealed partial class RouteEngine
{
    /// <summary>
    /// 手動進路の取消で入れた抑止のために、互いに待つ形になっていれば、司令員が出勤していないときだけ、その抑止を外す（理由つきで記録に出す）。
    /// 互いに待つ形（いちばん狭く見る。どちらも確かに止まっているときだけ）:
    /// ・この列車（抑止中）を、ほかの列車が待っている（その列車の場内か出発が「在線（この列車）」「前方在線（この列車）」「対向列車（この列車）」で待っている）
    /// ・その列車が、この列車の抑止している進路（場内抑止なら場内、出発抑止なら出発）の回路にいるか、そこへ進路を取っている（抑止を外しても、その列車が動かないと先が開かない）
    /// 外すのは、出所が「手動進路の取消」の抑止だけ（人が入れた抑止や、人の抑止に足した分は人のものなので触らない）。出勤中は何もしない（司令員が見て決める）。
    /// 抑止を外すと、この列車の待ちの理由が抑止から相手の列車に変わり、ほかの詰まりのほどき（番線の取消など）からも見えるようになる。
    /// </summary>
    private void UndoStuckManualHold(TrainRun run, StationRun st)
    {
        var hold = _central.Hold(run.Train, st.St.Id);
        if (hold == HoldKind.None) return;
        var mark = _central.HoldMark(run.Train, st.St.Id);
        if (!AutoInstructionRule.Owns(InstructionSource.ManualRouteCancel, mark)) return; // 人の抑止は外さない

        // この列車を待っている、ほかの列車
        var stuck = new[] { $"在線（{run.Train}）", $"対向列車（{run.Train}）" };
        bool WaitsForMe(string wait) => stuck.Any(s => wait.Contains(s, StringComparison.Ordinal));
        var mine = new HashSet<string>();
        if ((hold & HoldKind.Arrive) != 0) mine.UnionWith(Circuits(st.ArrivePath));
        if ((hold & HoldKind.Depart) != 0) mine.UnionWith(Circuits(st.DepartPath));
        if (mine.Count == 0) return;
        var other = _runs.Values.FirstOrDefault(o => o != run
            && o.Stations.Any(s => !s.Done && (s.Arrive == GroupState.Waiting && WaitsForMe(s.ArriveWait) || s.Depart == GroupState.Waiting && WaitsForMe(s.DepartWait)))
            // その列車が、抑止している進路にいるか、そこへ進路を取っている
            && (o.Player.TrackCircuits.Any(mine.Contains)
                || o.Requests.Any(r => !r.Released && r.CancelledUtc == null && r.Def.Circuits.Any(mine.Contains))));
        if (other == null) return;

        // 自分の抑止なので決まり（AutoInstructionRule.MayChange）の上はいつでも外せるが、手動進路の取消は人の操作から入るものなので、
        // 司令員の出勤中は外さない（ユーザーの決まり: 出勤中はサーバーが指示を自動で変えない）
        if (!AutoInstructionRule.MayOverridePerson(_crew) || !AutoInstructionRule.MayChange(InstructionSource.ManualRouteCancel, mark, _crew, untangle: true)) return;

        _central.SetHold(run.Train, st.St.Id, false, InstructionSource.ManualRouteCancel);
        var what = hold switch { HoldKind.Arrive => "場内抑止", HoldKind.Depart => "出発抑止", _ => "抑止" };
        _log.Note($"抑止: {run.Train} {st.St.Name} の{what}（手動進路の取消で入れたもの）を自動で外しました（司令員不在。{other.Train} がこの列車を待ち、この列車の先にも {other.Train} がいて、どちらも動けないため）");
    }
}
