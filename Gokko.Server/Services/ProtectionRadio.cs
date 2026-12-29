namespace Gokko.Server.Services;

/// <summary>
/// 防護無線。発報した地点で受信範囲を固定し、範囲にいる列車（上下・共有のモードを問わない）に警報を鳴らさせる。
/// 範囲: 駅間で発報したら前後2駅まで（B〜C駅間なら A〜D駅の構内と、その間の駅間）。駅構内で発報したら、その駅から前後それぞれ2駅まで。路線の端より先には広げない。
/// 発報者の切断・運転画面の外・TRAIN CREW の切断・列番の変更・報告が5秒以上止まったら、その発報は解除する。管理画面からも解除できる。
/// 車掌も運転士と同じに発報・受報できる。車掌は在線（<see cref="PlayerRegistry"/>）に数えないので、位置・列番は車掌自身の報告（<see cref="CrewRelay"/>）から取る。
/// 自動運転の車掌はその間だけ在線にも入るが、発報は車掌の報告で見続ける（切り替わりで発報が消えないように）。
/// （他の開発者の提案「防護無線追加版」を、今のサーバーに移したもの）
/// 自動運転列車も、深刻な踏切の特発を見たら発報する（<see cref="StartAuto"/>。ID は <see cref="AutoPrefix"/>＋列番）。範囲は運転士の発報と同じ。
/// 自動運転列車の発報は、参加者の報告では解除しない。司令用管理画面・管理画面から解除するか、司令員不在なら特発の復帰を確かめたところで AiTrains が解除する。
/// </summary>
public sealed class ProtectionRadio(GameData data, PlayerRegistry players, CrewRelay relay, IncidentManager log)
{
    /// <summary>自動運転列車の発報の ID の頭（あとに列番）。</summary>
    public const string AutoPrefix = "自動運転:";

    private sealed record Transmission(string Id, int First, int Last, string Train, int Center, DateTime StartedUtc, string? Crossing = null, bool Conductor = false)
    {
        /// <summary>記録に書く名前。</summary>
        public string Who => Conductor ? Train + "（車掌）" : Train;

        /// <summary>配信で発報を見分ける値（列番や接続IDは使わない）。</summary>
        public string Key { get; } = Guid.NewGuid().ToString("N");
    }

    /// <summary>自動運転列車の発報1つ（列番・どの踏切の特発で出したか・受信範囲）。</summary>
    public sealed record AutoTransmission(string Train, string Crossing, int First, int Last, string At, string Range, DateTime StartedUtc);

    private static bool IsAuto(string id) => id.StartsWith(AutoPrefix, StringComparison.Ordinal);

    /// <summary>
    /// 自動運転列車が、踏切の特発を見て発報する。center は列車の先頭のゾーン（駅は偶数・駅間は奇数）。
    /// その列車の発報がもうあれば何もしない（false）。範囲の決め方は運転士の発報（<see cref="Toggle"/>）と同じ。
    /// </summary>
    public bool StartAuto(string train, int center, string crossing)
    {
        lock (_lock)
        {
            var id = AutoPrefix + train;
            if (_active.ContainsKey(id)) return false;
            var max = (data.Line.StationIds.Count - 1) * 2;
            center = Math.Clamp(center, 0, max);
            var radius = center % 2 == 1 ? 3 : 4;
            var tx = new Transmission(id, Math.Max(0, center - radius), Math.Min(max, center + radius), train, center, DateTime.UtcNow, crossing);
            _active[id] = tx;
            log.Note($"防護無線: {train}（自動運転）が {data.Line.ZoneLabel(center)} で発報（{crossing} の特発。受信範囲 {RangeLabel(tx)}）");
            return true;
        }
    }

    /// <summary>自動運転列車の発報を解除する。why は記録に添える訳。なければ false。</summary>
    public bool StopAuto(string train, string why)
    {
        lock (_lock)
        {
            if (!_active.Remove(AutoPrefix + train, out var tx)) return false;
            log.Note($"防護無線: {tx.Train}（自動運転）の発報を解除（{why}）");
            return true;
        }
    }

