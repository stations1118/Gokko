using System.Text;
using System.Text.RegularExpressions;

namespace Gokko.Server.Services;

/// <summary>
/// 特発臨（運転整理のために、司令員がその場で立てる臨時列車）。司令用管理画面で立てる。
///
/// ・走っている列車（自動運転の列車でもユーザーの列車でも。止まっていても走っていてもよい）を選び、止まっている駅か、これから通る駅を発駅にして、
///   スジ（列番・種別・停車駅・時刻）を立てる。走っている列車は、発駅に着いて止まった番線から出る
///   時刻は、標準運転時分（RunTimes.json）から引いた案を、司令員が直してから立てる
/// ・立てたスジは、所定のダイヤに重ねる（<see cref="RailData.SetExtraTrains"/>、出どころ「特発臨」）。自動進路構成・運転順序・ダイヤグラム・
///   自動運転の列車からは、ふつうのダイヤの列車に見える
/// ・元の列車は、その駅で打ち切りにする（列車別設定の「打ち切り」と同じ指示）。元の列車の後運用は、時刻表どおりに残す。
///   「元の列車の後運用につなぐ」を選んだときは、後運用の差し替え（<see cref="TurnChanges"/>）で特発臨の終点からつなぐ
/// ・自動運転の列車は、その駅に止まったら特発臨の列番に変わって走る（<see cref="AiTrains"/>）。ユーザーの列車は、タブレットに特発臨が出るので、
///   運転士が列番を入れ直す
/// ・取り消せる。走り出す前なら、元の列車の打ち切りも外す。走り出したあとに取り消すと、自動運転の列車は消える
/// ・残し方は後運用の差し替えと同じ: メモリにだけ持ち、サーバーを再起動したとき・ロープレ時刻を設定したときに消える
/// ・特発臨の終点で折り返して、続けて次の特発臨を立てられる（終点のあと「次運用も特発臨」）。前の特発臨の後運用を、後運用の差し替え
///   （<see cref="TurnChanges"/>）で次の特発臨にする。いくつでもつなげる。前の特発臨を取り消すと、そのあとにつないだ特発臨も取り消す
/// ・元の列車を選ぶ代わりに、車庫（時刻表で出庫の列車が出ている所。江原検など）から出庫させることもできる。両数を選ぶ。
///   自動運転の列車は、ふつうの出庫の列車と同じく、発車時刻の少し前に車庫の番線に出る。元の列車から立てたときは、元の列車の両数を引き継ぐ
/// ・行先の代わりに、発駅の構内入換（<see cref="StationDef.ShuntMoves"/>。番線 → 引上げ線、引上げ線 → 番線 など）も選べる。駅が1つだけの列車になり、
///   入換を終えたら、次の特発臨（折返）を立てるか取り消すまで、入った線に残る。引上げ線に止まっている列車も元の列車にできる
/// </summary>
public sealed class TokuhatsuRinji(RailData rail, CentralControl central, PlayerRegistry players, GameClock clock)
{
    public const string Source = "特発臨";

    /// <summary>種別（列番の読み方と合わせる。<see cref="RouteEngine.TrainInfo"/>）。</summary>
    public static readonly string[] Types = ["普通", "準急", "区急", "急行", "快急", "特急", "回送"];

    private readonly object _lock = new();
    private readonly List<Entry> _entries = new();

    private sealed class Entry
    {
        public required DiaTrain Dia { get; init; }
        /// <summary>解放: 元の列車から切り離す「解＋元の列番」の列車（発駅だけの短い列車。特発臨に折り返す）。解放でなければ null。</summary>
        public DiaTrain? SplitDia { get; init; }
        /// <summary>解放: 切り離す元の列車の列番。</summary>
        public string? SplitFrom { get; init; }
        /// <summary>連結: 終点で連結する列車の列番。</summary>
        public string? Couple { get; init; }
        /// <summary>連結: 終点で特発臨が変わる増結車「連」＋連結する列車の列番（終点の駅だけの短い列車）。連結でなければ null。</summary>
        public DiaTrain? CoupleDia { get; init; }

        /// <summary>この特発臨で重ねる列車（解放の「解」・特発臨・連結の「連」）。</summary>
        public IEnumerable<DiaTrain> Trains()
        {
            if (SplitDia != null) yield return SplitDia;
            yield return Dia;
            if (CoupleDia != null) yield return CoupleDia;
        }
        /// <summary>元の列車の列番（出庫なら null）。</summary>
        public string? From { get; init; }
        /// <summary>出庫させた車庫（江原検 など）。元の列車から立てたときは null。</summary>
        public string? Depot { get; init; }
        /// <summary>出庫に充てた編成（編成番号か「形式 N両」。決めていなければ空）。</summary>
        public List<string> Sets { get; set; } = [];
        /// <summary>元の列車の発駅の番線を、特発臨の向きへ出られる番線に指定した（取消で外す）。</summary>
        public bool TrackSet { get; set; }
        public required string StationId { get; init; }
        /// <summary>立てた日（CarDay）。日が変わったら、元の運行は別の日の割り当てになる。</summary>
        public int CarDay { get; init; }
        /// <summary>発駅の番線。走っている列車から立てたときは、着いた番線（着くまでは null）。</summary>
        public int? Track { get; set; }
        /// <summary>入換で出るとき（引上げ線から・番線から別の番線へ）の、元の軌道回路。番線からそのまま出るなら null。</summary>
        public string? ShuntStart { get; init; }
        /// <summary>構内入換だけの特発臨の、入換。</summary>
        public ShuntMove? Move { get; init; }
        public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
        /// <summary>特発臨の列番の列車が出てきた（自動運転の列車が列番を変えた・運転士が列番を入れ直した）。</summary>
        public bool Started { get; set; }
        /// <summary>元の列車の後運用を、特発臨の終点からつないだ。</summary>
        public bool TurnLinked { get; set; }
        /// <summary>折り返してつないだ前の特発臨の列番（前の特発臨の終点から出る。つないでいなければ null）。</summary>
        public string? After { get; init; }
        /// <summary>前の特発臨の終点の番線を、この特発臨の向きへ出られる番線に決めた（取消で外す）。</summary>
        public bool AfterTrackSet { get; init; }
    }

    public sealed record StopSpec(string St, string? Stop, string? Arr, string? Dep, int? Track);

    /// <summary>立てる・案を引くときの入力。Stops があれば、それをそのまま立てる。なければ Dest・Dep・StopAt から案を引く。</summary>
    /// Station は発駅（元の列車が止まっている駅か、これから通る駅）。なければ、止まっている駅か、次の駅。
    /// Depot は出庫させる車庫（江原検 など。Train の代わり）、Cars は出庫・解放の両数。
    /// Sets は出庫に充てる編成（編成番号。両数はここから決まるので、Cars は見ない）。
    /// Shunt は行先の代わりに選ぶ構内入換（<see cref="ShuntMove.Key"/>。向きは Number から）。
    /// Split は解放する元の列車（Train の代わり。Station で切り離す）、Couple は終点で連結する列車（列番は「連」＋その列番、種別は回送になる）。
    public sealed record Request(string? Train, string? Station, string? Number, string? Type, string? Dest, string? Dep, List<string>? StopAt, List<StopSpec>? Stops, bool LinkTurn,
        string? Depot = null, int? Cars = null, string? Split = null, string? Couple = null, List<string>? Sets = null, string? After = null, string? Shunt = null);

    /// <summary>
    /// 発駅。Train は元の列車（出庫・解放なら空）、Track は止まっている番線（走っている列車・出庫は null）、Depot は出庫の車庫、
    /// SplitFrom は解放する元の列車（Track はその列車が発駅に着く番線）。After は折り返してつなぐ前の特発臨（Track はその終点の番線。決まっていなければ null）。
    /// </summary>
    /// Siding は引上げ線・留置線にいるときの線の名前、Circuit はいる所の軌道回路（番線が決まっていなければ null）。
    private sealed record From(string Train, StationDef Station, int? Track, string? Depot, string? SplitFrom = null, string? After = null, string? Siding = null, string? SidingCircuit = null)
    {
        public string? Circuit => SidingCircuit ?? (Track is { } t ? Station.TrackCircuit.GetValueOrDefault(t) : null);
        /// <summary>元の列車が、まだ発駅に着いていない。</summary>
        public bool Arriving => Circuit == null && Depot == null && SplitFrom == null && After == null;
        /// <summary>線区の外の車庫（長野区）からの出庫。発駅は三郷で、そこから線区に入る（三郷は通過でもよい）。</summary>
        public bool Outside => Depot == CarAssign.NaganoDepot;
        /// <summary>発駅の名前（江原検 など車庫の名前。線区の外の車庫なら、線区に入る駅の名前）。</summary>
        public string Name => Depot == null || Outside ? Station.Name : Depot;
    }

    /// <summary>自動運転の列車の両数（列番 → 両数。走っていなければ null）。Program.cs で AiTrains につなぐ。</summary>
    public Func<string, int?>? AiCars { get; set; }

    /// <summary>出庫に充てる編成を確かめ、両数を返す（Program.cs で CarAssign につなぐ）。</summary>
    public Func<string, IReadOnlyList<string>, (List<string>? Parts, int Cars, string? Error)>? CheckSets { get; set; }

    public event Action<string>? Changed;

    /// <summary>すべて取り消した（ロープレ時刻の設定）。</summary>
    public event Action? Cleared;

    /// <summary>取り消した特発臨のうち、もう走り出していた列番（自動運転の列車を消すため）。</summary>
    public event Action<IReadOnlyCollection<string>>? Removed;

    // =========================================================================================
    // 自動運転の列車・タブレットから
    // =========================================================================================

    /// <summary>その列車に、まだ走り出していない特発臨があれば、(特発臨の列番, 駅ID, 番線（決まっていなければ null）)。</summary>
    public (string Number, string StationId, int? Track)? PendingFor(string train)
    {
        var key = RailData.NormalizeTrain(train);
        lock (_lock)
            return _entries.FirstOrDefault(e => !e.Started && e.From == key) is { } e ? (e.Dia.Number, e.StationId, e.Track) : null;
    }

