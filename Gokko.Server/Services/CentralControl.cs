using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>抑止の種類（場内・出発。両方なら全部の進路を取らない）。</summary>
[Flags]
public enum HoldKind
{
    None = 0,
    Arrive = 1,
    Depart = 2,
    Both = Arrive | Depart
}

/// <summary>
/// 集中扱い（司令役の指示）。列車扱い（ユーザーの選択・ダイヤ・所定・待避）より優先される。
/// ・番線の指定: 列番＋駅 → 番線（列車扱いの選択や待避より優先）
/// ・抑止: 列番＋駅 → その駅の場内・出発（どちらか、または両方）の進路を開通させない
/// ・開通指示: 列番＋駅 → 手前の駅を通過していなくても、安全の確認ができしだい開通させる（集中扱いの駅では必須）
/// ・駅扱い（強制進路）: 列番＋駅＋「本線→1番線」などの進路 → 連動に問題がなければ、サーバーの抑止・待ちを無視して開通させる
/// ・駅の出発順序: 駅・向き（上り・下り）ごとの列番の並び。進路が競合する列車どうしは、先の列車が駅を抜けるまで出発させない
/// ・単線区間の走行順: 駅間ごとの列番の並び。先の列車が区間を抜けるまで、後の列車をその区間へ出発させない
/// ・駅の扱い: 駅ごとに「列車扱い」「集中扱い」「駅扱い」。集中扱いの駅は、開通指示があるまで自動では開通させない。
///   駅扱いの駅は、信号制御盤（relaypanel.html）で進路を取れる（盤の解放の鍵も R のときだけ）。そのときは自動の進路から切り離し、手動（駅扱いの強制進路）でないと進路を取らない
/// 列番で覚えるので、クライアントがつなぎ直しても引き継がれる。サーバーを再起動すると消える。
/// 番線・抑止・開通指示・臨時停車など・発車時刻・出発順序・走行順は、1件ごとに出所（司令員・駅扱い・自動＝処理の名前）と入れた時刻を持つ（InstructionSource）。
/// 記録の頭も出所で変わる（司令員は「集中扱い: …」、自動は「自動（処理の名前）: …」）。
/// </summary>
public sealed class CentralControl(GameClock clock)
{
    private readonly object _lock = new();
    private readonly Dictionary<(string Train, string Station), int> _tracks = new();
    private readonly Dictionary<(string Train, string Station), HoldKind> _holds = new();
    private readonly HashSet<(string Train, string Station)> _forces = new();
    private readonly HashSet<string> _centralStations = new();
    private readonly HashSet<string> _localStations = new();
    // 発車時刻は GameClock.PositionOf の位置で持つ。何時間も先の列車にも入れられるので、UTC のまま持つと、時計を止める・速さを変えたときにずれる
    private readonly Dictionary<(string Train, string Station), long> _openAt = new();
    private readonly Dictionary<(string Station, Dir Dir), List<string>> _orders = new();
    private readonly Dictionary<(string A, string B), List<string>> _sectionOrders = new();
    private readonly Dictionary<(string Train, string Station), string> _manual = new();

    // 指示1件ごとの出所と入れた時刻。キーは（種類, 列番か駅, 駅か向き・駅）。値を消すときにいっしょに消す
    private const string MTrack = "track", MHold = "hold", MForce = "force", MOpenAt = "openAt", MStop = "stop", MOrder = "order", MSection = "section";
    private readonly Dictionary<(string What, string A, string B), InstructionMark> _marks = new();

    /// <summary>_lock の中で: 値があれば出所を付け直し、なければ出所も消す。</summary>
    private void Mark(string what, string a, string b, InstructionSource source, bool present)
    {
        if (present) _marks[(what, a, b)] = new InstructionMark(source, DateTime.UtcNow);
        else _marks.Remove((what, a, b));
    }

    private InstructionMark? MarkOf(string what, string a, string b)
    {
        lock (_lock) return _marks.GetValueOrDefault((what, a, b));
    }

    /// <summary>番線の指定の出所（指定がなければ null）。</summary>
    public InstructionMark? TrackMark(string train, string station) => MarkOf(MTrack, train, station);

    /// <summary>抑止の出所（場内・出発のどちらかを最後に変えたもの。抑止がなければ null）。</summary>
    public InstructionMark? HoldMark(string train, string station) => MarkOf(MHold, train, station);

    /// <summary>開通指示の出所。</summary>
    public InstructionMark? ForceMark(string train, string station) => MarkOf(MForce, train, station);

    /// <summary>発車時刻の出所。</summary>
    public InstructionMark? OpenAtMark(string train, string station) => MarkOf(MOpenAt, train, station);

    /// <summary>臨時停車・臨時通過・打ち切りの出所。</summary>
    public InstructionMark? StopMark(string train, string station) => MarkOf(MStop, train, station);

    /// <summary>出発順序の出所（入れ物に入っている並びのもの。走行順から合わせた並びは含まない）。</summary>
    public InstructionMark? OrderMark(string station, Dir dir) => MarkOf(MOrder, station, dir.ToString());

    /// <summary>単線区間の走行順の出所。</summary>
    public InstructionMark? SectionOrderMark(string a, string b)
    {
        var (x, y) = SectionKey(a, b);
        return MarkOf(MSection, x, y);
    }

    // 順序を最後に変えた順番（出発順序と走行順のどちらが新しいか。読む側が、新しい方に合わせた並びを作る。RouteEngine の MergedOrder・MergedSectionOrder）
    // _orders・_sectionOrders に入るのは、司令員が入れた並びだけ（合わせた並びをここへ書きもどさない。抜けた列車を外すだけ）
    private long _stamp;
    private readonly Dictionary<(string Station, Dir Dir), long> _orderStamps = new();
    private readonly Dictionary<(string A, string B), long> _sectionStamps = new();