    /// <summary>自動運転列車の発報の一覧（古い順）。</summary>
    public List<AutoTransmission> AutoTransmissions()
    {
        lock (_lock)
            return _active.Values.Where(t => IsAuto(t.Id)).OrderBy(t => t.StartedUtc)
                .Select(t => new AutoTransmission(t.Train, t.Crossing ?? "", t.First, t.Last, data.Line.ZoneLabel(t.Center), RangeLabel(t), t.StartedUtc)).ToList();
    }

    private readonly Dictionary<string, Transmission> _active = new();
    private readonly object _lock = new();
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(5);

    /// <summary>車掌を、防護無線の発報・受報と、非常停止の警報音の判定に使う参加者の形にする（在線には入れない）。</summary>
    public static PlayerInfo AsParticipant(ConductorInfo c) => new()
    {
        ConnectionId = c.ConnectionId, CrewId = c.CrewId, JoinedUtc = c.JoinedUtc, TrainNumber = c.TrainNumber, InGame = c.InGame,
        TrainCrewConnected = c.TrainCrewConnected, TrackCircuits = c.TrackCircuits, Direction = c.Direction, LastReportUtc = c.LastReportUtc,
        PlatformStation = c.PlatformStation, PlatformDir = c.PlatformDir, PlatformTrack = c.PlatformTrack, PlatformRemaining = c.PlatformRemaining, CarModels = c.CarModels
    };

    /// <summary>位置（ゾーン）。報告が新しく、運転画面にいるときだけ。古い Zones は使わず、最新の軌道回路から求める。</summary>
    private List<int> CurrentZones(PlayerInfo p, DateTime now) =>
        p.InGame && p.TrainCrewConnected && now - p.LastReportUtc <= Freshness ? data.Line.ZonesOf(p.TrackCircuits) : [];

    /// <summary>発報・解除の切り替え。自分の発報があれば解除（位置が分からなくても解除できる）、なければ今の位置で発報。受け付けたら true。</summary>
    public bool Toggle(string connectionId)
    {
        lock (_lock)
        {
            if (_active.Remove(connectionId, out var old))
            {
                log.Note($"防護無線: {old.Who} が解除");
                return true;
            }

            var conductor = relay.ConductorOf(connectionId);
            var p = conductor != null ? AsParticipant(conductor) : players.Get(connectionId);
            if (p == null) return false;
            var zones = CurrentZones(p, DateTime.UtcNow);
            if (zones.Count == 0) return false; // 位置が分からない（路線の外・運転画面の外）

            // 境目をまたいでいるときは、進む向きの先頭側。向きが分からなければ駅間を優先
            var center = p.Direction > 0 ? zones.Max() : p.Direction < 0 ? zones.Min() : zones.FirstOrDefault(z => z % 2 == 1, zones[0]);
            var radius = center % 2 == 1 ? 3 : 4; // 駅間(3)なら 0〜6（A〜D）、駅(4)なら前後2駅
            var tx = new Transmission(connectionId, Math.Max(0, center - radius), Math.Min((data.Line.StationIds.Count - 1) * 2, center + radius),
                p.TrainNumber, center, DateTime.UtcNow, Conductor: conductor != null);
            _active[connectionId] = tx;
            log.Note($"防護無線: {tx.Who} が {data.Line.ZoneLabel(center)} で発報（受信範囲 {RangeLabel(tx)}）");
            return true;
        }
    }

    /// <summary>この参加者が発報しているか。</summary>
    public bool IsSending(string connectionId)
    {
        lock (_lock) return _active.ContainsKey(connectionId);
    }

    /// <summary>発報者が退出した（その発報を解除）。</summary>
    public void Remove(string connectionId)
    {
        lock (_lock)
            if (_active.Remove(connectionId, out var tx)) log.Note($"防護無線: {tx.Who} の発報を解除（退出）");
    }

    // AI側の運転ロックを取る前に、その周期で有効な受信範囲を集める。
    internal void CopyActiveRangesTo(HashSet<(int First, int Last)> destination)
    {
        lock (_lock)
            foreach (var range in _active.Values) destination.Add((range.First, range.Last));
    }

    /// <summary>管理画面・司令用管理画面（by）からの解除。</summary>
    public bool Clear(string connectionId, string by = "管理画面")
    {
        lock (_lock)
        {
            if (!_active.Remove(connectionId, out var tx)) return false;
            log.Note($"防護無線: {tx.Who}{(IsAuto(tx.Id) ? "（自動運転）" : "")} の発報を{by}から解除");
            return true;
        }
    }