    /// <summary>入換で出る特発臨（引上げ線から・番線から別の番線へ）なら、元の軌道回路。</summary>
    public string? ShuntStartOf(string number)
    {
        var key = RailData.NormalizeTrain(number);
        lock (_lock) return _entries.FirstOrDefault(e => e.Dia.Number == key)?.ShuntStart;
    }

    /// <summary>特発臨の列番か。</summary>
    public bool IsRinji(string train)
    {
        var key = RailData.NormalizeTrain(train);
        lock (_lock) return _entries.Any(e => e.Dia.Number == key);
    }

    /// <summary>
    /// ほかの列車から変わって走る特発臨か（自動運転の列車を時刻表から出すときは出さない）。元の列車が列番を変える特発臨と、
    /// 解放（元の列車から切り離した車両が折り返して走る）、前の特発臨から折り返してつないだ特発臨が true。出庫の特発臨は false（ふつうの出庫と同じく出す）。
    /// </summary>
    public bool IsConversion(string train)
    {
        var key = RailData.NormalizeTrain(train);
        lock (_lock)
            return _entries.Any(e => e.Dia.Number == key && (e.From != null || e.SplitFrom != null
                // 折返: 前の特発臨の後運用がこの特発臨のままのときだけ（司令員が後運用を差し替えたら、出庫の特発臨と同じく時刻表から出す）
                || e.After != null && _entries.FirstOrDefault(p => p.Dia.Number == e.After) is { } pe && rail.Turns.TurnOf(pe.Dia)?.Number == key));
    }

    /// <summary>特発臨の列番の列車が出てきた（track は、自動運転の列車が列番を変えた番線）。</summary>
    public void MarkStarted(string number, int? track = null)
    {
        var key = RailData.NormalizeTrain(number);
        lock (_lock)
            foreach (var e in _entries.Where(e => e.Dia.Number == key))
            {
                e.Started = true;
                e.Track ??= track;
            }
    }

    /// <summary>タブレットに出す特発臨（その列車がまだ走り出していない特発臨の元の列車なら）。</summary>
    public object? TabletNotice(string train)
    {
        var key = RailData.NormalizeTrain(train);
        lock (_lock)
        {
            if (_entries.FirstOrDefault(e => !e.Started && e.From == key) is not { } e) return null;
            var first = e.Dia.Stops[0];
            var last = e.Dia.Stops[^1];
            return new
            {
                number = e.Dia.Number, type = e.Dia.Type, from = e.From, station = first.Name, track = e.Track,
                dep = first.Dep, dest = last.Name, arr = last.Arr ?? last.Dep,
                shunt = e.Move is { } m ? $"{m.From} → {m.To}" : null
            };
        }
    }

    // =========================================================================================
    // 司令用管理画面
    // =========================================================================================

