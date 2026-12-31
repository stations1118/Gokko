using System.Text;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 駅係員が立てるホーム（Data/StationPlatforms.csv）。駅・ホームごとに番線の軌道回路を書き、起動時に停目の表（<see cref="StopTargets"/>）の
/// 駅・方向・番線に読み替える。列車の位置（先頭から6両停目までの残り）は、運転士のクライアントが停目の表の駅名・方向・番線で送ってくる。
/// 駅ごとのホームの並びが、放送範囲のスイッチの F1〜F3 になる（F3 にホームがなければコンコース、F4 は一斉）。
/// ・番線のある駅: 停目の表の番線の回路（「N番線へ」の進路の最後の回路）
/// ・番線のない駅: 停止位置の閉塞信号機の手前の閉塞回路（TrackCircuits.json で、その向きの信号機がその閉塞信号機の回路）
/// </summary>
public sealed class StationPlatforms
{
    public const string FileName = "StationPlatforms.csv";

    /// <summary>ホーム1つ。Id は「駅 ホーム」、Keys は停目の表の（方向, 駅名, 番線）。</summary>
    public sealed record Platform(string Id, string Station, string Name, IReadOnlyList<string> Circuits, HashSet<(string Dir, string Station, string Track)> Keys);

    /// <summary>駅1つ。Platforms は表の並び（スイッチの F1〜F3）。</summary>
    public sealed record Station(string Name, IReadOnlyList<Platform> Platforms, IReadOnlyList<string> Tracks);

    /// <summary>放送範囲のスイッチの数（F1〜F4）。F4 は一斉。</summary>
    public const int TargetCount = 4;

    public const int AllTarget = 3, ConcourseTarget = 2;

    public IReadOnlyList<Platform> All { get; }

    public IReadOnlyList<Station> Stations { get; }

    /// <summary>読めなかった行・停目の表に読み替えられなかった回路（起動時の記録に出す）。</summary>
    public IReadOnlyList<string> Problems { get; }

    private readonly Dictionary<string, Platform> _byId;

