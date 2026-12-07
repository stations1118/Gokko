namespace Gokko.Server.Services;

// 手動介入の取消で、自動進路構成が取った進路を取り消す（2026-12-07 ユーザーの決定: その都度「取消」か「取消+抑止」を選ぶ）。
// 進路の取り直し（RouteEngine.Retake.cs）と同じ確かめ（列車が入っていれば断る・接近していれば通告の確かめ）で取り消す。
// ・取消: 抑止にしない。自動進路構成が今の番線・順序で取り直す（取り直しと同じ）
// ・取消+抑止: その列車のその駅を、場内なら場内抑止・出発なら出発抑止にする（出所は「手動進路の取消」。抑止を解くと自動で取り直す）
public sealed partial class RouteEngine
{
    /// <summary>
    /// 進路 interlock/routeName を取っている自動の列車を探し、その進路の駅の場内・出発の進路を取り消す。hold なら抑止にする。
    /// 取っている列車がいなければ null（呼ぶ側が「取っていません」と出す）。
    /// </summary>
    public RetakeResult? CancelAutoRoute(string interlock, string routeName, bool confirmed, bool hold)
    {
        lock (_lock)
        {
            if (!_data.Routes.TryGetValue((interlock, routeName), out var def)) return null;
            var owner = _runs.Values
                .SelectMany(r => r.Requests.Where(q => q.Def == def && !q.Released && q.CancelledUtc == null && !q.Manual).Select(q => (Run: r, Req: q)))
                .FirstOrDefault();
            if (owner.Run == null) return null;
            var (run, req) = owner;
            var kind = req.Departure ? "depart" : "arrive";
            // 取り直しと同じ確かめで取り消す（ロックの中なので、取り消してから抑止を入れるまでに自動進路構成が取り直すことはない）
            var r = Retake(run.Train, req.Station.St.Id, kind, confirmed);
            if (!r.Ok) return r;
            if (!hold)
            {
                _log.Note($"手動介入: {run.Train} {req.Station.St.Name} の {routeName} を取消（自動で取り直す）");
                return r;
            }
            _central.SetHold(run.Train, req.Station.St.Id, true, InstructionSource.ManualRouteCancel, req.Departure ? HoldKind.Depart : HoldKind.Arrive);
            var label = req.Departure ? "出発抑止" : "場内抑止";
            _log.Note($"手動介入: {run.Train} {req.Station.St.Name} の {routeName} を取消、{label}");
            return new(true, false, $"{run.Train}: {req.Station.St.Name}の {routeName} を取り消して、{label}にしました（抑止を解くと、自動で取り直します）");
        }
    }
}
