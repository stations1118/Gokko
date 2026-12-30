using System.Collections.Concurrent;
using Gokko.Common;
using Gokko.Server.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Services;

/// <summary>配信（/hub）に参加している車掌1人分。在線としては数えない。</summary>
public sealed class ConductorInfo
{
    public required string ConnectionId { get; init; }

    /// <summary>ログインしている乗務員の社員番号。</summary>
    public string CrewId { get; init; } = "";
    public DateTime JoinedUtc { get; init; }
    public string TrainNumber { get; set; } = "";
    public bool InGame { get; set; }
    public float TraveledDistance { get; set; }
    public DateTime LastReportUtc { get; set; }

    /// <summary>添乗: 乗客として乗っている（放送だけが聞こえる）。車掌では使わない。</summary>
    public bool Passenger { get; set; }

    public bool TrainCrewConnected { get; set; }

    /// <summary>交代を終えた人: 追従する列車の列番（"" なら追従しない）。ふつうの添乗・車掌は null。</summary>
    public string? FollowTrain { get; set; }

    /// <summary>交代を終えた人: 運転画面を出たら戻す役。</summary>
    public CrewRole Origin { get; init; }

    /// <summary>交代を終えた人: 運転画面を出てからの時刻（運転画面にいる間は null）。</summary>
    public DateTime? OutSinceUtc { get; set; }

    /// <summary>踏んでいる軌道回路（車掌だけ。引き継ぎの会話の相手を探す・防護無線の発報と受報の位置）。</summary>
    public List<string> TrackCircuits { get; set; } = new();

    /// <summary>進行方向（車掌だけ。防護無線の発報位置に使う）: 1=ゾーンの番号が大きくなる向き、-1=小さくなる向き、0=不明。</summary>
    public int Direction { get; set; }

    public double? LastCenter { get; set; }

    // ホームの位置（車掌だけ。駅の非常停止ボタンの警報音に使う。意味は PlayerInfo の同じ名前のものと同じ。古いクライアントは送ってこない）
    public string PlatformStation { get; set; } = "";
    public string PlatformDir { get; set; } = "";
    public string PlatformTrack { get; set; } = "";
    public float PlatformRemaining { get; set; }
    public string[] CarModels { get; set; } = [];

    /// <summary>引き継ぎの会話に対応したクライアントか（車掌だけ）。</summary>
    public bool HandoverTalk { get; set; }

    /// <summary>クライアントが測った通信状況（最後の報告）。</summary>
    public LinkHealth? Link { get; set; }
}

/// <summary>
/// 運転士と車掌の組み合わせ。
/// ・配信（/hub）に車掌として参加した人を覚える（<see cref="PlayerRegistry"/> には入れないので、在線・進路・信号には関わらない）
/// ・中継（/crew）: 運転士の操作を同じ列番の車掌へ、車掌の操作を運転士へそのまま送る（車掌は運転士の許可を得てから）
/// サーバーには何も記録しない（運転の記録は、各自のクライアントの exe のフォルダにだけ残す）。
/// </summary>
public sealed class CrewRelay(IHubContext<CrewHub> hub, ILogger<CrewRelay> logger)
{
    // ---- 配信（/hub）の車掌 ----
    private readonly ConcurrentDictionary<string, ConductorInfo> _conductors = new();

    public void AddConductor(string connectionId, string crewId = "") =>
        _conductors[connectionId] = new ConductorInfo { ConnectionId = connectionId, CrewId = crewId, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow };

    public bool IsConductor(string connectionId) => _conductors.ContainsKey(connectionId);

    /// <summary>車掌の社員番号（車掌でなければ null）。</summary>
    public string? ConductorCrew(string connectionId) => _conductors.TryGetValue(connectionId, out var c) ? c.CrewId : null;

