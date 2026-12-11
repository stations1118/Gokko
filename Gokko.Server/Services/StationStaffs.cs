using System.Text;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 駅係員が立てるホーム（Data/StationPlatforms.csv）。ホームごとに番線の軌道回路を書き、起動時に停目の表（<see cref="StopTargets"/>）の
/// 駅・方向・番線に読み替える。列車の位置（先頭から6両停目までの残り）は、運転士のクライアントが停目の表の駅名・方向・番線で送ってくる。
/// ・番線のある駅: 停目の表の番線の回路（「N番線へ」の進路の最後の回路）
/// ・番線のない駅: 停止位置の閉塞信号機の手前の閉塞回路（TrackCircuits.json で、その向きの信号機がその閉塞信号機の回路）
/// </summary>
public sealed class StationPlatforms
{
    public const string FileName = "StationPlatforms.csv";

    /// <summary>ホーム1つ。Keys は停目の表の（方向, 駅名, 番線）。</summary>
    public sealed record Platform(string Id, IReadOnlyList<string> Circuits, HashSet<(string Dir, string Station, string Track)> Keys);

    public IReadOnlyList<Platform> All { get; }

    /// <summary>読めなかった行・停目の表に読み替えられなかった回路（起動時の記録に出す）。</summary>
    public IReadOnlyList<string> Problems { get; }

    private readonly Dictionary<string, Platform> _byId;

    private StationPlatforms(List<Platform> all, List<string> problems)
    {
        All = all;
        Problems = problems;
        _byId = all.ToDictionary(p => p.Id, StringComparer.Ordinal);
    }

    public Platform? Find(string id) => _byId.GetValueOrDefault(id ?? "");

    /// <summary>表を読む。表がなければ空（駅係員はホームを選べない）。</summary>
    public static StationPlatforms Load(string dataDir, StopTargetTable stops)
    {
        var problems = new List<string>();
        var rows = new List<(string Id, List<string> Circuits)>();
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim().TrimStart('﻿');
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("ホーム,", StringComparison.Ordinal)) continue;
                var cells = line.Split(',');
                var circuits = cells.Length >= 2 ? cells[1].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : new List<string>();
                if (cells[0].Trim().Length == 0 || circuits.Count == 0)
                {
                    problems.Add($"{FileName}: 読めない行「{line}」");
                    continue;
                }
                rows.Add((cells[0].Trim(), circuits));
            }
        }
        else
        {
            problems.Add($"{FileName} がありません（駅係員はホームを選べません）");
        }

        // 停目の表の行 → その行の番線の回路
        var byCircuit = new Dictionary<string, List<(string Dir, string Station, string Track)>>(StringComparer.Ordinal);
        var beforeSignal = BlockCircuits(Path.Combine(dataDir, "TrackCircuits.json"));
        foreach (var t in stops.Targets)
        {
            var circuits = t.Circuit is { Length: > 0 } c ? new List<string> { c }
                : t.Signal is { Length: > 0 } s && t.Before != null && beforeSignal.TryGetValue((t.Dir, s), out var list) ? list
                : new List<string>();
            foreach (var name in circuits)
            {
                if (!byCircuit.TryGetValue(name, out var keys)) byCircuit[name] = keys = new();
                keys.Add((t.Dir, t.Station, t.Track));
            }
        }

        var all = new List<Platform>();
        foreach (var (id, circuits) in rows)
        {
            var keys = new HashSet<(string, string, string)>();
            foreach (var c in circuits)
            {
                if (byCircuit.TryGetValue(c, out var k)) keys.UnionWith(k);
                else problems.Add($"{FileName}: {id} の {c} は、停目の表のどの番線の回路でもありません");
            }
            all.Add(new Platform(id, circuits, keys));
        }

        return new StationPlatforms(all, problems);
    }

    /// <summary>（方向, 信号機）→ その向きの列車がその信号機の手前で踏む回路（TrackCircuits.json の upSignals・downSignals）。</summary>
    private static Dictionary<(string Dir, string Signal), List<string>> BlockCircuits(string path)
    {
        var map = new Dictionary<(string, string), List<string>>();
        if (!File.Exists(path)) return map;
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (!doc.RootElement.TryGetProperty("trackCircuits", out var list)) return map;
        foreach (var tc in list.EnumerateArray())
        {
            var name = tc.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            if (name.Length == 0) continue;
            foreach (var (prop, dir) in new[] { ("upSignals", "up"), ("downSignals", "down") })
            {
                if (!tc.TryGetProperty(prop, out var sigs) || sigs.ValueKind != JsonValueKind.Array) continue;
                foreach (var s in sigs.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0))
                {
                    if (!map.TryGetValue((dir, s), out var l)) map[(dir, s)] = l = new List<string>();
                    l.Add(name);
                }
            }
        }

        return map;
    }
}

