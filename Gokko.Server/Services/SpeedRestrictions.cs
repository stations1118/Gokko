using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 速度規制の1件。Zone は LineMap のゾーン（偶数＝駅構内、奇数＝駅間）。Dir が null なら両方向（駅構内は常に null）。
/// Notified は通告券を出した列番（→ 出した時刻）で、<see cref="SpeedRestrictions"/> のロックの中でだけ読み書きする。
/// </summary>
public sealed class SpeedRestriction
{
    public required long Id { get; init; }
    public required int Zone { get; init; }
    public Dir? Dir { get; init; }
    public required int Kmh { get; init; }
    public required string Reason { get; init; }
    public string? StartedGameTime { get; init; }
    /// <summary>規制を始めた司令員（解除のあとは解除した司令員）。分からなければ null。</summary>
    public string? IssuedBy { get; set; }
    public Dictionary<string, DateTime> Notified { get; } = new(StringComparer.Ordinal);
}

/// <summary>出す通告券1枚分。Lifted は解除の券。</summary>
public sealed record SpeedTicket(string Train, DiaNoticeLine Line, string? IssuedBy, long Id, bool Lifted);

/// <summary>
/// 速度規制（司令用管理画面）。駅構内か駅間に、向きと速度を決めて出す。
/// 自動運転列車はこの速度以下で走り、運転士・車掌には配信と運転通告券で知らせる。
/// Data/SpeedRestrictions.json に、場所を駅IDで残す（ゾーンの番号は路線の並びを変えるとずれる）。
/// 配信と自動運転列車は毎周期読むので、ロックを取らずに不変の一覧を読む。
/// </summary>
public sealed class SpeedRestrictions
{
    public const string FileName = "SpeedRestrictions.json";
    public const int MinKmh = 5, MaxLimitKmh = 110, MaxReason = 30;

    /// <summary>範囲の手前で知らせるゾーンの数。</summary>
    public const int AheadZones = 4;

    /// <summary>解除を知らせ続ける時間。</summary>
    public static readonly TimeSpan LiftedWindow = TimeSpan.FromSeconds(20);

    /// <summary>解除の通告券を出せる間。通告券を受けた乗務員が切断していても、戻れば出す。</summary>
    private static readonly TimeSpan LiftedTicketWindow = TimeSpan.FromMinutes(10);

    /// <summary>通告券を出した列番を覚えておく時間。</summary>
    public static readonly TimeSpan NotifiedKeep = TimeSpan.FromHours(6);

    private readonly RailData _rail;
    private readonly RunTimeModel _model;
    private readonly string? _path;
    private readonly ILogger? _logger;
    private readonly object _lock = new();
    private volatile SpeedRestriction[] _rules = [];
    private volatile (SpeedRestriction Rule, DateTime At)[] _lifted = [];
    private long _next = 1;