    /// <summary>車掌の報告。zones は報告の軌道回路のゾーン（進行方向を求める。渡さなければ向きは変えない）。</summary>
    public void UpdateConductor(string connectionId, ClientReport report, IReadOnlyList<int>? zones = null)
    {
        if (!_conductors.TryGetValue(connectionId, out var c)) return;
        lock (c)
        {
            c.TrainNumber = (report.TrainNumber ?? "").Trim();
            if (c.TrainNumber.Length > 64) c.TrainNumber = c.TrainNumber[..64];
            c.InGame = report.InGame;
            c.TraveledDistance = report.TraveledDistance;
            c.TrackCircuits = report.InGame ? (report.TrackCircuits ?? new()).Where(x => x is { Length: > 0 and <= 64 }).Take(200).ToList() : new List<string>();
            if (report.InGame && zones is { Count: > 0 })
            {
                // 向きの決め方は運転士（PlayerRegistry.ApplyReport）と同じ
                var center = zones.Average();
                if (c.LastCenter is { } last && Math.Abs(center - last) > 1e-9) c.Direction = center > last ? 1 : -1;
                c.LastCenter = center;
            }
            c.PlatformStation = report.InGame && report.PlatformStation is { Length: > 0 and <= 32 } ps ? ps : "";
            c.PlatformDir = report.PlatformDir is "up" or "down" ? report.PlatformDir : "";
            c.PlatformTrack = report.PlatformTrack is { Length: <= 4 } pt ? pt : "";
            c.PlatformRemaining = float.IsFinite(report.PlatformRemaining) ? report.PlatformRemaining : 0;
            c.CarModels = report.InGame && report.CarModels is { Length: <= 64 } cars ? cars : [];
            c.HandoverTalk = report.HandoverTalk;
            c.TrainCrewConnected = report.TrainCrewConnected;
            c.Link = report.Link;
            c.LastReportUtc = DateTime.UtcNow;
        }
    }

    public void RemoveConductor(string connectionId) => _conductors.TryRemove(connectionId, out _);

    public List<ConductorInfo> Conductors() => Copy(_conductors);

    /// <summary>車掌1人の複製（車掌でなければ null）。</summary>
    public ConductorInfo? ConductorOf(string connectionId) => _conductors.TryGetValue(connectionId, out var c) ? Copy(c) : null;

    private static List<ConductorInfo> Copy(ConcurrentDictionary<string, ConductorInfo> from) => from.Values.Select(Copy).ToList();

    private static ConductorInfo Copy(ConductorInfo c)
    {
        lock (c)
            return new ConductorInfo
            {
                ConnectionId = c.ConnectionId, CrewId = c.CrewId, JoinedUtc = c.JoinedUtc, TrainNumber = c.TrainNumber, InGame = c.InGame,
                TraveledDistance = c.TraveledDistance, LastReportUtc = c.LastReportUtc, Passenger = c.Passenger,
                HandoverTalk = c.HandoverTalk, TrackCircuits = c.TrackCircuits, // 報告ごとに新しいリストに置き換えるので、複製で共有してよい
                TrainCrewConnected = c.TrainCrewConnected, Link = c.Link, FollowTrain = c.FollowTrain, Direction = c.Direction,
                PlatformStation = c.PlatformStation, PlatformDir = c.PlatformDir, PlatformTrack = c.PlatformTrack, PlatformRemaining = c.PlatformRemaining, CarModels = c.CarModels
            };
    }

    // ---- 配信（/hub）の添乗 ----
    // 車掌と同じく、同じ列番の運転士の進路・信号を受け取るだけ（在線として数えない）。車掌とは別に覚える
    // （車掌を数えるところ・列車無線・内線電話に、そのまま混ざらないように）
    private readonly ConcurrentDictionary<string, ConductorInfo> _riders = new();

    public void AddRider(string connectionId, string crewId, bool passenger) =>
        _riders[connectionId] = new ConductorInfo
        {
            ConnectionId = connectionId, CrewId = crewId, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow, Passenger = passenger
        };

    // ---- 交代を終えた人（自分のゲームを、交代した人の列車に追従させる。添乗と同じ扱い） ----

    /// <summary>運転画面を出てからこれだけたったら、元の役に戻す（読み込みなどの一瞬の途切れでは戻さない）。</summary>
    private static readonly TimeSpan FollowOutTime = TimeSpan.FromSeconds(3);

    public void AddFollower(string connectionId, string crewId, CrewRole origin, string followTrain) =>
        _riders[connectionId] = new ConductorInfo
        {
            ConnectionId = connectionId, CrewId = crewId, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow, Origin = origin,
            FollowTrain = followTrain, TrainNumber = followTrain
        };

    public string? FollowTrainOf(string connectionId)
    {
        if (!_riders.TryGetValue(connectionId, out var c)) return null;
        lock (c) return c.FollowTrain;
    }

