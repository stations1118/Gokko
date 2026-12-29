using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 駅の非常停止ボタン。担当駅の構内と両隣の駅間（ゾーンは駅が偶数・駅間が奇数なので駅±1。隣の駅の構内は含めない）に、上下とも防護無線を発報する。
/// ・発報は押した駅に固定する（押した人が担当ホームを変えても残る）。1つの駅で1つ
/// ・復帰は、押した本人・同じ駅の駅係員・司令（司令機）・司令用管理画面から。押した人が全員退出・切断したら解除する
/// </summary>
public sealed class StationEmergency(GameData data, StationStaffs staffs, IncidentManager log)
{
    private static readonly TimeSpan Freshness = TimeSpan.FromSeconds(5);

    private sealed record Alarm(string Station, string Platform, int First, int Last, DateTime StartedUtc)
    {
        /// <summary>押した人（発報中にほかの駅係員が押したら増える）。</summary>
        public HashSet<string> Owners { get; } = new();

        /// <summary>配信で発報を見分ける値。</summary>
        public string Key { get; } = Guid.NewGuid().ToString("N");

        /// <summary>司令が動作させた（駅係員が抜けても解除しない）。</summary>
        public bool ByDispatcher { get; init; }

        public string Label => Platform.Length > 0 ? $"{Station}駅 {Platform} 非常停止ボタン" : $"{Station}駅 非常停止ボタン";
    }

    private readonly object _gate = new();
    private readonly List<Alarm> _active = new();

    /// <summary>駅係員が押した。担当駅に発報する（その駅がもう発報中なら、そのまま）。</summary>
    public TrainRadioResult Press(string staffId)
    {
        var (station, platform) = staffs.PlaceOf(staffId);
        if (station.Length == 0) return new() { Message = "担当ホームを選んでください" };
        var zone = ZoneOf(station);
        if (zone < 0) return new() { Message = $"{station}駅では発報できません" };
        lock (_gate)
        {
            if (_active.FirstOrDefault(a => a.Station == station) is { } now)
            {
                now.Owners.Add(staffId);
                return new() { Ok = true };
            }

            var alarm = Create(station, platform, zone);
            alarm.Owners.Add(staffId);
            _active.Add(alarm);
            log.Note($"非常停止ボタン: {alarm.Label} を駅係員 ID:{staffs.CrewOf(staffId)} が発報");
        }

        return new() { Ok = true };
    }

    private int ZoneOf(string station) => data.Line.ZoneOfStation(data.Line.StationIdByName(station) ?? "");

    private Alarm Create(string station, string platform, int zone, bool byDispatcher = false) =>
        new(station, platform, Math.Max(0, zone - 1), Math.Min((data.Line.StationIds.Count - 1) * 2, zone + 1), DateTime.UtcNow) { ByDispatcher = byDispatcher };

    /// <summary>司令用管理画面から、駅の非常停止ボタンを動作させる。</summary>
    public TrainRadioResult Activate(string station)
    {
        var zone = ZoneOf(station);
        if (zone < 0) return new() { Message = $"{station}駅では発報できません" };
        lock (_gate)
        {
            if (_active.Any(a => a.Station == station)) return new() { Message = $"{station}駅の非常停止ボタンは、すでに動作しています" };
            var alarm = Create(station, "", zone, byDispatcher: true);
            _active.Add(alarm);
            log.Note($"非常停止ボタン: {alarm.Label} を司令が発報");
        }

        return new() { Ok = true };
    }

    /// <summary>復帰。dispatcher は司令員。駅係員は、押した本人か、その駅を担当している人。</summary>
    public TrainRadioResult Release(string id, string station, bool dispatcher)
    {
        var mine = staffs.PlaceOf(id).Station;
        lock (_gate)
        {
            var alarm = _active.FirstOrDefault(a => a.Station == station);
            if (alarm == null) return new() { Message = "その非常停止ボタンは発報していません" };
            if (!dispatcher && !alarm.Owners.Contains(id) && !(staffs.IsStaff(id) && mine == station)) return new() { Message = "復帰できるのは、同じ駅の駅係員と司令です" };
            _active.Remove(alarm);
            log.Note($"非常停止ボタン: {alarm.Label} を{(dispatcher ? "司令" : $"駅係員 ID:{staffs.CrewOf(id)} ")}が復帰");
        }

        return new() { Ok = true };
    }