    /// <summary>
    /// 特発臨を立てられる列車（走っている列車すべて）と、発駅にできる駅: 止まっている駅（here）と、これから通る進路を扱う駅（ahead、近い順）。
    /// </summary>
    public List<object> Candidates()
    {
        var list = new List<(string Key, object Row)>();
        foreach (var p in players.Snapshot())
        {
            if (p.TrainNumber.Length == 0 || p.ConnectionId.StartsWith(PlayerRegistry.GhostPrefix)) continue;
            var number = RailData.NormalizeTrain(p.TrainNumber);
            var (here, ahead) = Stations(p, number);
            if (here == null && ahead.Count == 0) continue;
            var dia = rail.DiaOf(number);
            list.Add((number, new
            {
                train = number,
                here = here is { } h ? new { id = h.Station.Id, name = h.Station.Name, track = h.Track, siding = h.Siding, circuit = h.Circuit } : null,
                ahead = ahead.Select(s => new { id = s.Id, name = s.Name }),
                where = rail.Line.DescribeZones(p.Zones),
                ai = p.ConnectionId.StartsWith(PlayerRegistry.AiPrefix),
                speed = Math.Round(p.Speed),
                dir = RouteEngine.TrainInfo(number)?.Dir == Dir.Down ? "下り" : "上り",
                type = dia?.Type ?? RouteEngine.TrainInfo(number)?.Type,
                dest = dia?.Dest,
                rinji = PendingFor(number)?.Number,
                // 解放できる駅: この先の駅のうち、時刻表で停車して番線が決まっている駅（もう「解」の列車がある列車は切り離せない）
                split = dia == null || rail.DiaOf("解" + number) != null ? []
                    : ahead.Where(s => dia.Stations.TryGetValue(s.Id, out var ds) && ds.StopType == "停車" && ds.Track != null)
                        .Select(s => new { id = s.Id, name = s.Name, track = dia.Stations[s.Id].Track, circuit = s.TrackCircuit.GetValueOrDefault(dia.Stations[s.Id].Track!.Value) }).ToList()
            }));
        }
        return list.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Row).ToList();
    }

    /// <summary>
    /// 発駅にできる駅: 番線に止まっている駅（here）と、この先の進路を扱う駅（ahead、近い順。いま番線にいる駅は入れない）。
    /// 番線にいても走っている（出ていくところ・入ってくるところ）ときは、その駅は here にしない。
    /// </summary>
    private (Spot? Here, List<StationDef> Ahead) Stations(PlayerInfo p, string number)
    {
        var w = Where(p);
        var dir = RouteEngine.TrainInfo(number)?.Dir ?? (p.Direction < 0 ? Dir.Up : Dir.Down);
        var here = p.Speed <= 1 ? w : null;
        var ahead = new List<StationDef>();
        if (p.Zones.Count > 0)
        {
            var front = dir == Dir.Down ? p.Zones.Max() : p.Zones.Min();
            ahead = rail.ControlStations
                .Select(s => (s, z: rail.Line.ZoneOfStation(s.Id)))
                .Where(x => x.z >= 0 && (x.z - front) * dir.Step() > 0 && x.s.Id != w?.Station.Id)
                .OrderBy(x => (x.z - front) * dir.Step()).Select(x => x.s).ToList();
        }
        return (here, ahead);
    }

    /// <summary>列車がいる所。番線なら Track、引上げ線・留置線なら Siding（線の名前）。</summary>
    private sealed record Spot(StationDef Station, int? Track, string? Siding, string Circuit);

    /// <summary>列車がいる駅・番線（先頭がいる番線の回路で見る）。引上げ線・留置線は、そこだけにいるとき。</summary>
    private Spot? Where(PlayerInfo p)
    {
        foreach (var st in rail.ControlStations)
        {
            if (p.TrackCircuits is [var only] && st.Sidings.FirstOrDefault(x => x.Circuit == only) is { Label: { } label } && (!OnMainLine(st, only) || BelongsTo(p, st)))
                return new Spot(st, null, label, only);
            foreach (var (track, circuit) in st.TrackCircuit)
                if (p.TrackCircuits.Contains(circuit) && !st.Sidings.Any(x => x.Circuit == circuit)) return new Spot(st, track, null, circuit);
        }
        return null;
    }

    // 引き上げる線が駅間の本線にある（大道寺の X線・浜園の本線）
    private bool OnMainLine(StationDef st, string circuit) => rail.Line.ZoneOfCircuit(circuit) is { } z && z != rail.Line.ZoneOfStation(st.Id);

    // その駅で始まる・終わる列車（本線を走ってきて信号で止まった列車を、引上げ線にいると取り違えないため）
    private bool BelongsTo(PlayerInfo p, StationDef st) =>
        rail.DiaOf(p.TrainNumber) is { } d && (d.TerminalId == st.Id || d.Stops.FirstOrDefault()?.StationId == st.Id);

    /// <summary>構内入換の一覧（画面の選択肢）。駅ID → 入換。同じ入換が上り・下りの両方にあれば dirs にまとめる。arrive は、その番線に着ける列車の向き。</summary>
    public Dictionary<string, List<object>> ShuntView() => rail.ControlStations.Where(s => s.ShuntMoves.Count > 0).ToDictionary(s => s.Id, s => s.ShuntMoves
        .GroupBy(m => m.Key).Select(g => (object)new
        {
            key = g.Key, from = g.First().From, to = g.First().To, circuit = g.First().FromCircuit, dirs = g.Select(m => m.Dir.Label()),
            arrive = s.Routes.Where(r => r.Value.Arrive.Keys.Any(t => s.TrackCircuit.GetValueOrDefault(t) == g.First().FromCircuit)).Select(r => r.Key.Label())
        }).ToList());

    /// <summary>立てた特発臨の一覧。</summary>
    public List<object> View()
    {
        RefreshStarted();
        lock (_lock)
            return _entries.Select(e => (object)new
            {
                number = e.Dia.Number,
                type = e.Dia.Type,
                from = e.From ?? (e.After != null ? $"折返（{e.After} から）" : e.SplitFrom != null ? $"解放（{e.SplitFrom} から）" : $"出庫（{e.Depot}）"),
                after = e.After,
                // 終点で折り返して、次の特発臨をつなげるか（連結せず、後運用がなく、まだつないでいない。終点が進路を扱う駅）
                chain = e.Couple == null && e.Dia.TerminalId != null && rail.Turns.TurnOf(e.Dia) is null or { Kind: "入換" } && !_entries.Any(x => x.After == e.Dia.Number),
                destId = e.Dia.Stops[^1].StationId,
                shunt = e.Move is { } m ? $"{m.From} → {m.To}" : null,
                endCircuit = EndCircuit(e),
                dir = RouteEngine.TrainInfo(e.Dia.Number)?.Dir.Label(),
                depot = e.Depot,
                split = e.SplitFrom,
                couple = e.Couple,
                cars = e.Dia.Cars,
                sets = e.Sets,
                station = e.Dia.Stops[0].Name,
                track = e.Track,
                dest = e.Dia.Dest,
                dep = e.Dia.Stops[0].Dep,
                arr = e.Dia.Stops[^1].Arr ?? e.Dia.Stops[^1].Dep,
                started = e.Started,
                turn = rail.Turns.TurnOf(e.Dia)?.Number,
                stops = e.Dia.Stops.Select(s => new { name = s.Name, stop = s.Stop, arr = s.Arr, dep = s.Dep, track = s.Track })
            }).ToList();
    }

    // 特発臨が終わる所の軌道回路（番線が決まっていなければ null）
    private string? EndCircuit(Entry e) => e.Move is { } m ? m.ToCircuit
        : e.Dia.Stops[^1] is { StationId: { } id, Track: { } t } && rail.Stations.TryGetValue(id, out var st) ? st.TrackCircuit.GetValueOrDefault(t) : null;

    // 特発臨の列番の列車が出ていれば、走り出した印を付ける
    private void RefreshStarted()
    {
        var running = players.Snapshot().Select(p => RailData.NormalizeTrain(p.TrainNumber)).ToHashSet();
        lock (_lock)
            foreach (var e in _entries.Where(e => !e.Started && e.Trains().Any(d => running.Contains(d.Number)))) e.Started = true;
    }

    /// <summary>
    /// スジの案を引く: 元の列車のいる駅・番線から行先まで、路線の駅を並べ、標準運転時分で時刻を入れる。
    /// 停車駅は StopAt（なければ種別がふだん止まる駅）。発車時刻は Dep（なければ今のロープレ時刻の3分後）。
    /// </summary>
    public (object? Plan, string? Error) Draft(Request r)
    {
        var (f, error) = Origin(r);
        if (f == null) return (null, error);
        var type = (r.Type ?? "").Trim();
        if (!Types.Contains(type)) return (null, "種別を選んでください");
        if (r.Shunt is { Length: > 0 }) return DraftShunt(r, f, type);
        var destZone = r.Dest is { Length: > 0 } dz ? rail.Line.ZoneOfStation(dz) : -1;
        var hereZone = rail.Line.ZoneOfStation(f.Station.Id);
        if (destZone < 0) return (null, "行先の駅を選んでください");
        if (destZone == hereZone) return (null, "行先が発駅と同じです");
        var dir = destZone > hereZone ? Dir.Down : Dir.Up;
        var (startTrack, de, _) = StartTrack(f, dir);
        if (de != null) return (null, de);

        var (depAt, depError) = DraftDep(r, f, f.Siding != null || f.After != null && AfterPlan(f, dir).Shunt);
        if (depAt is not { } dep) return (null, depError);

        // 行先までの路線の駅（ゾーンの順）
        var ids = rail.Line.StationIds.Where(id => rail.Line.ZoneOfStation(id) is var z && z >= 0 && z >= Math.Min(hereZone, destZone) && z <= Math.Max(hereZone, destZone))
            .OrderBy(id => rail.Line.ZoneOfStation(id) * dir.Step()).ToList();
        var stopAt = r.StopAt?.ToHashSet() ?? UsualStops(type);
        var stops = new List<StopSpec>();
        var t = dep;
        for (var i = 0; i < ids.Count; i++)
        {
            var id = ids[i];
            var first = i == 0;
            var last = i == ids.Count - 1;
            var stop = first && !f.Outside || last || stopAt.Contains(id);
            if (first)
            {
                stops.Add(new StopSpec(id, stop ? "停" : "通", null, Hms(t), startTrack));
                continue;
            }

            var prevStops = stops[^1].Stop == "停";
            t += RunSeconds(type, dir, ids[i - 1], id, prevStops, stop);
            var arr = Math.Ceiling(t / 15) * 15;
            if (last) stops.Add(new StopSpec(id, "停", Hms(arr), null, null));
            else if (stop)
            {
                t = Math.Ceiling((arr + Math.Max(rail.DefaultDwellSeconds, 20)) / 15) * 15;
                stops.Add(new StopSpec(id, "停", Hms(arr), Hms(t), null));
            }
            else
            {
                t = arr;
                stops.Add(new StopSpec(id, "通", null, Hms(arr), null));
            }
        }

        return (new
        {
            train = f.Train,
            depot = f.Depot,
            after = f.After, // 折り返してつなぐ前の特発臨
            afterShunt = f.After != null && f.Siding == null && AfterPlan(f, dir) is { Error: null, Shunt: true } sp ? new { end = sp.End, via = sp.Via } : null, // 入換で折り返す（着く番線・引上線）
            siding = f.Siding, // 引上げ線から（入換で track の番線に入ってから出る）
            afterBusy = f.After != null && f.Siding == null && AfterPlan(f, dir) is { Error: null, Busy: true }, // 折り返す番線が、時刻表ではほかの列車で埋まっている
            split = f.SplitFrom,
            station = f.Station.Id,
            stationName = f.Name,
            outside = f.Outside, // 線区の外の車庫から（発駅の三郷は、停車か通過かを選べる）
            track = startTrack,
            arriving = f.Arriving, // まだ発駅に着いていない（その番線に入れる）
            cars = f.Depot != null ? r.Cars ?? 6 : f.SplitFrom != null ? r.Cars ?? 2 : f.After != null ? AfterCars(f.After) : CarsOf(f.Train),
            splitCars = f.SplitFrom != null ? CarsOf(f.SplitFrom) : null, // 解放する元の列車の両数
            couple = CoupleCandidates(stops[^1].St, Sec(stops[^1].Arr) ?? t, dir),
            dir = dir.Label(),
            type,
            stops = stops.Select((s, i) => new
            {
                st = s.St, name = i == 0 && f.Depot != null ? f.Name : rail.Line.StationName(s.St), stop = s.Stop, arr = s.Arr, dep = s.Dep, track = s.Track,
                control = rail.Stations.TryGetValue(s.St, out var sd) && sd.RouteControl
            })
        }, null);
    }

    /// <summary>構内入換だけの案。時刻は入換の1つだけ。</summary>
    private (object? Plan, string? Error) DraftShunt(Request r, From f, string type)
    {
        var (move, me) = MoveOf(r, f);
        if (move == null) return (null, me);
        var (depAt, de) = DraftDep(r, f, false);
        if (depAt is not { } dep) return (null, de);
        return (new
        {
            train = f.Train,
            depot = f.Depot,
            after = f.After,
            split = f.SplitFrom,
            station = f.Station.Id,
            stationName = f.Name,
            shunt = new { key = move.Key, from = move.From, to = move.To },
            arriving = f.Arriving,
            cars = f.SplitFrom != null ? r.Cars ?? 2 : f.After != null ? AfterCars(f.After) : CarsOf(f.Train),
            splitCars = f.SplitFrom != null ? CarsOf(f.SplitFrom) : null,
            dir = move.Dir.Label(),
            type,
            stops = new[] { new { st = f.Station.Id, name = f.Station.Name, stop = "停", arr = (string?)null, dep = Hms(dep), track = (int?)null, control = true } }
        }, null);
    }

    /// <summary>案の発車時刻（構内入換だけなら入換の時刻）。shuntTurn は、入換をしてから発車するとき。</summary>
    private (double? Dep, string? Error) DraftDep(Request r, From f, bool shuntTurn)
    {
        double dep;
        if (r.Dep is { Length: > 0 } dt)
        {
            if (Sec(dt) is not { } d) return (null, "発車時刻の形が違います（例 14:20 か 14:20:30）");
            dep = d;
        }
        else if (f.After != null && AfterArrival(f.After) is { } pa)
        {
            // 折返: 前の特発臨が終点に着いてから3分後（入換で折り返すなら8分後。今のロープレ時刻の3分後より前にはしない）
            dep = Math.Ceiling((pa + (shuntTurn ? ShuntTurnSeconds : TurnSeconds)) / 30) * 30;
            if (clock.Now is { } now0 && Math.Ceiling((now0.TotalSeconds + 180) / 30) * 30 is var soon && soon - dep is > 0 and < 6 * 3600) dep = soon;
        }
        else
        {
            if (clock.Now is not { } now) return (null, "ロープレ時刻が設定されていません（発車時刻を入れてください）");
            dep = Math.Ceiling((now.TotalSeconds + 180) / 30) * 30;
            // 解放: 元の列車がその駅に着く時刻の2分後より前にはしない（切り離してから出る）
            if (f.SplitFrom != null && rail.DiaOf(f.SplitFrom)?.Stops.FirstOrDefault(s => s.StationId == f.Station.Id) is { } ss && Sec(ss.Arr ?? ss.Dep) is { } st0)
            {
                var due = Math.Ceiling((st0 + 120) / 30) * 30;
                if (due - dep is > 0 and < 6 * 3600) dep = due;
            }
            // まだ発駅に着いていなければ、元の列車の時刻表のその駅の時刻の1分後より前にはしない
            else if (f.Arriving && rail.DiaOf(f.Train)?.Stops.FirstOrDefault(s => s.StationId == f.Station.Id) is { } os && Sec(os.Arr ?? os.Dep) is { } ot)
            {
                var due = Math.Ceiling((ot + 60) / 30) * 30;
                if (due - dep is > 0 and < 6 * 3600) dep = due;
            }
        }
        return (dep, null);
    }

    /// <summary>選んだ構内入換。発駅のいる所（着く前なら、元の列車が着ける番線）から、その向きの列番でできるものだけ。</summary>
    private (ShuntMove? Move, string? Error) MoveOf(Request r, From f)
    {
        if (f.Depot != null) return (null, "出庫では構内入換を選べません");
        var number = RailData.NormalizeTrain(r.Number);
        if (RouteEngine.TrainInfo(number)?.Dir is not { } dir) return (null, number.Length == 0 ? "列番を入れてください" : $"{number}: 列番に数字がありません");
        var moves = f.Station.ShuntMoves.Where(m => m.Key == r.Shunt && (f.Circuit is { } c ? m.FromCircuit == c : ArriveCircuits(f).Contains(m.FromCircuit))).ToList();
        if (moves.Count == 0) return (null, $"{f.Station.Name} では、その入換はできません");
        if (moves.FirstOrDefault(m => m.Dir == dir) is not { } move)
            return (null, $"{moves[0].From} → {moves[0].To} の入換は、{moves[0].Dir.Label()}の列番（数字の最後が{(moves[0].Dir == Dir.Down ? "奇数" : "偶数")}）にしてください");
        return (move, null);
    }

    // 元の列車（折返なら前の特発臨）が着ける番線の軌道回路
    private static HashSet<string> ArriveCircuits(From f) =>
        RouteEngine.TrainInfo(f.After ?? f.Train)?.Dir is { } d ? f.Station.Routes[d].Arrive.Keys.Select(t => f.Station.TrackCircuit.GetValueOrDefault(t)).OfType<string>().ToHashSet() : [];

    private static int? TrackOf(StationDef st, string circuit) => st.TrackCircuit.Where(kv => kv.Value == circuit).Select(kv => (int?)kv.Key).FirstOrDefault();

    /// <summary>特発臨を立てる。うまくいかなければ理由を返す。</summary>
    public string? Create(Request r)
    {
        var (f, error) = Origin(r);
        if (f == null) return error;
        // 連結: 特発臨は自分の列番（臨回1186 など）で走り、終点に着いたら増結車「連」＋連結する列車の列番に変わって待つ
        // （時刻表の 回730 → 連777 と同じ）
        ShuntMove? move = null;
        if (r.Shunt is { Length: > 0 } && MoveOf(r, f) is var (mv, me) && (move = mv) == null) return me;
        var couple = move == null && r.Couple is { Length: > 0 } cp ? RailData.NormalizeTrain(cp) : null;
        var coupleNumber = couple != null ? "連" + couple : null;
        var number = RailData.NormalizeTrain(r.Number);
        var type = (r.Type ?? "").Trim();
        if (number.Length == 0) return "列番を入れてください";
        if (number.StartsWith("連")) return $"{number}: 「連」で始まる列番は使えません（連結するときは、終点で自動で「連」＋相手の列番に変わります）";
        if (coupleNumber != null && rail.DiaOf(coupleNumber) != null) return $"{couple} には、もう増結車（{coupleNumber}）があります";
        if (!Types.Contains(type)) return "種別を選んでください";
        if (rail.DiaOf(number) != null) return $"{number} はもう時刻表にある列番です";
        if (RouteEngine.TrainInfo(number) is not { } info) return $"{number}: 列番に数字がありません";
        if (info.Type != type)
            return type == "回送" ? $"{number}: 回送の列番は「回」か「臨回」で始めてください"
                : type == "普通" ? $"{number}: 普通の列番は、数字のあとに種別の文字（A・B・C・D・K）を付けないでください"
                : $"{number}: {type}の列番は、末尾を {Suffix(type)} にしてください";

        var stops = r.Stops ?? new();
        if (move != null && stops.Count != 1) return "入換の時刻を入れてください";
        if (move == null && stops.Count < 2) return "駅を2つ以上入れてください";
        if (stops[0].St != f.Station.Id) return $"発駅が {f.Station.Name} になっていません";
        var zones = stops.Select(s => rail.Line.ZoneOfStation(s.St)).ToList();
        if (zones.Any(z => z < 0)) return "路線にない駅があります";
        for (var i = 1; i < zones.Count; i++)
            if ((zones[i] - zones[i - 1]) * info.Dir.Step() <= 0)
                return $"{number} は列番の数字の最後が{(info.Dir == Dir.Down ? "奇数（下り）" : "偶数（上り）")}ですが、駅の並びが{info.Dir.Label()}になっていません";
        // 構内入換: 元の番線（引上げ線からなら null）。着く前・折返で番線が決まっていなければ、その番線に入れる
        var (startTrack, de, setTrack) = move == null ? StartTrack(f, info.Dir)
            : f.Siding != null ? (null, null, false)
            : TrackOf(f.Station, move.FromCircuit) is var mt && f.Circuit != null ? (mt, null, false)
            : (mt, null, f.After != null || rail.DiaOf(f.Train)?.Stations.TryGetValue(f.Station.Id, out var mds) != true || mds.Track != mt);
        if (de != null) return de;
        int? cars;
        List<string> sets = [];
        if (f.Depot != null && r.Sets is { Count: > 0 } want && CheckSets != null)
        {
            var (parts, n, bad) = CheckSets(f.Depot, want);
            if (parts == null) return bad;
            sets = parts;
            cars = n;
            if (cars > 10) return $"{cars}両になります（10両までにしてください）";
        }
        else if (f.Depot != null || f.SplitFrom != null)
        {
            cars = r.Cars ?? (f.Depot != null ? 6 : 2);
            if (cars is < 1 or > 10) return "両数は1〜10両にしてください";
            if (f.SplitFrom != null && CarsOf(f.SplitFrom) is { } pc && cars >= pc)
                return $"切り離す両数（{cars}両）が、{f.SplitFrom} の両数（{pc}両）以上です";
        }
        else if (f.After != null) cars = AfterCars(f.After);
        else cars = CarsOf(f.Train);
        var splitNumber = f.SplitFrom != null ? "解" + f.SplitFrom : null;
        if (splitNumber != null && rail.DiaOf(splitNumber) != null) return $"{f.SplitFrom} には、もう切り離す列車（{splitNumber}）があります";

        // 時刻: 発駅は発、終点は着、途中の停車駅は着・発、通過駅は通過の時刻（発の欄）。前の駅より前にならないこと
        var dia = new DiaTrain { Number = number, Type = type, TypeLabel = type, Dest = rail.Line.StationName(stops[^1].St), Cars = cars };
        if (move != null)
        {
            if (NormTime(stops[0].Dep) is not { } at) return "入換の時刻を入れてください（例 14:20 か 14:20:30）";
            var track = move.ToTrack ?? startTrack;
            dia.Dest = move.To;
            dia.Stops.Add(new DiaStop(f.Station.Name, f.Station.Id, "停", null, at, track));
            dia.Stations[f.Station.Id] = ("停車", track);
            dia.Turn = new DiaTurn("入換", null, at, "入換", move.Out ? move.To : null);
        }
        double? prev = null;
        for (var i = 0; move == null && i < stops.Count; i++)
        {
            var s = stops[i];
            var first = i == 0;
            var last = i == stops.Count - 1;
            var name = first && f.Depot != null ? f.Name : rail.Line.StationName(s.St);
            var stop = first && !f.Outside || last || s.Stop == "停" ? "停" : "通";
            var arr = first || stop == "通" ? null : NormTime(s.Arr);
            var dep = last ? null : NormTime(s.Dep);
            if (!first && stop == "停" && s.Arr is { Length: > 0 } && arr == null || !last && s.Dep is { Length: > 0 } && dep == null)
                return $"{name}: 時刻の形が違います（例 14:20 か 14:20:30）";
            if (first && dep == null) return $"{name}: 発車時刻を入れてください";
            if (last && arr == null) return $"{name}: 着く時刻を入れてください";
            if (!first && !last && dep == null) return $"{name}: {(stop == "停" ? "発" : "通過")}の時刻を入れてください";
            foreach (var v in new[] { Sec(arr), Sec(dep) })
            {
                if (v == null) continue;
                var vv = prev is { } p0 && v < p0 - 12 * 3600 ? v + 86400 : v; // 0時をまたぐ
                if (prev != null && vv < prev) return $"{name}: 前の駅より早い時刻になっています";
                prev = vv;
            }

            var track = first ? startTrack : s.Track;
            if (track is { } tk && rail.Stations.TryGetValue(s.St, out var sd) && sd.RouteControl && !sd.TrackCircuit.ContainsKey(tk))
                return $"{name}: {tk}番線はありません";
            dia.Stops.Add(new DiaStop(name, s.St, stop, arr, dep, track));
            dia.Stations[s.St] = (stop == "停" ? "停車" : "通過", track);
        }

        var lastId = stops[^1].St;
        if (rail.Stations.TryGetValue(lastId, out var ts) && ts.RouteControl) dia.TerminalId = lastId;
        dia.Unyo = f.Depot == null && f.SplitFrom == null && f.After == null && rail.DiaOf(f.Train) is { } od ? rail.Turns.UnyoOf(od) : null;
        // 折返: 前の特発臨が終点に着いたあとに出ること。運行は前の特発臨のもの（後運用の差し替えでもつながる）
        if (f.After != null)
        {
            if (AfterArrival(f.After) is { } pa && Sec(dia.Stops[0].Dep) is { } d0 && (d0 - pa + 86400) % 86400 > 12 * 3600)
                return $"{f.Station.Name}: 発車時刻 {dia.Stops[0].Dep} が、{f.After} が着く時刻より前です";
            dia.Unyo = rail.DiaOf(f.After) is { } ad ? rail.Turns.UnyoOf(ad) : null;
        }

        // 連結: 終点で、あとから着く列車に連結する（増結車が先に番線に入って待つ）。終点の番線は、連結する列車が着く番線
        string? coupleNote = null;
        DiaTrain? coupleDia = null;
        if (couple != null)
        {
            var endName = rail.Line.StationName(lastId);
            if (rail.DiaOf(couple) is not { } pd) return $"連結する列車 {couple} は時刻表にありません";
            if (pd.Stops.FirstOrDefault(s => s.StationId == lastId) is not { Stop: "停" } ps) return $"{couple} は{endName}に停車しません";
            if (ps.Track is not { } ptk) return $"{couple} が{endName}で着く番線が、時刻表にありません";
            if (RouteEngine.TrainInfo(couple) is not { } pinfo || !RouteEngine.CanCoupleAt(rail, lastId, pinfo.Dir, ptk))
                return $"{endName} {ptk}番線は、{couple} が増結車のいる番線へ入る入換信号機がないので、連結できません";
            if (!rail.Stations[lastId].Routes[info.Dir].Arrive.ContainsKey(ptk))
                return $"{endName} {ptk}番線（{couple} が着く番線）には、{info.Dir.Label()}の特発臨は入れません";
            if (Sec(dia.Stops[^1].Arr) is { } ra && Sec(ps.Arr ?? ps.Dep) is { } pa && (pa - ra + 86400) % 86400 > 12 * 3600)
                return $"{couple} が{endName}に着く（{ps.Arr ?? ps.Dep}）のは、増結車が着くより前です（増結車が先に入って待ちます）";
            var last = dia.Stops[^1];
            dia.Stops[^1] = last with { Track = ptk };
            dia.Stations[lastId] = ("停車", ptk);
            // 終点に着いたら、その番線で増結車（連＋相手の列番）に変わり、相手が来るのを待つ
            coupleDia = new DiaTrain { Number = coupleNumber!, Type = "回送", TypeLabel = "回送", Dest = endName, Cars = cars, TerminalId = lastId };
            coupleDia.Stops.Add(new DiaStop(endName, lastId, "停", null, dia.Stops[^1].Arr, ptk));
            coupleDia.Stations[lastId] = ("停車", ptk);
            coupleDia.Turn = new DiaTurn("併結", couple, ps.Arr ?? ps.Dep, null);
            dia.Turn = new DiaTurn("折返", coupleNumber, dia.Stops[^1].Arr, "発");
            coupleNote = $"・{endName} {ptk}番線で {coupleNumber} になって {couple} に連結";
        }

        // 解放: 元の列車が発駅に着いたら「解」＋元の列番の車両を切り離し、その車両が特発臨に折り返して出る（時刻表の 解874 → 回933 と同じ）
        DiaTrain? splitDia = null;
        if (splitNumber != null)
        {
            var first = dia.Stops[0];
            splitDia = new DiaTrain { Number = splitNumber, Type = "回送", TypeLabel = "回送", Dest = first.Name, Cars = cars, TerminalId = f.Station.Id };
            splitDia.Stops.Add(new DiaStop(first.Name, f.Station.Id, "停", null, first.Dep, startTrack));
            splitDia.Stations[f.Station.Id] = ("停車", startTrack);
            splitDia.Turn = new DiaTurn("折返", number, first.Dep, "発");
        }

        Entry? pe = null;
        var afterPlan = f.After != null && f.Siding == null && move == null ? AfterPlan(f, info.Dir) : null;
        var endTrack = afterPlan?.End ?? startTrack; // 折返: 前の特発臨が着く番線
        // 入換で出る（引上げ線から・番線から別の番線へ）なら、元の軌道回路
        var shuntStart = f.SidingCircuit ?? (move is { Out: false } ? move.FromCircuit : null);
        var carDay = CarDay?.Invoke() ?? 0;
        lock (_lock)
        {
            if (_entries.Any(e => e.Dia.Number == number)) return $"{number} はもう特発臨で立てています";
            if (f.Depot == null && f.SplitFrom == null && f.After == null && _entries.Any(e => !e.Started && e.From == f.Train)) return $"{f.Train} には、まだ走り出していない特発臨があります（先に取り消してください）";
            if (f.After != null)
            {
                pe = _entries.FirstOrDefault(e => e.Dia.Number == f.After);
                if (pe == null) return $"{f.After} の特発臨はありません";
                if (_entries.FirstOrDefault(e => e.After == f.After) is { } other) return $"{f.After} には、もう折返の特発臨 {other.Dia.Number} をつないでいます";
                // 前の特発臨の終点の番線が決まっていなければ、折り返し方で決めた番線にする
                if (setTrack) SetEndTrack(pe, endTrack);
            }
            _entries.Add(new Entry
            {
                Dia = dia, From = f.Depot == null && f.SplitFrom == null && f.After == null ? f.Train : null, Depot = f.Depot, StationId = f.Station.Id,
                Track = startTrack, TrackSet = setTrack && f.After == null, Sets = sets, SplitDia = splitDia, SplitFrom = f.SplitFrom, Couple = couple, CoupleDia = coupleDia,
                After = f.After, AfterTrackSet = setTrack && f.After != null, Move = move, ShuntStart = shuntStart, CarDay = carDay
            });
            var skipped = ApplyLayer();
            if (skipped.Contains(number) || splitNumber != null && skipped.Contains(splitNumber) || coupleNumber != null && skipped.Contains(coupleNumber))
            {
                _entries.RemoveAll(e => e.Dia.Number == number);
                if (pe != null && setTrack) SetEndTrack(pe, null);
                ApplyLayer();
                return $"{number} はほかの臨時列車の列番とかぶっています";
            }
        }

        var run = move != null ? $"{dia.Stops[0].Dep}に {move.From}から{move.To}へ構内入換" : $"{dia.Stops[0].Dep}発 → {dia.Dest} {dia.Stops[^1].Arr}着";
        var place = f.Siding ?? $"{startTrack}番線";
        if (pe != null)
        {
            // 前の特発臨の後運用を、この特発臨にする（後運用の差し替え。車両のつながり・自動運転の列車の折り返し・通告は、ほかの差し替えと同じ）
            // 入換で折り返すなら、入換の時刻は発車の2分前（着いて1分より前にはしない）。引上線は時刻表の形のもの
            DiaTurn? turn = null;
            if (afterPlan is { Shunt: true } && Sec(dia.Stops[0].Dep) is { } sd0)
            {
                var tt = sd0 - 120;
                if (AfterArrival(pe.Dia.Number) is { } pa1 && (tt - (pa1 + 60) + 86400) % 86400 > 12 * 3600) tt = pa1 + 60;
                turn = new DiaTurn("折返", number, Hms(tt), "入換", afterPlan.Via);
            }
            // 前の特発臨が引上げ線へ入る構内入換なら、その線から出る。構内入換だけの列車は自分の入換時刻、ほかは発車の2分前に番線へ入れる
            else if (f.Siding != null && Sec(dia.Stops[0].Dep) is { } sd1)
                turn = new DiaTurn("折返", number, Hms(move != null ? sd1 : sd1 - 120), "入換", pe.Move!.To);
            if (rail.Turns.Set(pe.Dia.Number, number, InstructionSource.Tokuhatsu, turn) is { } terr)
            {
                lock (_lock)
                {
                    _entries.RemoveAll(e => e.Dia.Number == number);
                    if (setTrack) SetEndTrack(pe, null);
                    ApplyLayer();
                }
                return $"{pe.Dia.Number} の後運用にできません（{terr}）";
            }
            Changed?.Invoke($"特発臨: {number}（{type}・{cars}両）{f.Station.Name} {place}で {pe.Dia.Number} から折り返し{(afterPlan is { Shunt: true } ? $"（{pe.Dia.Stops[^1].Track}番線から入換）" : "")} {run}{coupleNote}");
            return null;
        }

        if (f.Depot != null)
        {
            Changed?.Invoke($"特発臨: {number}（{type}・{(sets.Count > 0 ? string.Join("+", sets.Select(x => x.Split(' ')[0])) + "・" : "")}{cars}両）{f.Depot}{(f.Outside ? $"（{f.Station.Name}" : "")} {startTrack}番線から{(f.Outside ? "）" : "")}出庫 {dia.Stops[0].Dep}発 → {dia.Dest} {dia.Stops[^1].Arr}着{coupleNote}");
            return null;
        }
        if (f.SplitFrom != null)
        {
            Changed?.Invoke($"特発臨: {number}（{type}・{cars}両）{f.Station.Name} {startTrack}番線で {f.SplitFrom} から切り離し（{splitNumber}） {run}{coupleNote}");
            return null;
        }

        // 元の列車は、その駅で打ち切り。着く番線から特発臨の向きへ出られないなら、出られる番線に入れる
        central.SetStop(f.Train, f.Station.Id, "打ち切り", InstructionSource.Tokuhatsu);
        if (setTrack) central.SetTrack(f.Train, f.Station.Id, startTrack, InstructionSource.Tokuhatsu);

        // 元の列車の後運用につなぐ（後運用の差し替え。元の列車の後運用は「なし」になる）
        string? turnNote = null;
        if (couple == null && move == null && r.LinkTurn && rail.DiaOf(f.Train) is { } orig && rail.Turns.TurnOf(orig) is { Kind: "折返", Number: { Length: > 0 } next })
        {
            var err = rail.Turns.Set(number, next, InstructionSource.Tokuhatsu);
            if (err == null)
            {
                lock (_lock) _entries.First(e => e.Dia.Number == number).TurnLinked = true;
                turnNote = $"・後運用 {next}";
            }
            else turnNote = $"・後運用はつなげませんでした（{err}）";
        }

        Changed?.Invoke($"特発臨: {number}（{type}）{f.Station.Name} {place} {run}。{f.Train} は {f.Station.Name} で打ち切り{turnNote}{coupleNote}");
        return null;
    }

    /// <summary>特発臨を取り消す。うまくいかなければ理由を返す。</summary>
    public string? Cancel(string? number)
    {
        RefreshStarted();
        var key = RailData.NormalizeTrain(number);
        Entry? e;
        string? next;
        lock (_lock)
        {
            e = _entries.FirstOrDefault(x => x.Dia.Number == key);
            if (e == null) return $"{key} の特発臨はありません";
            next = _entries.FirstOrDefault(x => x.After == key)?.Dia.Number;
        }
        // 折り返してつないだ特発臨は、先に（あとのものから）取り消す（前の特発臨がなくなると、出る所がなくなる）
        if (next != null) Cancel(next);

        // 後運用の差し替えを先に戻す（特発臨をダイヤから外す前に）。特発臨が立てた列車（切り離し・連結の回送も）が出てくる差し替えは、
        // 特発臨がつないだものも、司令員があとから入れたものも全部戻し、特発臨を立てる前の姿にする。
        // 特発臨に関わらない差し替えでも、戻す差し替えの列車をあとから動かしたものは一緒に戻す（TurnChanges.CancelAllOf）
        rail.Turns.CancelAllOf(e.Trains().Select(d => d.Number).ToList(), key, out var undone);
        foreach (var u in undone) TurnChanges.ClearDirectInstructions(central, u);
        lock (_lock)
        {
            _entries.Remove(e);
            // 前の特発臨の終点の番線を、この特発臨のために決めていたら外す
            if (e.AfterTrackSet && _entries.FirstOrDefault(x => x.Dia.Number == e.After) is { } pe) SetEndTrack(pe, null);
            ApplyLayer();
        }

        if (!e.Started && e.From != null)
        {
            // 戻すのは、特発臨が入れたもの（出所で見る）だけ。司令員があとから入れ直していれば、同じ値でも司令員のものなので残す（AutoInstructionRule）
            if (AutoInstructionRule.Owns(InstructionSource.Tokuhatsu, central.StopMark(e.From, e.StationId)) && central.StopOverride(e.From, e.StationId) == "打ち切り")
                central.SetStop(e.From, e.StationId, null, InstructionSource.Tokuhatsu);
            if (e.TrackSet && AutoInstructionRule.Owns(InstructionSource.Tokuhatsu, central.TrackMark(e.From, e.StationId)) && central.TrackOverride(e.From, e.StationId) == e.Track)
                central.SetTrack(e.From, e.StationId, null, InstructionSource.Tokuhatsu);
        }
        if (e.Started) Removed?.Invoke(e.Trains().Select(d => d.Number).ToList());
        Changed?.Invoke(e.Started
            ? $"特発臨を取消: {key}（走り出していたので、自動運転の列車なら消します）"
            : e.After != null ? $"特発臨を取消: {key}（{e.After} からの折返）"
            : e.From == null ? $"特発臨を取消: {key}（{e.Depot} からの出庫）"
            : $"特発臨を取消: {key}（{e.From} の {rail.Line.StationName(e.StationId)} での打ち切りも外します）");
        return null;
    }

    /// <summary>すべて取り消す（ロープレ時刻を設定したとき。打ち切り・後運用の差し替えは、それぞれのリセットで消える）。取り消した数を返す。</summary>
    public int Reset()
    {
        List<string> started;
        int n;
        lock (_lock)
        {
            n = _entries.Count;
            started = _entries.Where(e => e.Started).SelectMany(e => e.Trains().Select(d => d.Number)).ToList();
            _entries.Clear();
            ApplyLayer();
        }
        if (started.Count > 0) Removed?.Invoke(started);
        Cleared?.Invoke();
        return n;
    }

    /// <summary>立ててある特発臨の列番。</summary>
    public List<string> Numbers()
    {
        lock (_lock) return _entries.Select(e => e.Dia.Number).ToList();
    }

    /// <summary>車両の割り当ての日が変わった回数（CarAssign.DayChanges）。</summary>
    public Func<int>? CarDay { get; set; }

    /// <summary>
    /// 元の列車から立てた特発臨（その折返・そこからさらに立てたものも）の、元の運行。今ある特発臨でない・出庫や解放・前の日に立てたものなら null。
    /// </summary>
    public string? SourceUnyo(string? number)
    {
        var key = RailData.NormalizeTrain(number);
        var day = CarDay?.Invoke() ?? 0;
        string? source = null; // 特発臨を立てた所定の列車
        lock (_lock)
        {
            if (_entries.FirstOrDefault(x => x.Dia.Number == key) is not { } e) return null;
            for (var n = 0; n < 200; n++)
            {
                if (e.CarDay != day || (e.From ?? e.After) is not { } before) return null;
                if (_entries.FirstOrDefault(x => x.Dia.Number == before) is not { } pe) { source = before; break; }
                e = pe;
            }
        }
        // 特発臨自身の運行番号は使わない（別の運行の列車の後運用にすると、その運行になる）
        return rail.DiaOf(source) is { } d ? rail.Turns.UnyoOf(d) : null;
    }

    /// <summary>出庫の特発臨に充てた編成を変える（車両部・司令。両数は同じ。確かめるのは CarAssign.SetRinji）。</summary>
    public void ChangeSets(string number, List<string> sets)
    {
        lock (_lock)
            if (_entries.FirstOrDefault(e => e.Dia.Number == number && e.Sets.Count > 0) is { } e) e.Sets = sets;
    }

    /// <summary>編成を充てた出庫の特発臨と、そこから後運用・列番の読み替え・次の特発臨をたどった列車（CarAssign に渡す）。</summary>
    public List<CarAssign.RinjiCars> DepotCars()
    {
        List<(string Number, string Depot, List<string> Sets)> depots;
        Dictionary<string, string> into; // 元の列車 → その列車から立てた特発臨
        lock (_lock)
        {
            depots = _entries.Where(e => e.Sets.Count > 0).Select(e => (e.Dia.Number, e.Depot ?? "", e.Sets)).ToList();
            into = _entries.Where(e => e.From != null).GroupBy(e => e.From!).ToDictionary(g => g.Key, g => g.Last().Dia.Number);
        }
        return depots.Select(x =>
        {
            var trains = new List<string>();
            DiaTrain? first = null; // つながった所定の列車
            for (var no = x.Number; no is { Length: > 0 } && !trains.Contains(no) && trains.Count < 200;)
            {
                trains.Add(no);
                if (rail.DiaOf(no) is not { } d) break;
                if (first == null && d.Unyo != null && rail.BaseDia.ContainsKey(no)) first = d;
                no = into.GetValueOrDefault(no) ?? d.Next?.Number ?? (rail.Turns.TurnOf(d) is { Kind: "折返", Number: { } t } ? t : null);
            }
            return new CarAssign.RinjiCars { Number = x.Number, Depot = x.Depot, Parts = x.Sets.ToList(), Trains = trains, Unyo = first?.Unyo, From = first?.Number };
        }).ToList();
    }

    /// <summary>前の特発臨が終点に着く時刻（秒）。</summary>
    private double? AfterArrival(string after)
    {
        lock (_lock) return _entries.FirstOrDefault(e => e.Dia.Number == after) is { } pe ? Sec(pe.Dia.Stops[^1].Arr ?? pe.Dia.Stops[^1].Dep) : null;
    }

    /// <summary>前の特発臨の両数（折り返しても同じ車両）。</summary>
    private int? AfterCars(string after)
    {
        lock (_lock) return _entries.FirstOrDefault(e => e.Dia.Number == after)?.Dia.Cars;
    }

    /// <summary>折り返し方: 前の特発臨が着く番線（End）、この特発臨が出る番線（Start）、入換か（Shunt。入換なら Via は引上線。null は既定の線）。</summary>
    private sealed record TurnPlan(int End, int Start, bool Shunt, string? Via, bool SetEnd, string? Error = null, bool Busy = false);

    /// <summary>
    /// 前の特発臨の終点での折り返し方を決める。所定の時刻表がその駅でしている折り返し（着く番線 → 発・入換 → 出る番線。前の向き → この向き）を
    /// まねる（新野崎は1番線に着いて入換で4番線へ、など）。着いた番線からそのまま出られる番線も使う。前の特発臨の終点の番線が決まっていれば、
    /// その番線からの折り返しだけ。決まっていなければ、時刻表でよく使う形から、折り返す間にほかの列車が使っていない番線の組を先に選ぶ（SetEnd = true）。
    /// </summary>
    private TurnPlan AfterPlan(From f, Dir dir)
    {
        var st = f.Station;
        var pDir = RouteEngine.TrainInfo(f.After!)?.Dir ?? (dir == Dir.Down ? Dir.Up : Dir.Down);
        var arrive = st.Routes[pDir].Arrive;
        var depart = st.Routes[dir].Depart;
        var forms = new Dictionary<(int, int, bool, string?), int>();
        foreach (var d in rail.BaseDia.Values)
        {
            if (d.Stops.Count == 0 || d.Stops[^1] is not { StationId: var sid, Track: { } a } || sid != st.Id || d.Turn is not { Kind: "折返", Number: { } tn } tu) continue;
            if (RouteEngine.TrainInfo(d.Number)?.Dir != pDir || RouteEngine.TrainInfo(tn)?.Dir != dir) continue;
            if (rail.BaseDia.GetValueOrDefault(tn)?.Stops.FirstOrDefault() is not { StationId: var nsid, Track: { } b } || nsid != st.Id) continue;
            var key = (a, b, tu.How == "入換", tu.How == "入換" ? tu.Via : null);
            forms[key] = forms.GetValueOrDefault(key) + 1;
        }
        foreach (var a in arrive.Keys.Where(depart.ContainsKey)) forms.TryAdd((a, a, false, null), 0); // 着いた番線からそのまま出る
        var fixedEnd = f.Track;
        var list = forms.Where(kv => arrive.ContainsKey(kv.Key.Item1) && depart.ContainsKey(kv.Key.Item2) && (fixedEnd == null || kv.Key.Item1 == fixedEnd))
            .OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Item1).Select(kv => kv.Key).ToList();
        if (list.Count == 0)
        {
            var can = depart.Keys.OrderBy(x => x).ToList();
            var from = fixedEnd is { } fe ? [fe] : arrive.Keys.OrderBy(x => x).ToList();
            return new TurnPlan(0, 0, false, null, false,
                $"{st.Name} は、{f.After} が着{(fixedEnd != null ? "く" : "ける")}{string.Join("・", from.Select(x => $"{x}番線"))}から{dir.Label()}へ折り返す形（発・入換）が時刻表にありません"
                + (can.Count > 0 ? $"（{dir.Label()}へ出られるのは {string.Join("・", can.Select(x => $"{x}番線"))}）" : "") + "。ほかの駅を終点にしてください");
        }
        // 折り返す間（着く2分前から、入換なら15分後・そのままなら10分後まで）に、時刻表でほかの列車が使っていない組を先に選ぶ
        bool Free((int, int, bool, string?) x, double at) => !TrackBusy(st.Id, x.Item1, at - 120, at + (x.Item3 ? 300 : 600), f.After!)
            && (x.Item1 == x.Item2 || !TrackBusy(st.Id, x.Item2, at, at + 900, f.After!));
        var pick = list[0];
        var busy = false;
        if (AfterArrival(f.After!) is { } at)
        {
            var free = list.Where(x => Free(x, at)).ToList();
            busy = free.Count == 0; // どの組もほかの列車が使う（司令員が番線・時刻を確かめる）
            if (!busy) pick = free[0];
        }
        return new TurnPlan(pick.Item1, pick.Item2, pick.Item3, pick.Item4, fixedEnd == null, Busy: busy);
    }

    /// <summary>
    /// 時刻表で、ほかの列車がその駅の番線を from〜to（秒）の間に使うか。着いてから出るまで（終着の列車は、後運用の列車が出るまで。
    /// 後運用がなければ着いてから10分）を使っているとみる。except と、特発臨に変わった元の列車は数えない。
    /// </summary>
    private bool TrackBusy(string stationId, int track, double from, double to, string except)
    {
        bool Overlap(double s, double e) => (s - to + 86400) % 86400 > 12 * 3600 && (from - e + 86400) % 86400 > 12 * 3600;
        HashSet<string> cut; // 特発臨に変わった元の列車（打ち切りで、その先へは来ない）
        lock (_lock) cut = _entries.Where(e => e.From != null).Select(e => e.From!).ToHashSet();
        foreach (var d in rail.Dia.Values)
        {
            if (d.Number == except || cut.Contains(d.Number) || d.Stops.FirstOrDefault(s => s.StationId == stationId && s.Track == track) is not { } s) continue;
            var start = Sec(s.Arr ?? s.Dep);
            if (start == null) continue;
            var end = Sec(s.Dep);
            // 終着: 列番の読み替え・後運用をたどり、その駅を出る時刻まで使う
            for (var (cur, hop) = (d, 0); end == null && s == d.Stops[^1] && hop < 4; hop++)
            {
                var no = cur.Next?.Number ?? rail.Turns.TurnOf(cur)?.Number;
                if (no == null || rail.DiaOf(no) is not { } nd || nd.Stops.FirstOrDefault(x => x.StationId == stationId) is not { } ns) break;
                end = Sec(ns.Dep);
                cur = nd;
            }
            if (Overlap(start.Value, end ?? start.Value + 600)) return true;
        }
        return false;
    }

    /// <summary>折り返すまでの時間の目安（前の特発臨が着いてから、次の特発臨が出るまで。秒）。</summary>
    private const int TurnSeconds = 180;

    /// <summary>入換で折り返すときの目安（秒）。</summary>
    private const int ShuntTurnSeconds = 480;

    /// <summary>特発臨の終点の番線を決める・外す（_lock の中で。呼んだあと ApplyLayer する）。</summary>
    private static void SetEndTrack(Entry e, int? track)
    {
        var last = e.Dia.Stops[^1];
        if (last.StationId is not { } id) return;
        e.Dia.Stops[^1] = last with { Track = track };
        e.Dia.Stations[id] = ("停車", track);
    }

    // _lock の中で呼ぶ
    private List<string> ApplyLayer() => rail.SetExtraTrains(Source, _entries.SelectMany(e => e.Trains()).ToList());

    // =========================================================================================
    // 下ごしらえ
    // =========================================================================================

    /// <summary>
    /// 発駅。元の列車なら、止まっている駅（番線が決まる）か、これから通る駅（番線は null）。station がなければ、止まっている駅か、次の駅。
    /// 出庫（Depot）なら、その車庫の駅。立てられなければ理由。
    /// </summary>
    private (From? From, string? Error) Origin(Request r)
    {
        if (r.Depot is { Length: > 0 } depot)
        {
            var d = Depots().FirstOrDefault(x => x.Name == depot);
            return d.Station == null ? (null, $"{depot} という車庫はありません") : (new From("", d.Station, null, depot), null);
        }
        // 折返: 前の特発臨の終点で折り返して、続けて走る
        if (r.After is { Length: > 0 } after)
        {
            var ak = RailData.NormalizeTrain(after);
            Entry? pe;
            lock (_lock) pe = _entries.FirstOrDefault(e => e.Dia.Number == ak);
            if (pe == null) return (null, $"{ak} の特発臨はありません");
            if (pe.Couple != null) return (null, $"{ak} は終点で {pe.Couple} に連結するので、折り返せません");
            var endId = pe.Dia.Stops[^1].StationId;
            if (pe.Dia.TerminalId == null || endId == null || !rail.Stations.TryGetValue(endId, out var es) || !es.RouteControl)
                return (null, $"{ak} の終点は進路を扱う駅ではないので、折り返せません");
            if (pe.Move is { Out: true } po && rail.Turns.TurnOf(pe.Dia) is { Kind: "入換" })
            {
                // 引上げ線の名前は、そこから出る入換のほうの名前で持つ（新野崎は「5番線（引上線）」へ入り「5番線」から出る）
                var label = es.Sidings.FirstOrDefault(x => x.Circuit == po.ToCircuit).Label;
                return label == null ? (null, $"{ak} が入る{po.To}からは出られません") : (new From("", es, null, null, After: ak, Siding: label, SidingCircuit: po.ToCircuit), null);
            }
            if (rail.Turns.TurnOf(pe.Dia) is { Number: { Length: > 0 } tn }) return (null, $"{ak} にはもう後運用（{tn}）があります（先に後運用の差し替えを取り消してください）");
            return (new From("", es, pe.Dia.Stops[^1].Track, null, After: ak), null);
        }
        // 解放: 走っている元の列車が、この先で停車する駅（時刻表で番線が決まっている駅）で切り離す
        if (r.Split is { Length: > 0 } split)
        {
            var sk = RailData.NormalizeTrain(split);
            var sp = players.Snapshot().FirstOrDefault(x => RailData.NormalizeTrain(x.TrainNumber) == sk && !x.ConnectionId.StartsWith(PlayerRegistry.GhostPrefix));
            if (sp == null) return (null, $"{sk} は走っていません");
            if (rail.DiaOf(sk) is not { } sd) return (null, $"{sk} は時刻表にありません（切り離す駅を決められません）");
            var (_, sAhead) = Stations(sp, sk);
            var sst = sAhead.FirstOrDefault(s => s.Id == r.Station);
            if (sst == null) return (null, $"{sk} はこの先 {rail.Line.StationName(r.Station ?? "")} を通りません（切り離すのは、この先の停車駅です）");
            if (!sd.Stations.TryGetValue(sst.Id, out var sds) || sds.StopType != "停車" || sds.Track is not { } stk)
                return (null, $"{sk} は{sst.Name}に停車しないか、番線が時刻表にありません（切り離すのは、停車する駅です）");
            return (new From("", sst, stk, null, sk), null);
        }
        var key = RailData.NormalizeTrain(r.Train);
        if (key.Length == 0) return (null, "元の列車を選ぶか、出庫する車庫を選んでください");
        var p = players.Snapshot().FirstOrDefault(x => RailData.NormalizeTrain(x.TrainNumber) == key && !x.ConnectionId.StartsWith(PlayerRegistry.GhostPrefix));
        if (p == null) return (null, $"{key} は走っていません");
        var (here, ahead) = Stations(p, key);
        var station = r.Station;
        if (string.IsNullOrEmpty(station))
        {
            if (here is { } h0) return (new From(key, h0.Station, h0.Track, null, Siding: h0.Siding, SidingCircuit: h0.Siding != null ? h0.Circuit : null), null);
            return ahead.Count > 0 ? (new From(key, ahead[0], null, null), null) : (null, $"{key} の先に、進路を扱う駅がありません");
        }
        if (here is { } h && h.Station.Id == station) return (new From(key, h.Station, h.Track, null, Siding: h.Siding, SidingCircuit: h.Siding != null ? h.Circuit : null), null);
        if (ahead.FirstOrDefault(s => s.Id == station) is { } a) return (new From(key, a, null, null), null);
        var name = rail.Line.StationName(station);
        return (null, Where(p)?.Station.Id == station
            ? $"{key} は {name} を出ていくところです（この先の駅を発駅にしてください）"
            : $"{key} はこの先 {name} を通りません");
    }

    /// <summary>
    /// 発駅の番線。特発臨の向き（dir）へ出発する進路がある番線にする。出られる番線がなければ理由。
    /// ・止まっている列車: その番線から出られること（浜園の上りは1番線に着くが、1番線から下りへは入換をしないと出られない、など）
    /// ・走っている列車: 元の列車の向きで着けて、dir へ出られる番線（元の列車の時刻表の番線を先に）。時刻表の番線と違うなら、
    ///   元の列車の番線をそこに指定する（SetTrack = true）。着いた番線から出られないと、列番を変えたあと動けなくなるため
    /// ・出庫: 車庫の番線のうち、dir へ出られる番線（時刻表で出庫に使っている番線）
    /// </summary>
    private (int? Track, string? Error, bool SetTrack) StartTrack(From f, Dir dir)
    {
        var depart = f.Station.Routes[dir].Depart;
        var name = f.Name;
        string NoTrack(IEnumerable<int> tracks, string who)
        {
            var can = depart.Keys.OrderBy(x => x).ToList();
            return $"{name} は、{who}{string.Join("・", tracks.OrderBy(x => x).Select(x => $"{x}番線"))}から{dir.Label()}へ出発する進路がありません"
                + (can.Count > 0 ? $"（{dir.Label()}へ出られるのは {string.Join("・", can.Select(x => $"{x}番線"))}）" : "") + "。ほかの駅を発駅にしてください";
        }

        if (f.Depot != null)
        {
            var tracks = Depots().First(x => x.Name == f.Depot).Tracks;
            var ok = tracks.Where(depart.ContainsKey).OrderBy(x => x).ToList();
            return ok.Count > 0 ? (ok[0], null, false) : (null, $"{f.Depot} から{dir.Label()}へ出庫する番線がありません", false);
        }
        // 引上げ線から: 入換で入れて、dir へ出られる番線。時刻表でほかの列車がまだ使っていない番線を先に
        if (f.Siding != null)
        {
            var to = f.Station.ShuntMoves.Where(m => m.Dir == dir && !m.Out && m.FromCircuit == f.SidingCircuit).Select(m => m.ToTrack).OfType<int>().Where(depart.ContainsKey).Order().ToList();
            if (to.Count == 0) return (null, $"{name} {f.Siding}から{dir.Label()}へは出られません。構内入換でほかの線に移してください", false);
            var now = f.After != null ? AfterArrival(f.After) : clock.Now?.TotalSeconds;
            return (now is { } n && to.FirstOrDefault(k => !TrackBusy(f.Station.Id, k, n, n + 900, f.After ?? f.Train), -1) is > 0 and var free ? free : to[0], null, false);
        }
        if (f.After != null)
        {
            var ap = AfterPlan(f, dir);
            return ap.Error != null ? (null, ap.Error, false) : (ap.Start, null, ap.SetEnd);
        }
        if (f.SplitFrom != null && f.Track is { } stt) // 解放: 元の列車が着く番線から、そのまま出る
            return depart.ContainsKey(stt) ? (stt, null, false) : (null, NoTrack([stt], $"{f.SplitFrom} が着く"), false);
        if (f.Track is { } t) return depart.ContainsKey(t) ? (t, null, false) : (null, NoTrack([t], $"{f.Train} が止まっている"), false);

        var fromDir = RouteEngine.TrainInfo(f.Train)?.Dir ?? dir;
        var arrive = f.Station.Routes[fromDir].Arrive.Keys.ToList();
        var good = arrive.Where(depart.ContainsKey).OrderBy(x => x).ToList();
        if (good.Count == 0) return (null, NoTrack(arrive, $"{f.Train} が着ける"), false);
        int? diaTrack = rail.DiaOf(f.Train)?.Stations.TryGetValue(f.Station.Id, out var ds) == true ? ds.Track : null;
        var pick = diaTrack is { } dt && good.Contains(dt) ? dt : good[0];
        return (pick, null, pick != diaTrack);
    }

    /// <summary>
    /// 連結できる相手: 終点（stationId）に停車し、特発臨が着いたあと（arrSec から90分以内）に着く列車で、
    /// 増結車のいる番線へ入換信号機で入れる番線に着くもの（着く早い順）。特発臨（dir の向き）もその番線に入れること。もう増結車（連＋列番）がある列車は除く。
    /// </summary>
    private List<object> CoupleCandidates(string stationId, double arrSec, Dir dir)
    {
        var list = new List<(double Wait, object Row)>();
        foreach (var d in rail.Dia.Values)
        {
            if (d.Number.StartsWith("連") || d.Number.StartsWith("解") || rail.DiaOf("連" + d.Number) != null) continue;
            if (d.Stops.FirstOrDefault(s => s.StationId == stationId) is not { Stop: "停" } s || s == d.Stops[0] || s.Track is not { } tk) continue;
            if (Sec(s.Arr ?? s.Dep) is not { } at || RouteEngine.TrainInfo(d.Number) is not { } info) continue;
            var wait = (at - arrSec + 86400) % 86400;
            if (wait > 90 * 60 || !RouteEngine.CanCoupleAt(rail, stationId, info.Dir, tk) || !rail.Stations[stationId].Routes[dir].Arrive.ContainsKey(tk)) continue;
            list.Add((wait, new { train = d.Number, type = d.Type, time = s.Arr ?? s.Dep, track = tk }));
        }
        return list.OrderBy(x => x.Wait).Take(20).Select(x => x.Row).ToList();
    }

    /// <summary>
    /// 出庫できる車庫: 所定のダイヤで、進路を扱う駅の中の、駅とは別の名前の所から出る列車（江原検 = 江ノ原信号場の 10〜13番線 など）。
    /// 名前ごとに、時刻表で使っている番線をまとめる。
    /// 長野区（新長野公園の近く）は線区の外なので、線区に入る三郷から出す。番線は、時刻表で三郷に入ってくる下りの列車が使う番線。
    /// </summary>
    public List<(string Name, StationDef Station, List<int> Tracks)> Depots()
    {
        return _depots ??= rail.BaseDia.Values
            .Select(d => d.Stops.FirstOrDefault())
            .Where(s => s?.StationId is { } id && s.Track != null && rail.Stations.TryGetValue(id, out var st) && st.RouteControl && s.Name != st.Name)
            .GroupBy(s => (s!.Name, Id: s.StationId!))
            .Select(g => (g.Key.Name, rail.Stations[g.Key.Id], g.Select(s => s!.Track!.Value).Distinct().OrderBy(x => x).ToList()))
            .Concat(NaganoDepot())
            .OrderBy(x => rail.Line.ZoneOfStation(x.Item2.Id)).ToList();
    }

    private IEnumerable<(string Name, StationDef Station, List<int> Tracks)> NaganoDepot()
    {
        const string entry = "TH57"; // 三郷（線区の新大路方の端）
        if (!rail.Stations.TryGetValue(entry, out var st)) yield break;
        var tracks = rail.BaseDia.Values.Where(d => RouteEngine.TrainInfo(d.Number)?.Dir == Dir.Down)
            .Select(d => d.Stops.FirstOrDefault(s => s.StationId == entry)?.Track).OfType<int>().Distinct().OrderBy(x => x).ToList();
        if (tracks.Count > 0) yield return (CarAssign.NaganoDepot, st, tracks);
    }
    private List<(string Name, StationDef Station, List<int> Tracks)>? _depots;

    /// <summary>出庫できる車庫（画面の選択肢）。向きごとに出庫できる番線を添える。</summary>
    public List<object> DepotView() => Depots().Select(d => (object)new
    {
        name = d.Name, station = d.Station.Id, stationName = d.Station.Name,
        down = d.Tracks.Where(d.Station.Routes[Dir.Down].Depart.ContainsKey).ToList(),
        up = d.Tracks.Where(d.Station.Routes[Dir.Up].Depart.ContainsKey).ToList()
    }).ToList();

    /// <summary>元の列車の両数（引き継ぐ）: 運転士のクライアントが送る編成 → 自動運転の列車 → 時刻表の両数。分からなければ null。</summary>
    private int? CarsOf(string train)
    {
        var key = RailData.NormalizeTrain(train);
        if (players.Snapshot().FirstOrDefault(p => RailData.NormalizeTrain(p.TrainNumber) == key && p.CarModels.Length > 0) is { } p) return p.CarModels.Length;
        return AiCars?.Invoke(key) ?? rail.DiaOf(key)?.Cars;
    }

    private static string Suffix(string type) => type switch { "特急" => "A", "急行" => "B", "準急" => "C", "区急" => "D", "快急" => "K", _ => "" };

    private Dictionary<string, HashSet<string>>? _usualStops;

    /// <summary>種別がふだん止まる駅: 所定のダイヤで、その種別の列車の1割以上が止まる駅。回送は止まらない。</summary>
    private HashSet<string> UsualStops(string type)
    {
        if (type == "回送") return new();
        _usualStops ??= rail.BaseDia.Values
            .SelectMany(t => t.Stops.Where(s => s.StationId != null).Select(s => (Id: s.StationId!, t.Type, Stop: s.Stop == "停")))
            .GroupBy(x => x.Type)
            .ToDictionary(g => g.Key, g => g.GroupBy(x => x.Id).Where(s => s.Count(x => x.Stop) * 10 >= s.Count()).Select(s => s.Key).ToHashSet());
        return _usualStops.TryGetValue(type, out var set) ? set : new();
    }

    /// <summary>
    /// 隣の駅までの標準運転時分（秒）。同じ種別・向き・停車の組み合わせ → 同じ種別・向き → ほかの種別で停車の組み合わせが同じもの →
    /// ほかの種別で同じ区間、の順に探す。回送は特急の通過の時分を使う。見つからなければ 120秒。
    /// </summary>
    private int RunSeconds(string type, Dir dir, string fromId, string toId, bool fromStops, bool toStops)
    {
        var from = rail.Line.StationName(fromId);
        var to = rail.Line.StationName(toId);
        var rows = rail.RunTimes.Where(x => x.Dir == dir && x.From == from && x.To == to).ToList();
        if (rows.Count == 0) return 120;
        var t = type == "回送" ? "特急" : type;
        return (rows.FirstOrDefault(x => x.Type == t && x.FromStops == fromStops && x.ToStops == toStops)
            ?? rows.FirstOrDefault(x => x.FromStops == fromStops && x.ToStops == toStops && x.Type == "普通")
            ?? rows.FirstOrDefault(x => x.FromStops == fromStops && x.ToStops == toStops)
            ?? rows.FirstOrDefault(x => x.Type == t)
            ?? rows[0]).Seconds;
    }

    private static readonly Regex TimeRe = new(@"^(\d{1,2}):(\d{2})(?::(\d{2}))?$");

    /// <summary>"H:mm" "HH:mm:ss" → "HH:mm:ss"。読めなければ null。</summary>
    private static string? NormTime(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var m = TimeRe.Match(s.Normalize(NormalizationForm.FormKC).Trim());
        if (!m.Success) return null;
        int h = int.Parse(m.Groups[1].Value), mi = int.Parse(m.Groups[2].Value), se = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0;
        if (h > 27 || mi > 59 || se > 59) return null;
        return $"{h % 24:00}:{mi:00}:{se:00}";
    }

    private static double? Sec(string? s)
    {
        if (NormTime(s) is not { } t) return null;
        var p = t.Split(':');
        return int.Parse(p[0]) * 3600 + int.Parse(p[1]) * 60 + int.Parse(p[2]);
    }

    private static string Hms(double sec)
    {
        var s = (int)Math.Round(sec) % 86400;
        return $"{s / 3600:00}:{s / 60 % 60:00}:{s % 60:00}";
    }
}