    /// <summary>追従をやめる（交代を終えた人のまま）。追従していなければ false。</summary>
    public bool StopFollowing(string connectionId)
    {
        if (!_riders.TryGetValue(connectionId, out var c)) return false;
        lock (c)
        {
            if (c.FollowTrain is not { Length: > 0 }) return false;
            c.FollowTrain = c.TrainNumber = "";
            return true;
        }
    }

    /// <summary>交代を終えた人が運転画面を出ていれば、戻す役と社員番号。</summary>
    public (CrewRole Origin, string CrewId)? FollowEnded(string connectionId, DateTime now)
    {
        if (!_riders.TryGetValue(connectionId, out var c)) return null;
        lock (c) return c.FollowTrain != null && c.OutSinceUtc is { } at && now - at >= FollowOutTime ? (c.Origin, c.CrewId) : null;
    }

    public bool IsRider(string connectionId) => _riders.ContainsKey(connectionId);

    public void UpdateRider(string connectionId, ClientReport report)
    {
        if (!_riders.TryGetValue(connectionId, out var c)) return;
        lock (c)
        {
            c.TrainNumber = (report.TrainNumber ?? "").Trim();
            if (c.TrainNumber.Length > 64) c.TrainNumber = c.TrainNumber[..64];
            c.InGame = report.InGame;
            c.TraveledDistance = report.TraveledDistance;
            if (c.FollowTrain != null) c.TrainNumber = c.FollowTrain; // 自分のゲームの列番ではなく、追従する列車に乗っているとみなす
            c.OutSinceUtc = report.InGame ? null : c.OutSinceUtc ?? DateTime.UtcNow;
            c.Passenger = report.Passenger;
            c.TrainCrewConnected = report.TrainCrewConnected;
            c.Link = report.Link;
            c.LastReportUtc = DateTime.UtcNow;
        }
    }

    public void RemoveRider(string connectionId) => _riders.TryRemove(connectionId, out _);

    public List<ConductorInfo> Riders() => Copy(_riders);

    /// <summary>
    /// 列車無線を聞ける、車掌と添乗（乗客でない添乗だけ）の接続ID。並びは Conductors・Riders と同じ。
    /// 音声1パケットごとに宛先を決めるので、Conductors・Riders のように全部の項目を複製しない。
    /// </summary>
    public List<string> RadioListenerIds()
    {
        var list = new List<string>();
        foreach (var c in _conductors.Values)
            lock (c) list.Add(c.ConnectionId);
        foreach (var r in _riders.Values)
            lock (r)
                if (!r.Passenger) list.Add(r.ConnectionId);
        return list;
    }

    /// <summary>
    /// 社員番号の人が、その列番に車掌として許可されて乗っているか（中継 /crew の側で）。
    /// 放送装置は、許可された車掌だけに使わせる（列番を入れただけの人に、インターホンを聞かせないため）。
    /// </summary>
    public bool IsApprovedConductor(string crewId, string train) =>
        crewId.Length > 0 && train.Length > 0
                          && _members.Values.Any(x => x.Role == CrewRole.Conductor && x.Approval == ApprovalState.Approved && x.CrewId == crewId && x.TrainNumber == train);

    /// <summary>社員番号の人が、その列番の運転士に車掌の乗務を断られたままか（引き継ぎの会話の相手にしない）。</summary>
    public bool IsDeclinedConductor(string crewId, string train) =>
        _members.Values.Any(x => x.Role == CrewRole.Conductor && x.Approval == ApprovalState.Declined && x.CrewId == crewId && x.TrainNumber == train);

    /// <summary>車掌が許可されて乗っている列番の、運転士の社員番号（中継 /crew の側で）。許可されていないか、運転士がいなければ null。</summary>
    public string? DriverOfApproved(string crewId, string train) =>
        IsApprovedConductor(crewId, train) ? _members.Values.FirstOrDefault(x => x.Role == CrewRole.Driver && x.TrainNumber == train)?.CrewId : null;