    /// <summary>司令用管理画面・管理画面からの復帰（key は <see cref="AdminView"/> の id）。</summary>
    public bool Clear(string key)
    {
        lock (_gate)
        {
            var alarm = _active.FirstOrDefault(a => a.Key == key);
            if (alarm == null) return false;
            _active.Remove(alarm);
            log.Note($"非常停止ボタン: {alarm.Label} を管理画面から復帰");
            return true;
        }
    }

    /// <summary>押した人が退出・切断した。</summary>
    public void Remove(string id)
    {
        lock (_gate)
            foreach (var a in _active.Where(a => a.Owners.Contains(id)).ToList())
            {
                a.Owners.Remove(id);
                if (a.Owners.Count > 0 || a.ByDispatcher) continue;
                _active.Remove(a);
                log.Note($"非常停止ボタン: {a.Label} を解除（押した駅係員の退出）");
            }
    }

    // AI側の運転ロックを取る前に、その周期で有効な受信範囲を集める。
    internal void CopyActiveRangesTo(HashSet<(int First, int Last)> destination)
    {
        lock (_gate)
            foreach (var a in _active) destination.Add((a.First, a.Last));
    }

    /// <summary>受信範囲にいる参加者ごとの、発報の識別子。報告が新しく、運転画面にいる列車だけ。</summary>
    public Dictionary<string, List<string>> ReceiverKeys(IReadOnlyList<PlayerInfo> snapshot, DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var keys = new Dictionary<string, List<string>>();
        lock (_gate)
        {
            if (_active.Count == 0) return keys;
            foreach (var p in snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId)
                                                  && p.InGame && p.TrainCrewConnected && now - p.LastReportUtc <= Freshness))
            {
                var zones = data.Line.ZonesOf(p.TrackCircuits);
                var hit = _active.Where(a => zones.Any(z => z >= a.First && z <= a.Last)).Select(a => a.Key).ToList();
                if (hit.Count > 0) keys[p.ConnectionId] = hit;
            }
        }

        return keys;
    }

    /// <summary>
    /// 非常停止の警報音を鳴らす参加者（音はホームで鳴るので、発報した駅のホームにかかっている列車だけ）。
    /// 引数は <see cref="ReceiverKeys"/> の結果。ほかの受信範囲の列車は、通常の防護の警報になる。
    /// conductors は在線に数えない車掌（車掌自身の報告の位置で、運転士と同じ範囲で見る）。
    /// </summary>
    public Dictionary<string, List<string>> SoundKeys(Dictionary<string, List<string>> received, IReadOnlyList<PlayerInfo> conductors)
    {
        var sound = new Dictionary<string, List<string>>();
        if (received.Count == 0) return sound;
        List<(string Station, string Key)> alarms;
        lock (_gate) alarms = _active.Select(a => (a.Station, a.Key)).ToList();
        foreach (var (station, key) in alarms)
            foreach (var id in staffs.DriversOnPlatforms(station).Concat(conductors.Where(c => staffs.IsOnPlatform(c, station)).Select(c => c.ConnectionId)))
            {
                if (!received.TryGetValue(id, out var keys) || !keys.Contains(key)) continue;
                if (!sound.TryGetValue(id, out var list)) sound[id] = list = new();
                list.Add(key);
            }

        return sound;
    }

    /// <summary>駅係員の画面に出す、発報中の非常停止ボタン（担当駅のものと、自分が押したもの）。</summary>
    public List<StationEmergencyView> ViewFor(string staffId)
    {
        var mine = staffs.PlaceOf(staffId).Station;
        lock (_gate)
            return _active.Where(a => a.Station == mine || a.Owners.Contains(staffId))
                .Select(a => new StationEmergencyView { Station = a.Station, Label = a.Label }).ToList();
    }

    /// <summary>司令機の防護監視に出す一覧。</summary>
    public List<ProtectionSource> Sources()
    {
        lock (_gate)
            return _active.Select(a => new ProtectionSource { Train = a.Station + "駅", Position = (a.Platform + " 非常停止ボタン").TrimStart(), Station = a.Station }).ToList();
    }

    /// <summary>発報中の一覧（管理画面・司令用管理画面）。</summary>
    public List<object> AdminView()
    {
        lock (_gate)
            return _active.Select(a => (object)new { id = a.Key, label = a.Label, started = a.StartedUtc }).ToList();
    }
}