    /// <summary>駅名 → 館浜からのキロ程（Data/StationKm.csv）。</summary>
    private readonly Dictionary<string, double> _km = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Type, Dir Dir, int Zone), (double Length, double Speed)> _sections = new();
    private readonly ConcurrentDictionary<(Dir Dir, int Zone), double> _leads = new();

    /// <summary>軌道回路の長さ（m）。起動のときに AiTrains のものを入れる。なければ駅間距離だけで見込む。</summary>
    public Func<string, double>? CircuitLength { get; set; }

    /// <summary>今の時刻（テストで進める）。</summary>
    public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>出来事の記録に出す文。</summary>
    public event Action<string>? Changed;

    /// <param name="dataDir">null なら保存しない。</param>
    public SpeedRestrictions(RailData rail, string? dataDir, ILogger? logger = null)
    {
        _rail = rail;
        _model = new RunTimeModel(rail);
        _logger = logger;
        if (dataDir == null) return;
        _path = Path.Combine(dataDir, FileName);
        LoadKm(Path.Combine(dataDir, "StationKm.csv"));
        Load();
    }

    private LineMap Line => _rail.Line;

    public bool HasAny => _rules.Length > 0;

    /// <summary>配信するものがあるか（規制か、解除の直後）。</summary>
    public bool Active => _rules.Length > 0 || _lifted.Any(x => UtcNow() - x.At < LiftedWindow);

    /// <summary>通告券の処理が要るか（規制か、解除の通告券を出せる間）。</summary>
    public bool HasTickets => _rules.Length > 0 || _lifted.Any(x => UtcNow() - x.At < LiftedTicketWindow);

    public IReadOnlyList<SpeedRestriction> List() => _rules;

    /// <summary>駅構内は「大道寺駅構内」、駅間は「津崎〜浜園（下り）」。</summary>
    public string Label(int zone, Dir? dir) => PlaceName(zone) + (dir is { } d && zone % 2 != 0 ? $"（{d.Label()}）" : "");

    public string PlaceName(int zone)
    {
        var name = Line.ZoneLabel(zone);
        if (zone % 2 != 0) return name;
        return name + (name.EndsWith("信号場") ? "構内" : "駅構内");
    }

    /// <summary>保存と API で使う場所の書き方（"TH64" か "TH64-TH65"）。</summary>
    public string PlaceId(int zone) => string.Join("-", StationIdsOf(zone));

    private string[] StationIdsOf(int zone) => zone % 2 == 0
        ? [Line.StationAtZone(zone)!]
        : [Line.StationAtZone(zone - 1)!, Line.StationAtZone(zone + 1)!];

    /// <summary>速度規制を出せるゾーン（軌道回路のある駅構内・駅間。路線の並びの順）。</summary>
    public IEnumerable<int> Zones() =>
        Enumerable.Range(0, Line.StationIds.Count * 2 - 1).Where(z => Line.CircuitsOfZone(z).Any());

    /// <summary>"TH64" か "TH64-TH65" をゾーンにする。速度規制を出せない場所なら null。</summary>
    public int? ZoneOfPlace(string? place)
    {
        var parts = (place ?? "").Trim().Split('-');
        if (parts.Length is < 1 or > 2) return null;
        var zones = parts.Select(Line.ZoneOfStation).ToArray();
        if (zones.Any(z => z < 0)) return null;
        if (zones.Length == 2 && Math.Abs(zones[0] - zones[1]) != 2) return null;
        var zone = zones.Sum() / zones.Length;
        return Line.CircuitsOfZone(zone).Any() ? zone : null;
    }

    /// <summary>理由の文字（改行などの制御文字は除く）。</summary>
    public static string CleanReason(string? reason) =>
        new string((reason ?? "").Where(c => !char.IsControl(c) && c is not ('\u2028' or '\u2029')).ToArray()).Trim();

    /// <summary>規制を出す。出せなければ Error に理由。</summary>
    public (SpeedRestriction? Rule, string? Error) Add(int zone, Dir? dir, int kmh, string? reason, string? gameTime = null, string? issuedBy = null)
    {
        if (zone < 0 || zone > (Line.StationIds.Count - 1) * 2 || !Line.CircuitsOfZone(zone).Any()) return (null, "場所を選んでください");
        if (kmh is < MinKmh or > MaxLimitKmh) return (null, $"速度は {MinKmh}〜{MaxLimitKmh}km/h で入れてください");
        var text = CleanReason(reason);
        if (text.Length == 0) return (null, "理由を入れてください");
        if (text.Length > MaxReason) return (null, $"理由は {MaxReason} 字までです");
        if (zone % 2 == 0) dir = null;
        SpeedRestriction rule;
        lock (_lock)
        {
            if (_rules.Any(r => r.Zone == zone && (r.Dir == null || dir == null || r.Dir == dir)))
                return (null, "その場所にはもう速度規制が出ています");
            rule = new SpeedRestriction { Id = _next++, Zone = zone, Dir = dir, Kmh = kmh, Reason = text, StartedGameTime = gameTime, IssuedBy = issuedBy };
            _rules = [.. _rules, rule];
            Save();
        }
        Changed?.Invoke($"{InstructionSource.Dispatcher.Label}: 速度規制: {Describe(rule)} を開始");
        return (rule, null);
    }

    public bool Remove(long id, string? issuedBy = null)
    {
        SpeedRestriction? rule;
        lock (_lock)
        {
            rule = _rules.FirstOrDefault(r => r.Id == id);
            if (rule == null) return false;
            rule.IssuedBy = issuedBy;
            var now = UtcNow();
            _lifted = [.. _lifted.Where(x => now - x.At < LiftedTicketWindow), (rule, now)];
            _rules = _rules.Where(r => r != rule).ToArray();
            Save();
        }
        Changed?.Invoke($"{InstructionSource.Dispatcher.Label}: 速度規制: {Describe(rule)} を解除");
        return true;
    }

    private string Describe(SpeedRestriction r) => $"{Label(r.Zone, r.Dir)}{r.Kmh}km/h {r.Reason}";

    /// <summary>そのゾーン・向きで一番低い規制（km/h）。なければ null。</summary>
    public double? MaxKmh(int zone, Dir dir)
    {
        double? min = null;
        foreach (var r in _rules)
            if (r.Zone == zone && (r.Dir == null || r.Dir == dir) && (min == null || r.Kmh < min)) min = r.Kmh;
        return min;
    }

    // ---- 列車に関係する規制 ----

    /// <summary>
    /// その列車に関係するか。zones は編成のいるゾーン。範囲にいれば Inside、進む向きの先 <see cref="AheadZones"/> ゾーン以内なら Inside=false。
    /// 関係しなければ null。
    /// </summary>
    private static bool? Relates(SpeedRestriction r, Dir dir, IReadOnlyCollection<int> zones, int? terminal)
    {
        if (r.Dir != null && r.Dir != dir) return null;
        if (zones.Contains(r.Zone)) return true;
        var step = dir.Step();
        var front = dir == Services.Dir.Down ? zones.Max() : zones.Min();
        var ahead = (r.Zone - front) * step;
        if (ahead <= 0 || ahead > AheadZones) return null;
        return terminal is { } t && (r.Zone - t) * step > 0 ? null : false;
    }

    private int? TerminalZone(string train) =>
        _rail.DiaOf(train)?.TerminalId is { } id && Line.ZoneOfStation(id) is >= 0 and var z ? z : null;

    /// <summary>その列車に関係する規制（配信用）。なければ null。</summary>
    public List<SpeedRestrictionView>? ViewsFor(string trainNumber, IReadOnlyCollection<int> zones)
    {
        var rules = _rules;
        var lifted = _lifted;
        if (rules.Length == 0 && lifted.Length == 0) return null;
        trainNumber = RailData.NormalizeTrain(trainNumber); // 車掌の列番は入力のまま届く（全角の数字など）
        if (zones.Count == 0 || trainNumber.Length == 0 || RouteEngine.TrainInfo(trainNumber) is not { } info) return null;
        var terminal = TerminalZone(trainNumber);
        List<SpeedRestrictionView>? list = null;
        void Add(SpeedRestriction r, bool isLifted)
        {
            if (Relates(r, info.Dir, zones, terminal) is not { } inside) return;
            var stations = StationIdsOf(r.Zone).Select(Line.StationName).ToList();
            if (info.Dir == Services.Dir.Up) stations.Reverse();
            (list ??= []).Add(new SpeedRestrictionView
            {
                Id = r.Id, Label = Label(r.Zone, r.Dir), Stations = stations, Kmh = r.Kmh, Reason = r.Reason, Lead = LeadOf(info.Dir, r.Zone), Inside = inside, Lifted = isLifted
            });
        }
        foreach (var r in rules) Add(r, false);
        var now = UtcNow();
        foreach (var (r, at) in lifted)
            if (now - at < LiftedWindow) Add(r, true);
        return list;
    }

    // ---- 運転通告券 ----

    /// <summary>
    /// 通告券を出す。trains は人の乗務している列車（列番は正規化したもの、1列車1件）。issue は1枚出し、出せなければ false（次の回でまた試す）。
    /// 1つのスレッドから呼ぶ。
    /// </summary>
    public void IssueTickets(IReadOnlyDictionary<string, IReadOnlyCollection<int>> trains, Func<SpeedTicket, bool> issue)
    {
        var due = new List<(SpeedRestriction Rule, SpeedTicket Ticket)>();
        lock (_lock)
        {
            var now = UtcNow();
            var changed = false;
            // 解除を先に出す（解除のあとで同じ場所に出し直した規制の券が、あとに届くように）
            foreach (var (rule, at) in _lifted)
            {
                if (now - at >= LiftedTicketWindow) continue;
                foreach (var train in rule.Notified.Keys)
                    if (trains.TryGetValue(train, out var zones) && zones.Count > 0 && RouteEngine.TrainInfo(train) is { } info
                        && Relates(rule, info.Dir, zones, TerminalZone(train)) != null)
                        due.Add((rule, Ticket(rule, train, true)));
            }
            foreach (var rule in _rules)
            {
                // 期限切れと、範囲を過ぎた列車を忘れる（接続が切れただけでは忘れない）
                foreach (var (train, at) in rule.Notified.ToList())
                {
                    var passed = trains.TryGetValue(train, out var z) && z.Count > 0 && RouteEngine.TrainInfo(train) is { } i
                                 && z.All(x => (x - rule.Zone) * i.Dir.Step() > 0);
                    if (passed || now - at >= NotifiedKeep) changed |= rule.Notified.Remove(train);
                }
                foreach (var (train, zones) in trains)
                {
                    if (rule.Notified.ContainsKey(train) || zones.Count == 0 || RouteEngine.TrainInfo(train) is not { } info) continue;
                    if (Relates(rule, info.Dir, zones, TerminalZone(train)) != null) due.Add((rule, Ticket(rule, train, false)));
                }
            }
            if (changed) Save();
        }

        foreach (var (rule, ticket) in due)
        {
            if (!issue(ticket)) continue;
            lock (_lock)
            {
                if (ticket.Lifted) rule.Notified.Remove(ticket.Train);
                else rule.Notified[ticket.Train] = UtcNow();
                Save();
            }
        }
    }

    private SpeedTicket Ticket(SpeedRestriction r, string train, bool lifted)
    {
        var head = $"速度規制 {Label(r.Zone, r.Dir)}";
        var body = lifted ? "解除" : $"{r.Kmh}km/h以下（{r.Reason}）";
        return new SpeedTicket(train, new DiaNoticeLine("その他", [], head, body, null, $"{head} {body}"), r.IssuedBy, r.Id, lifted);
    }

    // ---- 見込み ----

    /// <summary>規制の範囲の外で、遅れを取り戻すときの速度（km/h）。</summary>
    private const double RecoverKmh = 80;

    /// <summary>fromZone から toZone まで行く間に、速度規制で余計にかかる秒数（0以上）。fraction は駅間を進んだ割合。</summary>
    public double LossSeconds(string type, Dir dir, int fromZone, double fraction, int toZone)
    {
        if (_rules.Length == 0) return 0;
        var step = dir.Step();
        if ((toZone - fromZone) * step <= 0) return 0;
        double loss = 0;
        for (var z = fromZone; (toZone - z) * step >= 0; z += step)
        {
            if (MaxKmh(z, dir) is not { } limit) continue;
            var weight = z % 2 != 0 ? z == fromZone ? 1 - Math.Clamp(fraction, 0, 1) : 1
                : z == fromZone || z == toZone ? 0.5 : 1;
            var (length, speed) = _sections.GetOrAdd((type, dir, z), SectionOf);
            loss += Math.Max(0, length / (limit / 3.6) - length / (speed / 3.6)) * weight;
        }
        return loss;
    }

    /// <summary>そのゾーンの長さ（m。編成長 120m を足す）と、時刻表どおりに走れる速度（km/h）。</summary>
    private (double Length, double Speed) SectionOf((string Type, Dir Dir, int Zone) key)
    {
        var (type, dir, zone) = key;
        var last = (Line.StationIds.Count - 1) * 2;
        var section = zone % 2 != 0 ? zone : zone + dir.Step() is var ahead && ahead >= 0 && ahead <= last ? ahead : zone - dir.Step();
        var a = Line.StationAtZone(section - dir.Step())!;
        var b = Line.StationAtZone(section + dir.Step())!;
        double? distance = _km.TryGetValue(Line.StationName(a), out var ka) && _km.TryGetValue(Line.StationName(b), out var kb)
            ? Math.Abs(ka - kb) * 1000 : null;
        var d = distance ?? 1500;
        var length = (zone % 2 != 0 ? SectionLength(dir, zone, d) : StationLength(dir, zone)) + 120;
        // 範囲の外は RecoverKmh で走って取り戻すとして、範囲の分に残る時間から出す
        var left = _model.SecondsBetween(type, dir, a, b) is > 0 and var sec ? sec - Math.Max(0, d - length) / (RecoverKmh / 3.6) : 0;
        var speed = left > 0 ? Math.Min(RecoverKmh, length / left * 3.6) : RecoverKmh;
        return (length, speed);
    }

    /// <summary>駅間の長さ（m）。駅間だけの軌道回路でできていればその合計、分岐などの回路が混ざれば駅間距離から両端の駅の分を引く。</summary>
    private double SectionLength(Dir dir, int zone, double distance) =>
        LineLength(dir, zone) is { } line && Line.CircuitsOfZone(zone).All(c => c.StartsWith("上り") || c.StartsWith("下り"))
            ? line : Math.Max(100, distance - (StationLength(dir, zone - 1) + StationLength(dir, zone + 1)) / 2);

    /// <summary>駅構内の範囲の先頭から停止位置までの見込み（m）。場内の進路のうち一番長いものとし、進路がない駅は本線の軌道回路の長さ。駅間は 0。</summary>
    private double LeadOf(Dir dir, int zone) => _leads.GetOrAdd((dir, zone), key =>
    {
        if (key.Zone % 2 != 0) return 0;
        double route = 0;
        if (CircuitLength is { } lengthOf && Line.StationAtZone(key.Zone) is { } id && _rail.Stations.TryGetValue(id, out var station))
            foreach (var defs in station.Routes[key.Dir].Arrive.Values)
                route = Math.Max(route, defs.SelectMany(d => d.Circuits).Distinct().Where(c => Line.ZoneOfCircuit(c) == key.Zone).Sum(lengthOf));
        return Math.Max(route, LineLength(key.Dir, key.Zone) ?? 0) is > 0 and var known ? Math.Max(400, known + 50) : 500; // 長さの分からない回路は短めの決め打ちなので、下限を置く
    });

    private double StationLength(Dir dir, int zone) => LineLength(dir, zone) ?? 300;

    /// <summary>そのゾーンの「上り30T」「下り41T」のような本線の軌道回路の長さの合計。なければ null。</summary>
    private double? LineLength(Dir dir, int zone)
    {
        if (CircuitLength is not { } lengthOf) return null;
        var own = Line.CircuitsOfZone(zone).Where(c => c.StartsWith(dir.Label(), StringComparison.Ordinal)).ToList();
        return own.Count > 0 ? own.Sum(lengthOf) : null;
    }

    private void LoadKm(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadLines(path, Encoding.UTF8).Skip(1))
            {
                var p = line.Split(',');
                if (p.Length >= 2 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var km)) _km[p[0].Trim()] = km;
            }
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "StationKm.csv を読めませんでした（速度規制の見込みは距離を決め打ちにします）"); }
    }

    // ---- 保存 ----

    private sealed record SavedRule(long Id, string[] Stations, string? Dir, int Kmh, string? Reason, string? Since, string? IssuedBy,
        Dictionary<string, DateTime>? Notified);

    private sealed record SavedFile(long Next, List<SavedRule> Rules);

    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private void Load()
    {
        if (_path == null || !File.Exists(_path)) return;
        try
        {
            var file = JsonSerializer.Deserialize<SavedFile>(File.ReadAllText(_path), Json) ?? throw new JsonException("中身がありません");
            var rules = new List<SpeedRestriction>();
            foreach (var s in file.Rules)
            {
                var reason = CleanReason(s?.Reason);
                if (s?.Stations == null || ZoneOfPlace(string.Join("-", s.Stations)) is not { } zone || s.Kmh is < MinKmh or > MaxLimitKmh
                    || reason.Length is 0 or > MaxReason || s.Dir is not (null or "上り" or "下り") || rules.Any(r => r.Id == s.Id))
                {
                    _logger?.LogWarning("{File}: 読めない行を捨てます（番号 {Id}）", FileName, s?.Id);
                    continue;
                }
                var rule = new SpeedRestriction
                {
                    Id = s.Id, Zone = zone, Kmh = s.Kmh, Reason = reason, StartedGameTime = s.Since, IssuedBy = s.IssuedBy,
                    Dir = zone % 2 == 0 ? null : s.Dir switch { "上り" => Services.Dir.Up, "下り" => Services.Dir.Down, _ => null }
                };
                foreach (var (train, at) in s.Notified ?? []) rule.Notified[train] = at.ToUniversalTime();
                rules.Add(rule);
            }
            _rules = rules.ToArray();
            _next = Math.Max(file.Next, rules.Count == 0 ? 1 : rules.Max(r => r.Id) + 1);
        }
        catch (Exception ex) when (ex is JsonException or NullReferenceException)
        {
            _logger?.LogWarning(ex, "{File} が壊れているので .bad に移して、速度規制なしで始めます", FileName);
            try { File.Move(_path, _path + ".bad", true); }
            catch (Exception move) when (move is IOException or UnauthorizedAccessException) { _logger?.LogWarning(move, "{File} を移せませんでした", FileName); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "{File} を読めませんでした", FileName);
        }
    }

    /// <summary>_lock の中で呼ぶ。</summary>
    private void Save()
    {
        if (_path == null) return;
        try
        {
            var file = new SavedFile(_next, _rules.Select(r => new SavedRule(r.Id, StationIdsOf(r.Zone), r.Dir?.Label(), r.Kmh, r.Reason,
                r.StartedGameTime, r.IssuedBy, r.Notified)).ToList());
            File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(file, Json));
            File.Move(_path + ".tmp", _path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning(ex, "{File} に書けませんでした", FileName);
        }
    }
}