    // ---- 中継（/crew） ----
    //
    // 車掌は、運転士の許可を得てから乗務に入る（いきなり乗り込まれると、運転士が戸惑うため）。
    // ・運転士が「車掌乗務を許可」を入れているときだけ、車掌の申し込みを運転士に届ける（「○○さんが乗務します。よろしいですか？」）
    // ・車掌が列番を確定したとき、または先に列番を入れて待っていた車掌の列車に、運転士が入った・許可を入れたときに申し込む
    // ・断られたら車掌に知らせる。車掌がもう一度［確定］を押すと、また申し込む
    // ・許可するまで、車掌は中継のグループに入れない（運転士の操作は届かず、車掌の操作も運転士に届かない）
    // ・一度許可した運転士と車掌（社員番号）の組み合わせは、同じ列番なら、つなぎ直しても聞き直さない

    private sealed class Member
    {
        public required string ConnectionId { get; init; }
        public CrewRole Role { get; set; }
        public string TrainNumber { get; set; } = "";
        public long LastSeq { get; set; } = -1;

        /// <summary>社員番号とユーザー名（ログインの合い札から）。</summary>
        public string CrewId { get; set; } = "";
        public string Name { get; set; } = "";

        /// <summary>運転士: 「車掌乗務を許可」が入っているか。</summary>
        public bool AllowConductor { get; set; }

        /// <summary>車掌: 許可の状態。</summary>
        public ApprovalState Approval { get; set; }

        /// <summary>車掌: 運転士に送った申し込みの番号（確かめている間だけ）。</summary>
        public string RequestId { get; set; } = "";
    }

    private readonly ConcurrentDictionary<string, Member> _members = new();

    /// <summary>許可した組み合わせ（列番・運転士の社員番号・車掌の社員番号）。</summary>
    private readonly HashSet<(string Train, string Driver, string Conductor)> _approved = new();

    /// <summary>運転士の交代: 前の列番で許可されて乗っている車掌を、交代した運転士（社員番号 driver）の許可済みにする。</summary>
    public void CarryApproval(string oldTrain, string newTrain, string oldDriver, string driver)
    {
        // 許可の記録から写す。車掌の交代が先に（同時に）成立していると、交代した車掌はまだ /crew に車掌として入っていない
        lock (_joinLock)
            foreach (var (_, _, conductor) in _approved.Where(a => a.Driver == oldDriver && (a.Train == oldTrain || a.Train == newTrain)).ToList())
                _approved.Add((newTrain, driver, conductor));
    }

    /// <summary>
    /// 車掌の交代: 交代した車掌（社員番号 conductor）を、乗ってきた列車の運転士の許可済みにする。前の車掌の許可は取り消す
    /// （交代した車掌の接続が一瞬切れた間に、前の車掌が乗り直さないように）。
    /// 運転士は社員番号で受け取る（交代したばかりの運転士は、まだ /crew に運転士として入っていないことがある）。
    /// </summary>
    public void ApproveSuccessor(string oldTrain, string newTrain, string driver, string oldConductor, string conductor)
    {
        lock (_joinLock)
        {
            _approved.RemoveWhere(a => a.Conductor == oldConductor && (a.Train == oldTrain || a.Train == newTrain));
            _approved.Add((newTrain, driver, conductor));
        }
    }

    private static string Group(string train, CrewRole role) =>
        $"{role switch { CrewRole.Driver => "d", CrewRole.Rider => "r", CrewRole.StationStaff => "s", _ => "c" }}:{train}";

    /// <summary>運転士の操作を受け取るだけの役（添乗と駅係員。許可は要らず、何人でもよい）。</summary>
    private static bool Follower(CrewRole role) => role is CrewRole.Rider or CrewRole.StationStaff;

    private readonly object _joinLock = new();

    private static string Who(string name, string id) =>
        name.Length > 0 ? $"{name}さん" : id.Length > 0 ? $"ID:{id} さん" : "車掌";