/// <summary>
/// 駅係員（ホームに立つ人）。在線として数えない。
/// ・放送が聞こえる範囲: 列車がいる番線の6両停目から <see cref="Ahead"/> m 先〜 <see cref="Behind"/> m 手前。
///   運転士（と添乗）は列車の先頭、車掌は最後尾（先頭から 両数 × <see cref="CarLength"/> m 後ろ）で見る。
///   入るときは運転士が先・車掌が後、抜けるときも運転士が先に聞こえなくなる
/// ・駅係員が聞く運転士・車掌の放送: 列車の先頭か最後尾が範囲にいる間
/// ・扉とブレーキを映す列車: ホームの範囲にいる列車のうち、列番に「解」がない列車を先に、同じならあとから入ってきた列車
///   （連結は先に止まっている列車に後ろから入ってくる。解放は先に動く方＝「解」のない方を映したい）
/// </summary>
public sealed class StationStaffs(PlayerRegistry players, StationPlatforms platforms, ILogger<StationStaffs> logger)
{
    /// <summary>範囲: 6両停目から先へ（m）。</summary>
    public const double Ahead = 20;

    /// <summary>範囲: 6両停目から手前へ（m）。</summary>
    public const double Behind = 130;

    /// <summary>1両の長さ（m）。最後尾（車掌）の位置を出すのに使う。</summary>
    public const double CarLength = 20;

    /// <summary>両数が分からないときの両数。</summary>
    private const int DefaultCars = 6;

    private sealed class Staff
    {
        public required string Id { get; init; }
        public string CrewId { get; init; } = "";
        public string PlatformId { get; set; } = "";
        public bool Broadcasting { get; set; }
    }

    /// <summary>ホームの範囲にいる列車1本。DriverId は在線の報告をしている接続（運転士か、自動運転の車掌）。</summary>
    public sealed record TrainAt(string Train, string DriverId, string Track, float Head, float Tail, bool HeadIn, bool TailIn, DateTime Since);

    private readonly object _gate = new();
    private readonly Dictionary<string, Staff> _staff = new();
    private readonly Dictionary<(string Platform, string Train), DateTime> _since = new();
    private Dictionary<string, List<TrainAt>> _zones = new();
    private DateTime _zonesAt = DateTime.MinValue;

    public static bool Inside(double remaining) => remaining >= -Ahead && remaining <= Behind;

    public IReadOnlyList<StationPlatformInfo> PlatformList() =>
        platforms.All.Select(p => new StationPlatformInfo { Id = p.Id, Name = p.Id }).ToList();

    public void Add(string id, string crewId)
    {
        lock (_gate) _staff.TryAdd(id, new Staff { Id = id, CrewId = crewId });
    }

    public bool IsStaff(string id)
    {
        lock (_gate) return _staff.ContainsKey(id);
    }

    public void Remove(string id)
    {
        lock (_gate) _staff.Remove(id);
    }

    public List<string> StaffIds()
    {
        lock (_gate) return _staff.Keys.ToList();
    }