    private StationPlatforms(List<Platform> all, List<string> problems)
    {
        All = all;
        Problems = problems;
        _byId = all.ToDictionary(p => p.Id, StringComparer.Ordinal);
        Stations = all.GroupBy(p => p.Station).Select(g => new Station(g.Key, g.ToList(), TracksOf(g))).ToList();
        _stations = Stations.ToDictionary(s => s.Name, StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Station> _stations;

    public Platform? Find(string id) => _byId.GetValueOrDefault(id ?? "");

    public Station? StationOf(Platform? p) => p == null ? null : _stations.GetValueOrDefault(p.Station);

    /// <summary>在線の表示に使う番線の名前（「1番線」。番線のない駅は「上り」「下り」）。</summary>
    public static string TrackLabel(string dir, string track) => track.Length > 0 ? track + "番線" : dir == "up" ? "上り" : "下り";

    /// <summary>駅の番線（番線の数字の順。番線のない駅は上り・下り）。</summary>
    private static List<string> TracksOf(IEnumerable<Platform> platforms) =>
        platforms.SelectMany(p => p.Keys).Select(k => (Label: TrackLabel(k.Dir, k.Track), k.Track, k.Dir)).DistinctBy(x => x.Label)
            .OrderBy(x => int.TryParse(x.Track, out var n) ? n : int.MaxValue).ThenBy(x => x.Dir == "up" ? 0 : 1).Select(x => x.Label).ToList();

    /// <summary>
    /// 放送範囲のスイッチの位置（0〜3）が指すホーム。F1〜F3 は表の並びのホーム、F4 は駅の全部のホーム。
    /// コンコース（F3 にホームがない駅）と、ホームのない位置（ホームが1つの駅の F2）は空。
    /// </summary>
    public static IReadOnlyList<Platform> TargetPlatforms(Station station, int target) =>
        target == AllTarget ? station.Platforms : target >= 0 && target < station.Platforms.Count ? [station.Platforms[target]] : [];

    /// <summary>スイッチの銘板と、放送範囲の表示（F1〜F4）。</summary>
    public static List<StationTargetInfo> TargetsOf(Station station)
    {
        var list = new List<StationTargetInfo>();
        for (var i = 0; i < TargetCount; i++)
        {
            if (i == AllTarget) list.Add(new StationTargetInfo { Text = "一斉", Name = "一斉" });
            else if (i < station.Platforms.Count)
            {
                var name = station.Platforms[i].Name;
                var m = System.Text.RegularExpressions.Regex.Match(name, @"^([\d/]+)(番線|番のりば)$");
                list.Add(m.Success ? new StationTargetInfo { Number = m.Groups[1].Value, Text = m.Groups[2].Value, Name = name } : new StationTargetInfo { Text = name, Name = name });
            }
            else if (i == ConcourseTarget) list.Add(new StationTargetInfo { Text = "コンコース", Name = "コンコース" });
            else list.Add(new StationTargetInfo());
        }

        return list;
    }

    /// <summary>表を読む。表がなければ空（駅係員はホームを選べない）。</summary>
    public static StationPlatforms Load(string dataDir, StopTargetTable stops)
    {
        var problems = new List<string>();
        var rows = new List<(string Station, string Name, List<string> Circuits)>();
        var path = Path.Combine(dataDir, FileName);
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim().TrimStart('﻿');
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("駅,", StringComparison.Ordinal)) continue;
                var cells = line.Split(',');
                var circuits = cells.Length >= 3 ? cells[2].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : new List<string>();
                if (cells.Length < 3 || cells[0].Trim().Length == 0 || cells[1].Trim().Length == 0 || circuits.Count == 0)
                {
                    problems.Add($"{FileName}: 読めない行「{line}」");
                    continue;
                }
                if (rows.Count(r => r.Station == cells[0].Trim()) >= TargetCount - 1)
                {
                    problems.Add($"{FileName}: {cells[0].Trim()} のホームが4つ以上あります（放送範囲のスイッチに入るのは3つまで）");
                    continue;
                }
                rows.Add((cells[0].Trim(), cells[1].Trim(), circuits));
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
        foreach (var (station, name, circuits) in rows)
        {
            var id = station + " " + name;
            var keys = new HashSet<(string, string, string)>();
            foreach (var c in circuits)
            {
                if (byCircuit.TryGetValue(c, out var k)) keys.UnionWith(k);
                else problems.Add($"{FileName}: {id} の {c} は、停目の表のどの番線の回路でもありません");
            }
            if (all.Any(p => p.Id == id)) { problems.Add($"{FileName}: {id} が2つあります"); continue; }
            all.Add(new Platform(id, station, name, circuits, keys));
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
/// 駅係員（ホームに立つ人）。在線として数えない。勤務駅・担当ホーム（立つ場所）・放送範囲（スイッチ）を別々に選ぶ。
/// ・放送が聞こえる範囲: 列車がいる番線の6両停目から <see cref="Ahead"/> m 先〜 <see cref="Behind"/> m 手前。
///   運転士（と添乗）は列車の先頭、車掌は最後尾（先頭から 両数 × <see cref="CarLength"/> m 後ろ）で見る。
///   入るときは運転士が先・車掌が後、抜けるときも運転士が先に聞こえなくなる
/// ・駅係員が聞く運転士・車掌の放送: 担当ホームの範囲にいる列車はふつうに、同じ駅のほかのホームの範囲にいる列車は小さめに
/// ・駅係員の放送: 放送範囲のホームの範囲にいる列車と、そのホームに立つ駅係員に届く。コンコースは自分にだけ（モニター）、一斉は駅の全部のホーム
/// ・扉とブレーキを映す列車: 自分で選んだ列車（担当ホームの範囲を出たら自動に戻す）。自動なら、担当ホームの範囲にいる列車のうち、
///   列番に「解」がない列車を先に、同じならあとから入ってきた列車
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

    /// <summary>この速さ（km/h）より遅ければ止まっているとみなす。</summary>
    private const float StoppedKmh = 1f;

    /// <summary>停止位置をこれ（m）より過ぎてブレーキをかけている列車は、止まろうとしているとみなさない（発車したあとのブレーキ）。</summary>
    private const float StopOverrun = 10f;

    private sealed class Staff
    {
        public required string Id { get; init; }
        public string CrewId { get; init; } = "";
        public string PlatformId { get; set; } = "";
        public int Target { get; set; }
        public bool Broadcasting { get; set; }
        public string MirrorChoice { get; set; } = "";
        public MirrorHold Hold { get; set; }
        public DateTime Since { get; init; }
    }

    /// <summary>ホームの範囲にいる列車1本。DriverId は在線の報告をしている接続（運転士か、自動運転の車掌）。Ai は自動運転列車（DriverId は ""）。Stopping はこのホームに止まろうとして走っている。Previous は折り返しで列番が変わる前の列番（なければ ""）。</summary>
    public sealed record TrainAt(string Train, string DriverId, string Track, float Head, float Tail, bool HeadIn, bool TailIn, bool Stopped, bool DoorsOpen, DateTime Since, bool Ai = false,
        bool Stopping = false, string Previous = "");

    /// <summary>
    /// 自動運転列車の一覧（Program で後から入れる）。在線の一覧と映す列車にだけ使い、放送・非常停止の宛先には入れない。
    /// </summary>
    public Func<IReadOnlyList<AiMotionTrain>>? AiTrains { get; set; }

    private readonly object _gate = new();
    private readonly Dictionary<string, Staff> _staff = new();
    private readonly Dictionary<(string Platform, string Train), DateTime> _since = new();
    private Dictionary<string, List<TrainAt>> _zones = new(), _userZones = new();
    private DateTime _zonesAt = DateTime.MinValue;

    public static bool Inside(double remaining) => remaining >= -Ahead && remaining <= Behind;

    /// <summary>駅の一覧（勤務駅・担当ホーム・スイッチの銘板・在線の番線）。</summary>
    public IReadOnlyList<StationInfo> StationList() =>
        platforms.Stations.Select(s => new StationInfo
        {
            Name = s.Name, Platforms = s.Platforms.Select(p => new StationPlatformInfo { Id = p.Id, Name = p.Name }).ToList(),
            Targets = StationPlatforms.TargetsOf(s), Tracks = s.Tracks.ToList()
        }).ToList();

    public void Add(string id, string crewId)
    {
        lock (_gate) _staff.TryAdd(id, new Staff { Id = id, CrewId = crewId, Since = DateTime.UtcNow });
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

    /// <summary>出勤簿に出す駅係員。ホームを選んでいなければ Station・Platform は ""。</summary>
    public sealed record OnDuty(string CrewId, string Station, string Platform, DateTime Since);

    /// <summary>
    /// 駅係員の一覧（出勤簿）。同じ社員番号の接続は1人にまとめる（ホームを選んでいる接続を優先し、時刻は早いほう）。
    /// 並びは駅・ホームが表の順、同じホームは時刻順、ホームを選んでいない人は最後。
    /// </summary>
    public IReadOnlyList<OnDuty> List()
    {
        List<(string CrewId, StationPlatforms.Platform? Place, DateTime Since)> people;
        lock (_gate)
            people = _staff.Values.GroupBy(s => s.CrewId.Length > 0 ? s.CrewId : "\n" + s.Id) // 社員番号のない接続はまとめない
                .Select(g => (g.First().CrewId,
                    g.OrderBy(s => s.Since).Select(s => platforms.Find(s.PlatformId)).FirstOrDefault(p => p != null),
                    g.Min(s => s.Since)))
                .ToList();
        var order = platforms.Stations.SelectMany(s => s.Platforms).Select((p, i) => (p.Id, i)).ToDictionary(x => x.Id, x => x.i);
        return people.OrderBy(p => p.Place is { } pf ? order[pf.Id] : int.MaxValue).ThenBy(p => p.Since)
            .Select(p => new OnDuty(p.CrewId, p.Place?.Station ?? "", p.Place?.Name ?? "", p.Since)).ToList();
    }

    /// <summary>担当ホームを選ぶ。駅が変わったら、放送範囲は F1、映す列車は自動に戻す。</summary>
    public TrainRadioResult SetPlatform(string id, string platformId)
    {
        platformId = (platformId ?? "").Trim();
        var pf = platforms.Find(platformId);
        if (platformId.Length > 0 && pf == null) return new TrainRadioResult { Message = "そのホームはありません" };
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s)) return new TrainRadioResult { Message = "駅係員として参加していません" };
            if (s.PlatformId == platformId) return new TrainRadioResult { Ok = true, Message = "" };
            if (platforms.Find(s.PlatformId)?.Station != pf?.Station) s.Target = 0;
            s.PlatformId = platformId;
            s.MirrorChoice = "";
            s.Hold = default;
            if (platformId.Length == 0) s.Broadcasting = false;
            logger.LogInformation("駅係員 ID:{CrewId} {Platform}", s.CrewId, platformId.Length > 0 ? platformId : "（ホームを離れた）");
        }

        return new TrainRadioResult { Ok = true, Message = "" };
    }

    /// <summary>放送範囲（スイッチの位置 0〜3）を選ぶ。</summary>
    public TrainRadioResult SetTarget(string id, int target)
    {
        if (target is < 0 or >= StationPlatforms.TargetCount) return new TrainRadioResult { Message = "そのスイッチの位置はありません" };
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s)) return new TrainRadioResult { Message = "駅係員として参加していません" };
            s.Target = target;
        }

        return new TrainRadioResult { Ok = true, Message = "" };
    }

    /// <summary>映す列車を選ぶ（"" で自動）。担当ホームの範囲にいる列車だけ選べる。</summary>
    public TrainRadioResult SetMirror(string id, string train)
    {
        train = (train ?? "").Trim();
        if (train.Length > 0 && TrainsNear(id).All(t => t.Train != train)) return new TrainRadioResult { Message = "その列車は担当ホームにいません" };
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s)) return new TrainRadioResult { Message = "駅係員として参加していません" };
            s.MirrorChoice = train;
        }

        return new TrainRadioResult { Ok = true, Message = "" };
    }

    public TrainRadioResult SetBroadcast(string id, bool on)
    {
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s)) return new TrainRadioResult { Message = "駅係員として参加していません" };
            if (on && s.PlatformId.Length == 0) return new TrainRadioResult { Message = "先に担当ホームを選んでください" };
            s.Broadcasting = on;
        }

        return new TrainRadioResult { Ok = true, Message = "" };
    }

    public bool IsBroadcasting(string id)
    {
        lock (_gate) return _staff.TryGetValue(id, out var s) && s.Broadcasting;
    }

    /// <summary>駅係員の社員番号（駅係員でなければ ""）。</summary>
    public string CrewOf(string id)
    {
        lock (_gate) return _staff.TryGetValue(id, out var s) ? s.CrewId : "";
    }

    /// <summary>社員番号の人が、駅係員として参加している接続（乗務タブレットから扱うため）。なければ null。</summary>
    public string? ConnectionOfCrew(string crewId)
    {
        if (crewId.Length == 0) return null;
        lock (_gate) return _staff.Values.FirstOrDefault(s => s.CrewId == crewId)?.Id;
    }

    /// <summary>担当している駅とホームの名前（選んでいなければ ""）。</summary>
    public (string Station, string Platform) PlaceOf(string id)
    {
        lock (_gate)
            return _staff.TryGetValue(id, out var s) && platforms.Find(s.PlatformId) is { } pf ? (pf.Station, pf.Name) : ("", "");
    }

    /// <summary>担当ホームと、放送範囲のスイッチ（乗務タブレットに出す。銘板 F1〜F4 と、いまの位置）。ホームを選んでいなければ銘板は空。</summary>
    public (string Platform, List<StationTargetInfo> Targets, int Target) Describe(string id)
    {
        lock (_gate)
        {
            if (!_staff.TryGetValue(id, out var s) || platforms.Find(s.PlatformId) is not { } pf || platforms.StationOf(pf) is not { } st) return ("", new(), 0);
            return (pf.Id, StationPlatforms.TargetsOf(st), s.Target);
        }
    }

    /// <summary>勤務駅の全部のホームの回路（ホームを選んでいなければ空）。駅係員のゲームに入れる進路・信号の範囲を決める。</summary>
    public IReadOnlyCollection<string> StationCircuits(string id)
    {
        lock (_gate)
            return _staff.TryGetValue(id, out var s) && platforms.StationOf(platforms.Find(s.PlatformId)) is { } st
                ? st.Platforms.SelectMany(p => p.Circuits).ToHashSet()
                : Array.Empty<string>();
    }

    public bool AnyStaff
    {
        get { lock (_gate) return _staff.Count > 0; }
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
            void Put((string Dir, string Station, string Track) key, string train, Func<DateTime, TrainAt> at)
            {
                foreach (var pf in platforms.All)
                {
                    if (!pf.Keys.Contains(key)) continue;
                    var k = (pf.Id, train);
                    seen.Add(k);
                    if (!_since.TryGetValue(k, out var since)) _since[k] = since = now;
                    if (!zones.TryGetValue(pf.Id, out var list)) zones[pf.Id] = list = new List<TrainAt>();
                    list.Add(at(since));
                }
            }

            if (platforms.All.Count > 0)
            {
                var snapshot = players.Snapshot();
                foreach (var p in snapshot)
                {
                    if (PlayerRegistry.IsVirtual(p.ConnectionId) || PlaceAt(p) is not var (key, head, tail, headIn, tailIn)) continue;
                    var stopped = Math.Abs(p.ReportedSpeed) < StoppedKmh;
                    var stopping = !stopped && p.BrakeOn && (p.StopRemaining ?? head) > -StopOverrun;
                    var track = StationPlatforms.TrackLabel(p.PlatformDir, p.PlatformTrack);
                    Put(key, p.TrainNumber, since => new TrainAt(p.TrainNumber, p.ConnectionId, track, head, tail, headIn, tailIn, stopped, p.DoorsOpen, since, Stopping: stopping));
                }

                if (AiTrains?.Invoke() is { Count: > 0 } ai)
                {
                    // 同じ列番をユーザーが運転していれば、ユーザーの列車だけ
                    var users = snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && p.TrainNumber.Length > 0)
                        .Select(p => RailData.NormalizeTrain(p.TrainNumber)).ToHashSet();
                    foreach (var a in ai)
                    {
                        if (users.Contains(a.Train)) continue;
                        var head = (float)a.Remaining;
                        var tail = (float)(head + (a.Cars > 0 ? a.Cars : DefaultCars) * CarLength);
                        bool headIn = Inside(head), tailIn = Inside(tail);
                        if (!headIn && !tailIn) continue;
                        var track = StationPlatforms.TrackLabel(a.Dir, a.Track);
                        var stopped = Math.Abs(a.Motion.Speed) < StoppedKmh;
                        var stopping = a.Motion is { TargetIsStop: true, Dwelling: false } && a.Motion.Station == a.Station; // 発車したあとは次の駅になる
                        Put((a.Dir, a.Station, a.Track), a.Train, since => new TrainAt(a.Train, "", track, head, tail, headIn, tailIn, stopped, a.DoorsOpen, since, true, stopping, a.Motion.Previous));
                    }
                }
            }

            foreach (var k in _since.Keys.Where(k => !seen.Contains(k)).ToList()) _since.Remove(k);
            _zones = zones;
            _userZones = zones.ToDictionary(z => z.Key, z => z.Value.Where(t => !t.Ai).ToList());
            _zonesAt = now;
            return zones;
        }
    }

    /// <summary>報告から、列車がかかっているホームの番線と、先頭・最後尾の位置。先頭も最後尾も範囲になければ null。</summary>
    private static ((string Dir, string Station, string Track) Key, float Head, float Tail, bool HeadIn, bool TailIn)? PlaceAt(PlayerInfo p)
    {
        if (p.TrainNumber.Length == 0 || !p.InGame || p.PlatformStation.Length == 0) return null;
        var cars = p.CarModels.Length > 0 ? p.CarModels.Length : DefaultCars;
        var head = p.PlatformRemaining;
        var tail = (float)(head + cars * CarLength);
        bool headIn = Inside(head), tailIn = Inside(tail);
        return headIn || tailIn ? ((p.PlatformDir, p.PlatformStation, p.PlatformTrack), head, tail, headIn, tailIn) : null;
    }

    /// <summary>
    /// その駅のどれかのホームにかかっているか（在線に数えない車掌を、<see cref="DriversOnPlatforms"/> と同じ範囲で見る。放送の範囲や駅係員の画面の在線には入れない）。
    /// </summary>
    public bool IsOnPlatform(PlayerInfo p, string station) =>
        PlaceAt(p) is var (key, _, _, _, _) && platforms.All.Any(pf => pf.Station == station && pf.Keys.Contains(key));

    /// <summary>放送・非常停止の宛先に使う、ユーザーの列車だけの一覧（<see cref="Zones"/> と一緒に作り直す。放送の声が届くたびに呼ばれる）。</summary>
    private Dictionary<string, List<TrainAt>> UserZones()
    {
        lock (_gate)
        {
            Zones();
            return _userZones;
        }
    }

    private static IEnumerable<TrainAt> TrainsOn(Dictionary<string, List<TrainAt>> zones, IEnumerable<StationPlatforms.Platform> pfs) =>
        pfs.SelectMany(pf => zones.GetValueOrDefault(pf.Id) ?? []).DistinctBy(t => t.Train);

    /// <summary>その駅のどれかのホームにかかっている列車の、運転士の接続ID。</summary>
    public HashSet<string> DriversOnPlatforms(string station)
    {
        var zones = UserZones();
        return TrainsOn(zones, platforms.All.Where(p => p.Station == station)).Select(t => t.DriverId).ToHashSet();
    }

    /// <summary>担当ホームの範囲にいる列車。</summary>
    public IReadOnlyList<TrainAt> TrainsNear(string staffId)
    {
        var zones = Zones();
        lock (_gate)
            return _staff.TryGetValue(staffId, out var s) && zones.TryGetValue(s.PlatformId, out var list) ? list : Array.Empty<TrainAt>();
    }

    /// <summary>
    /// 列車の放送が聞こえる駅係員。Near は担当ホームの範囲にその列車がいる人、Far は同じ駅のほかのホームの範囲にいる人（小さめに聞こえる）。
    /// </summary>
    public (List<string> Near, List<string> Far) StaffHearing(string train)
    {
        var near = new List<string>();
        var far = new List<string>();
        if (train.Length == 0) return (near, far);
        var zones = UserZones();
        lock (_gate)
            foreach (var s in _staff.Values)
            {
                var pf = platforms.Find(s.PlatformId);
                if (pf == null) continue;
                if (zones.GetValueOrDefault(pf.Id)?.Any(t => t.Train == train) == true) near.Add(s.Id);
                else if (platforms.StationOf(pf) is { } st && TrainsOn(zones, st.Platforms).Any(t => t.Train == train)) far.Add(s.Id);
            }

        return (near, far);
    }

    /// <summary>その列車の扉が開いているか（駅係員が聞く車内放送のこもり方）。分からなければ false（閉まっている）。</summary>
    public bool DoorsOpen(string train)
    {
        var zones = UserZones();
        lock (_gate) return zones.Values.SelectMany(l => l).FirstOrDefault(t => t.Train == train)?.DoorsOpen == true;
    }

    /// <summary>
    /// 駅係員の放送の宛先: 放送範囲のホームの範囲にいる列車と、そのホームに立つほかの駅係員（同じ番線を受け持つホームも。館浜の 3/4 番のりばと 1/2 番のりばは 2番線が重なる）。
    /// コンコースとホームのない位置は空（自分のモニターだけ）。
    /// </summary>
    public (IReadOnlyList<TrainAt> Trains, List<string> Staff) BroadcastTargets(string staffId)
    {
        var zones = UserZones();
        lock (_gate)
        {
            if (!_staff.TryGetValue(staffId, out var me) || platforms.StationOf(platforms.Find(me.PlatformId)) is not { } st) return ([], new List<string>());
            var targets = StationPlatforms.TargetPlatforms(st, me.Target);
            if (targets.Count == 0) return ([], new List<string>());
            var keys = targets.SelectMany(p => p.Keys).ToHashSet();
            var staff = _staff.Values.Where(s => s.Id != staffId && platforms.Find(s.PlatformId) is { } p && p.Keys.Overlaps(keys)).Select(s => s.Id).ToList();
            return (TrainsOn(zones, targets).ToList(), staff);
        }
    }

    /// <summary>自動で映す列車: 列番に「解」がない列車を先に、同じならあとから入ってきた列車。</summary>
    public static TrainAt? MirrorOf(IReadOnlyList<TrainAt> trains) =>
        trains.OrderBy(t => t.Train.Contains('解') ? 1 : 0).ThenByDescending(t => t.Since).ThenBy(t => t.Train, StringComparer.Ordinal).FirstOrDefault();

    /// <summary>止まろうとしているか扉が開いたので映し続ける列車と、そうでなくなったあとも映しておく期限。</summary>
    public readonly record struct MirrorHold(string? Train, DateTime Until);

    /// <summary>自動運転列車の扉が閉まる見込みから、駅係員のゲームで扉が閉まりきり、発車でブレーキが緩むまで（ゲームでは、遅れて出る列車の扉が閉まりきるまで約 6 秒）。</summary>
    private static readonly TimeSpan AiDoorClosing = TimeSpan.FromSeconds(10);

    /// <summary>止まってから扉が開くまで（扉を扱わない列車は、この時間で自動の選び方に戻る）。途中でブレーキを緩めたときも、この間は続ける。</summary>
    private static readonly TimeSpan DoorOpening = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 映す列車。選んだ列車（choice）がなければ自動: 映している列車が止まろうとしたら、扉が閉まるまでその列車を続け、それ以外は <see cref="MirrorOf"/>。
    /// </summary>
    public static (TrainAt? Mirror, MirrorHold Hold) MirrorOf(IReadOnlyList<TrainAt> trains, string choice, MirrorHold hold, DateTime now)
    {
        var held = trains.FirstOrDefault(t => t.Train == hold.Train) ?? trains.FirstOrDefault(t => t.Previous.Length > 0 && t.Previous == hold.Train);
        var mirror = (choice.Length > 0 ? trains.FirstOrDefault(t => t.Train == choice) : null)
                     ?? (held is { DoorsOpen: true } || now < hold.Until ? held : null)
                     ?? MirrorOf(trains);
        if (mirror == null) return (null, default);
        if (mirror.DoorsOpen) return (mirror, new MirrorHold(mirror.Train, mirror.Ai ? now + AiDoorClosing : now));
        if (mirror.Stopping) return (mirror, new MirrorHold(mirror.Train, now + DoorOpening));
        return (mirror, mirror == held ? hold with { Train = mirror.Train } : default);
    }

    /// <summary>駅係員から見た状態（駅係員でなければ null）。</summary>
    public StationStaffState? ViewOf(string staffId)
    {
        var zones = Zones();
        lock (_gate)
        {
            if (!_staff.TryGetValue(staffId, out var s)) return null;
            var pf = platforms.Find(s.PlatformId);
            var st = platforms.StationOf(pf);
            var standing = pf != null ? zones.GetValueOrDefault(pf.Id) ?? [] : [];
            // 選んだ列車が担当ホームの範囲を出たら、自動に戻す
            if (s.MirrorChoice.Length > 0 && standing.All(t => t.Train != s.MirrorChoice)) s.MirrorChoice = "";
            (var mirror, s.Hold) = MirrorOf(standing, s.MirrorChoice, s.Hold, DateTime.UtcNow);
            var all = st != null ? TrainsOn(zones, st.Platforms).ToList() : new List<TrainAt>();
            var others = st == null ? 0 : _staff.Values.Count(o => o.Id != staffId && platforms.Find(o.PlatformId)?.Station == st.Name);
            return new StationStaffState
            {
                PlatformId = s.PlatformId, Station = st?.Name ?? "", Target = s.Target, Broadcasting = s.Broadcasting,
                MirrorTrain = mirror?.Train ?? "", MirrorChoice = s.MirrorChoice, OtherStaff = others,
                Trains = all.OrderBy(t => t.Since).Select(t => new StationStaffTrain
                {
                    TrainNumber = t.Train, Track = t.Track, Stopped = t.Stopped, DoorsOpen = t.DoorsOpen,
                    Standing = standing.Any(x => x.Train == t.Train), Mirrored = t.Train == mirror?.Train
                }).ToList()
            };
        }
    }
}