    /// <summary>
    /// 乗務に入る。1列車には運転士1人・車掌1人まで（同じ列番・同じ役割に、ほかの人がもう入っていたら断る）。添乗は何人でもよく、許可も要らない。
    /// 車掌は、入っても運転士の許可を得るまでは中継のグループに入らない。
    /// 断ったら理由を返し、前の列番からも抜ける。入れたら null。
    /// </summary>
    public async Task<string?> JoinAsync(string connectionId, CrewJoinRequest req, string crewId, string name)
    {
        var role = req.Role;
        var train = (req.TrainNumber ?? "").Trim();
        if (train.Length > 64) train = train[..64];
        var m = _members.GetOrAdd(connectionId, id => new Member { ConnectionId = id });
        string oldTrain;
        CrewRole oldRole;
        string? rejected = null;
        string? cancelRequest = null;
        lock (_joinLock)
        lock (m)
        {
            oldTrain = m.TrainNumber;
            oldRole = m.Role;
            m.CrewId = crewId;
            m.Name = name;
            if (role == CrewRole.Driver) m.AllowConductor = req.AllowConductor;
            if (oldTrain == train && m.Role == role)
            {
                // 同じ列番で入り直し: 断られた車掌は、もう一度申し込む（［確定］を押し直した）
                if (role == CrewRole.Conductor && m.Approval == ApprovalState.Declined) m.Approval = ApprovalState.Waiting;
                else if (role != CrewRole.Driver || !req.AllowConductor) return null;
            }
            else
            {
                if (train.Length > 0 && !Follower(role) && _members.Values.Any(x => x.ConnectionId != connectionId && x.TrainNumber == train && x.Role == role
                                                                 && !(x.Role == CrewRole.Conductor && x.Approval == ApprovalState.Declined)))
                {
                    rejected = $"列番 {train} には、もう{(role == CrewRole.Driver ? "運転士" : "車掌")}が乗っています（1列車に運転士1人・車掌1人まで）";
                    train = "";
                }

                if (m.Role == CrewRole.Conductor && m.RequestId.Length > 0) cancelRequest = m.RequestId;
                m.Role = role;
                m.TrainNumber = train;
                m.LastSeq = -1;
                m.Approval = ApprovalState.Waiting;
                m.RequestId = "";
            }
        }

        // 列番か役が変わった（同じ列番で役だけ変えて入り直したときも、前の役のグループから出す）
        var moved = oldTrain != train || oldRole != role;
        if (moved || role == CrewRole.Driver)
        {
            if (moved)
            {
                foreach (var r in new[] { CrewRole.Driver, CrewRole.Conductor, CrewRole.Rider, CrewRole.StationStaff })
                    if (oldTrain.Length > 0) await hub.Groups.RemoveFromGroupAsync(connectionId, Group(oldTrain, r));
                // 運転士・添乗・駅係員は、すぐ中継のグループに入る（添乗・駅係員は運転士の操作を受け取るだけ。許可は要らない）
                if (train.Length > 0 && (role == CrewRole.Driver || Follower(role))) await hub.Groups.AddToGroupAsync(connectionId, Group(train, role));
                logger.LogInformation("乗務 {Role} {Train} ID:{CrewId}（{Id}）",
                    role switch { CrewRole.Driver => "運転士", CrewRole.Rider => "添乗", CrewRole.StationStaff => "駅係員", _ => "車掌" }, train, crewId,
                    connectionId[..Math.Min(6, connectionId.Length)]);
            }

            if (cancelRequest != null && oldTrain.Length > 0) await CancelRequestAsync(oldTrain, cancelRequest);
            // 前の列番から運転士が抜けたか（前の役で見る。同じ列番で運転士から車掌などに変えたときも、運転士は抜けている）
            if (oldTrain.Length > 0 && moved) await DriverGoneAsync(oldTrain, oldRole, connectionId);
            if (oldTrain.Length > 0 && oldTrain != train) await SendStatusAsync(oldTrain);
            if (train.Length > 0) await SendStatusAsync(train);
        }

        if (train.Length > 0) await EvaluateAsync(train);
        return rejected;
    }

    /// <summary>運転士が「車掌乗務を許可」を入・切した。入れたら、待っている車掌の申し込みを届ける。</summary>
    public async Task SetAllowAsync(string connectionId, bool allow)
    {
        if (!_members.TryGetValue(connectionId, out var m)) return;
        string train;
        lock (m)
        {
            if (m.Role != CrewRole.Driver) return;
            m.AllowConductor = allow;
            train = m.TrainNumber;
        }

        if (train.Length > 0) await EvaluateAsync(train);
    }