    public long OrderStamp(string station, Dir dir) { lock (_lock) return _orderStamps.GetValueOrDefault((station, dir)); }
    public long SectionStamp(string a, string b) { lock (_lock) return _sectionStamps.GetValueOrDefault(SectionKey(a, b)); }

    public event Action<string>? Changed;

    /// <summary>
    /// 画面の記録には出さず、ファイル（出来事の記録 logs/incidents-yyyyMMdd.log）にだけ残す変化。ロックの外で呼ぶ。
    /// 片づけ（駅を抜けた列車を順序から外す・抜けた駅の指示を消す）や、ロープレ時刻の設定で取り消した指示の中身。
    /// どれも、変わったときだけ呼ぶ（同じ行をくり返さない）。頭に出所（自動（処理の名前）・集中扱い）を付ける。
    /// </summary>
    public event Action<string>? Recorded;

    /// <summary>
    /// 指示が変わった（運転整理の記録 DiaChangeLog が受ける）。番線・抑止・臨時停車など・発車時刻・出発順序・走行順の、
    /// 入れる・変える・外す（ロープレ時刻の設定でまとめて取り消したものも1件ずつ）。値が変わったときだけ。ロックの外で呼ぶ。
    /// 片づけ（駅を抜けた列車の指示を消す・順序から外す）は呼ばない（ダイヤの変更ではないため）。
    /// </summary>
    public event Action<InstructionChange>? Altered;

    private void Alter(List<InstructionChange>? changes)
    {
        if (changes == null || Altered is not { } h) return;
        foreach (var c in changes) h(c);
    }

    /// <summary>_lock の中で: 変わっていれば記録の1件を作る（Before・After は画面に出す形の文字）。prev は変える前の出所。</summary>
    private static InstructionChange? Change(string what, string a, string b, string? before, string? after, InstructionSource source, InstructionMark? prev) =>
        before == after ? null : new InstructionChange(what, a, b, before, after, source, prev);

    private static string? HoldText(HoldKind kind) => kind == HoldKind.None ? null : HoldLabel(kind);
    private static string? OrderText(IReadOnlyList<string>? list) => list is { Count: > 0 } ? string.Join(" → ", list) : null;

    /// <summary>指示の出所と入れた時刻（実際の時刻）。記録に「〔集中扱い・21:03:15〕」の形で付ける。</summary>
    private static string Who(InstructionMark? mark) =>
        mark == null ? "〔出所なし〕" : $"〔{mark.Source.Label}・{mark.Utc.ToLocalTime():HH:mm:ss}〕";

    private static string HoldLabel(HoldKind kind) => kind switch { HoldKind.Arrive => "場内抑止", HoldKind.Depart => "出発抑止", _ => "抑止" };

    // ---- 駅の出発順序 ----

    /// <summary>駅の出発順序（その向きの列車の列番の並び）。上り・下りは別々に持ち、片方だけ自動に戻せる。</summary>
    public IReadOnlyList<string>? Order(string station, Dir dir)
    {
        lock (_lock) return _orders.TryGetValue((station, dir), out var l) ? l.ToList() : null;
    }

    public void SetOrder(string station, Dir dir, IReadOnlyList<string>? trains, InstructionSource source)
    {
        InstructionChange? change;
        lock (_lock)
        {
            var prev = _marks.GetValueOrDefault((MOrder, station, dir.ToString()));
            var before = OrderText(_orders.GetValueOrDefault((station, dir)));
            if (trains is { Count: > 0 }) _orders[(station, dir)] = trains.Distinct().ToList();
            else _orders.Remove((station, dir));
            _orderStamps[(station, dir)] = ++_stamp;
            Mark(MOrder, station, dir.ToString(), source, trains is { Count: > 0 });
            change = Change(MOrder, station, dir.ToString(), before, OrderText(_orders.GetValueOrDefault((station, dir))), source, prev);
        }

        if (change != null) Alter([change]);

        Changed?.Invoke($"{source.Label}: {station} {dir.Label()}出発順序 → {(trains is { Count: > 0 } ? string.Join(" → ", trains) : "自動に戻す")}");
    }

    /// <summary>
    /// その駅を抜けた列車を出発順序から外す（全部抜けたら順序を消す）。画面の記録には出さず、外したときだけファイルに残す（Recorded）。
    /// why は外した理由（「駅を抜けた」など）。
    /// </summary>
    public void RemoveFromOrder(string station, string train, string why)
    {
        List<string>? lines = null;
        lock (_lock)
        {
            foreach (var dir in new[] { Dir.Down, Dir.Up })
            {
                if (!_orders.TryGetValue((station, dir), out var l) || !l.Remove(train)) continue;
                var who = Who(_marks.GetValueOrDefault((MOrder, station, dir.ToString())));
                if (l.Count == 0) { _orders.Remove((station, dir)); _marks.Remove((MOrder, station, dir.ToString())); }
                (lines ??= new()).Add($"{InstructionSource.PassedCleanup.Label}: {station} {dir.Label()}出発順序から {train} を外す（{why}）"
                    + $" → {(l.Count > 0 ? string.Join(" → ", l) : "残りなし（順序を消す）")} 入れたもの{who}");
            }
        }

        if (lines != null) foreach (var line in lines) Recorded?.Invoke(line);
    }

    // ---- 単線区間の走行順 ----