    /// <summary>
    /// 受信している参加者（接続ID）と、発報している参加者。配信のたびに呼ぶ。
    /// 発報者が切断・運転画面の外・列番を変えた・報告が止まった発報は、ここで解除する。車掌の発報は、snapshot によらず車掌の報告で見る。
    /// </summary>
    public (HashSet<string> Receivers, HashSet<string> Senders) Evaluate(IReadOnlyList<PlayerInfo> snapshot, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        lock (_lock)
        {
            var byId = snapshot.GroupBy(p => p.ConnectionId).ToDictionary(g => g.Key, g => g.First());
            foreach (var (id, tx) in _active.ToArray())
                if (IsAuto(id)) continue; // 自動運転列車の発報は、参加者の報告では解除しない
                else if ((relay.ConductorOf(id) is { } c ? AsParticipant(c) : byId.GetValueOrDefault(id)) is not { } p || !p.InGame || !p.TrainCrewConnected || now - p.LastReportUtc > Freshness || p.TrainNumber != tx.Train)
                {
                    _active.Remove(id);
                    log.Note($"防護無線: {tx.Who} の発報を解除（切断・運転画面の外・列番の変更・報告の停止）");
                }

            if (_active.Count == 0) return (new HashSet<string>(), new HashSet<string>());
            var receivers = snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId)
                                                && CurrentZones(p, now).Any(z => _active.Values.Any(tx => z >= tx.First && z <= tx.Last)))
                .Select(p => p.ConnectionId).ToHashSet();
            return (receivers, _active.Keys.ToHashSet());
        }
    }

    /// <summary>参加者ごとに、受けている発報の識別子を足す（<see cref="Evaluate"/> のあとに呼ぶ）。</summary>
    public void AddReceiverKeys(IReadOnlyList<PlayerInfo> snapshot, Dictionary<string, List<string>> keys, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        lock (_lock)
        {
            if (_active.Count == 0) return;
            foreach (var p in snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId)))
            {
                var zones = CurrentZones(p, now);
                foreach (var tx in _active.Values.Where(t => zones.Any(z => z >= t.First && z <= t.Last)))
                {
                    if (!keys.TryGetValue(p.ConnectionId, out var list)) keys[p.ConnectionId] = list = new();
                    list.Add(tx.Key);
                }
            }
        }
    }

    /// <summary>発報中の一覧（管理画面用）。</summary>
    public List<object> View()
    {
        lock (_lock)
            return _active.Values.OrderBy(t => t.StartedUtc).Select(t => (object)new
            {
                id = t.Id,
                train = t.Train,
                conductor = t.Conductor,
                at = data.Line.ZoneLabel(t.Center),
                range = RangeLabel(t),
                started = t.StartedUtc
            }).ToList();
    }

    /// <summary>人（運転士・車掌）が発報した分だけの一覧（司令用管理画面の強制解除用。自動運転列車の発報は別の欄で扱う）。</summary>
    public List<object> ManualView()
    {
        lock (_lock)
            return _active.Values.Where(t => !IsAuto(t.Id)).OrderBy(t => t.StartedUtc).Select(t => (object)new
            {
                id = t.Id,
                train = t.Train,
                role = t.Conductor ? "車掌" : "運転士",
                at = data.Line.ZoneLabel(t.Center),
                range = RangeLabel(t),
                started = t.StartedUtc
            }).ToList();
    }

    /// <summary>司令員へ配る、発報の一覧（発報した時点の場所のまま。古い順）。</summary>
    public List<Gokko.Common.ProtectionSource> Sources()
    {
        lock (_lock)
            return _active.Values.OrderBy(t => t.StartedUtc).Select(t => new Gokko.Common.ProtectionSource
            {
                Train = t.Train.Length > 0 ? $"{t.Train}列車" : "列番未設定", Position = data.Line.ZoneLabel(t.Center)
            }).ToList();
    }

    private string RangeLabel(Transmission t) => $"{data.Line.ZoneLabel(t.First)}〜{data.Line.ZoneLabel(t.Last)}";
}