    /// <summary>運転士の返事。</summary>
    public async Task AnswerAsync(string connectionId, ConductorAnswer answer)
    {
        if (!_members.TryGetValue(connectionId, out var d)) return;
        string train, driverId, driverName;
        lock (d)
        {
            if (d.Role != CrewRole.Driver || d.TrainNumber.Length == 0) return;
            (train, driverId, driverName) = (d.TrainNumber, d.CrewId, d.Name);
        }

        var c = _members.Values.FirstOrDefault(x => x.Role == CrewRole.Conductor && x.RequestId.Length > 0 && x.RequestId == answer.RequestId);
        if (c == null) return;
        lock (_joinLock)
        lock (c)
        {
            if (c.TrainNumber != train || c.Approval != ApprovalState.Asking) return;
            c.RequestId = "";
            c.Approval = answer.Accept ? ApprovalState.Approved : ApprovalState.Declined;
            if (answer.Accept) _approved.Add((train, driverId, c.CrewId));
        }

        logger.LogInformation("乗務 {Train} 車掌 ID:{Conductor} を運転士 ID:{Driver} が{Answer}", train, c.CrewId, driverId, answer.Accept ? "許可" : "断った");
        if (answer.Accept)
        {
            await ApprovedAsync(c, train, $"運転士の{Who(driverName, driverId)}が乗務を許可しました。列番 {train} に乗務します");
        }
        else
        {
            await SendApprovalAsync(c.ConnectionId, ApprovalState.Declined,
                $"運転士の{Who(driverName, driverId)}が、列番 {train} への乗務を断りました。列番を確かめて、もう一度［確定］を押すと、また申し込みます");
        }
    }

    /// <summary>
    /// その列番の、待っている車掌の申し込みを進める（運転士がいない・許可が切れている・確かめている・許可済みの組み合わせ）。
    /// </summary>
    private async Task EvaluateAsync(string train)
    {
        var toDriver = new List<(string Driver, ConductorRequest Request)>();
        var toConductor = new List<(string Id, ApprovalState State, string Message)>();
        var approve = new List<(Member C, string Message)>();
        lock (_joinLock)
        {
            var driver = _members.Values.FirstOrDefault(x => x.Role == CrewRole.Driver && x.TrainNumber == train);
            foreach (var c in _members.Values.Where(x => x.Role == CrewRole.Conductor && x.TrainNumber == train))
            lock (c)
            {
                if (c.Approval != ApprovalState.Waiting) continue;
                if (driver == null)
                {
                    toConductor.Add((c.ConnectionId, ApprovalState.Waiting, $"列番 {train} の運転士が、まだ乗務に入っていません。運転士が入るのを待っています"));
                }
                else if (_approved.Contains((train, driver.CrewId, c.CrewId)))
                {
                    c.Approval = ApprovalState.Approved;
                    approve.Add((c, $"列番 {train} に乗務します（運転士の{Who(driver.Name, driver.CrewId)}の許可済み）"));
                }
                else if (!driver.AllowConductor)
                {
                    toConductor.Add((c.ConnectionId, ApprovalState.Waiting, $"運転士の{Who(driver.Name, driver.CrewId)}が「車掌乗務を許可」を押すのを待っています"));
                }
                else
                {
                    c.Approval = ApprovalState.Asking;
                    c.RequestId = Guid.NewGuid().ToString("N");
                    toDriver.Add((driver.ConnectionId, new ConductorRequest { RequestId = c.RequestId, TrainNumber = train, CrewId = c.CrewId, Name = c.Name }));
                    toConductor.Add((c.ConnectionId, ApprovalState.Asking, $"運転士の{Who(driver.Name, driver.CrewId)}に、乗務してよいか確かめています…"));
                }
            }
        }

        foreach (var (c, message) in approve) await ApprovedAsync(c, train, message);
        foreach (var (id, state, message) in toConductor) await SendApprovalAsync(id, state, message);
        foreach (var (driver, request) in toDriver)
            await TrySendAsync(() => hub.Clients.Client(driver).SendAsync(CrewProtocol.ReceiveConductorRequest, request));
    }

    private async Task ApprovedAsync(Member c, string train, string message)
    {
        await hub.Groups.AddToGroupAsync(c.ConnectionId, Group(train, CrewRole.Conductor));
        await SendApprovalAsync(c.ConnectionId, ApprovalState.Approved, message);
        await SendStatusAsync(train);
    }