    private static (string, string) SectionKey(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    /// <summary>単線区間（駅間）の走行順。列番の並び（上下とも）。</summary>
    public IReadOnlyList<string>? SectionOrder(string a, string b)
    {
        lock (_lock) return _sectionOrders.TryGetValue(SectionKey(a, b), out var l) ? l.ToList() : null;
    }

    public void SetSectionOrder(string a, string b, IReadOnlyList<string>? trains, InstructionSource source)
    {
        InstructionChange? change;
        lock (_lock)
        {
            var k = SectionKey(a, b);
            var prev = _marks.GetValueOrDefault((MSection, k.Item1, k.Item2));
            var before = OrderText(_sectionOrders.GetValueOrDefault(k));
            if (trains is { Count: > 0 }) _sectionOrders[k] = trains.Distinct().ToList();
            else _sectionOrders.Remove(k);
            _sectionStamps[k] = ++_stamp;
            Mark(MSection, k.Item1, k.Item2, source, trains is { Count: > 0 });
            change = Change(MSection, k.Item1, k.Item2, before, OrderText(_sectionOrders.GetValueOrDefault(k)), source, prev);
        }

        if (change != null) Alter([change]);

        Changed?.Invoke($"{source.Label}: {a}〜{b} 走行順 → {(trains is { Count: > 0 } ? string.Join(" → ", trains) : "自動に戻す")}");
    }

    /// <summary>区間を抜けた列車を走行順から外す（全部抜けたら走行順を消す）。外したときだけファイルに残す（Recorded）。</summary>
    public void RemoveFromSectionOrder(string a, string b, string train, string why)
    {
        string line;
        lock (_lock)
        {
            var k = SectionKey(a, b);
            if (!_sectionOrders.TryGetValue(k, out var l) || !l.Remove(train)) return;
            var who = Who(_marks.GetValueOrDefault((MSection, k.Item1, k.Item2)));
            if (l.Count == 0) { _sectionOrders.Remove(k); _marks.Remove((MSection, k.Item1, k.Item2)); }
            line = $"{InstructionSource.PassedCleanup.Label}: {a}〜{b} 走行順から {train} を外す（{why}）"
                + $" → {(l.Count > 0 ? string.Join(" → ", l) : "残りなし（走行順を消す）")} 入れたもの{who}";
        }

        Recorded?.Invoke(line);
    }

    // ---- 発車時刻（ダイヤグラムのスジずらし） ----

    /// <summary>ダイヤグラムで指定した発車時刻（UTC）。この時刻の30秒前まで、その駅の出発進路を開通させない。</summary>
    public DateTime? OpenAt(string train, string station)
    {
        lock (_lock) return _openAt.TryGetValue((train, station), out var t) ? clock.AtPosition(t) : null;
    }

    public void SetOpenAt(string train, string station, DateTime? utc, InstructionSource source)
    {
        InstructionChange? change;
        lock (_lock)
        {
            var prev = _marks.GetValueOrDefault((MOpenAt, train, station));
            var before = _openAt.TryGetValue((train, station), out var old) ? clock.TextAt(clock.AtPosition(old)) : null;
            if (utc is { } t) _openAt[(train, station)] = clock.PositionOf(t);
            else _openAt.Remove((train, station));
            Mark(MOpenAt, train, station, source, utc != null);
            change = Change(MOpenAt, train, station, before, utc is { } nt ? clock.TextAt(nt) : null, source, prev);
        }

        if (change != null) Alter([change]);

        Changed?.Invoke($"{source.Label}: {train} {station} 発車時刻 → {(utc is { } at ? clock.TextAt(at) : "指定解除")}");
    }

    // ---- 運転モード（フリー運転・ダイヤ運転） ----

    private bool _diaMode;

    /// <summary>ダイヤ運転中か。ダイヤ運転中は、列車番号の手入力が要り、継続乗務は常に入（時間で消さない）。</summary>
    public bool DiaMode
    {
        get { lock (_lock) return _diaMode; }
    }

    public void SetDiaMode(bool dia)
    {
        lock (_lock)
        {
            if (_diaMode == dia) return;
            _diaMode = dia;
        }

        Changed?.Invoke($"集中扱い: 運転モード: {(dia ? "ダイヤ運転" : "フリー運転")}に切り替え");
    }

    // ---- 臨時停車・臨時通過・打ち切り（サーバーの扱いだけ。ゲームの停車駅は変わらない） ----

    private readonly Dictionary<(string Train, string Station), string> _stops = new();

    /// <summary>
    /// "停車"（臨時停車）・"通過"（臨時通過）・"打ち切り"。指定がなければ null。
    /// 臨時停車の「運転停車」（停まるだけで乗り降りしない）も "停車" を返す（列車の動きは乗降扱いの臨時停車と同じ）。区別は <see cref="StopKind"/>。
    /// </summary>
    public string? StopOverride(string train, string station)
    {
        lock (_lock) return _stops.GetValueOrDefault((train, station)) is var k && k == "運転停車" ? "停車" : k;
    }

    /// <summary>指示の種類そのもの（"停車"＝乗降扱いの臨時停車・"運転停車"・"通過"・"打ち切り"）。画面の選択肢・通告の文面に使う。</summary>
    public string? StopKind(string train, string station)
    {
        lock (_lock) return _stops.GetValueOrDefault((train, station));
    }

    // 打ち切りにした駅（列車がいなくなっても残す。ダイヤグラムの計画の線を、打ち切った駅で切るため）。指定を外す・ダイヤのリセットで消す
    private readonly Dictionary<string, string> _cuts = new();

    /// <summary>打ち切りを変えるたびに増える（ダイヤグラムの計画の線を読み直す合図）。</summary>
    public int CutVersion { get; private set; }

    /// <summary>列車を打ち切りにした駅（列車がもう走り終えていても）。なければ null。</summary>
    public string? CutStation(string train)
    {
        lock (_lock) return _cuts.GetValueOrDefault(train);
    }

    /// <summary>打ち切りにした列車と駅（列車がもう走り終えていても）。</summary>
    public List<(string Train, string Station)> Cuts()
    {
        lock (_lock) return _cuts.Select(c => (c.Key, c.Value)).ToList();
    }

    /// <summary>臨時停車・臨時通過・打ち切りの指示を変えるたびに増える（自動運転列車の停車駅を作り直す合図）。増やすのは _lock の中で。</summary>
    public int StopVersion { get { lock (_lock) return _stopVersion; } }
    private int _stopVersion;

    /// <summary>臨時停車・臨時通過・打ち切りの指示が変わった（浜園の特急の臨時停車の時刻を作り直す合図）。</summary>
    public event Action? StopsChanged;

    public void SetStop(string train, string station, string? kind, InstructionSource source)
    {
        InstructionChange? change;
        lock (_lock)
        {
            var prev = _marks.GetValueOrDefault((MStop, train, station));
            var before = _stops.GetValueOrDefault((train, station));
            if (kind is "停車" or "運転停車" or "通過" or "打ち切り") _stops[(train, station)] = kind;
            else _stops.Remove((train, station));
            Mark(MStop, train, station, source, kind is "停車" or "運転停車" or "通過" or "打ち切り");
            if (kind == "打ち切り") { _cuts[train] = station; CutVersion++; }
            else if (_cuts.GetValueOrDefault(train) == station) { _cuts.Remove(train); CutVersion++; }
            _stopVersion++;
            change = Change(MStop, train, station, before, _stops.GetValueOrDefault((train, station)), source, prev);
        }

        StopsChanged?.Invoke();
        if (change != null) Alter([change]);
        Changed?.Invoke($"{source.Label}: {train} {station} {StopLabel(kind)}");
    }

    // ---- 番線・抑止・開通指示 ----

    /// <summary>
    /// 番線の指定の「本線通過」（司令用管理画面の手動進路構成の［通過］ボタン。2026-12-07）。_tracks に 0 で入れる。
    /// 本線を通り抜ける進路がある駅（江ノ原信号場など）でだけ効く（RouteEngine.ChooseTrack・ApplyTrackChange）。
    /// TrackOverride は 0 を返さない（番線の数として読む所を変えないため）。本線通過かは ThroughOverride で見る。
    /// </summary>
    public const int ThroughTrack = 0;

    private static string TrackText(int t) => t == ThroughTrack ? "通過" : t.ToString();

    public bool ThroughOverride(string train, string station)
    {
        lock (_lock) return _tracks.TryGetValue((train, station), out var t) && t == ThroughTrack;
    }

    public int? TrackOverride(string train, string station)
    {
        lock (_lock) return _tracks.TryGetValue((train, station), out var t) && t != ThroughTrack ? t : null;
    }

    public HoldKind Hold(string train, string station)
    {
        lock (_lock) return _holds.GetValueOrDefault((train, station));
    }

    public bool IsHeld(string train, string station) => Hold(train, station) != HoldKind.None;

    public bool IsForced(string train, string station)
    {
        lock (_lock) return _forces.Contains((train, station));
    }

    public bool IsCentral(string station)
    {
        lock (_lock) return _centralStations.Contains(station);
    }

    /// <summary>駅扱い（信号制御盤で進路を取る駅）か。</summary>
    public bool IsLocal(string station)
    {
        lock (_lock) return _localStations.Contains(station);
    }

    private readonly HashSet<string> _panelKeys = new();

    /// <summary>信号制御盤で開通させている進路（盤が入れる）。</summary>
    public Func<IReadOnlyList<RouteCommand>> RelayRoutes { get; set; } = () => Array.Empty<RouteCommand>();

    /// <summary>司令員が司令用管理画面の手動進路構成の手動介入（全員に送る）で取った進路（RouteEngine が入れる）。</summary>
    public Func<IReadOnlyList<RouteCommand>> DispatchRoutes { get; set; } = () => Array.Empty<RouteCommand>();

    /// <summary>
    /// 人が取った進路: 信号制御盤の進路と、司令員が手動進路構成の手動介入（全員に送る）で取った進路。在線共有の全員のゲームに写す（RouteEngine.OtherRoutes）。
    /// 自動進路構成は、これと重なる進路を取らずに待つ（RouteEngine.DispatchConflict）
    /// </summary>
    public IReadOnlyList<RouteCommand> PanelRoutes()
    {
        var relay = RelayRoutes();
        var dispatch = DispatchRoutes();
        return dispatch.Count == 0 ? relay : relay.Concat(dispatch).ToList();
    }

    /// <summary>
    /// サーバーが自動で要求していて、まだゲームの進路の一覧に出ていない進路（連動装置, 進路名）。RouteEngine が入れる。
    /// 信号制御盤は、集中のとき、これを見て転てつ器を転換させる（要求 → 盤で転換 → ゲームで開通を確かめたら白い灯）
    /// </summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> AutoRouteRequests { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>サーバーの列車が持っている進路（要求中・開通中。取り消してもゲームに残っている間を含む）。RouteEngine が入れる。
    /// 人間卒業モードの切替中は、ゲームに残っていても、これにない進路（持ち主の列車がもういない）は待たない。</summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> AutoOwnedRoutes { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>
    /// サーバーが持っている進路のうち、ゲームで開通を確かめたもの（連動装置, 進路名）。取り消したものは除く。在線位置の画面の緑の線と同じ一覧で、
    /// 自動の進路と司令員の進路。RouteEngine が入れる。信号制御盤のラインライトと信号表示灯は、盤で取っていない進路をこれで点ける
    /// </summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> AutoOpenRoutes { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>
    /// サーバーが自動で取った進路のうち、ゲームで開通したが現示時素（踏切防護）の間なので信号を停止に押さえているもの（連動装置, 進路名）。RouteEngine が入れる。
    /// 信号制御盤は、これがなくなってから信号表示灯を点ける（ラインライトは進路ができた時点、信号灯は信号が開いた時点）
    /// </summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> AutoHeldRoutes { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>信号制御盤の進路のうち、ゲームには送っているが現示時素（踏切の警報時分）の間なので信号を停止に押さえるもの（連動装置, 進路名）。</summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> PanelHeldRoutes { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>信号制御盤が鎖錠している進路（信号が停止のもの・接近鎖錠の時素の間・列車が通り終わるまでを含む）。RelayPanels が入れる。</summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> PanelSetRoutes { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>単線区間へ出る出発進路の内方に列車がいる区間と、その列車の向き。RouteEngine が入れ、信号制御盤が向かい合う出発を止めるのに使う。</summary>
    public Func<IReadOnlyList<((string, string) Section, Dir Dir)>> LeavingSections { get; set; } = () => Array.Empty<((string, string), Dir)>();

    /// <summary>同時に開通させない組の進路（RailData.RoutePairs）のうち、自動・司令員が取っているもの・列車が進入して鎖錠が残っているもの。RouteEngine が入れる。</summary>
    public Func<IReadOnlyList<(string Interlock, string Route)>> PairRoutesHeld { get; set; } = () => Array.Empty<(string, string)>();

    /// <summary>
    /// 信号制御盤の誘導てこで、着点の番線の在線を無視して開通させ、ゲームに送っている入換の進路（RelayPanels が入れる）。
    /// 参加者のゲームでは、この信号機を番線の在線で停止にしない。番線にいる列車のゲームには送らない
    /// </summary>
    public Func<IReadOnlySet<(string Interlock, string Route)>> PanelCallOnRoutes { get; set; } = () => new HashSet<(string, string)>();

    /// <summary>信号制御盤の方向てこで、駅扱いにしている単線区間の向き（区間 → 向き）。盤が入れ、RouteEngine が区間方向に使う。</summary>
    public Func<IReadOnlyDictionary<(string, string), Dir>> PanelSectionDirs { get; set; } = () => new Dictionary<(string, string), Dir>();

    private readonly Dictionary<(string, string), Dir> _sectionDirs = new();

    /// <summary>いまの単線区間の向き（TID の区間方向と同じ）。RouteEngine が毎周期入れる。</summary>
    public void SetSectionDir((string, string) section, Dir dir)
    {
        lock (_lock) _sectionDirs[section] = dir;
    }

    public Dir? SectionDir((string, string) section)
    {
        lock (_lock)
            return _sectionDirs.TryGetValue(section, out var d) ? d
                : _sectionDirs.TryGetValue((section.Item2, section.Item1), out var e) ? e : null;
    }

    /// <summary>信号制御盤の解放の鍵が R になっているか（盤から知らせる）。</summary>
    public void SetPanelKey(string station, bool turned)
    {
        lock (_lock) { if (turned) _panelKeys.Add(station); else _panelKeys.Remove(station); }
    }

    /// <summary>
    /// 盤で扱っている駅（管理画面で駅扱い、かつ盤の解放の鍵が R）。人間卒業モードで、区間の許可と画面からの申請がそろった駅も同じ。自動の進路から切り離し、手動でないと進路を取らない
    /// （管理画面の「駅扱い（強制進路）」は通す）。
    /// </summary>
    public bool IsPanelControlled(string station)
    {
        lock (_lock) return PanelOperatedLocked(station) || _releaseHolds.Contains(station);
    }

    /// <summary>
    /// 信号制御盤か人間卒業モードの画面で、いま人が進路を扱える駅か。駅扱いの開放を申請中なだけの駅と、人間卒業モードへ切替中の駅は含まない
    /// （まだ人が扱えないので、途中の列車は自動が最後まで進める）。盤のロックを取るので、自分のロックの外で切替中かを見る
    /// </summary>
    public bool IsPanelOperated(string station)
    {
        lock (_lock)
        {
            if (!PanelOperatedLocked(station)) return false;
            if (_localStations.Contains(station) && _panelKeys.Contains(station)) return true;
        }
        return !GraduateSwitching(station);
    }

    /// <summary>人間卒業モードの切替中（自動の進路がなくなるのを待っている）か。RelayPanels が入れる。</summary>
    public Func<string, bool> GraduateSwitching { get; set; } = _ => false;

    private bool PanelOperatedLocked(string station) =>
        _localStations.Contains(station) && _panelKeys.Contains(station) || _graduateApplied.Contains(station) && GraduateAllowedLocked(station);

    /// <summary>
    /// 盤で扱っている駅なら、その訳（手動進路構成で断るときの文）。扱っていなければ null。
    /// 手動進路はその列車の自動進路の要求に足すものなので、盤・人間卒業モードの画面が扱う駅に送ると、盤の知らない進路がゲームに入る。
    /// </summary>
    public string? PanelControlReason(string station)
    {
        lock (_lock)
        {
            if (_localStations.Contains(station) && _panelKeys.Contains(station)) return "駅扱いで、信号制御盤で扱っています";
            if (_graduateApplied.Contains(station) && GraduateAllowedLocked(station)) return "人間卒業モードで扱っています";
            if (_releaseHolds.Contains(station)) return "駅扱いの開放を申請中です";
            return null;
        }
    }

    // ---- 司令員がいないときの駅扱いの開放（StationRelease）: 申請の出た駅は、自動の進路を新しく取らない ----
    private readonly HashSet<string> _releaseHolds = new();

    /// <summary>
    /// 駅扱いの開放の申請で、自動の進路を止めている駅か（StationRelease が入れる）。止めている間は盤で扱っているのと同じく、
    /// 自動では進路を取らない（取ってある進路は、列車が通れば解ける）。
    /// </summary>
    public bool IsReleaseHeld(string station)
    {
        lock (_lock) return _releaseHolds.Contains(station);
    }

    public void SetReleaseHold(string station, bool on)
    {
        lock (_lock) { if (on) _releaseHolds.Add(station); else _releaseHolds.Remove(station); }
    }

    // ---- 人間卒業モード（GraduateSections）: 区間の許可（司令用管理画面）と、駅ごとの申請（画面から。盤の解放の鍵と同じ働き） ----
    private readonly HashSet<string> _graduateAllowed = new();   // 許可した区間の ID
    private readonly HashSet<string> _graduateApplied = new();   // 申請の出ている駅

    private bool GraduateAllowedLocked(string station) =>
        GraduateSections.All.Any(s => _graduateAllowed.Contains(s.Id) && s.Stations.Contains(station));

    /// <summary>駅が、許可した人間卒業モードの区間に入っているか。</summary>
    public bool GraduateAllowed(string station)
    {
        lock (_lock) return GraduateAllowedLocked(station);
    }

    public bool GraduateSectionAllowed(string section)
    {
        lock (_lock) return _graduateAllowed.Contains(section);
    }

    public bool GraduateApplied(string station)
    {
        lock (_lock) return _graduateApplied.Contains(station);
    }

    /// <summary>人間卒業モードが動いている駅か（申請と許可がそろい、駅扱いでない。駅扱いの駅は信号制御盤だけで扱う）。</summary>
    public bool GraduateActive(string station)
    {
        lock (_lock) return _graduateApplied.Contains(station) && GraduateAllowedLocked(station)
                            && !(_localStations.Contains(station) && _panelKeys.Contains(station));
    }

    /// <summary>区間の許可を出す・取り消す（司令用管理画面から）。</summary>
    public void SetGraduateAllowed(string section, bool allow)
    {
        lock (_lock) { if (allow) _graduateAllowed.Add(section); else _graduateAllowed.Remove(section); }
    }

    /// <summary>駅の申請が出ているか（信号制御盤の駅から知らせる）。</summary>
    public void SetGraduateApplied(string station, bool on)
    {
        lock (_lock) { if (on) _graduateApplied.Add(station); else _graduateApplied.Remove(station); }
    }

    /// <summary>駅の扱い: train（列車扱い）/ central（集中扱い）/ local（駅扱い）。</summary>
    public string ModeOf(string station)
    {
        lock (_lock) return _centralStations.Contains(station) ? "central" : _localStations.Contains(station) ? "local" : "train";
    }

    public void SetTrack(string train, string station, int? track, InstructionSource source)
    {
        InstructionChange? change;
        lock (_lock)
        {
            var prev = _marks.GetValueOrDefault((MTrack, train, station));
            var before = _tracks.TryGetValue((train, station), out var old) ? TrackText(old) : null;
            if (track is { } t) _tracks[(train, station)] = t;
            else _tracks.Remove((train, station));
            Mark(MTrack, train, station, source, track != null);
            change = Change(MTrack, train, station, before, track is { } nt ? TrackText(nt) : null, source, prev);
        }

        if (change != null) Alter([change]);

        Changed?.Invoke($"{source.Label}: {train} {station} 番線 → {(track is { } ct ? TrackText(ct) : "指定解除")}");
    }

    /// <summary>抑止をかける・外す。kind を省くと場内・出発の両方。</summary>
    public void SetHold(string train, string station, bool hold, InstructionSource source, HoldKind kind = HoldKind.Both)
    {
        InstructionChange? change;
        lock (_lock)
        {
            var prev = _marks.GetValueOrDefault((MHold, train, station));
            var cur = _holds.GetValueOrDefault((train, station));
            var before = cur;
            cur = hold ? cur | kind : cur & ~kind;
            if (cur == HoldKind.None) _holds.Remove((train, station));
            else _holds[(train, station)] = cur;
            // 自動の処理（手動進路の取消）が、人の抑止に場内・出発を足すときは、出所を人のままにする（人の指示を自動のものに書きかえない。AutoInstructionRule）
            var keepPerson = hold && source.Kind == InstructionSourceKind.Auto && _marks.GetValueOrDefault((MHold, train, station)) is { Source.ByPerson: true };
            if (!keepPerson) Mark(MHold, train, station, source, cur != HoldKind.None);
            change = Change(MHold, train, station, HoldText(before), HoldText(cur), source, prev);
        }

        if (change != null) Alter([change]);

        Changed?.Invoke($"{source.Label}: {train} {station} {HoldLabel(kind)}{(hold ? "" : "解除")}");
    }

    public void Force(string train, string station, InstructionSource source)
    {
        InstructionChange? change = null;
        lock (_lock)
        {
            _forces.Add((train, station));
            // 開通指示で抑止も外れる（開通指示そのものは記録しないが、外れた抑止は記録する）
            if (_holds.Remove((train, station), out var held))
                change = Change(MHold, train, station, HoldText(held), null, source, _marks.GetValueOrDefault((MHold, train, station)));
            Mark(MForce, train, station, source, true);
            _marks.Remove((MHold, train, station));
        }

        if (change != null) Alter([change]);

        Changed?.Invoke($"{source.Label}: {train} {station} 開通指示");
    }

    // ---- 駅扱い（強制進路） ----

    /// <summary>
    /// 駅扱い: 「本線→1番線」（arrive:1）「1番線→本線」（depart:1）「通過」（through）「入換」（shunt:3）などの進路を、
    /// 連動に問題がなければ（進路に他の列車がいない・他の列車の進路と重ならない）、抑止・待ちを無視して開通させる。
    /// 実際の開通は進路の判断（RouteEngine）が次の周期で行う。
    /// </summary>
    public void RequestManual(string train, string station, string action, string label)
    {
        lock (_lock) _manual[(train, station)] = action;
        Changed?.Invoke($"駅扱い: {train} {station} {label}");
    }

    /// <summary>駅扱いの指示を受け取る（1回だけ）。</summary>
    public string? TakeManual(string train, string station)
    {
        lock (_lock) return _manual.Remove((train, station), out var a) ? a : null;
    }

    public void SetCentral(string station, bool central) => SetMode(station, central ? "central" : "train");

    /// <summary>駅の扱いを切り替える（train / central / local）。</summary>
    public void SetMode(string station, string mode, string head = "集中扱い")
    {
        lock (_lock)
        {
            _centralStations.Remove(station);
            _localStations.Remove(station);
            if (mode == "central") _centralStations.Add(station);
            else if (mode == "local") _localStations.Add(station);
        }

        var label = mode == "central" ? "集中扱い" : mode == "local" ? "駅扱い" : "列車扱い";
        Changed?.Invoke($"{head}: {station} を{label}に切り替え");
    }

    /// <summary>
    /// 列車走行位置（お客様向け）の「運転整理中」の印を付ける列車: 出発順序・走行順・番線・抑止・開通指示・臨時停車などの指示が出ている列車。
    /// </summary>
    public HashSet<string> PassengerAdvisoryTrains()
    {
        lock (_lock)
        {
            var trains = _orders.Values.SelectMany(list => list).ToHashSet(StringComparer.Ordinal);
            foreach (var list in _sectionOrders.Values) trains.UnionWith(list);
            foreach (var key in _tracks.Keys) trains.Add(key.Train);
            foreach (var key in _holds.Keys) trains.Add(key.Train);
            foreach (var key in _openAt.Keys) trains.Add(key.Train);
            foreach (var key in _stops.Keys) trains.Add(key.Train);
            return trains;
        }
    }

    /// <summary>列車ごとの指示（番線・抑止・開通指示・発車時刻・臨時停車など）が1つでも入っている列番。</summary>
    public HashSet<string> InstructedTrains()
    {
        lock (_lock)
            return _tracks.Keys.Concat(_holds.Keys).Concat(_forces).Concat(_openAt.Keys).Concat(_stops.Keys)
                .Select(k => k.Train).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// 手で入れた指示をまとめて取り消す（ロープレ時刻を設定したとき）: 列車ごとの指示（番線・抑止・開通指示・臨時停車など・
    /// 発車時刻・駅扱いの強制進路）と、出発順序・走行順。駅の扱い（列車扱い・集中扱い・駅扱い）と運転モードは残す。
    /// 取り消した数を返す。
    /// </summary>
    public int ResetManual()
    {
        int n;
        bool hadStops;
        List<string> removed;
        List<InstructionChange> cleared;
        lock (_lock)
        {
            removed = DescribeAll();
            cleared = ClearedAll(new InstructionSource(InstructionSourceKind.Dispatcher, "ロープレ時刻の設定で取消"));
            n = ResetManualCore(out hadStops);
            if (hadStops) _stopVersion++;
        }
        if (hadStops) StopsChanged?.Invoke();
        Alter(cleared);
        // ほかで持っている指示（切った接続。RouteEngine がつなぐ）も同じ操作で戻す。ロックの外で呼ぶ
        if (ResetOthers is { } others)
        {
            var more = others();
            n += more.Count;
            removed.AddRange(more);
        }
        // 画面の記録は件数だけ（呼ぶ側）。取り消した中身は、1件1行でファイルにだけ残す
        foreach (var item in removed) Recorded?.Invoke($"集中扱い（ロープレ時刻の設定で取消）: {item}");
        return n;
    }

    /// <summary>
    /// ResetManual で一緒に戻す、ほかで持っている指示（切った接続）。戻したものを1件1行の文で返す（記録と件数に足す）。
    /// </summary>
    public Func<List<string>>? ResetOthers { get; set; }

    /// <summary>_lock の中で: いま入っている指示を、1件ずつ「列番 駅 中身〔出所・時刻〕」の形にする（ResetManual の記録用）。</summary>
    private List<string> DescribeAll()
    {
        var list = new List<string>();
        foreach (var (k, t) in _tracks) list.Add($"{k.Train} {k.Station} 番線 {TrackText(t)}{Who(_marks.GetValueOrDefault((MTrack, k.Train, k.Station)))}");
        foreach (var (k, h) in _holds) list.Add($"{k.Train} {k.Station} {HoldLabel(h)}{Who(_marks.GetValueOrDefault((MHold, k.Train, k.Station)))}");
        foreach (var k in _forces) list.Add($"{k.Train} {k.Station} 開通指示{Who(_marks.GetValueOrDefault((MForce, k.Train, k.Station)))}");
        foreach (var (k, a) in _manual) list.Add($"{k.Train} {k.Station} 駅扱いの強制進路 {a}（まだ扱っていないもの）");
        // 発車時刻は実際の時刻で書く（呼ばれるのはロープレ時刻を設定し直したあとなので、ロープレ時刻にすると読み違える）
        foreach (var (k, at) in _openAt) list.Add($"{k.Train} {k.Station} 発車時刻 実時刻{clock.AtPosition(at).ToLocalTime():HH:mm:ss}{Who(_marks.GetValueOrDefault((MOpenAt, k.Train, k.Station)))}");
        foreach (var (k, s) in _stops) list.Add($"{k.Train} {k.Station} {StopLabel(s)}{Who(_marks.GetValueOrDefault((MStop, k.Train, k.Station)))}");
        foreach (var (k, l) in _orders) list.Add($"{k.Station} {k.Dir.Label()}出発順序 {string.Join(" → ", l)}{Who(_marks.GetValueOrDefault((MOrder, k.Station, k.Dir.ToString())))}");
        foreach (var (k, l) in _sectionOrders) list.Add($"{k.A}〜{k.B} 走行順 {string.Join(" → ", l)}{Who(_marks.GetValueOrDefault((MSection, k.A, k.B)))}");
        return list;
    }

    /// <summary>_lock の中で: いま入っている指示（記録の対象のもの）を、すべて外す変更の形にする（ResetManual の記録用）。</summary>
    private List<InstructionChange> ClearedAll(InstructionSource source)
    {
        var list = new List<InstructionChange>();
        void Add(string what, string a, string b, string? before) =>
            list.Add(new InstructionChange(what, a, b, before, null, source, _marks.GetValueOrDefault((what, a, b))));
        foreach (var (k, t) in _tracks) Add(MTrack, k.Train, k.Station, TrackText(t));
        foreach (var (k, h) in _holds) Add(MHold, k.Train, k.Station, HoldText(h));
        foreach (var (k, at) in _openAt) Add(MOpenAt, k.Train, k.Station, clock.TextAt(clock.AtPosition(at)));
        foreach (var (k, s) in _stops) Add(MStop, k.Train, k.Station, s);
        foreach (var (k, l) in _orders) Add(MOrder, k.Station, k.Dir.ToString(), OrderText(l));
        foreach (var (k, l) in _sectionOrders) Add(MSection, k.A, k.B, OrderText(l));
        return list;
    }

    private static string StopLabel(string? kind) => kind switch { "停車" => "臨時停車", "運転停車" => "臨時停車（運転停車）", "通過" => "臨時通過", "打ち切り" => "打ち切り", _ => "停車・通過を元に戻す" };

    /// <summary>
    /// 列車がその駅を抜けた・その駅で走り終えたので、その駅の指示（番線・抑止・開通指示・駅扱いの強制進路・発車時刻）を消す。
    /// 消さないと、終夜運転で翌日の同じ列番や、同じ列番でやり直した列車に、前の指示が効いてしまう。まだ通っていない駅の指示は残る。
    /// 臨時停車・臨時通過・打ち切りは消さない: 浜園の臨時停車は関わる列車の時刻を変えていて（消すと、走っている列車の時刻が元に戻る）、
    /// 打ち切りはダイヤグラムの計画の線を打ち切った駅で切るのに、走り終えたあとも使う。これらは、指示を外すか、ロープレ時刻の設定で消える。
    /// 消したものがあれば、その中身（「番線 3〔集中扱い・21:03:15〕・出発抑止〔…〕」の形）を返す。なければ null。
    /// 消したときは、出所つきでファイルにも残す（Recorded）。why は消した理由（「駅を抜けた」など）。
    /// </summary>
    public string? ForgetAt(string train, string station, string why)
    {
        var key = (train, station);
        string detail;
        lock (_lock)
        {
            var parts = new List<string>();
            if (_tracks.Remove(key, out var t)) parts.Add($"番線 {TrackText(t)}{Who(_marks.GetValueOrDefault((MTrack, train, station)))}");
            if (_holds.Remove(key, out var h)) parts.Add($"{HoldLabel(h)}{Who(_marks.GetValueOrDefault((MHold, train, station)))}");
            if (_forces.Remove(key)) parts.Add($"開通指示{Who(_marks.GetValueOrDefault((MForce, train, station)))}");
            if (_manual.Remove(key, out var m)) parts.Add($"駅扱いの強制進路 {m}（まだ扱っていないもの）");
            if (_openAt.Remove(key, out var at)) parts.Add($"発車時刻 {clock.TextAt(clock.AtPosition(at))}{Who(_marks.GetValueOrDefault((MOpenAt, train, station)))}");
            foreach (var what in new[] { MTrack, MHold, MForce, MOpenAt }) _marks.Remove((what, train, station));
            if (parts.Count == 0) return null;
            detail = string.Join("・", parts);
        }

        Recorded?.Invoke($"{InstructionSource.PassedCleanup.Label}: {train} {station} の指示を消す（{why}）: {detail}");
        return detail;
    }

    /// <summary>ResetManual の中身（_lock の中で）。臨時停車などの指示があったかを hadStops に返す。</summary>
    private int ResetManualCore(out bool hadStops)
    {
        var n = _tracks.Count + _holds.Count + _forces.Count + _manual.Count + _openAt.Count + _stops.Count
            + _orders.Count + _sectionOrders.Count;
        hadStops = _stops.Count > 0;
        _tracks.Clear();
        _holds.Clear();
        _forces.Clear();
        _manual.Clear();
        _openAt.Clear();
        _stops.Clear();
        if (_cuts.Count > 0) { _cuts.Clear(); CutVersion++; }
        // 順序は消したうえで更新時刻を進める（同期で古い順序から書き戻されないように）
        foreach (var k in _orders.Keys.ToList()) _orderStamps[k] = ++_stamp;
        foreach (var k in _sectionOrders.Keys.ToList()) _sectionStamps[k] = ++_stamp;
        _orders.Clear();
        _sectionOrders.Clear();
        _marks.Clear();
        return n;
    }

}

/// <summary>
/// 指示の変更1件（CentralControl.Altered）。What は種類（track 番線・hold 抑止・stop 臨時停車など・openAt 発車時刻・order 出発順序・section 走行順）。
/// A・B は、列車ごとの指示なら（列番, 駅ID）、出発順序なら（駅ID, 向き Up/Down）、走行順なら（駅ID, 駅ID）。
/// Before・After は変える前・後の値（画面に出す形の文字。番線 "3"、抑止 "場内抑止"、臨時停車など "停車"・"通過"・"打ち切り"、
/// 発車時刻 "21:03:15"（ロープレ時刻）、順序 "1201 → 1203"）。null は指示なし。Prev は変える前の指示の出所（なければ null）。
/// </summary>
public sealed record InstructionChange(string What, string A, string B, string? Before, string? After, InstructionSource Source, InstructionMark? Prev);
