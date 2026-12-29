using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 駅での運転士どうし・車掌どうしの交代（ダイヤ運転中だけ）。相手の組み合わせは引き継ぎの会話（<see cref="HandoverTalk"/>）と同じ。
/// ・交代ボタンは、会話の範囲にいる間だけ押せる。双方が押し、乗ってきた列車が停車してブレーキが入っていれば成立する
/// ・運転士: 成立すると、在線と進路は交代した人の列車へ移り、前の人は在線から外れて添乗と同じ扱いになる
/// ・車掌: 成立すると、交代した人が運転士の許可済みになり（申し込み直さない）、前の人は添乗と同じ扱いになる
/// ・前の人は、同じ向きに走り続ける列車なら、運転画面を出るまで交代した人の操作に追従する
/// </summary>
public sealed class HandoverDesk(PlayerRegistry players, CrewRelay relay, CentralControl central, ProtectionRadio radio, TrainRadio trainRadio, CrewRoster crew,
    ILogger<HandoverDesk> logger)
{
    private const float StoppedKmh = 1;

    private readonly object _gate = new();
    private readonly HashSet<string> _pressed = new(); // 交代ボタンを押している人（接続ID）
    private List<HandoverPair> _pairs = new(); // ボタンを押せる組
    private Dictionary<string, HandoverState> _views = new();
    private readonly Dictionary<string, DateTime> _completed = new(); // 交代した人（接続ID）→ お知らせを出し終える時刻

    /// <summary>成立を知らせ続ける時間（配信を1回落としても届くように）。</summary>
    private static readonly TimeSpan CompletedTime = TimeSpan.FromSeconds(5);

    /// <summary>交代ボタンを押す・取り消す。戻り値は結果のお知らせ。</summary>
    public string Press(string id, bool on)
    {
        lock (_gate)
        {
            if (!on) return _pressed.Remove(id) ? "交代を取り消しました" : "";
            if (!_pairs.Any(h => h.Old == id || h.New == id)) return "いまは交代できる相手がいません";
            _pressed.Add(id);
            return "交代ボタンを押しました";
        }
    }

    /// <summary>交代したあとの追従を終える（運転画面を出るまで、在線には戻さない）。</summary>
    public string EndFollow(string id) => relay.StopFollowing(id) ? "追従を終えました" : "";

    /// <summary>参加者ごとの交代の状態（なければ null）。</summary>
    public HandoverState? ViewOf(string id)
    {
        if (relay.FollowTrainOf(id) is { } train) return new HandoverState { FollowTrain = train };
        lock (_gate) return _views.GetValueOrDefault(id);
    }

    /// <summary>
    /// 組を作り直し、双方が押していれば交代する。配信の周期で、進路の処理（RouteEngine.Tick）の直前に同じスレッドから呼ぶ
    /// （在線を入れ替える途中を、進路の処理に見せないため）。
    /// </summary>
    public void Step()
    {
        lock (_gate)
        {
            if (!central.DiaMode)
            {
                _pressed.Clear();
                _pairs = new();
                _views = new();
                return;
            }

            var snapshot = players.SnapshotWithoutVirtualTrains();
            var conductors = relay.Conductors();
            var found = HandoverTalk.Find(snapshot, conductors, [], relay.IsApprovedConductor, relay.IsDeclinedConductor, players.SameRun)
                .OrderByDescending(h => h.Role == CrewRole.Conductor).ToList(); // 同時に成立するときは車掌が先（許可を、交代した運転士へ引き継ぐため）
            var conductorById = conductors.ToDictionary(c => c.ConnectionId);
            var byId = snapshot.ToDictionary(p => p.ConnectionId);
            _pressed.RemoveWhere(id => !found.Any(h => h.InRange && (h.Old == id || h.New == id)));

            var views = new Dictionary<string, HandoverState>();
            var pairs = new List<HandoverPair>();
            foreach (var h in found)
            {
                var old = byId[h.Train]; // 乗ってきた列車の運転士
                var blocked = Math.Abs(old.ReportedSpeed) >= StoppedKmh ? "列車が停車すると交代できます"
                    : !old.BrakeOn ? "ブレーキを入れると交代できます"
                    : radio.IsSending(h.Old) ? "防護無線の発報を解除すると交代できます"
                    : "";
                if (h.InRange && blocked.Length == 0 && _pressed.Contains(h.Old) && _pressed.Contains(h.New)
                    && (h.Role == CrewRole.Driver ? SwapDriver(old, byId[h.New]) : SwapConductor(old, conductorById[h.Old], conductorById[h.New])))
                {
                    _pressed.Remove(h.Old);
                    _pressed.Remove(h.New);
                    _completed[h.New] = DateTime.UtcNow + CompletedTime;
                    continue;
                }

                if (h.InRange) pairs.Add(h);
                string CrewOf(string id) => h.Role == CrewRole.Driver ? byId[id].CrewId : conductorById[id].CrewId;
                views[h.New] = View(h.New, h.Old, CrewOf(h.Old), h, blocked);
                // 折り返しの列車にもう許可されて乗っている車掌は、そのまま乗務させる
                if (h.Role == CrewRole.Driver || !relay.IsApprovedConductor(CrewOf(h.New), conductorById[h.New].TrainNumber)) views[h.New].WatchTrain = old.TrainNumber;
                if (h.InRange) views[h.Old] = View(h.Old, h.New, CrewOf(h.New), h, blocked);
            }

            foreach (var (id, until) in _completed.ToList())
                if (until < DateTime.UtcNow) _completed.Remove(id);
                else if (views.TryGetValue(id, out var v)) v.Completed = true;
                else views[id] = new HandoverState { Completed = true };

            _pairs = pairs;
            _views = views;
        }
    }

    private HandoverState View(string me, string partner, string partnerCrew, HandoverPair h, string blocked)
    {
        if (!h.InRange) return new HandoverState();
        var name = crew.InfoOf(partnerCrew)?.Name ?? "";
        return new HandoverState
        {
            Partner = (h.Role == CrewRole.Driver ? "運転士" : "車掌") + (name.Length > 0 ? $"　{name}" : $"　ID:{partnerCrew}"),
            Pressed = _pressed.Contains(me), PartnerPressed = _pressed.Contains(partner), Blocked = blocked
        };
    }

    private bool SwapDriver(PlayerInfo old, PlayerInfo next)
    {
        if (!players.TakeOver(next.ConnectionId, old.ConnectionId)) return false;
        relay.CarryApproval(old.TrainNumber, next.TrainNumber, old.CrewId, next.CrewId); // 乗っている車掌は、新しい運転士に申し込み直さなくてよい
        // 報告が参加者として断られないように、添乗に入れてから参加者を外す
        relay.AddFollower(old.ConnectionId, old.CrewId, CrewRole.Driver, FollowTrain(old.TrainNumber, next.TrainNumber));
        players.Remove(old.ConnectionId, leaveGhost: false); // 列車は交代した人が動かすので、在線は残さない
        radio.Remove(old.ConnectionId);
        trainRadio.Remove(old.ConnectionId);
        logger.LogInformation("運転士の交代 {Old} ID:{OldCrew} → {New} ID:{NewCrew}", old.TrainNumber, old.CrewId, next.TrainNumber, next.CrewId);
        return true;
    }

    private bool SwapConductor(PlayerInfo driver, ConductorInfo old, ConductorInfo next)
    {
        relay.ApproveSuccessor(old.TrainNumber, next.TrainNumber, driver.CrewId, old.CrewId, next.CrewId);
        relay.AddFollower(old.ConnectionId, old.CrewId, CrewRole.Conductor, FollowTrain(old.TrainNumber, next.TrainNumber));
        relay.RemoveConductor(old.ConnectionId);
        radio.Remove(old.ConnectionId);
        trainRadio.Remove(old.ConnectionId);
        logger.LogInformation("車掌の交代 {Old} ID:{OldCrew} → {New} ID:{NewCrew}", old.TrainNumber, old.CrewId, next.TrainNumber, next.CrewId);
        return true;
    }

    /// <summary>追従する列番。向きが変わる（折り返す）か、向きが分からなければ ""（自分のゲームでは追えない）。</summary>
    private static string FollowTrain(string old, string next) =>
        RouteEngine.TrainInfo(old) is { } a && RouteEngine.TrainInfo(next) is { } b && a.Dir == b.Dir ? next : "";
}