    /// <summary>
    /// 運転士がその列番から抜けた: 乗っていた・確かめていた車掌は、待ちに戻す（同じ運転士がつなぎ直したら、許可済みの組み合わせとしてすぐ戻る）。
    /// </summary>
    private async Task DriverGoneAsync(string train, CrewRole role, string connectionId)
    {
        if (role != CrewRole.Driver) return;
        if (_members.Values.Any(x => x.ConnectionId != connectionId && x.Role == CrewRole.Driver && x.TrainNumber == train)) return;
        var back = new List<string>();
        lock (_joinLock)
            foreach (var c in _members.Values.Where(x => x.Role == CrewRole.Conductor && x.TrainNumber == train))
            lock (c)
            {
                if (c.Approval is not (ApprovalState.Approved or ApprovalState.Asking)) continue;
                c.Approval = ApprovalState.Waiting;
                c.RequestId = "";
                back.Add(c.ConnectionId);
            }

        foreach (var id in back) await hub.Groups.RemoveFromGroupAsync(id, Group(train, CrewRole.Conductor));
        await EvaluateAsync(train);
    }

    private Task CancelRequestAsync(string train, string requestId)
    {
        var driver = _members.Values.FirstOrDefault(x => x.Role == CrewRole.Driver && x.TrainNumber == train);
        return driver == null
            ? Task.CompletedTask
            : TrySendAsync(() => hub.Clients.Client(driver.ConnectionId).SendAsync(CrewProtocol.ReceiveRequestCancelled, requestId));
    }

    private Task SendApprovalAsync(string connectionId, ApprovalState state, string message) =>
        TrySendAsync(() => hub.Clients.Client(connectionId).SendAsync(CrewProtocol.ReceiveApproval, new CrewApproval { State = state, Message = message }));