    public TrainRadioResult SetPlatform(string id, string platformId)
    {
        platformId = (platformId ?? "").Trim();
        if (platformId.Length > 0 && platforms.Find(platformId) == null) return new TrainRadioResult { Message = "そのホームはありません" };
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s)) return new TrainRadioResult { Message = "駅係員として参加していません" };
            if (s.PlatformId == platformId) return new TrainRadioResult { Ok = true, Message = "" };
            s.PlatformId = platformId;
            if (platformId.Length == 0) s.Broadcasting = false;
            logger.LogInformation("駅係員 ID:{CrewId} {Platform}", s.CrewId, platformId.Length > 0 ? platformId : "（ホームを離れた）");
        }

        return new TrainRadioResult { Ok = true, Message = platformId.Length > 0 ? $"{platformId}に立ちました" : "ホームを離れました" };
    }

    public TrainRadioResult SetBroadcast(string id, bool on)
    {
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s)) return new TrainRadioResult { Message = "駅係員として参加していません" };
            if (on && s.PlatformId.Length == 0) return new TrainRadioResult { Message = "先にホームを選んでください" };
            s.Broadcasting = on;
        }

        return new TrainRadioResult { Ok = true, Message = on ? "放送を流しています（そのホームにいる列車に聞こえます）" : "放送を終えました" };
    }

    public bool IsBroadcasting(string id)
    {
        lock (_gate) return _staff.TryGetValue(id, out var s) && s.Broadcasting;
    }

    /// <summary>ホームごとの、範囲にいる列車（0.25 秒ごとに作り直す）。</summary>
    private Dictionary<string, List<TrainAt>> Zones()
    {
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            if (now - _zonesAt < TimeSpan.FromMilliseconds(250)) return _zones;
            var zones = new Dictionary<string, List<TrainAt>>();
            var seen = new HashSet<(string, string)>();
            if (platforms.All.Count > 0)
                foreach (var p in players.Snapshot())
                {
                    if (PlayerRegistry.IsVirtual(p.ConnectionId) || p.TrainNumber.Length == 0 || !p.InGame || p.PlatformStation.Length == 0) continue;
                    var key = (p.PlatformDir, p.PlatformStation, p.PlatformTrack);
                    var cars = p.CarModels.Length > 0 ? p.CarModels.Length : DefaultCars;
                    var head = p.PlatformRemaining;
                    var tail = (float)(head + cars * CarLength);
                    bool headIn = Inside(head), tailIn = Inside(tail);
                    if (!headIn && !tailIn) continue;
                    foreach (var pf in platforms.All)
                    {
                        if (!pf.Keys.Contains(key)) continue;
                        var k = (pf.Id, p.TrainNumber);
                        seen.Add(k);
                        if (!_since.TryGetValue(k, out var since)) _since[k] = since = now;
                        if (!zones.TryGetValue(pf.Id, out var list)) zones[pf.Id] = list = new List<TrainAt>();
                        list.Add(new TrainAt(p.TrainNumber, p.ConnectionId, p.PlatformTrack, head, tail, headIn, tailIn, since));
                    }
                }

            foreach (var k in _since.Keys.Where(k => !seen.Contains(k)).ToList()) _since.Remove(k);
            _zones = zones;
            _zonesAt = now;
            return zones;
        }
    }

    /// <summary>ホームの範囲にいる列車（駅係員の立っているホーム）。</summary>
    public IReadOnlyList<TrainAt> TrainsNear(string staffId)
    {
        var zones = Zones();
        lock (_gate)
            return _staff.TryGetValue(staffId, out var s) && zones.TryGetValue(s.PlatformId, out var list) ? list : Array.Empty<TrainAt>();
    }

    /// <summary>列車の放送が聞こえる駅係員（列車の先頭か最後尾が、立っているホームの範囲にいる）。</summary>
    public List<string> StaffHearing(string train)
    {
        if (train.Length == 0) return new List<string>();
        var zones = Zones();
        lock (_gate)
            return _staff.Values.Where(s => s.PlatformId.Length > 0 && zones.TryGetValue(s.PlatformId, out var list) && list.Any(t => t.Train == train))
                .Select(s => s.Id).ToList();
    }

    /// <summary>駅係員の放送が聞こえる、ほかの駅係員（同じホームか、同じ番線を受け持つホーム。館浜の 3/4 番のりばと 1/2 番のりばは 2番線が重なる）。</summary>
    public List<string> StaffNear(string staffId)
    {
        lock (_gate)
        {
            if (!_staff.TryGetValue(staffId, out var me) || platforms.Find(me.PlatformId) is not { } mine) return new List<string>();
            return _staff.Values.Where(s => s.Id != staffId && platforms.Find(s.PlatformId) is { } p && p.Keys.Overlaps(mine.Keys)).Select(s => s.Id).ToList();
        }
    }

    /// <summary>扉とブレーキを映す列車: 列番に「解」がない列車を先に、同じならあとから入ってきた列車。</summary>
    public static TrainAt? MirrorOf(IReadOnlyList<TrainAt> trains) =>
        trains.OrderBy(t => t.Train.Contains('解') ? 1 : 0).ThenByDescending(t => t.Since).ThenBy(t => t.Train, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>駅係員から見た状態（駅係員でなければ null）。</summary>
    public StationStaffState? ViewOf(string staffId)
    {
        var trains = TrainsNear(staffId);
        var others = StaffNear(staffId).Count;
        lock (_gate)
        {
            if (!_staff.TryGetValue(staffId, out var s)) return null;
            var mirror = MirrorOf(trains);
            return new StationStaffState
            {
                PlatformId = s.PlatformId, PlatformName = s.PlatformId, Broadcasting = s.Broadcasting, MirrorTrain = mirror?.Train ?? "", OtherStaff = others,
                Trains = trains.OrderBy(t => t.Since).Select(t => new StationStaffTrain
                {
                    TrainNumber = t.Train, Track = t.Track, Head = t.Head, Tail = t.Tail, HeadInside = t.HeadIn, TailInside = t.TailIn, Mirrored = ReferenceEquals(t, mirror)
                }).ToList()
            };
        }
    }
}