    private async Task TrySendAsync(Func<Task> send)
    {
        try
        {
            await send();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "乗務の知らせを送れなかった");
        }
    }

    public async Task LeaveAsync(string connectionId)
    {
        if (!_members.TryRemove(connectionId, out var m)) return;
        string train, requestId;
        CrewRole role;
        lock (m) (train, role, requestId) = (m.TrainNumber, m.Role, m.RequestId);

        if (train.Length == 0) return;
        if (role == CrewRole.Conductor && requestId.Length > 0) await CancelRequestAsync(train, requestId);
        await DriverGoneAsync(train, role, connectionId);
        await SendStatusAsync(train);
    }

    /// <summary>運転士の操作を、同じ列番の（許可された）車掌と添乗へ送る。</summary>
    public Task FromDriverAsync(string connectionId, DriverInput input)
    {
        if (!_members.TryGetValue(connectionId, out var m)) return Task.CompletedTask;
        string train;
        lock (m)
        {
            if (m.Role != CrewRole.Driver || m.TrainNumber.Length == 0 || input.Seq <= m.LastSeq) return Task.CompletedTask;
            m.LastSeq = input.Seq;
            train = m.TrainNumber;
        }

        return hub.Clients.Groups(Group(train, CrewRole.Conductor), Group(train, CrewRole.Rider), Group(train, CrewRole.StationStaff))
            .SendAsync(CrewProtocol.ReceiveDriverInput, input);
    }

    /// <summary>中継に駅係員として入っている接続と、映している列番。</summary>
    public List<(string Train, string ConnectionId)> StationStaffMembers() =>
        _members.Values.Where(x => x.Role == CrewRole.StationStaff && x.TrainNumber.Length > 0)
            .Select(x => (x.TrainNumber, x.ConnectionId)).ToList();

    /// <summary>自動運転列車の動きを、その列番を映している駅係員にだけ送る。</summary>
    public Task SendAiMotionAsync(string train, AiTrainMotion motion) =>
        TrySendAsync(() => hub.Clients.Group(Group(train, CrewRole.StationStaff)).SendAsync(CrewProtocol.ReceiveAiTrainMotion, motion));

    /// <summary>車掌の操作を、同じ列番の運転士へ送る（許可されていなければ送らない）。</summary>
    public Task FromConductorAsync(string connectionId, ConductorInput input)
    {
        if (!_members.TryGetValue(connectionId, out var m)) return Task.CompletedTask;
        string train;
        lock (m)
        {
            if (m.Role != CrewRole.Conductor || m.TrainNumber.Length == 0 || m.Approval != ApprovalState.Approved) return Task.CompletedTask;
            train = m.TrainNumber;
        }

        if (!ConductorInput.Actions.Contains(input.Action ?? "-")) return Task.CompletedTask;
        // ドアの開け閉めは添乗・駅係員にも送る（運転士・車掌のゲームと同時にドアを動かす。閉まりきってから合わせると、発車が遅れる）
        if (input.Action is { Length: > 0 } a && (a.StartsWith("DoorOpn") || a.StartsWith("DoorCls")))
            return hub.Clients.Groups(Group(train, CrewRole.Driver), Group(train, CrewRole.Rider), Group(train, CrewRole.StationStaff))
                .SendAsync(CrewProtocol.ReceiveConductorInput, input);
        return hub.Clients.Group(Group(train, CrewRole.Driver)).SendAsync(CrewProtocol.ReceiveConductorInput, input);
    }

    /// <summary>
    /// 乗務の試験（管理キーの要る crewtest.html から）: 車掌の操作を、列番の運転士へそのまま送る（車掌が乗っていなくても）。
    /// 送れなければ理由を返す。
    /// </summary>
    public async Task<string?> FromTestAsync(string train, ConductorInput input)
    {
        if (train.Length == 0) return "列番を入れてください";
        if (!ConductorInput.Actions.Contains(input.Action ?? "-")) return "送れない操作です";
        if (!Members(train).Any(x => x.Role == CrewRole.Driver)) return $"列番 {train} の運転士が中継にいません（運転士のクライアントを在線共有でつなぎ、列番を確定してください）";
        await hub.Clients.Group(Group(train, CrewRole.Driver)).SendAsync(CrewProtocol.ReceiveConductorInput, input);
        return null;
    }

    private List<Member> Members(string train) => _members.Values.Where(x => x.TrainNumber == train).ToList();

    /// <summary>同じ列番の顔ぶれ（車掌は、許可されて乗務に入っている人だけ数える）。</summary>
    public CrewStatus StatusOf(string train)
    {
        var list = Members(train);
        return new CrewStatus
        {
            TrainNumber = train,
            Drivers = list.Count(x => x.Role == CrewRole.Driver),
            Conductors = list.Count(x => x.Role == CrewRole.Conductor && x.Approval == ApprovalState.Approved),
            Riders = list.Count(x => Follower(x.Role)), // 駅係員も数える（運転士のクライアントは、車掌か添乗がいるときだけ操作を送るので、数えないと駅係員に届かない）
            StationStaff = list.Count(x => x.Role == CrewRole.StationStaff)
        };
    }

    private async Task SendStatusAsync(string train)
    {
        var status = StatusOf(train);
        try
        {
            await hub.Clients.Groups(Group(train, CrewRole.Driver), Group(train, CrewRole.Conductor), Group(train, CrewRole.Rider)).SendAsync(CrewProtocol.ReceiveStatus, status);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "乗務の顔ぶれを送れなかった");
        }
    }

    /// <summary>許可されて車掌として乗っている人（列番・社員番号・ユーザー名）。乗務タブレットの行路一覧の車掌の枠に出す。</summary>
    public List<(string Train, string CrewId, string Name)> ApprovedConductors() =>
        _members.Values.Where(x => x.Role == CrewRole.Conductor && x.Approval == ApprovalState.Approved && x.TrainNumber.Length > 0)
            .Select(x => (x.TrainNumber, x.CrewId, x.Name)).ToList();

    public string? TrainOf(string connectionId) => _members.TryGetValue(connectionId, out var m) ? m.TrainNumber : null;

    /// <summary>中継（/crew）に車掌として入っている接続の社員番号（車掌でなければ null）。スマホの車掌盤へ状態を渡すのに使う。</summary>
    public string? ConductorCrewOf(string connectionId) =>
        _members.TryGetValue(connectionId, out var m) && IsPanelRole(m.Role) && m.CrewId.Length > 0 ? m.CrewId : null;

    /// <summary>社員番号 crewId で中継に車掌か運転士として入っている接続（なければ null）。スマホの車掌盤の操作を渡す先。</summary>
    public string? ConductorConnectionOf(string crewId) =>
        crewId.Length == 0 ? null : _members.Values.FirstOrDefault(x => IsPanelRole(x.Role) && x.CrewId == crewId)?.ConnectionId;

    /// <summary>スマホの車掌盤を結べる役（車掌は車掌の画面、運転士は運転士の画面。添乗は扱えるものがない）。</summary>
    public static bool IsPanelRole(CrewRole role) => role is CrewRole.Conductor or CrewRole.Driver;
}
