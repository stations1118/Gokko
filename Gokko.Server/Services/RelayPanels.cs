using System.Text.Json;
using Gokko.Common;
using System.Text.Json.Serialization;

namespace Gokko.Server.Services;

// 信号制御盤（relaypanel.html）。盤の状態はサーバーだけが持ち、開いている全員に同じ状態を配る。
// 駅のデータは wwwroot/relaypanel/stations/<駅ID>.json（画面の絵の位置と、連動のデータを1つのファイルに書く）。
// 盤で進路が開通している間、その進路を在線共有の全員のゲームに設定する（RouteEngine.OtherRoutes に混ぜて送る。列車が進路に入ったら外す）。
// 現示時素（clearTime）のある進路は、先に送って時素の間は信号を停止に押さえる（RouteEngine.ClearTimeStopSignals）。
//  ・発点てこを倒し、着点ボタンを押すと、その間の進路を構成する。進路は発点てこを戻したときだけ解ける
//  ・総括制御: 第一場内のてこを倒して番線の着点を押すと、第二場内もいっしょに開通する（進路の through）。第二場内は、第一場内のてこを戻しても
//    開通と現示を保つ。列車が入ると、ふつうの進路と同じく通り終わった区分から解ける。第二場内のてこを倒して戻しても解ける
//  ・進路てこ式（藤江など。着点ボタンがない駅）: 進路の dest を書かない。てこを倒すだけで、その向きの進路を構成する（12 を R で 12R、L で 12L）
//  ・接近区間に列車がいるときに戻すと、時素（進路の approachTime 秒）が過ぎてから解ける（一度も進行にしていない進路は、すぐ解ける）。時素の間に列車が進路に入ったら進路区分鎖錠に移る
//  ・進路区分鎖錠: 列車が進路に入ってから戻すと、列車が通り終わった区分から解ける。列車がいる区分と、その先の区分は鎖錠したまま
//    列車が入ったあとに戻したてこ（着点ボタン式）を倒し直しても、前の進路は生き返らない。着点ボタンを押した次の進路が、要る回路と転てつ器が解けしだい開通する
//  ・誘導てこ（進路の callOn）: 倒すと（dest のある進路は、続けて着点ボタンを押すと）、入換信号機（進路の gameName）をゲームに開通させる。着点の番線の在線だけを
//    無視し（着点が番線でない進路は ignoreTrack を false にして、何も無視しない）、転てつ器の向き・競合する進路・ほかの回路の在線は、ふつうの進路と同じに確かめる。はじめはキャップをかぶせておく
//  ・保留鎖錠は入れない
//  ・一斉停止: 全部の信号が停止になる。進路は残る

public sealed class RelayStationData
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>ゲームの連動装置の名前（Interlockings.json の interlock。例: 津崎連動装置）。ゲームに進路を送るのに使う。</summary>
    public string Interlock { get; set; } = "";
    public int ApproachTime { get; set; } = 30;
    /// <summary>操作画面。"" = 信号制御盤（relaypanel.html）、"denshirendo" = 電子連動装置（denshirendo.html。データは wwwroot/denshirendo/stations）。</summary>
    public string Screen { get; set; } = "";
    /// <summary>列車が進路に入ったら、発点のてこを自動で定位に戻す（電子連動装置。進路は通り終わった区分から解け、列車が通り抜けても進路を取り直さない）。</summary>
    public bool AutoCancel { get; set; }
    public List<RelayArea> Areas { get; set; } = new();
    public List<RelayDirection> Directions { get; set; } = new();
    public List<RelayPoint> Points { get; set; } = new();
    public List<RelayLever> SignalLevers { get; set; } = new();
    public List<RelayDest> DestButtons { get; set; } = new();
    public List<RelayRoute> Routes { get; set; } = new();
    public List<RelayBell> ApproachBells { get; set; } = new();
    public List<RelayTimer> Timers { get; set; } = new();
    public List<RelayTrackLamp> TrackLamps { get; set; } = new();   // ラインライト。回路だけ読む（在線を受け取る回路に入れる）
    public JsonElement? ReleaseKey { get; set; }
    public JsonElement? AllStop { get; set; }
}

public sealed class RelayArea { public string Id { get; set; } = ""; }
public sealed class RelayTrackLamp { public string C { get; set; } = ""; }
/// <summary>単線の方向てこ。倒した向きに区間が開く: L = 下り、R = 上り（盤の左が下り方、右が上り方。全駅共通）。
/// 当駅から隣の駅へ出す向きは outSide（駅の左の区間は L、右の区間は R）。
/// area の駅扱いてこが R（駅扱）のときだけ効き、out の進路は出す向き、in の進路は受ける向きでないと開通しない。集中（N）のときは CTC が決めるので、倒しても効き目がない。
/// 駅間の回路（circuits）に列車がいるときと、out・in の進路があるときは、向きを変えられない。</summary>
public sealed class RelayDirection
{
    public string N { get; set; } = "";
    public string? Area { get; set; }
    public List<string> Circuits { get; set; } = new();
    public List<string> Out { get; set; } = new();
    public List<string> In { get; set; } = new();
    /// <summary>単線区間（RouteRules.json の singleTrackSections の駅ID 2つ）。</summary>
    public List<string> Section { get; set; } = new();
    /// <summary>当駅から隣の駅へ出すときの、てこの向き（L か R）。受けるときは反対。</summary>
    public string OutSide { get; set; } = "R";
    public string InSide => OutSide == "R" ? "L" : "R";
    public (string, string) Key => (Section.ElementAtOrDefault(0) ?? "", Section.ElementAtOrDefault(1) ?? "");
    public Dir DirOf(string lever) => lever == "L" ? Dir.Down : Dir.Up;
    public string LeverOf(Dir d) => d == Dir.Down ? "L" : "R";
}
/// <summary>転てつ器。circuit は てっ査の回路。2動の転てつ器などで回路が2つ以上あるときは circuits に並べる。</summary>
public sealed class RelayPoint
{
    public string N { get; set; } = "";
    public string Circuit { get; set; } = "";
    public List<string> Circuits { get; set; } = new();
    public IEnumerable<string> All => Circuits.Count > 0 ? Circuits : new[] { Circuit };
}
public sealed class RelayLever { public string N { get; set; } = ""; public string Kind { get; set; } = ""; public string Side { get; set; } = "R"; public string? Area { get; set; } }
public sealed class RelayDest { public string Id { get; set; } = ""; public string? Area { get; set; } }
/// <summary>接近ボタン。circuits に列車が入ると鳴る。when は「ほかの駅の進路（"連動装置/進路"）がゲームで開通しているときだけ見る回路」
/// （例: 江ノ原信号場で大道寺へ向かう進路が出ているときだけ、江ノ原の回路で鳴らす。車庫へ入る列車では鳴らさない）。</summary>
public sealed class RelayBell
{
    public string Id { get; set; } = "";
    public List<string> Circuits { get; set; } = new();
    public List<RelayBellIf> When { get; set; } = new();
}
public sealed class RelayBellIf
{
    public List<string> Routes { get; set; } = new();
    public List<string> Circuits { get; set; } = new();
    /// <summary>鳴り始めには使わず、鳴ったあと列車がここにいる間も接近中とみなす回路（隣の駅を出て駅間へ入るまで。鳴り直しを防ぐ）。</summary>
    public List<string> Keep { get; set; } = new();
}
public sealed class RelayTimer { public int Sec { get; set; } }

/// <summary>
/// 接近区間の条件。circuits の回路は、書いてある条件が全部そろっているときだけ接近区間になる（approach にも書いてある回路も同じ。
/// 1つの回路を複数の条件に書いたら、どれか1つがそろえばよい）。条件がないと、駅を出ていった列車やほかの番線の列車でも、
/// 戻したてこが時素の間解けない。
/// </summary>
public sealed class RelayApproachIf
{
    public List<string> Circuits { get; set; } = new();
    /// <summary>この駅の進路が全部、開通していること（てこを戻しても、時素で解けるまでは開通とみなす）。</summary>
    public List<string> Signals { get; set; } = new();
    /// <summary>転てつ器が全部この向きであること。</summary>
    public Dictionary<string, string> Points { get; set; } = new();
    /// <summary>単線区間の向き。方向てこの番号と L・R（例: 1R）。</summary>
    public string? Dir { get; set; }
    /// <summary>この回路にも列車がいること。</summary>
    public string? Occ { get; set; }
    /// <summary>隣の駅の進路のどれかが開通していること（連動装置の名前/進路の名前）。</summary>
    public List<string> Other { get; set; } = new();
    /// <summary>隣の駅の転てつ器が全部この向きであること（駅ID_番号 → N・R）。</summary>
    public Dictionary<string, string> OtherPoints { get; set; } = new();
}

/// <summary>盤に渡す列車1本の在線: いまいる回路と、少し前（60秒以内）からいままでに踏んだ回路。Id は接続ID、Number は列番（誘導の進路が、番線にいた列車と入ってきた列車を見分ける）。</summary>
public sealed record RelayTrain(HashSet<string> Occ, HashSet<string> Touched, string Id = "", string Number = "");

public sealed class RelayRoute
{
    public string Name { get; set; } = "";
    public string Lever { get; set; } = "";
    public string Side { get; set; } = "R";
    /// <summary>ゲームの進路の名前（Interlockings.json）。書かなければ name と同じ。誘導の進路だけに書く（11LZ は入換 27L を開通させる）。</summary>
    public string? GameName { get; set; }
    [JsonIgnore] public string Game => GameName ?? Name;
    /// <summary>誘導の進路: 着点の番線に列車がいても開通する。</summary>
    public bool CallOn { get; set; }
    /// <summary>誘導の進路で、着点の在線を無視するか。着点が番線でない進路（着点 LC・LD は転てつ器の回路）は false。</summary>
    public bool IgnoreTrack { get; set; } = true;
    /// <summary>誘導の進路が在線を無視する回路（着点の番線）。誘導でない進路と、着点が番線でない進路は null。</summary>
    [JsonIgnore] public string? CallOnTrack => CallOn && IgnoreTrack ? Circuits.LastOrDefault(c => !Overrun.Contains(c)) : null;
    /// <summary>着点ボタン。書かない進路は進路てこ式で、てこを倒すだけで構成する。</summary>
    public string? Dest { get; set; }
    [JsonIgnore] public bool ByLever => string.IsNullOrEmpty(Dest);
    /// <summary>
    /// この進路を選ぶ、ほかの着点ボタン（取り違えの救済）。新野崎の 25LD は、場内の着点 SD を押しても 25LD（＋ゲームの 22L）を取る。
    /// 場内の進路を取る癖で SD を押すと、着点がないまま 25 のてこだけが倒れて、22L が取れずに詰むため
    /// </summary>
    public List<string> DestAlso { get; set; } = new();
    public bool HasDest(string id) => Dest == id || DestAlso.Contains(id);
    /// <summary>総括制御: 着点 → いっしょに開通させる進路（例: 1RA の {"1": "2R"}。1 のてこを倒して着点 1 を押すと、1RA と 2R）。</summary>
    public Dictionary<string, string> Through { get; set; } = new();
    /// <summary>
    /// ゲームでは2つの進路に分かれている進路: 盤のこの進路が開いたら、ここに書いたゲームの進路もいっしょに、先に送る
    /// （新野崎 25LC: ゲームは 25LC（5番→34T）と 21L（34T→3番）に分かれていて、25LC だけでは 21L が上がらず、列車が手前で止まる）。
    /// </summary>
    public List<string> GameWith { get; set; } = new();
    /// <summary>過走余裕の回路（着点の先）。鎖錠はするが、ラインライトは点けない。</summary>
    public List<string> Overrun { get; set; } = new();
    public Dictionary<string, string> Points { get; set; } = new();
    /// <summary>
    /// 進路の回路（鎖錠の区分）に入っていないが、着点より手前にあって、列車が通り過ぎる転てつ器（渡り線の反対側の端など。館浜 5LD の 21、駒野 9LC の 50）。
    /// 書いておくと、てこを戻していて、列車が着点の区分だけになれば解ける。書かなければ、進路が全部解けるまで鎖錠する。
    /// 着点の先の過走余裕にある転てつ器は書かない（列車が止まりきるまで動かせないので）
    /// </summary>
    public List<string> BehindPoints { get; set; } = new();
    public List<string> Circuits { get; set; } = new();
    /// <summary>
    /// 列車が実際に通る回路の順（ラインライトと在線位置の画面の線に使う）。書かなければ circuits と同じ。
    /// 列車は通るのに circuits（鎖錠の回路）に入っていない回路がある進路だけに書く（駒野の 1RD5・1RD6 は 43ロT を通る）。鎖錠には使わない
    /// </summary>
    public List<string> Path { get; set; } = new();
    /// <summary>接近区間の回路（列車が進む順）。approachIf にも書いた回路は、その条件がそろっているときだけ接近区間になる。</summary>
    public List<string> Approach { get; set; } = new();
    public int? ApproachTime { get; set; }
    /// <summary>現示時素（秒）。進路ができてから、この秒数たってから信号を進行にする（踏切の警報時分のため）。</summary>
    public int? ClearTime { get; set; }
    public List<string> Stops { get; set; } = new();
    /// <summary>出発信号機の進路（ゲームに送るとき、列選に列車の種別を出す）。</summary>
    public bool Departure { get; set; }
    /// <summary>進路区分鎖錠の区分（列車が進む順）。書かなければ回路1つずつ。</summary>
    public List<List<string>>? LockGroups { get; set; }
    /// <summary>区分ごとの時間解錠（秒、0 = なし）。列車がその区分に入ってからこの秒数たつと、まだ在線していても解ける（{1RAT if 30秒} など）。</summary>
    public List<int>? GroupTimes { get; set; }
    /// <summary>接近区間の条件（{68T 74T if(1RB)} など）。</summary>
    public List<RelayApproachIf> ApproachIf { get; set; } = new();

    [JsonIgnore] public List<List<string>> Groups { get; set; } = new();

    /// <summary>
    /// 線を引く回路（過走余裕を除く）と、その回路が消えてよくなる鎖錠の区分の番号。区分に入っている回路は、その区分（Own = true）。
    /// 区分に入っていない回路（出発の進路の着点 XT・TST など）は、手前にある最後の区分（なければ -1）で、その先の区分に列車が進むまで消さない
    /// </summary>
    [JsonIgnore] public List<(string Circuit, int Group, bool Own)> Lamps { get; private set; } = new();

    public void BuildLamps()
    {
        Lamps = new();
        var at = -1;
        foreach (var c in (Path.Count > 0 ? Path : Circuits).Where(c => !Overrun.Contains(c)))
        {
            var g = Groups.FindIndex(x => x.Contains(c));
            if (g >= 0) at = Math.Max(at, g);
            Lamps.Add((c, g >= 0 ? g : at, g >= 0));
        }
    }
}

/// <summary>
/// 単線区間の出発の取り合い（盤どうし）。区間へ出る出発進路を盤で開通させるとき、その区間をその向きで押さえる。
/// 先に押さえた盤がある間は、反対向きの出発進路は開通しない（両方の駅を盤で扱い、方向てこを自動のままにしても、単線区間で向かい合わない）。
/// 自分の出発進路がなくなったら放す。駅どうしのロックをまたがないよう、これだけで1つのロックを持つ。
/// </summary>
public sealed class SectionClaims
{
    private readonly object _lock = new();
    private readonly Dictionary<(string, string), (Dir Dir, string Owner)> _claims = new();

    public static (string, string) Norm((string, string) k) => string.CompareOrdinal(k.Item1, k.Item2) <= 0 ? k : (k.Item2, k.Item1);

    /// <summary>ほかの盤が反対向きで押さえていないか。</summary>
    public bool Free((string, string) key, Dir dir, string owner)
    {
        lock (_lock) return !_claims.TryGetValue(Norm(key), out var c) || c.Owner == owner || c.Dir == dir;
    }

    /// <summary>押さえる。ほかの盤が反対向きで押さえていれば false。</summary>
    public bool TryClaim((string, string) key, Dir dir, string owner)
    {
        lock (_lock)
        {
            var k = Norm(key);
            if (_claims.TryGetValue(k, out var c) && c.Owner != owner && c.Dir != dir) return false;
            if (!_claims.ContainsKey(k) || c.Owner == owner) _claims[k] = (dir, owner);
            return true;
        }
    }

    public void Release((string, string) key, string owner)
    {
        lock (_lock) { var k = Norm(key); if (_claims.TryGetValue(k, out var c) && c.Owner == owner) _claims.Remove(k); }
    }
}

/// <summary>1駅の盤。操作と時間の経過で状態が変わったら <see cref="Changed"/> を起こす。</summary>
public sealed class RelayStation
{
    /// <summary>転てつ器の転換にかかる時間。電気転てつ機の目安で 4 秒（ユーザーの指示があれば変える）。</summary>
    public const int PointTimeMs = 4000;
    private const int MaxEvents = 64;

    private sealed class SetRoute
    {
        public bool Entered;
        public bool Cleared;           // 進路ができてから（通り抜けて元に戻ってから）、信号を進行にしてよい状態（Ready）に一度でもなった
        public bool[] WasOcc = [];
        public bool[] Passed = [];
        public long? ReleaseUntil;
        public int ReleaseSec;
        public long GoAfter;   // 現示時素: この時刻を過ぎてから進行にする（ゲームで開通を確かめたら、そこから数え直す）
        public bool Seen;      // ゲームで開通したのを確かめた（現示時素をそこから数えた）
        public long[] OccSince = [];   // 区分に列車が入った時刻（時間解錠に使う。0 = まだ）
        public bool Spent;             // 列車が入ったあとにてこを戻した進路（進路てこ式は、解けた区分があるとき）。てこを倒し直しても生き返らず、通り終わった区分から解けるのを待つだけ
        public bool Hold;              // 総括制御で開通させた進路: てこが定位でも、列車が入るまで保つ
        public HashSet<string> Before = [];   // 誘導の進路: 開通させたときに着点の番線にいた列車（接続ID と列番）。この列車の在線では、進路に入ったとみなさない
        public bool BeforeUnknown;            // 同じく、どの列車のものか分からない在線があった
    }

    // 接近ボタンの直接の回路（circuits）。単線区間の回路なら、当駅へ向かう向きの列車のときだけ数える。
    // 当駅から出ていく列車（出発進路の先の区間）が接近として鳴らさないように。区間の向きが分からないときは向きを問わない
    private bool BellDirectOcc(RelayBell b)
    {
        if (!b.Circuits.Any(_occ.Contains)) return false;
        foreach (var d in Data.Directions)
        {
            if (d.Section.Count != 2 || !b.Circuits.Any(d.Circuits.Contains)) continue;
            if (_sectionDir(d.Key) is { } a && a != d.DirOf(d.InSide)) return false;
        }
        return true;
    }

    private sealed class Bell { public bool WasOcc, Ringing, Acked, Direct; public bool[] When = [], In = []; }

    private readonly object _lock = new();
    private readonly Dictionary<string, RelayRoute> _routes;
    private readonly Dictionary<string, List<string>> _pointCircuit;
    private readonly HashSet<string> _known;

    private readonly Dictionary<string, string> _sig = new();       // 発点てこ N / L / R
    private readonly Dictionary<string, long> _revAt = new();       // 発点てこを倒した時刻
    private readonly Dictionary<string, string> _request = new();   // 着点まで選んで待っている進路（てこ → 進路）
    private readonly Dictionary<string, string> _through = new();   // 総括制御で待っている進路（進路 → 元の進路のてこ）
    private readonly Dictionary<string, string> _ptLever = new();   // 転てつ器てこ N / A（自動）/ R
    private readonly Dictionary<string, string> _point = new();     // 転てつ器の向き N / R
    private readonly Dictionary<string, (string Target, long Until)> _moving = new();
    private readonly HashSet<string> _testOcc = new();
    private HashSet<string> _gameOcc = new();
    private readonly HashSet<string> _occ = new();
    private readonly Dictionary<string, SetRoute> _set = new();
    private readonly Dictionary<string, string> _area = new();      // 集中／駅扱の切換てこ N（集中）/ R（駅扱）
    private bool _keyIn;
    private string _keyPos = "N";
    private string? _keyBy;
    private string _allStop = "N";
    private readonly Dictionary<string, string> _dir = new();       // 方向てこの位置 L（下り）/ R（上り）。てこはいつでも倒せる
    private readonly Dictionary<string, string> _dirSet = new();    // 方向てこで決まっている向き。駅間に列車がいる・その方向の進路があるうちは、てこを倒しても変わらない
    private readonly Dictionary<string, Bell> _bells = new();

    private readonly List<(long Seq, string Type, string Id)> _events = new();
    private long _seq;
    private long _version;
    private string _lastJson = "";
    private int _viewers;    // いま状態を受け取っている画面（/events）の数。0 の間は状態の JSON を作らない
    private bool _stale;     // 見ている人がいなくて、状態の JSON を作らずにおいた（次に読むときに作る）
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public RelayStationData Data { get; }
    public string DataJson { get; }

    private readonly Func<bool> _adminLocal;
    private readonly Action<bool> _keyChanged;
    private readonly Func<(string, string), Dir?> _sectionDir;
    private readonly Action<string> _note;

    /// <param name="adminLocal">管理画面でこの駅が「駅扱い」になっているか</param>
    private readonly SectionClaims _claims;

    public RelayStation(RelayStationData data, string dataJson, Func<bool> adminLocal, Action<bool>? keyChanged = null, Func<(string, string), Dir?>? sectionDir = null, Action<string>? note = null, SectionClaims? claims = null,
        Func<string, string>? indicatorOf = null, Func<bool>? graduateAllowed = null, Action<bool>? graduateChanged = null, Func<long>? clock = null,
        Func<string, IReadOnlySet<string>>? opposing = null, Func<string, IEnumerable<string>>? paired = null)
    {
        _paired = paired ?? (_ => []);
        _opposing = opposing ?? (_ => new HashSet<string>());
        _clock = clock ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _indicatorOf = indicatorOf ?? (_ => "");
        _graduateAllowed = graduateAllowed ?? (() => false);
        _graduateChanged = graduateChanged ?? (_ => { });
        _claims = claims ?? new SectionClaims();
        _note = note ?? (_ => { });
        _adminLocal = adminLocal;
        _sectionDir = sectionDir ?? (_ => null);
        _keyChanged = keyChanged ?? (_ => { });
        Data = data;
        DataJson = dataJson;
        foreach (var r in data.Routes)
            // 鎖錠の区分は、書いていなければ回路ごと。過走余裕（overrun）の回路は列車が入らないので区分にしない
            // （入れると、その区分がいつまでも解けず、進路が残る。新野崎の 25LC は着点 SC の先の 4LT が過走余裕）
            r.Groups = r.LockGroups is { Count: > 0 } g ? g : r.Circuits.Except(r.Overrun).Select(c => new List<string> { c }).ToList();
        foreach (var r in data.Routes) r.BuildLamps();
        _routes = data.Routes.ToDictionary(r => r.Name);
        _pointCircuit = data.Points.ToDictionary(p => p.N, p => p.All.ToList());
        _known = data.Routes.SelectMany(r => r.Circuits.Concat(r.Approach).Concat(r.ApproachIf.SelectMany(a => a.Circuits))).Concat(data.Points.SelectMany(p => p.All))
            .Concat(data.ApproachBells.SelectMany(b => b.Circuits.Concat(b.When.SelectMany(w => w.Circuits.Concat(w.Keep)))))
            // ラインライトだけある回路（館浜の上り6T など、進路にも接近区間にも入らない駅の外の回路）も、在線を赤く点けるので受け取る
            .Concat(data.TrackLamps.Select(l => l.C)).ToHashSet();
        foreach (var l in data.SignalLevers)
        {
            _sig[l.N] = "N";
            if (l.Kind == "callOn") _caps.Add("s:" + l.N);   // 誘導てこは、誤操作防止のキャップをかぶせた状態から始める
        }
        foreach (var p in data.Points) { _ptLever[p.N] = "A"; _point[p.N] = "N"; }
        foreach (var a in data.Areas) _area[a.Id] = "N";
        foreach (var d in data.Directions) _dir[d.N] = _dirSet[d.N] = d.InSide;   // 初めは受ける向き
        foreach (var b in data.ApproachBells) _bells[b.Id] = new Bell { When = new bool[b.When.Count], In = new bool[b.When.Count] };
        lock (_lock) Update(Now());
    }

    private readonly Func<long> _clock;   // 時計（ミリ秒）。試験（Gokko.Tests の RelayCheck）は、自分で進める時計を渡す
    private long Now() => _clock();

    /// <summary>状態が変わったときに終わる Task（待つ前に取ってから状態を読む）。</summary>
    public Task Changed { get { lock (_lock) return _changed.Task; } }

    // ---- 連動 ----

    /// <summary>進路のてこが戻っているか。戻して通り終わりを待っている進路（Spent）は、てこを倒し直しても戻ったまま（倒し直したてこは、次の進路のもの）。</summary>
    private bool Back(RelayRoute r) => _set.TryGetValue(r.Name, out var s) && s.Spent || _sig.GetValueOrDefault(r.Lever, "N") != r.Side && s?.Hold != true;
    private bool GroupLive(RelayRoute r, SetRoute s, int i) => !(s.Entered && Back(r) && (s.Passed[i] || TimedOut(r, s, i)));

    // 着点の区分（最後の区分）は、時素の書いていない進路でも、列車が入って DestReleaseSec たてば解ける（てこを戻していれば）。
    // 列車が着点に止まったままだと進路が残り、向かいの進路（引上線から戻す進路など）が取れなくなる
    // （新野崎で 23R の引上線 23RT に列車を入れたら、23R が残り、戻す 25LC・25LD や 8R が取れなくなった）。
    // 着点に列車がいる間は、そこへ入る進路はどれも在線で取れないので、解いても列車の上に進路はできない
    private const int DestReleaseSec = 30;

    private bool TimedOut(RelayRoute r, SetRoute s, int i)
    {
        var t = r.GroupTimes is { } g && i < g.Count ? g[i] : i == r.Groups.Count - 1 ? DestReleaseSec : 0;
        return t > 0 && s.OccSince[i] > 0 && _now >= s.OccSince[i] + t * 1000L;
    }

    // 接近区間に列車がいるか（条件つきの回路は、条件がそろっているときだけ）
    private bool TrainNear(RelayRoute r) =>
        r.Approach.Any(c => _occ.Contains(c) && !r.ApproachIf.Any(a => a.Circuits.Contains(c)))
        || r.ApproachIf.Any(a => a.Circuits.Any(_occ.Contains) && Holds(a));

    private bool Holds(RelayApproachIf a) =>
        // 手前の進路は、てこを戻しても、時素で解けるまでは条件に入れる（止まりきれない列車が来るかもしれない間に、この進路だけ先に解けないように）
        a.Signals.All(n => _set.TryGetValue(n, out var s) ? !Back(_routes[n]) || !s.Entered : AutoOpen(_routes[n]))
        && a.Points.All(p => _point[p.Key] == p.Value && !_moving.ContainsKey(p.Key))
        && (a.Dir == null || SectionToward(a.Dir))
        && (a.Occ == null || _occ.Contains(a.Occ))
        // 隣の駅の進路や転てつ器の向きが分からない（渡されていない・転換中）ときは、そろっているとみなす（長く鎖錠する側）
        && (a.Other.Count == 0 || _neighborOpen == null || a.Other.Any(_neighborOpen.Contains))
        && a.OtherPoints.All(p => _neighborPoints?.GetValueOrDefault(p.Key, p.Value) != Opposite(p.Value));

    private static string Opposite(string pos) => pos == "N" ? "R" : "N";

    // 単線区間が、この方向てこの向き（番号＋L・R）か。区間の向きが分からないときは、その向きとみなす（長く鎖錠する側）
    private bool SectionToward(string lever)
    {
        var d = Data.Directions.First(x => x.N == lever[..^1]);
        return _sectionDir(d.Key) is { } a ? d.LeverOf(a) == lever[^1..] : d.Section.Count == 2 || _dirSet[d.N] == lever[^1..];
    }

    private HashSet<string>? _neighborOpen;   // 全駅の、開通している進路（連動装置の名前/進路の名前）。接近区間の条件に使う
    private IReadOnlyDictionary<string, string>? _neighborPoints;   // 全駅の転てつ器の向き（駅ID_番号 → N・R）。同じく条件に使う

    private IEnumerable<string> LiveCircuits(RelayRoute r, SetRoute s)
    {
        for (var i = 0; i < r.Groups.Count; i++)
            if (GroupLive(r, s, i)) foreach (var c in r.Groups[i]) yield return c;
    }

    // ---- ラインライトの白・在線位置の画面の緑（開通の表示） ----
    // 条件は TID の自動の進路の緑と同じ: ゲームの進路の一覧に出ている（開通を確かめた）進路の、列車がまだ通り終わっていない回路。
    // 盤で取った進路も、ゲームの一覧に出るまでは白くしない。盤で取っていない自動の進路（集中のときにサーバーが取った進路）も白くする
    // （2026-11-19 ユーザーの決まり）。過走余裕の回路は白くしない

    private readonly Dictionary<string, int> _autoFrom = new(); // 自動の進路 → 列車が入った区分（入る前は -1、通り抜けたら int.MaxValue）

    /// <summary>
    /// 線を白く（在線位置の画面では緑に）する回路。鎖錠している区分（LiveCircuits）に、区分に入っていない回路を足す。
    /// 鎖錠の区分だけで決めると、列車が入ったとたんに着点の回路が消える（大道寺の 6L は TST、7R は XT、藤江の 13R は 15LT）
    /// </summary>
    private IEnumerable<string> LampCircuits(RelayRoute r, SetRoute s)
    {
        foreach (var (c, g, own) in r.Lamps)
        {
            if (!s.Entered || !Back(r)) yield return c;
            else if (own ? GroupLive(r, s, g) : _occ.Contains(c) || !s.WasOcc.Skip(g + 1).Any(x => x)) yield return c;
        }
    }

    /// <summary>
    /// 盤で取っていない進路が開通しているか（白い灯・信号表示灯）。サーバーが持っている進路のうち、開通を確かめたもの（在線位置の画面の緑と同じ一覧）。
    /// だれかのゲームの一覧に載っているだけでは点けない: 取り消した進路も、列車が接近区間にいる参加者のゲームには残ることがあり、灯が消えなくなる
    /// </summary>
    private bool AutoOpen(RelayRoute r) => !r.CallOn && !ByCallOn(r) && (_autoOpen?.Contains(r.Name) ?? InGame(r));

    /// <summary>この入換の進路を、盤の誘導てこが開通させている（ゲームの一覧にあっても、自動の進路ではない）。</summary>
    private bool ByCallOn(RelayRoute r) => !r.CallOn && _set.Keys.Any(n => _routes[n].CallOn && _routes[n].Game == r.Name);

    private bool InGame(RelayRoute r) => Data.Interlock.Length > 0 && _otherRoutes.Contains($"{Data.Interlock}/{r.Game}");

    /// <summary>自動の進路の、列車がどこまで進んだか（Update のたびに）。ゲームの一覧から消えたら忘れる。</summary>
    private HashSet<string> _enteredBefore = new(); // 前の Update で、列車が入っていた盤の進路
    private void TrackAutoRoutes()
    {
        foreach (var r in Data.Routes)
        {
            if (_set.ContainsKey(r.Name) || !InGame(r) && !AutoOpen(r)) { _autoFrom.Remove(r.Name); continue; }
            var at = r.Groups.FindIndex(g => g.Any(_occ.Contains));
            // 列車が入ったあとに盤で解いた進路が、まだゲームの一覧に残っているとき: 通り終わった所を白く点け直さない
            if (!_autoFrom.ContainsKey(r.Name) && _enteredBefore.Contains(r.Name)) _autoFrom[r.Name] = at >= 0 ? at : int.MaxValue;
            var prev = _autoFrom.GetValueOrDefault(r.Name, -1);
            _autoFrom[r.Name] = at >= 0 ? Math.Max(prev == int.MaxValue ? at : prev, at) : prev >= 0 ? int.MaxValue : prev;
        }
        _enteredBefore = _set.Where(kv => kv.Value.Entered).Select(kv => kv.Key).ToHashSet();
    }

    /// <summary>
    /// ゲームの進路の一覧に残っている前の進路（盤で取っていない自動の進路）が、転てつ器 p を別の向き（need でない向き）で使っているか。
    /// 列車がその転てつ器の区分を通り終わるまで（TrackAutoRoutes の _autoFrom）は使っているとみなす
    /// </summary>
    private bool HeldByGameRoute(string p, string need)
    {
        foreach (var o in Data.Routes)
        {
            if (_set.ContainsKey(o.Name) || !InGame(o) || !o.Points.TryGetValue(p, out var w) || w == need) continue;
            var from = _autoFrom.GetValueOrDefault(o.Name, -1);
            if (from == int.MaxValue) continue;
            var gi = o.Groups.FindIndex(g => g.Any(_pointCircuit[p].Contains));
            if (gi < 0 || gi >= from) return true;
        }
        return false;
    }

    /// <summary>
    /// 信号表示灯を点ける進路: ゲームで開通していて（一覧に出ていて）、信号が開いているもの。
    /// 盤の進路は現示時素がたってから（Go）、自動の進路はサーバーが停止に押さえている間（現示時素・踏切防護）を除く。
    /// ラインライトは進路ができた時点（LitCircuits）、信号灯は信号が開いた時点（2026-11-19 ユーザーの決まり）
    /// </summary>
    private IEnumerable<string> GoRoutes()
    {
        foreach (var r in Data.Routes)
        {
            // 盤で取った進路は、サーバーが持つ進路。ゲームの一覧に載るのを待たずに、盤の判断で進行にする
            // （対象の列車がいないとゲームは一覧に載せないので。2026-11-27 ユーザーの決まり。載らないまま列車が近づいたら NotInGame）
            if (_set.ContainsKey(r.Name)) { if (Go(r)) yield return r.Name; continue; }
            if (Data.Interlock.Length > 0 && !AutoOpen(r)) continue;
            if (_autoHeld.Contains(r.Name) || _allStop != "N" || r.Points.Keys.Any(_moving.ContainsKey) || r.Circuits.Any(_occ.Contains)) continue;
            if (_autoFrom.GetValueOrDefault(r.Name, -1) >= 0) continue;   // 列車が入ったあと
            // 転てつ器が進路の向きにないものは点けない。ゲームの一覧には、まだ開通していない進路も載る
            // （津崎で盤が 4R を取っている間、ゲームに 5R が載ると、23 が反位のままでも 5R の表示灯が点いた）
            if (r.Points.Any(p => _point.GetValueOrDefault(p.Key) != p.Value)) continue;
            yield return r.Name;
        }
    }

    private IEnumerable<string> LitCircuits() => LitRoutes().SelectMany(x => x.Circuits);

    /// <summary>
    /// ラインライトを白く点ける進路と、その回路。盤は、この進路の転てつ器の向き（進路の points）で、回路のどちら側の灯を点けるか決める。
    /// 盤の転てつ器の向きは、ゲームの一覧のほかの進路や列車からの推しで、進路と食い違ったまま残ることがある（新野崎で 23R・9R が分岐側に点いた）
    /// </summary>
    private IEnumerable<(string Route, List<string> Circuits)> LitRoutes()
    {
        foreach (var r in Data.Routes)
        {
            // 盤で取った進路はゲームの一覧を待たない。自動の進路は、ゲームの一覧に出てから。転てつ器の転換中は、まだ点けない
            // （通り終わりを待っている進路の転てつ器が動くのは、その区分が解けて次の進路が転換させるとき。残りの区分の灯は消さない）
            var taken = _set.TryGetValue(r.Name, out var s);
            if (!taken && !AutoOpen(r) || s?.Spent != true && r.Points.Keys.Any(_moving.ContainsKey)) continue;
            IEnumerable<string> cs;
            if (s != null) cs = LampCircuits(r, s);
            else
            {
                var from = _autoFrom.GetValueOrDefault(r.Name, -1);
                cs = from == int.MaxValue ? [] : r.Lamps.Where(x => x.Group >= from || !x.Own && _occ.Contains(x.Circuit)).Select(x => x.Circuit);
            }
            var list = cs.ToList();
            if (list.Count > 0) yield return (r.Name, list);
        }
    }

    // 過走余裕の回路は、在線だけを見て、ほかの進路が使っていても構わない（続きの出発進路は、先に取っても後に取っても両立する。
    // 反対向きや分岐の違う進路とは、転てつ器の向きと stops で競合する）
    private bool UsedByOther(string c, RelayRoute self) =>
        _set.Any(kv => kv.Key != self.Name && LiveCircuits(_routes[kv.Key], kv.Value).Contains(c));

    private bool StoppedBy(RelayRoute r) => _set.Any(kv => _routes[kv.Key].Stops.Contains(r.Game) && !LeadsTo(kv.Key, kv.Value, r)) || _opposing(r.Game).Any(_autoOwned.Contains) || StoppedByPair(r);

    /// <summary>
    /// 誘導の進路 r へこれから進む列車が、いま使っている手前の進路か（大道寺の 27L に対する 13LC）。競合する進路だが、列車がもう入っていて、
    /// その列車のために r を開けるので、鎖錠しない。列車が入る前の手前の進路と、ほかから来る進路は、ふつうに鎖錠する
    /// </summary>
    private bool LeadsTo(string name, SetRoute s, RelayRoute r)
    {
        var o = _routes[name];
        return r.CallOn && s.Entered && o.Side == r.Side && o.Circuits.LastOrDefault(c => !o.Overrun.Contains(c)) is { } end && r.Approach.Contains(end) && o.Circuits.Any(_occ.Contains);
    }

    /// <summary>誘導の進路が開通している間、それと競合する手前の進路は、列車が通り抜けて元に戻っても進行にしない（続く列車を番線の手前へ入れない）。</summary>
    private bool StoppedByCallOn(RelayRoute r) => _set.Keys.Any(n => n != r.Name && _routes[n].CallOn && _routes[n].Stops.Contains(r.Game));

    // ---- 誘導の進路の在線 ----

    /// <summary>進路を開通させない在線。誘導の進路は、着点の番線の在線を見ない。</summary>
    private bool Blocked(RelayRoute r, string c) => _occ.Contains(c) && c != r.CallOnTrack;

    /// <summary>着点の番線の在線のうち、どの列車のものか分からないもの（試験の在線など）があるか。</summary>
    private bool UnknownOcc(string track) => _occ.Contains(track) && (_testOcc.Contains(track) || !_trains.Any(t => t.Occ.Contains(track)));

    /// <summary>この回路に、進路に入った列車がいるか。誘導の進路の着点の番線は、開通させたあとに入ってきた列車だけを数える。</summary>
    private bool EnteredOcc(RelayRoute r, SetRoute s, string c) => c != r.CallOnTrack ? _occ.Contains(c)
        : _trains.Any(t => t.Occ.Contains(c) && !s.Before.Contains(t.Id) && !s.Before.Contains(t.Number)) || !s.BeforeUnknown && UnknownOcc(c);

    private SetRoute NewSet(RelayRoute r, long now, bool hold = false)
    {
        var n = r.Groups.Count;
        var s = new SetRoute { WasOcc = new bool[n], Passed = new bool[n], OccSince = new long[n], GoAfter = now + (r.ClearTime ?? 0) * 1000L, Hold = hold };
        if (r.CallOnTrack is { } track)
        {
            foreach (var t in _trains.Where(t => t.Occ.Contains(track))) { s.Before.Add(t.Id); s.Before.Add(t.Number); }
            s.Before.Remove("");
            s.BeforeUnknown = UnknownOcc(track);
        }
        return s;
    }

    /// <summary>同じ番線から反対向きに出る進路。盤で扱う前に自動・司令員が取った進路が残っている間も、反対向きは開通させない（RailData.OpposingRoutes）。</summary>
    private readonly Func<string, IReadOnlySet<string>> _opposing;

    /// <summary>回路が重ならなくても、同時に開通させない進路（RailData.RoutePairs）。</summary>
    private readonly Func<string, IEnumerable<string>> _paired;
    private HashSet<string> _pairHeld = new();   // 組の進路のうち、自動・司令員が取っているもの・列車が進入して鎖錠が残っているもの（この駅の分）

    private bool StoppedByPair(RelayRoute r) => _paired(r.Game).Any(n => _pairHeld.Contains(n) || _set.Keys.Any(k => _routes[k].Game == n));

    /// <summary>この盤が鎖錠している進路。</summary>
    public IReadOnlyList<string> SetRoutes { get { lock (_lock) return _set.Keys.Select(n => _routes[n].Game).Distinct().ToList(); } }

    /// <summary>ゲームに送っている誘導の進路のうち、番線の在線を無視するもの（ゲームの進路の名前）。</summary>
    public IReadOnlyList<string> CallOnRoutes { get { lock (_lock) return _callOn; } }
    private List<string> _callOn = new();

    /// <summary>てこを戻していて、列車が着点の区分に入り、その手前の区分を全部通り終わった。</summary>
    private bool OnlyDestLeft(RelayRoute r, SetRoute s) => s.Entered && Back(r) && s.OccSince[^1] > 0 && s.Passed.SkipLast(1).All(x => x);

    private bool PointLocked(string p)
    {
        var circuits = _pointCircuit[p];
        if (circuits.Any(_occ.Contains)) return true;
        foreach (var (name, s) in _set)
        {
            var r = _routes[name];
            if (!r.Points.ContainsKey(p)) continue;
            foreach (var circuit in circuits)
            {
                var gi = r.Groups.FindIndex(g => g.Contains(circuit));
                if (gi >= 0 && GroupLive(r, s, gi)) return true;
            }
            if (!circuits.Any(c => r.Groups.Any(g => g.Contains(c))) && !(r.BehindPoints.Contains(p) && OnlyDestLeft(r, s))) return true;   // 進路の回路にない転てつ器（過走余裕など）は、進路があるあいだ鎖錠

        }
        return false;
    }

    /// <summary>
    /// このてこの進路があるか。あるうちは、同じてこの次の進路を選ばない。通り終わりを待っているだけの進路（Spent）は数えない:
    /// 次の進路を選んで待てるようにし、要る回路と転てつ器が解けたら（CanSet）、前の進路の着点の区分が残っていても開通させる。
    /// このとき _set には同じてこの進路が2つ並ぶ（前の進路は残りの区分の鎖錠だけ。信号もゲームへの進路も出さない）
    /// </summary>
    private bool LeverHasRoute(string lever) => _set.Any(kv => _routes[kv.Key].Lever == lever && !kv.Value.Spent);

    /// <summary>方向てこが、この進路の向きと合っているか（駅扱いのときだけ見る）。</summary>
    private bool DirectionOk(RelayRoute r)
    {
        foreach (var d in Data.Directions)
        {
            if (d.Area != null && _area.GetValueOrDefault(d.Area) != "R") continue;
            // いまの区間方向（隣の駅とてこがそろって変わった向き）で見る。分からなければてこの向き
            var actual = ActualDir(d);
            if (d.Out.Contains(r.Name) && actual != d.OutSide) return false;
            if (d.In.Contains(r.Name) && actual != d.InSide) return false;
        }
        return true;
    }

    /// <summary>いまの区間方向を、この盤の方向てこの L・R で。</summary>
    private string ActualDir(RelayDirection d) => _sectionDir(d.Key) is { } a ? d.LeverOf(a) : _dirSet[d.N];

    /// <summary>この盤の方向てこで駅扱いにしている単線区間と、てこの向き（解放の鍵が R で、駅扱いてこが駅扱のとき）。
    /// ByKey は、解放の鍵で駅扱いにしている（方向てこを倒せる）。人間卒業モードの駅は、てこを倒せない。</summary>
    public IEnumerable<((string, string) Section, Dir Dir, bool ByKey)> PanelSectionDirs()
    {
        lock (_lock)
        {
            if (!Local()) yield break;
            foreach (var d in Data.Directions)
                if (d.Section.Count == 2 && (d.Area == null || _area.GetValueOrDefault(d.Area) == "R"))
                    yield return (d.Key, d.DirOf(_dirSet[d.N]), KeyLocal());
        }
    }

    /// <summary>盤でない側（自動進路構成・司令員）が取っている、単線区間へ出る出発進路の区間（SectionClaims.Norm）と向き。
    /// 進路の記録がなくても、列車が出発進路の内方にいれば入る（CentralControl.LeavingSections）。</summary>
    private HashSet<((string, string) Section, Dir Dir)> _autoDepart = new();

    /// <summary>盤でない側が、この区間へ、当駅へ向かう向きの出発進路を取っているか。</summary>
    private bool AutoComing(RelayDirection d) => d.Section.Count == 2 && _autoDepart.Contains((SectionClaims.Norm(d.Key), d.DirOf(d.InSide)));

    // 単線区間へ出る出発進路: ほかの盤も自動も、反対向きの出発で区間を押さえていない。区間に列車がいれば、その列車と同じ向きのときだけ
    private bool SectionOk(RelayRoute r)
    {
        foreach (var d in Data.Directions)
        {
            if (!d.Out.Contains(r.Name) || d.Section.Count != 2) continue;
            var dir = d.DirOf(d.OutSide);
            if (!_claims.Free(d.Key, dir, Data.Id) || AutoComing(d)) return false;
            if (d.Circuits.Any(_occ.Contains) && _sectionDir(d.Key) != dir) return false;
        }
        return true;
    }

    // 開通させるときに区間を押さえる（取り合いに負けたら開通させない）
    private bool ClaimSections(RelayRoute r)
    {
        foreach (var d in Data.Directions)
            if (d.Out.Contains(r.Name) && d.Section.Count == 2 && !_claims.TryClaim(d.Key, d.DirOf(d.OutSide), Data.Id)) return false;
        return true;
    }

    private bool CanSet(RelayRoute r)
    {
        if (!DirectionOk(r) || !SectionOk(r)) return false;
        if (_set.ContainsKey(r.Name)) return false;   // 同じ進路の前の列車がまだ通り終わっていない（Spent）
        foreach (var (p, need) in r.Points) if (_point[p] != need || _moving.ContainsKey(p)) return false;
        if (r.Circuits.Any(c => Blocked(r, c) || !r.Overrun.Contains(c) && UsedByOther(c, r))) return false;
        return !StoppedBy(r);
    }

    private bool Feasible(RelayRoute r, Dictionary<string, string> claims)
    {
        if (r.Circuits.Any(c => Blocked(r, c) || !r.Overrun.Contains(c) && UsedByOther(c, r)) || StoppedBy(r) || !SectionOk(r)) return false;
        foreach (var (p, need) in r.Points)
        {
            var lev = _ptLever[p];
            if (lev != "A") { if (lev != need) return false; continue; }
            if (claims.TryGetValue(p, out var c) && c != need) return false;
            if (_point[p] != need && PointLocked(p)) return false;
        }
        return true;
    }

    // ---- ゲームに送る進路 ----
    // 盤の信号が進行の間だけ、全員のゲームにその進路を設定する。番号は進行になるたびに振り直す（クライアントは同じ番号を送り直さない）
    private static long _gameIdSeq = 9_000_000_000_000;
    private readonly Dictionary<string, long> _gameIds = new();
    private List<RouteCommand> _gameRoutes = new();
    private readonly Func<string, string> _indicatorOf;   // 進路名 → 進路表示器の値（進路のデータ Interlockings.json の indicator）

    public IReadOnlyList<RouteCommand> GameRoutes { get { lock (_lock) return _gameRoutes; } }

    private void UpdateGameRoutes()
    {
        if (Data.Interlock.Length == 0) return;
        var list = new List<RouteCommand>();
        // 総括制御（第一場内の着点で、第一場内と場内をいっしょに取る）は、場内を先にゲームへ送り、場内ができるまで第一場内は送らない。
        // ゲームは第一場内の現示を、送られた時点の場内の現示で決め、あとで場内が開いても直さない
        // （大道寺の館浜方から2番線: 1RA を先に送ると、2R がまだ停止なので第一場内が警戒のまま。正しくは注意（2R が警戒））
        var seconds = Data.Routes.SelectMany(r => r.Through.Values).ToHashSet();
        foreach (var r in Data.Routes.OrderBy(r => seconds.Contains(r.Name) ? 0 : 1))
        {
            if (!Ready(r) && !KeepWhileEntering(r)) { ForgetGameIds(r); continue; }
            if (r.Through.Values.Any(sn => _through.TryGetValue(sn, out var lv) && lv == r.Lever
                    || _set.TryGetValue(sn, out var s2) && s2.Hold && !Ready(_routes[sn])))
            { ForgetGameIds(r); continue; }
            if (!_gameIds.TryGetValue(r.Name, out var id)) _gameIds[r.Name] = id = Interlocked.Increment(ref _gameIdSeq);
            // 進路表示器（場内・入換・誘導の進路）の値も、自動の進路と同じく進路のデータから付ける。付けないと、ゲームの進路表示器が点かない
            // （出発は列選。クライアントがゲームの種別から作る）
            foreach (var gw in r.GameWith)
            {
                var key = r.Name + ">" + gw;
                if (!_gameIds.TryGetValue(key, out var gid)) _gameIds[key] = gid = Interlocked.Increment(ref _gameIdSeq);
                list.Add(new RouteCommand { Id = gid, Interlocking = Data.Interlock, RouteName = gw, Indicator = _indicatorOf(gw), StopType = "停車" });
            }
            list.Add(new RouteCommand { Id = id, Interlocking = Data.Interlock, RouteName = r.Game, Indicator = r.Departure ? "" : _indicatorOf(r.Game), UseTrainType = r.Departure, StopType = "停車" });
        }
        _gameRoutes = list;
        // 着点の在線を無視しない誘導の進路（着点 LC・LD）は、ゲームでも普通の入換の進路と同じに扱う
        _callOn = Data.Routes.Where(r => r.CallOnTrack != null && _gameIds.ContainsKey(r.Name)).Select(r => r.Game).ToList();
    }

    private void ForgetGameIds(RelayRoute r)
    {
        _gameIds.Remove(r.Name);
        foreach (var gw in r.GameWith) _gameIds.Remove(r.Name + ">" + gw);
    }

    private long _now;

    // 進路が開通していて、信号を進行にしてよい条件（現示時素を除く）。この間はゲームに進路を送る。
    // 現示時素のある進路（踏切がすぐ先にある出発信号機）は、ゲームに先に進路を送って踏切を鳴らし始め、時素がたつまでは
    // 信号を停止に押さえる（HeldRoutes → RouteEngine.ClearTimeStopSignals。自動の進路の clearTimes と同じ仕組み）。
    // 時素がたってから送ると、ゲームでは進路が入った瞬間に信号が進行になり、踏切の警報時分が取れない
    private bool Ready(RelayRoute r) =>
        _set.TryGetValue(r.Name, out var s) && !Back(r) && !s.Entered && s.ReleaseUntil == null && _allStop == "N" && !r.Circuits.Any(c => Blocked(r, c))
        && !Opposed(r) && !StoppedByCallOn(r) && !_paired(r.Game).Any(_pairHeld.Contains);   // 組の進路が、開通させるのと同時に自動・司令員に取られていたら進行にしない

    /// <summary>
    /// 単線区間へ出る出発進路で、反対側の駅で自動・司令員が、向かい合う出発進路を取っている。開通させるとき（SectionOk）だけでなく、進行にする間も見る:
    /// 取り消したあとの時素の間や一斉停止の間は、自動の側からこの進路が見えず、向かい合う進路が取れる。そのあと取り直しても進行にしない
    /// </summary>
    private bool Opposed(RelayRoute r) => Data.Directions.Any(d => d.Out.Contains(r.Name) && AutoComing(d));

    /// <summary>
    /// 2つの進路をゲームへ組で送る進路（gameWith。新野崎の 25LD と 22L）は、列車が進路に入っても、着点の区分に入りきるまでは送り続ける。
    /// てこが倒れていても定位に戻しても同じ。一覧から外すと、ゲームで 22L が取り消され、列車は 22L の手前で止まってしまう
    /// （25LD は信号機を越えたのでゲームでは取り消せず残る。盤でも 25LD が通り終わりを待って残るので、22L は取り直せない。本番 2026-12-18 の新野崎）。
    /// 同じてこの次の進路を選んで待っているときは送らない（館浜 2026-12-16 の、前の進路を生き返らせない決まりのまま）。
    /// </summary>
    private bool KeepWhileEntering(RelayRoute r) =>
        r.GameWith.Count > 0 && _set.TryGetValue(r.Name, out var s) && s.Entered && s.ReleaseUntil == null && _allStop == "N"
        && s.OccSince.Length > 0 && s.OccSince[^1] == 0
        && !_set.Any(kv => kv.Key != r.Name && _routes[kv.Key].Lever == r.Lever)
        && (!_request.TryGetValue(r.Lever, out var next) || next == r.Name);

    private bool Held(RelayRoute r) => Ready(r) && _now < _set[r.Name].GoAfter;

    private bool Go(RelayRoute r) => Ready(r) && _now >= _set[r.Name].GoAfter;

    private List<string> _held = new();

    // 盤で取った進路が、ゲームの一覧に載らないまま列車が近づいた（接近区間に入って NotInGameMs たった）。
    // 盤は転てつ不良の灯を点け、その進路の信号表示灯を点滅させる。ゲームに載れば消える
    private const long NotInGameMs = 5000;
    private readonly Dictionary<string, long> _missSince = new();
    private List<string> _notInGame = new();

    private void TrackNotInGame(long now)
    {
        foreach (var r in Data.Routes)
        {
            var miss = Data.Interlock.Length > 0 && Ready(r) && !InGame(r) && TrainNear(r);
            if (!miss) _missSince.Remove(r.Name);
            else _missSince.TryAdd(r.Name, now);
        }
        _notInGame = _missSince.Where(kv => now - kv.Value >= NotInGameMs).Select(kv => kv.Key).OrderBy(n => n).ToList();
    }

    /// <summary>ゲームに送っているが、現示時素の間なので信号を停止に押さえる進路の名前（連動装置は <see cref="RelayStationData.Interlock"/>）。</summary>
    public IReadOnlyList<string> HeldRoutes { get { lock (_lock) return _held; } }

    private void Event(string type, string id)
    {
        _events.Add((++_seq, type, id));
        if (_events.Count > MaxEvents) _events.RemoveAt(0);
    }

    private void Update(long now)
    {
        _now = now;
        _occ.Clear();
        _occ.UnionWith(_testOcc);
        _occ.UnionWith(_gameOcc);

        // 転換が終わった転てつ器
        foreach (var (p, m) in _moving.ToList())
            if (now >= m.Until) { _point[p] = m.Target; _moving.Remove(p); Event("pointEnd", p); }

        _keyChanged(_keyIn && _keyPos == "R");   // 鍵が R の駅は、自動の進路から切り離す（RouteEngine が見る）
        // 駅扱い（鍵が R）になったとき・やめたとき（2026-12-11 ユーザーの決定）
        var keyLocal = KeyLocal();
        if (keyLocal != _wasKeyLocal)
        {
            _wasKeyLocal = keyLocal;
            if (keyLocal && _gradOn)
            {
                // 駅扱いになったら、その駅の人間卒業モードの申請は取り下げる。残すと、鍵を N に戻した瞬間に自動ではなく人間卒業モードになる
                _gradOn = false; _gradBy = null;
                Event("graduate", "off");
                _note($"信号制御盤 {Data.Name}: 駅扱いになったので、人間卒業モードの申請を取り下げました");
            }
            else if (!keyLocal) ReturnToAuto();
        }
        _graduateChanged(_gradOn);   // 人間卒業モードの申請も、鍵と同じく自動の進路から切り離す（許可と両方そろったとき）
        // 切替中: 申請と許可がそろったら、自動進路構成は新しい進路を取らない（CentralControl.IsPanelControlled）。すでに取った自動の進路が
        // 全部なくなる（列車が通り終わる）まで、画面からは扱わせない。なくなったら動作中にする（2026-12-06 ユーザーの指示。司令員がいないときにぶつからないように）
        if (!GraduateWanted()) _gradReady = false;
        else if (!_gradReady && AutoLeft().Count == 0)
        {
            _gradReady = true;
            Event("graduate", "ready");
            _note($"信号制御盤 {Data.Name}: 自動進路構成の進路がなくなったので、人間卒業モードを動かします");
        }
        var grad = Graduate();
        if (_wasGraduate && !grad && !KeyLocal()) ReturnLevers();   // 人間卒業モードが止まったら、画面で倒したてこを定位へ戻す（進路は盤と同じく解ける）
        _wasGraduate = grad;
        var local = Local();

        // 方向てこ: てこの向きに変えるのは、駅間に列車がいなくて、今の向きの進路（選んで待っているものも）がないときだけ。
        // 隣の駅で自動が当駅へ向かう出発進路を取っている間も、出す向きには変えない（変えると、出てくる列車と区間の向きが逆になる）
        // 新しい向きを待っている進路は数えない（数えると、進路は向きを、向きは進路を待って、てこを戻すまで動かなくなる）
        foreach (var d in Data.Directions)
            if (_dirSet[d.N] != _dir[d.N] && (!local || !d.Circuits.Any(_occ.Contains) && !(_dir[d.N] == d.OutSide && AutoComing(d))
                    && !_set.Keys.Any(n => d.Out.Contains(n) || d.In.Contains(n))
                    && !_request.Values.Any(n => (_dirSet[d.N] == d.OutSide ? d.Out : d.In).Contains(n))))
                _dirSet[d.N] = _dir[d.N];
        foreach (var lever in _request.Keys.ToList())
            if (_sig[lever] == "N" || !local) _request.Remove(lever);

        // 集中（CTC）の間は盤で転てつ器を動かさないので、ゲームで開通している進路から転てつ器の向きを写す。
        // 写さないと、盤の転てつ器が前の向き（初めは定位）のままで、線路の灯が列車のいない側に点く（大道寺で 1RB の列車が 1RA 側に点いた）。
        // 進路が解けても、転てつ器はその向きのまま残す。列車が通り抜けたあと一覧に残っている進路からは写さない（次の進路の転換を戻さない）
        if (!local && Data.Interlock.Length > 0) TrackAutoRoutes();
        if (!local && Data.Interlock.Length > 0)
            foreach (var r in Data.Routes)
            {
                // サーバーが持っていない進路（取り消したのに、だれかのゲームに残っているだけのもの）からは写さない
                if (!(_set.ContainsKey(r.Name) ? InGame(r) : AutoOpen(r))) continue;
                var from = _set.ContainsKey(r.Name) ? -1 : _autoFrom.GetValueOrDefault(r.Name, -1);
                if (from == int.MaxValue) continue;
                foreach (var (p, need) in r.Points)
                {
                    if (!_point.ContainsKey(p)) continue;
                    // 列車が通り終わった区分の転てつ器は、もうこの進路のものではない（次の進路の向きを戻さない）
                    if (r.Groups.FindIndex(g => g.Any(_pointCircuit[p].Contains)) is var gi && gi >= 0 && gi < from) continue;
                    // 自動の進路の要求で、その向きへ転換中なら、転換し終わるまで待つ（白い灯は転換し終わってから点く）
                    if (_moving.TryGetValue(p, out var mv) && mv.Target == need) continue;
                    _moving.Remove(p);
                    if (_point[p] != need) { _point[p] = need; Event("pointEnd", p); }
                }
            }
        // 集中のとき、サーバーが自動で要求した進路（まだゲームの一覧に出ていない）の転てつ器を、要求した時点で転換させる。
        // 要求 → 盤で転換 → ゲームで開通を確かめたら白い灯（2026-11-19 ユーザーの決まり）。ほかの要求の向きへ転換中なら、そちらが先。
        // 前の進路（盤の進路・ゲームの一覧に残っている進路）がまだその転てつ器を使っている間と、列車が転てつ器の上にいる間は、転換を待つ
        if (!local && Data.Interlock.Length > 0)
            foreach (var r in Data.Routes)
            {
                if (!_autoRequests.Contains(r.Name)) continue;
                foreach (var (p, need) in r.Points)
                {
                    if (!_point.ContainsKey(p) || _point[p] == need || _moving.ContainsKey(p) || PointLocked(p) || HeldByGameRoute(p, need)) continue;
                    _moving[p] = (need, now + PointTimeMs);
                    Event("pointStart", p);
                }
            }
        if (!local) InferPointsFromTrains();

        // 開通している進路: 列車が入ったか、区分を通り終わったか。発点てこが戻っていれば解く
        foreach (var (name, s) in _set.ToList())
        {
            var r = _routes[name];
            var occG = r.Groups.Select(g => g.Any(c => EnteredOcc(r, s, c))).ToArray();
            if (!s.Entered && occG.Any(o => o))
            {
                // 接近鎖錠の時素の間に入った（てこを倒し直していても、取り直していない）進路は、てこを戻したのと同じ
                if (s.ReleaseUntil != null && !r.ByLever) s.Spent = true;
                s.Entered = true; s.ReleaseUntil = null; s.Hold = false;
                // 人間卒業モードも同じ: 画面から取った進路は、列車が進んだら（自動進路構成と同じく）消える。残すと、その向きの進路が単線区間の向きを押さえ続ける
                if ((Data.AutoCancel || Graduate()) && _sig.GetValueOrDefault(r.Lever) == r.Side) { _sig[r.Lever] = "N"; Event("lever", "s" + r.Lever); }
            }
            // 列車が入ったあとにてこを戻したら、倒し直しても生き返らせない（館浜で 5LC の列車のあとに 5LA を取ろうとすると、前の 5LC が生き返って
            // 5LA を選べなかった。2026-12-16）。進路てこ式は着点で選び分けないので、どの区分もまだ解けていなければ、倒し直すと続く。
            // 解けた区分があれば、その転てつ器はもう動かせる（違う向きに転換したまま、列車が抜けたあとに信号が開いた）ので、新しく取り直す
            for (var i = 0; i < occG.Length; i++)
            {
                if (occG[i]) { s.WasOcc[i] = true; if (s.OccSince[i] == 0) s.OccSince[i] = now; }
                else if (s.WasOcc[i]) s.Passed[i] = true;
            }
            if (s.Entered && Back(r) && (!r.ByLever || Enumerable.Range(0, occG.Length).Any(i => !GroupLive(r, s, i)))) s.Spent = true;
            if (!Back(r))
            {
                // 接近鎖錠の時素の間にてこを倒し直しただけでは、進路は戻らない。同じ進路の着点ボタンを押すと戻る（取り直し）
                if (s.ReleaseUntil != null)
                {
                    if (now >= s.ReleaseUntil) { _set.Remove(name); Event("release", name); }
                    continue;
                }
                // てこを倒したまま列車が進路を全部通り抜けたら、最初に進路を作ったときと同じ状態に戻り、信号はまた進行になる
                // （てこが進行の指示を出し続けているのと同じ。2026-11-16 ユーザーの決まり）
                // 誘導の進路は戻さない。続けて使うときは、てこを戻してから倒し直す（次の列車を、在線のある番線へ黙って入れない）
                if (s.Entered && !r.CallOn && !occG.Any(o => o))
                {
                    s.Entered = false;
                    s.Cleared = false;
                    Array.Clear(s.WasOcc);
                    Array.Clear(s.Passed);
                    Array.Clear(s.OccSince);
                    s.GoAfter = now + (r.ClearTime ?? 0) * 1000L;
                    s.Seen = false;
                    Event("route", name);
                }
                continue;
            }
            if (s.Entered)
            {
                // 列車が進路の中にいなくなるか、全部の区分が解けたら進路を解く。いる間は、通り終わった区分（と時間解錠の区分）だけ解ける（GroupLive）
                if (!occG.Any(o => o) || Enumerable.Range(0, occG.Length).All(i => !GroupLive(r, s, i))) { _set.Remove(name); Event("release", name); }
                continue;
            }
            if (s.ReleaseUntil == null)
            {
                // 接近鎖錠: 一度も進行にしていない進路は、接近区間に列車がいても時素なしで解く
                if (s.Cleared && TrainNear(r))
                {
                    s.ReleaseSec = r.ApproachTime ?? Data.ApproachTime;
                    s.ReleaseUntil = now + s.ReleaseSec * 1000L;
                }
                else { _set.Remove(name); Event("release", name); }
            }
            else if (now >= s.ReleaseUntil) { _set.Remove(name); Event("release", name); }
        }

        // 進路てこ式: 倒れているてこの進路を選ぶ（進路も選んだ進路もまだないとき）
        if (local)
            foreach (var l in Data.SignalLevers)
            {
                var side = _sig[l.N];
                if (side == "N" || _request.ContainsKey(l.N) || LeverHasRoute(l.N)) continue;
                if (Data.Routes.FirstOrDefault(r => r.ByLever && r.Lever == l.N && r.Side == side) is { } lr) _request[l.N] = lr.Name;
            }

        // 着点まで選んだ進路: 自動の転てつ器を向け、条件がそろったら開通させる
        var claims = new Dictionary<string, string>();
        foreach (var (lever, name) in _request.OrderBy(kv => _revAt.GetValueOrDefault(kv.Key)).ToList())
        {
            var r = _routes[name];
            if (LeverHasRoute(lever)) { _request.Remove(lever); continue; }
            if (CanSet(r) && ClaimSections(r))
            {
                _set[name] = NewSet(r, now);
                _request.Remove(lever);
                Event("route", name);
                continue;
            }
            if (!Feasible(r, claims)) continue;
            foreach (var (p, need) in r.Points) claims[p] = need;
        }

        // 総括制御で待っている進路: 元の進路のてこが戻ったら取りやめる。開通させた進路は Hold で保つ
        foreach (var (name, fromLever) in _through.ToList())
        {
            var r = _routes[name];
            if (!local || _sig[fromLever] == "N" || LeverHasRoute(r.Lever)) { _through.Remove(name); continue; }
            if (CanSet(r) && ClaimSections(r))
            {
                _set[name] = NewSet(r, now, hold: true);
                _through.Remove(name);
                Event("route", name);
                continue;
            }
            if (!Feasible(r, claims)) continue;
            foreach (var (p, need) in r.Points) claims[p] = need;
        }

        // 信号を進行にしてよい状態になった進路（現示時素の間も含む）は、戻すときに接近鎖錠がかかる
        foreach (var (name, s) in _set)
            if (!s.Cleared && Ready(_routes[name])) s.Cleared = true;

        // 自分の出発進路がなくなった単線区間は放す
        foreach (var d in Data.Directions)
            if (d.Section.Count == 2 && !_set.Keys.Any(d.Out.Contains)) _claims.Release(d.Key, Data.Id);

        foreach (var p in _point.Keys.ToList())
        {
            var lev = _ptLever[p];
            // 自動（A）: 選んで待っている進路が求める向きへだけ動かす。求める進路がなければ今の向きのまま（R・N で転換した向きを保つ）
            var target = lev == "A" ? claims.GetValueOrDefault(p, _point[p]) : lev;
            if (local && _point[p] != target && !_moving.ContainsKey(p) && !PointLocked(p))
            {
                _moving[p] = (target, now + PointTimeMs);
                Event("pointStart", p);
            }
        }

        // 接近ボタン: 接近区間に列車が入ったら鳴らす
        foreach (var b in Data.ApproachBells)
        {
            var st = _bells[b.Id];
            // 鳴り始めは circuits か、when の進路が出ているときの回路。いちど鳴ったら、進路が消えても列車が接近の回路にいる間は続ける（鳴り直さない）
            // when は1つずつ見る。前の列車がまだ接近の回路にいても、別の when の列車が来たら鳴らす（江ノ原から出庫する列車）。
            // circuits に入ったときは、when で鳴らした列車が進んできただけなら鳴り直さない
            var before = st.When.Any(x => x);
            var start = false;
            for (var i = 0; i < b.When.Count; i++)
            {
                var w = b.When[i];
                // 前の列車が keep に残っていても、次の列車が circuits に入れば鳴らす（藤江を続けて通る下り列車）
                var inside = w.Circuits.Any(_occ.Contains) && (st.In[i] || w.Routes.Any(_otherRoutes.Contains));
                start |= inside && !st.In[i];
                st.In[i] = inside;
                st.When[i] = inside || st.When[i] && w.Keep.Any(_occ.Contains);
            }
            var direct = BellDirectOcc(b);
            start |= direct && !st.Direct && !before;
            st.Direct = direct;
            var occ = direct || st.When.Any(x => x);
            if (start) { st.Ringing = true; st.Acked = false; Event("bell", b.Id); }
            if (!occ) { st.Ringing = false; st.Acked = false; }
            st.WasOcc = occ;
        }

        // 現示時素は、ゲームで進路が開通した（踏切が鳴り始めた）ときから数え直す。ゲームに誰もいなければ、盤で開通したときから
        foreach (var r in Data.Routes)
        {
            if (r.ClearTime is not > 0 || !Ready(r)) continue;
            var s = _set[r.Name];
            if (s.Seen || !_otherRoutes.Contains($"{Data.Interlock}/{r.Game}")) continue;
            s.Seen = true;
            s.GoAfter = Math.Max(s.GoAfter, now + r.ClearTime.Value * 1000L);
        }

        TrackAutoRoutes();
        UpdateGameRoutes();
        TrackNotInGame(now);
        _held = Data.Interlock.Length == 0 ? new() : Data.Routes.Where(Held).Select(r => r.Game).ToList();
        Publish();
    }

    /// <summary>
    /// 在線位置の画面（tid.html）用: 盤で取っている進路。circuits はまだ鎖錠している回路（列車が入ったあとは、通り終わった区分を除く）。
    /// open はゲームの進路の一覧に出ている（実線。自動の進路の緑・盤の白い灯と同じ条件）、それ以外は転換待ち・現示時素の間・
    /// ゲームに出るのを待っている間（破線）。approach は線をどちらの枝へ引くかの手がかり
    /// </summary>
    public List<object> TidRoutes(Func<string, string, (string? Dest, string From, string To)> infoOf)
    {
        lock (_lock)
        {
            // 取っている進路と、選んで待っている進路（転てつ器の転換中など、まだ進路ができていない。要求中＝破線）
            var items = _set.OrderBy(kv => kv.Key).Select(kv =>
            {
                var r = _routes[kv.Key];
                var s = kv.Value;
                return (r, open: InGame(r), entered: s.Entered, circuits: LampCircuits(r, s).ToList());
            }).ToList();
            foreach (var name in _request.Values.Concat(_through.Keys).Distinct().Where(n => !_set.ContainsKey(n) && _routes.ContainsKey(n)).OrderBy(n => n))
                items.Add((_routes[name], false, false, _routes[name].Lamps.Select(x => x.Circuit).ToList()));
            var info = _routes.Values.ToDictionary(r => r.Name, r => infoOf(Data.Interlock, r.Game));
            bool Leads(string from, string to) => info[from].To.Length > 0 && !info[from].To.EndsWith('方') && info[to].From == info[from].To;
            // 続けて取っている進路の回路。まだ取っていなければ、この進路の行き先から出る進路すべてに入っている回路
            // （大道寺の 13LD は 44T まで。44T から出るのは 12L・28L で、どちらも 4番線の 12LT を通る。13LD で 5番・6番へは入らない）
            List<string> Next(RelayRoute r)
            {
                var taken = items.Where(y => y.r != r && Leads(r.Name, y.r.Name)).SelectMany(y => y.r.Circuits).Distinct().ToList();
                if (taken.Count > 0) return taken;
                var all = _routes.Values.Where(y => y != r && Leads(r.Name, y.Name)).Select(y => y.Circuits).ToList();
                return all.Count == 0 ? [] : all.Skip(1).Aggregate(all[0].AsEnumerable(), (a, b) => a.Intersect(b)).ToList();
            }
            return items.Select(x => (object)new
            {
                route = x.r.Game,
                open = x.open,
                // 列車がこの進路に入っている。盤の進路には列車の名前がないので、在線位置の画面は、これで在線をこの進路の枝に塗る
                entered = x.entered,
                circuits = x.circuits,
                // 進路の回路全部（行き先の番線も）。列車が入って circuits が鎖錠中の区分だけになっても、
                // 在線位置の画面がどちらの枝を引くか決められるように（津崎の 6LC で、24T の渡り線側に線が出た）
                all = x.r.Path.Count > 0 ? x.r.Path : x.r.Circuits,
                approach = x.r.Approach,
                // 行き先の番線の回路。回路の並びが同じで行き先だけ違う進路（新野崎の 10LC・10LD）を、行き先の枝へ引くため
                dest = info[x.r.Name].Dest,
                // 続く進路（この進路の行き先から出る進路）の回路。行き先が分かれる回路で終わる進路を、続く進路の側へ引くため
                // （大道寺の 13LD は 44T まで。これがないと、44T を 6番側の枝で引いてしまう）
                next = Next(x.r)
            }).ToList();
        }
    }

    /// <summary>在線位置の画面と、隣の駅の接近区間の条件に使う: 盤の転てつ器の今の向き（転換中のものは除く）。番号は point-links.json と同じ。</summary>
    public Dictionary<string, string> TidPoints()
    {
        lock (_lock) return _point.Where(kv => !_moving.ContainsKey(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    // 盤で進路を取れるのは、管理画面で駅扱いになっていて、盤の解放の鍵が R のときだけ。
    // それ以外のときも、てこは倒せてボタンは押せるが、効果はない（進路を選ばない・転てつ器を動かさない。戻したてこで進路が解けるのは同じ）
    // 人間卒業モード（GraduateSections）: 画面からの申請と、司令用管理画面の区間の許可がそろったときも、盤で扱っているのと同じ（鍵が R と同じ働き）。
    // 駅扱い（KeyLocal）の駅は信号制御盤だけで扱い、人間卒業モードは動かない（2026-12-05 ユーザーの指示）。人間卒業モードの間は、盤のてこ・ボタンは断る
    private bool Local() => KeyLocal() || Graduate();
    private bool KeyLocal() => !CtcOnly && _adminLocal() && _keyIn && _keyPos == "R";
    private bool GraduateWanted() => _gradOn && _graduateAllowed() && !KeyLocal();
    private bool Graduate() => GraduateWanted() && _gradReady;
    private bool _gradReady;       // 切替中が終わった（自動進路構成が取った進路が、全部なくなった）

    /// <summary>人間卒業モードの切替中（申請と許可がそろい、自動進路構成が取った進路がなくなるのを待っている）。司令用管理画面に出す。</summary>
    public bool GraduateSwitching { get { lock (_lock) return GraduateWanted() && !_gradReady; } }

    /// <summary>
    /// 自動進路構成が取って、まだ残っているこの駅の進路: 要求してゲームの一覧にまだ出ていないものと、ゲームで開通していて、列車がまだ最後の区分まで入っていないもの。
    /// 最後の区分まで入った列車（番線に止まっている列車など）は在線で守られるので数えない。数えると、番線に止まった列車の進路がいつまでも残り、
    /// その列車の出発の進路を誰も取れずに詰まる（大道寺の 2R）。列車が通り抜けたあと一覧に残っているだけのものも数えない。盤（画面）で取った進路は数えない。
    /// ゲームに残っていても、サーバーの列車がもう持っていない進路（持ち主の列車が消えた）は数えない（待っても解けないので、切替中が終わらない）。
    /// 持ち主の列車がまだ接近していない進路は、サーバーが解く（RouteEngine.ReleaseForHandOver）
    /// </summary>
    private List<string> AutoLeft() => Data.Routes
        .Where(r => !_set.ContainsKey(r.Name) && (_autoRequests.Contains(r.Name) || InGame(r) && AutoNotIn(r) && _autoOwned.Contains(r.Name)))
        .Select(r => r.Name).Distinct().ToList();

    /// <summary>ゲームで開通している自動の進路に、列車がまだ最後の区分まで入っていない（入る前か、途中の区分にいる）。</summary>
    private bool AutoNotIn(RelayRoute r)
    {
        var from = _autoFrom.GetValueOrDefault(r.Name, -1);
        return from < 0 || from != int.MaxValue && from < r.Groups.Count - 1;
    }

    /// <summary>人間卒業モードの申請が出ていれば、申請した人の社員番号（出ていなければ null。申請した人がわからなければ ""）。</summary>
    public string? GraduateBy { get { lock (_lock) return _gradOn ? _gradBy ?? "" : null; } }

    /// <summary>信号制御盤のない駅（三郷）。人間卒業モードの画面だけで扱う（Screen = "ctc"）。</summary>
    public bool CtcOnly => Data.Screen == "ctc";

    private readonly Func<bool> _graduateAllowed;
    private readonly Action<bool> _graduateChanged;
    private bool _gradOn;          // 人間卒業モードの申請が出ている
    private string? _gradBy;       // 申請した人
    private bool _wasGraduate;     // 前の Update で人間卒業モードが動いていた
    private bool _wasKeyLocal;     // 前の Update で駅扱い（鍵が R）だった

    /// <summary>
    /// 駅扱いをやめた（鍵を N に戻した・司令用管理画面で駅扱いをやめた）とき: 倒れている発点てこを定位へ、転てつてこを自動へ戻す。
    /// 盤で取った進路は、てこを戻したのと同じく解ける（接近区間に列車がいれば接近鎖錠の時素のあと）。
    /// 戻さないと、てこが倒れたままの進路が自動の間もゲームへ出続け、列車が通るたびに開き直す（2026-12-10 本番の新野崎）
    /// </summary>
    private void ReturnToAuto()
    {
        ReturnLevers();
        foreach (var p in _ptLever.Where(kv => kv.Value != "A").Select(kv => kv.Key).ToList()) { _ptLever[p] = "A"; Event("lever", "p" + p); }
    }

    /// <summary>倒れている発点てこを全部定位へ戻し、選んで待っている進路を取りやめる（人間卒業モードが止まったとき）。</summary>
    private void ReturnLevers()
    {
        foreach (var l in _sig.Where(kv => kv.Value != "N").Select(kv => kv.Key).ToList()) { _sig[l] = "N"; Event("lever", "s" + l); }
        foreach (var s in _set.Values) s.Hold = false;
        _request.Clear();
        _through.Clear();
    }

    /// <summary>
    /// 人間卒業モードの画面のボタン: 進路 name（"1RA+2R" は総括制御で2つ）を1回で取る。
    /// 盤で発点てこを倒して着点ボタンを押すのと同じ（取ったあとは、てこが倒れたまま。取り消すまで進路が残る）
    /// </summary>
    private string? Take(string id)
    {
        if (KeyLocal()) return $"{Data.Name}は駅扱いで、信号制御盤で扱っています。人間卒業モードの画面からは扱えません";
        if (GraduateWanted() && !_gradReady) return $"{Data.Name}は切替中です。自動進路構成が取った進路（{string.Join("・", AutoLeft())}）がなくなるまで待ってください";
        if (!Local()) return "いまは進路を取れません（人間卒業モードの申請と、司令用管理画面の許可の両方が要ります）";
        var names = id.Split('+');
        if (names.Length > 2 || names.Any(n => !_routes.ContainsKey(n))) return "その進路はありません";
        var r = _routes[names[0]];
        var second = names.Length == 2 ? _routes[names[1]] : null;
        if (second != null && !r.Through.ContainsValue(second.Name)) return "その2つの進路は、いっしょには取れません";
        foreach (var x in second == null ? [r] : new[] { r, second })
        {
            var other = _set.Keys.Concat(_request.Values).Concat(_through.Keys).FirstOrDefault(n => n != x.Name && _routes[n].Lever == x.Lever && _routes[n].Side == x.Side);
            if (other != null) return Stuck(other) ?? $"同じ信号機の進路 {other} が取ってあります。先に取り消してください";
            // てこが反対に倒れている（三郷の 12R と 12L のように、1本のてこの左右で別の信号機）: 倒し直すと、取ってある進路が解けてしまう
            var opposite = _set.Keys.Concat(_request.Values).Concat(_through.Keys).FirstOrDefault(n => _routes[n].Lever == x.Lever && _routes[n].Side != x.Side);
            if (opposite != null) return Stuck(opposite) ?? $"進路 {opposite} が取ってあります。先に取り消してください";
        }
        if (_sig[r.Lever] != r.Side) { _sig[r.Lever] = r.Side; _revAt[r.Lever] = Now(); Event("lever", "s" + r.Lever); }
        if (_set.TryGetValue(r.Name, out var s) && !s.Spent)
        {
            // 取り直し: 接近鎖錠の時素の間なら、すぐ進路が戻る
            if (s.ReleaseUntil != null) { s.ReleaseUntil = null; Event("route", r.Name); }
        }
        else _request[r.Lever] = r.Name;
        if (second != null && !_set.ContainsKey(second.Name)) _through[second.Name] = r.Lever;
        if (r.Dest != null) Event("button", "d" + r.Dest);
        return null;
    }

    /// <summary>人間卒業モードの画面の取消: 進路のてこを定位へ戻す（盤でてこを戻すのと同じ。接近鎖錠の時素も同じ）。</summary>
    private string? Cancel(string id)
    {
        if (KeyLocal()) return $"{Data.Name}は駅扱いで、信号制御盤で扱っています。人間卒業モードの画面からは扱えません";
        var names = id.Split('+');
        if (names.Any(n => !_routes.ContainsKey(n))) return "その進路はありません";
        var changed = false;
        foreach (var r in names.Select(n => _routes[n]))
        {
            if (_sig[r.Lever] == r.Side) { _sig[r.Lever] = "N"; Event("lever", "s" + r.Lever); changed = true; }
            if (_request.GetValueOrDefault(r.Lever) == r.Name) { _request.Remove(r.Lever); changed = true; }
            if (_through.Remove(r.Name)) changed = true;
            if (_set.TryGetValue(r.Name, out var s) && s.Hold) { s.Hold = false; changed = true; }   // 総括制御で保っている進路も、てこを戻したのと同じに
        }
        if (changed) return null;
        // てこはもう定位で、何も変わらない: 解けない理由を返す（成功にすると記録に「取り消す」と出るのに進路が残り、消えないように見える。2026-12-10 本番の新野崎 3L）
        foreach (var r in names.Select(n => _routes[n]))
        {
            if (Stuck(r.Name) is { } why) return why;
        }
        return $"進路 {id} は取ってありません";
    }

    /// <summary>取り消しても（もう取り消してあっても）すぐには解けない進路の、解けない理由。取り消せる進路は null。</summary>
    private string? Stuck(string name)
    {
        if (!_set.TryGetValue(name, out var s)) return null;
        if (s.Entered) return $"進路 {name} は列車が中にいるので、列車が通り終わるまで解けません";
        if (s.ReleaseUntil is { } until) return $"進路 {name} は接近鎖錠の時素で解ける途中です（あと {Math.Max(0, (until - Now() + 999) / 1000)} 秒）";
        return null;
    }

    private string? AreaOfLever(string n) => Data.SignalLevers.FirstOrDefault(l => l.N == n)?.Area;

    private object Snapshot() => new
    {
        sig = _sig,
        req = _request,
        thr = _through.Keys.OrderBy(n => n).ToList(),   // 総括制御で待っている進路（人間卒業モードの画面の、まとめたボタンの点滅）
        ptLever = _ptLever,
        point = _point,
        moving = _moving.Keys.ToList(),
        locked = _point.Keys.Where(PointLocked).ToList(),
        occ = _occ.OrderBy(c => c).ToList(),
        testOcc = _testOcc.OrderBy(c => c).ToList(),
        caps = _caps.OrderBy(c => c).ToList(),   // 誤操作防止のキャップをかぶせたてこ・ボタン
        // ラインライトの白: 開通している進路の、列車がまだ通り終わっていない回路（LitCircuits）
        route = LitCircuits().Distinct().OrderBy(c => c).ToList(),
        lit = LitRoutes().Select(x => new { r = x.Route, c = x.Circuits }).ToList(),   // 白く点ける進路ごとの回路（灯の側は進路の points で決める）
        set = _set.Keys.OrderBy(n => n).ToList(),
        spent = _set.Where(kv => kv.Value.Spent).Select(kv => kv.Key).OrderBy(n => n).ToList(),   // そのうち、てこを戻して列車の通り終わりを待っているだけの進路（同じてこで次の進路を選べる）
        go = GoRoutes().ToList(),   // 信号表示灯（信号が開いている進路）
        notInGame = _notInGame,   // 盤で取ったのに、列車が近づいてもゲームの一覧に載らない進路（転てつ不良の灯・信号表示灯の点滅）
        game = _gameRoutes.Select(r => r.RouteName).ToList(),   // 全員のゲームに送っている進路
        // 列車が接近区間に来た進路（電子連動装置の画面が点滅させる）
        near = _set.Keys.Where(n => TrainNear(_routes[n])).ToList(),
        timers = _set.Where(kv => kv.Value.ReleaseUntil != null).ToDictionary(kv => kv.Key, kv => new { until = kv.Value.ReleaseUntil, sec = kv.Value.ReleaseSec }),
        area = _area,
        local = Local(),
        adminLocal = _adminLocal(),
        key = new { inserted = _keyIn, pos = _keyPos, by = _keyBy },
        graduate = new { on = _gradOn, by = _gradBy, allowed = _graduateAllowed(), active = Graduate(), switching = GraduateWanted() && !_gradReady,
            left = GraduateWanted() && !_gradReady ? AutoLeft() : new List<string>() },   // 人間卒業モード（申請・区間の許可・動いているか・切替中と残っている自動の進路）
        allStop = _allStop,
        dir = _dir,
        // 方向の灯: いま取れている区間方向。分からないとき（集中で、まだ向きが決まっていない）は "N"（どちらも点けない）
        dirActual = Data.Directions.ToDictionary(d => d.N, d => _sectionDir(d.Key) is { } a ? d.LeverOf(a)
            : d.Area == null || _area.GetValueOrDefault(d.Area) == "R" ? _dirSet[d.N] : "N"),
        bells = _bells.ToDictionary(kv => kv.Key, kv => new { ringing = kv.Value.Ringing && !kv.Value.Acked, occ = kv.Value.WasOcc })
    };

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private void Publish()
    {
        // 見ている人がいなければ、0.2秒ごとに状態全体を JSON にしない。次に画面が読むときに作る（Read）
        if (_viewers == 0) { _stale = true; return; }
        PublishCore();
    }

    private void PublishCore()
    {
        _stale = false;
        var json = JsonSerializer.Serialize(Snapshot(), Json);
        var hasNewEvents = _events.Count > 0 && _events[^1].Seq > _publishedSeq;
        if (json == _lastJson && !hasNewEvents) return;
        _lastJson = json;
        _publishedSeq = _seq;
        _version++;
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }
    private long _publishedSeq;

    /// <summary>配る中身（状態と、seq より後の出来事）。</summary>
    public (long Version, long Seq, string Json) Read(long afterSeq)
    {
        lock (_lock)
        {
            if (_stale || _lastJson == "") PublishCore();
            var events = _events.Where(e => e.Seq > afterSeq).Select(e => new { type = e.Type, id = e.Id }).ToList();
            var json = "{\"v\":" + _version + ",\"now\":" + Now() + ",\"state\":" + _lastJson + ",\"events\":" + JsonSerializer.Serialize(events, Json) + "}";
            return (_version, _seq, json);
        }
    }

    public long CurrentSeq { get { lock (_lock) return _seq; } }

    /// <summary>状態を受け取る画面（/events）が開いた・閉じた。見ている人がいない駅は、状態の JSON を作らない。</summary>
    public void AddViewer() { lock (_lock) _viewers++; }
    public void RemoveViewer() { lock (_lock) _viewers = Math.Max(0, _viewers - 1); }

    // ---- 時間の経過・ゲームの在線 ----

    private HashSet<string> _otherRoutes = new();   // ゲームで開通している進路（"連動装置/進路"）。接近ボタンの when に使う
    private IReadOnlyList<RelayTrain> _trains = Array.Empty<RelayTrain>();

    /// <summary>
    /// 集中（CTC）の間、ゲームの進路が出ていないまま列車が転てつ器の上を通ったとき（側線から出る列車・入換など）、
    /// 列車が踏んできた回路の並びに合う盤の進路から、転てつ器の向きを推して写す（大道寺で YT から 50ロT・ET・48T・44T を通って
    /// 12LT へ出る列車は、場内も入換の進路も出ないので、50・48・46 が前の向きのまま、線路の灯が列車のいない側に点いた）。
    /// 進路の並び（接近区間＋進路の回路＋総括制御の続きの進路の回路）のうち、列車が踏んだ回路が続けて2つ以上並び、
    /// 進路の先がまだ続くのに列車がほかの回路へ行ったものは除き、いちばん多く踏んだ進路どうしが同じ向きを言う転てつ器だけ変える。
    /// ゲームの開通している進路が使う転てつ器は、そちらを優先して触らない
    /// </summary>
    private void InferPointsFromTrains()
    {
        if (_trains.Count == 0) return;
        // ゲームの一覧の進路と、盤で取ってある進路が使う転てつ器は、推しで変えない
        var claimed = Data.Routes.Where(r => AutoOpen(r) || _set.ContainsKey(r.Name)).SelectMany(r => r.Points.Keys).ToHashSet();
        foreach (var t in _trains)
        {
            if (!t.Occ.Any(_known.Contains)) continue;
            var best = new Dictionary<string, (int Score, string? Pos)>(); // 転てつ器 → いちばん多く踏んだ進路の数と向き（食い違えば null）
            foreach (var r in Data.Routes)
            {
                if (r.Points.Count == 0 || r.CallOn) continue;   // 誘導の進路は、同じ所へ入る入換の進路で見る
                var seq = r.Approach.Concat(r.Circuits).ToList();
                if (r.Through.Count == 1 && _routes.TryGetValue(r.Through.Values.First(), out var next)) seq.AddRange(next.Circuits);
                var idx = Enumerable.Range(0, seq.Count).Where(i => t.Touched.Contains(seq[i])).ToList();
                if (idx.Count < 2 || idx[^1] - idx[0] + 1 != idx.Count) continue;   // 2つ以上、とびとびでなく
                if (!r.Circuits.Any(t.Touched.Contains)) continue;
                if (idx[^1] < seq.Count - 1 && t.Touched.Any(c => !seq.Contains(c))) continue;   // 進路の先へ行かず、ほかへ行った
                foreach (var (p, pos) in r.Points)
                {
                    if (claimed.Contains(p) || !_point.ContainsKey(p) || !_pointCircuit[p].Any(t.Occ.Contains)) continue;   // いま転てつ器の上にいる列車だけ
                    if (!best.TryGetValue(p, out var b) || idx.Count > b.Score) best[p] = (idx.Count, pos);
                    else if (idx.Count == b.Score && b.Pos != pos) best[p] = (b.Score, null);
                }
            }
            foreach (var (p, (_, pos)) in best)
            {
                if (pos == null || _point[p] == pos) continue;
                _moving.Remove(p);
                _point[p] = pos;
                Event("pointEnd", p);
            }
        }
    }

    private HashSet<string> _autoRequests = new(); // サーバーが自動で要求していて、まだゲームの一覧に出ていない、この駅の進路
    private HashSet<string> _autoHeld = new();
    private HashSet<string>? _autoOpen;            // サーバーが持っていて、開通を確かめた、この駅の進路（自動の進路と司令員の進路）。渡されなければ null（ゲームの一覧で見る）
    private HashSet<string> _autoOwned = new();    // サーバーの列車が持っている、この駅の進路（切替中に待つのはこれだけ）     // サーバーが自動で取った進路のうち、現示時素（踏切防護）の間で信号を停止に押さえている、この駅の進路

    public void Tick(HashSet<string> gameOcc, HashSet<string>? gameRoutes = null, IReadOnlyList<RelayTrain>? trains = null,
        IEnumerable<(string Interlock, string Route)>? autoRequests = null, IEnumerable<(string Interlock, string Route)>? autoHeld = null,
        IEnumerable<(string Interlock, string Route)>? autoOwned = null, IEnumerable<(string Interlock, string Route)>? autoOpen = null,
        HashSet<string>? neighborOpen = null, IReadOnlyDictionary<string, string>? neighborPoints = null, HashSet<((string, string) Section, Dir Dir)>? autoDepart = null,
        IEnumerable<(string Interlock, string Route)>? pairHeld = null)
    {
        lock (_lock)
        {
            _pairHeld = (pairHeld ?? []).Where(a => a.Interlock == Data.Interlock).Select(a => a.Route).ToHashSet();
            _autoDepart = autoDepart ?? new();
            _otherRoutes = gameRoutes ?? new();
            _neighborOpen = neighborOpen;
            _neighborPoints = neighborPoints;
            _autoRequests = (autoRequests ?? Array.Empty<(string, string)>()).Where(a => a.Interlock == Data.Interlock).Select(a => a.Route).ToHashSet();
            _autoHeld = (autoHeld ?? Array.Empty<(string, string)>()).Where(a => a.Interlock == Data.Interlock).Select(a => a.Route).ToHashSet();
            _autoOwned = (autoOwned ?? Array.Empty<(string, string)>()).Where(a => a.Interlock == Data.Interlock).Select(a => a.Route).ToHashSet();
            _autoOpen = autoOpen?.Where(a => a.Interlock == Data.Interlock).Select(a => a.Route).ToHashSet();
            _trains = trains ?? Array.Empty<RelayTrain>();
            var mine = gameOcc.Where(_known.Contains).ToHashSet();
            if (!mine.SetEquals(_gameOcc)) _gameOcc = mine;
            Update(Now());
        }
    }

    // ---- 操作 ----

    /// <summary>盤の操作。できなければ理由を返す。</summary>
    /// <summary>扱った後の向きを、記録の文にする（変わらなかった操作や、記録しない操作は null）。</summary>
    private string? LogText(string op, string id, string dir) => op switch
    {
        "signal" => $"信号てこ {id} を {(_sig.GetValueOrDefault(id) is "N" or null ? "定位" : _sig[id] + " に反位")}",
        "point" => $"転てつてこ {id} を {_ptLever.GetValueOrDefault(id) switch { "N" => "定位", "R" => "反位", _ => "自動" }}",
        "dest" => $"着点ボタン {id}",
        "direction" => $"方向てこ {id} を {_dir.GetValueOrDefault(id)}",
        "area" => $"駅扱いてこ {id} を {(_area.GetValueOrDefault(id) == "R" ? "駅扱" : "集中")}",
        "allStop" => $"一斉停止てこを {(_allStop == "R" ? "反位" : "定位")}",
        "take" => $"進路 {id} を取る（人間卒業モード）",
        "cancel" => $"進路 {id} を取り消す（人間卒業モード）",
        "graduate" => _gradOn ? "人間卒業モードを申請" : "人間卒業モードの申請を取り下げ",
        "key" when id == "turn" => _keyPos == "R" ? "解放の鍵を R（CTC から解放）" : "解放の鍵を N（自動に復位）",
        _ => null
    };

    public string? Operate(string op, string id, string? dir, bool keyAllowed, string? crewId)
    {
        lock (_lock)
        {
            var wasLocal = Local();
            // 鍵・駅扱いてこ・一斉停止は N（定位）を指定する画面がある（電子連動装置の鍵）ので、N はそのまま通す
            var d = dir is "L" or "R" || dir == "N" && op is "key" or "area" or "allStop" ? dir : "R";
            var error = OperateCore(op ?? "", id ?? "", d, keyAllowed, crewId);
            // 管理画面の記録: 解放（鍵を R）から自動に復位（鍵を N）するまでの、てこ・ボタンの扱い
            if (error == null && (wasLocal || Local()) && LogText(op ?? "", id ?? "", d) is { } text)
                _note($"信号制御盤 {Data.Name}: {text}{(crewId != null ? $"（{crewId}）" : "")}");
            Update(Now());
            return error;
        }
    }

    // 誤操作防止のキャップ（"s:12" 発点てこ・"p:31" 転てつ器てこ・"d:A" 着点ボタン・"allStop" 一斉停止・"dir:11" 方向てこ・"a:98" 駅扱の切換てこ）。
    // かぶせている間、そのてこ・ボタンは動かない。盤の状態として全員の画面に出す（サーバーを再起動するまで残る）
    private readonly HashSet<string> _caps = new();

    private bool CapOk(string cap) => cap == "allStop" && Data.AllStop != null
        || cap.StartsWith("s:") && Data.SignalLevers.Any(l => "s:" + l.N == cap)
        || cap.StartsWith("p:") && _ptLever.ContainsKey(cap[2..])
        || cap.StartsWith("d:") && Data.DestButtons.Any(b => "d:" + b.Id == cap)
        || cap.StartsWith("dir:") && Data.Directions.Any(d => "dir:" + d.N == cap)
        || cap.StartsWith("a:") && Data.Areas.Any(a => "a:" + a.Id == cap);

    private string? OperateCore(string op, string id, string dir, bool keyAllowed, string? crewId)
    {
        // キャップをかぶせたてこ・ボタンは、扱っても何も起きない
        var capOf = op switch { "signal" => "s:" + id, "point" => "p:" + id, "dest" => "d:" + id, "allStop" => "allStop", "direction" => "dir:" + id, "area" => "a:" + id, _ => null };
        if (capOf != null && _caps.Contains(capOf)) return "";   // 文は出さない（記録にも残さない）
        // 信号制御盤のない駅（三郷）は、人間卒業モードの画面の操作だけ
        if (CtcOnly && op is not ("take" or "cancel" or "graduate" or "occ")) return $"{Data.Name}には信号制御盤がありません（人間卒業モードの画面から扱います）";
        // 人間卒業モードで扱っている間は、盤のてこ・ボタンで進路や転てつ器を動かさない（両方から扱って食い違わないように。鍵・一斉停止・接近ボタンは扱える）
        if (GraduateWanted() && op is ("signal" or "point" or "dest" or "direction" or "area"))
            return "人間卒業モードで扱っています。信号制御盤から扱うには、司令用管理画面で駅扱いにして、解放の鍵を R にしてください";
        switch (op)
        {
            case "cap":
            {
                if (!CapOk(id)) return "そのてこ・ボタンはありません";
                if (!_caps.Remove(id)) _caps.Add(id);
                return null;
            }
            case "signal":
            {
                var l = Data.SignalLevers.FirstOrDefault(x => x.N == id);
                if (l == null) return "そのてこはありません";
                var cur = _sig[id];
                var next = cur == "N" ? (l.Side.Contains(dir) ? dir : "N") : (cur == dir ? cur : "N");
                if (next == cur) return null;
                _sig[id] = next;
                if (next != "N") _revAt[id] = Now();
                Event("lever", "s" + id);
                // 総括制御で保っている進路は、そのてこを倒すと、ふつうの進路に戻る（てこを戻せば解ける）
                foreach (var (n, s) in _set)
                    if (s.Hold && _routes[n].Lever == id && next == _routes[n].Side) s.Hold = false;
                // 進路てこ式の取り直し: 接近鎖錠の時素の間に、てこを同じ向きに倒し直すと、すぐ進路が戻る
                if (next != "N" && Local() && Data.Routes.FirstOrDefault(r => r.ByLever && r.Lever == id && r.Side == next
                        && _set.TryGetValue(r.Name, out var rs) && rs.ReleaseUntil != null) is { } back)
                {
                    _set[back.Name].ReleaseUntil = null;
                    Event("route", back.Name);
                }
                return null;
            }
            case "point":
            {
                if (!_ptLever.TryGetValue(id, out var cur)) return "そのてこはありません";
                string[] order = ["N", "A", "R"];
                var k = Math.Clamp(Array.IndexOf(order, cur) + (dir == "L" ? -1 : 1), 0, 2);
                if (order[k] == cur) return null;
                _ptLever[id] = order[k];
                Event("lever", "p" + id);
                return null;
            }
            case "dest":
            {
                var b = Data.DestButtons.FirstOrDefault(x => x.Id == id);
                if (b == null) return "そのボタンはありません";
                Event("button", "d" + id);
                if (!Local()) return null;
                // 取り直し: 接近鎖錠の時素の間に、てこを倒し直して同じ進路の着点ボタンを押すと、すぐ進路が戻る
                var retake = Data.Routes.FirstOrDefault(r => r.HasDest(id) && _sig[r.Lever] == r.Side && _set.TryGetValue(r.Name, out var rs) && rs.ReleaseUntil != null);
                if (retake != null)
                {
                    _set[retake.Name].ReleaseUntil = null;
                    Event("route", retake.Name);
                    return null;
                }
                // 倒れている発点てこ（いちばん新しく倒したもの）から、このボタンまでの進路を選ぶ
                var cand = Data.Routes.Where(r => r.HasDest(id) && _sig[r.Lever] == r.Side && !LeverHasRoute(r.Lever))
                    .OrderByDescending(r => _revAt.GetValueOrDefault(r.Lever)).FirstOrDefault();
                if (cand != null) { _request[cand.Lever] = cand.Name; return null; }
                // 総括制御: 倒れている第一場内のてこから、この着点まで（第一場内と第二場内をいっしょに）
                var first = Data.Routes.Where(r => r.Through.ContainsKey(id) && _sig[r.Lever] == r.Side)
                    .OrderByDescending(r => _revAt.GetValueOrDefault(r.Lever)).FirstOrDefault();
                if (first == null) return null;
                if (!_set.TryGetValue(first.Name, out var fs) || fs.Spent)
                {
                    if (LeverHasRoute(first.Lever)) return null;   // 同じてこの別の進路がある
                    _request[first.Lever] = first.Name;
                }
                var second = _routes[first.Through[id]];
                if (!LeverHasRoute(second.Lever)) _through[second.Name] = first.Lever;
                return null;
            }
            case "area":
            {
                if (!_area.ContainsKey(id)) return "その切換てこはありません";
                var next = dir == "R" ? "R" : "N";
                if (_area[id] == next) return null;
                _area[id] = next;
                Event("lever", "a" + id);
                return null;
            }
            case "direction":
            {
                var d = Data.Directions.FirstOrDefault(x => x.N == id);
                if (d == null) return "その方向てこはありません";
                var next = dir == "R" ? "R" : "L";
                if (_dir[id] == next) return null;
                _dir[id] = next;   // てこは倒れる。向きが変わるのは、条件がそろってから（Update）
                Event("lever", "d" + id);
                return null;
            }
            case "allStop":
            {
                var next = dir == "R" ? "R" : "N";
                if (_allStop == next) return null;
                _allStop = next;
                Event("lever", "allStop");
                return null;
            }
            case "key":
            {
                if (Data.ReleaseKey == null) return "鍵はありません";
                if (!keyAllowed) return "鍵を扱えるのは、勤怠管理で役職「" + CrewRoster.RelayKeyRole + "」を振られた人だけです";
                switch (id)
                {
                    case "insert":
                        if (_keyIn) return null;
                        _keyIn = true; _keyPos = "N"; _keyBy = crewId;
                        Event("keyIn", "release");
                        return null;
                    case "remove":
                        if (!_keyIn) return null;
                        if (_keyPos != "N") return "鍵を N に戻してから抜いてください";
                        _keyIn = false; _keyBy = null;
                        Event("keyOut", "release");
                        return null;
                    case "turn":
                        if (!_keyIn) return "鍵が刺さっていません";
                        var next = dir == "R" ? "R" : "N";
                        if (_keyPos == next) return null;
                        _keyPos = next;
                        Event("keyTurn", "release");
                        return null;
                }
                return "その操作はありません";
            }
            case "take": return Take(id);
            case "cancel": return Cancel(id);
            case "graduate":
            {
                // 人間卒業モードの申請（on）・取り下げ（off）。動くのは、司令用管理画面で区間の許可も出ているとき
                var on = id == "on";
                if (_gradOn == on) return null;
                // 駅扱いの駅は申請を受けない（鍵を N に戻したら自動の進路に戻る。2026-12-11 ユーザーの決定）
                if (on && KeyLocal()) return $"{Data.Name}は駅扱いで、信号制御盤で扱っています。人間卒業モードは申請できません（解放の鍵を N に戻すと、自動の進路に戻ります）";
                _gradOn = on; _gradBy = on ? crewId : null;
                Event("graduate", on ? "on" : "off");
                return null;
            }
            case "bell":
            {
                if (!_bells.TryGetValue(id, out var b)) return "そのボタンはありません";
                Event("button", "b" + id);
                if (b.Ringing) b.Acked = true;
                return null;
            }
            case "occ":
            {
                // 試験用: 線路をクリックして在線を置く・消す（relaypanel.html?test=1 のときだけ画面から送る。窓口が、試験を許したサーバーか管理キーのときだけ通す）
                if (!_known.Contains(id)) return "その回路はありません";
                if (!_testOcc.Remove(id)) _testOcc.Add(id);
                return null;
            }
        }
        return "その操作はありません";
    }
}

/// <summary>全駅の盤。駅のデータを読み、0.2 秒ごとに時間を進め、ゲームの在線を渡す。</summary>
public sealed class RelayPanels : IDisposable
{
    private readonly Dictionary<string, RelayStation> _stations = new(StringComparer.OrdinalIgnoreCase);
    private readonly SectionClaims _sectionClaims = new();   // 単線区間の出発の取り合い（盤どうし）
    private readonly PlayerRegistry _players;
    private readonly CentralControl _central;
    private readonly Timer _timer;
    private readonly ILogger<RelayPanels> _logger;

    /// <summary>
    /// 単線区間の向きを、両端の駅の方向てこから決める。両端とも解放の鍵で駅扱いなら、てこがそろったときだけその向きにし、
    /// 食い違っている間は今の向き（current）のまま変えない。片方だけなら、その駅のてこで決まる。
    /// 人間卒業モードの駅はてこを倒せないので、鍵で駅扱いにしている駅があれば数えない
    /// </summary>
    public static Dictionary<(string, string), Dir> AgreedDirs(IReadOnlyList<((string, string) Section, Dir Dir, bool ByKey)> levers, Func<(string, string), Dir?> current)
    {
        var dirs = levers.GroupBy(x => x.Section).ToDictionary(g => g.Key, g => g.First().Dir);
        foreach (var g in levers.Where(x => x.ByKey).GroupBy(x => string.CompareOrdinal(x.Section.Item1, x.Section.Item2) <= 0 ? x.Section : (x.Section.Item2, x.Section.Item1)))
        {
            dirs.Remove(g.Key);
            dirs.Remove((g.Key.Item2, g.Key.Item1));
            var dir = g.Select(x => x.Dir).Distinct().Count() == 1 ? g.First().Dir : current(g.Key);
            if (dir is { } d) dirs[g.Key] = d;
        }
        return dirs;
    }

    public RelayPanels(IWebHostEnvironment env, PlayerRegistry players, CentralControl central, IncidentManager incidents, ILogger<RelayPanels> logger, RailData rail)
    {
        _players = players;
        _central = central;
        _logger = logger;
        var root = env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        // 信号制御盤と電子連動装置（denshirendo.html）の駅。どちらも同じ仕組みで動かす（駅ID は1駅に1つ）。
        // ctc/stations は信号制御盤のない駅（三郷）。人間卒業モードの画面（tid.html?ctc=）だけで扱う（Screen = "ctc"）
        foreach (var dir in new[] { Path.Combine(root, "relaypanel", "stations"), Path.Combine(root, "denshirendo", "stations"), Path.Combine(root, "ctc", "stations") })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var text = File.ReadAllText(file);
                    var data = JsonSerializer.Deserialize<RelayStationData>(text, options);
                    if (data == null || string.IsNullOrEmpty(data.Id)) continue;
                    var id = data.Id;
                    // 在線位置の画面に渡す進路の転てつ器の向き（番号は、共通の表 point-links.json と同じ）
                    if (dir.EndsWith("stations") && dir.Contains("relaypanel"))
                        _routePoints[id] = data.Routes.GroupBy(r => r.Name).ToDictionary(g => g.Key, g => g.First().Points);
                    var interlock = data.Interlock;
                    _stations[id] = new RelayStation(data, text, () => central.IsLocal(id), turned => central.SetPanelKey(id, turned), central.SectionDir, incidents.Note, _sectionClaims,
                        route => rail.Routes.TryGetValue((interlock, route), out var def) ? def.Indicator : "",
                        () => central.GraduateAllowed(id), on => central.SetGraduateApplied(id, on), opposing: route => rail.OpposingRoutes(interlock, route),
                        paired: route => rail.PairedRoutes(interlock, route));
                }
                catch (Exception e)
                {
                    logger.LogWarning("信号制御盤のデータを読めません {File}: {Message}", Path.GetFileName(file), e.Message);
                }
            }
        }
        logger.LogInformation("信号制御盤: {Count}駅（{Ids}）", _stations.Count, string.Join("・", _stations.Keys));
        central.RelayRoutes = () => _stations.Values.SelectMany(st => st.GameRoutes).ToList();
        central.PanelHeldRoutes = () => _stations.Values.SelectMany(st => st.HeldRoutes.Select(r => (st.Data.Interlock, r))).ToList();
        central.PanelSetRoutes = () => _stations.Values.SelectMany(st => st.SetRoutes.Select(r => (st.Data.Interlock, r))).ToList();
        central.GraduateSwitching = id => _stations.TryGetValue(id, out var st) && st.GraduateSwitching;
        central.PanelCallOnRoutes = () => _stations.Values.SelectMany(st => st.CallOnRoutes.Select(r => (st.Data.Interlock, r))).ToHashSet();
        central.PanelSectionDirs = () => AgreedDirs(_stations.Values.SelectMany(st => st.PanelSectionDirs().ToList()).ToList(), central.SectionDir);
        _timer = new Timer(_ => Tick(), null, 200, 200);
    }

    public RelayStation? Get(string id) => _stations.GetValueOrDefault(id ?? "");

    /// <summary>
    /// 在線位置の画面（tid.html）用: 駅ごとに、盤で扱っているか（管理画面で駅扱い、かつ盤の解放の鍵が R）と、盤で取っている進路。
    /// </summary>
    public object TidView(Func<string, string, (string? Dest, string From, string To)> infoOf) => _stations.Select(kv => new
    {
        station = kv.Key,
        controlled = _central.IsPanelControlled(kv.Key),
        points = kv.Value.TidPoints(),
        routes = kv.Value.TidRoutes(infoOf)
    }).ToList();

    /// <summary>在線位置の画面（tid.html）用: 駅 → 進路 → 転てつ器の向き（盤の駅データの points）。</summary>
    public Dictionary<string, Dictionary<string, Dictionary<string, string>>> RoutePoints() => _routePoints;
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, string>>> _routePoints = new();

    private readonly Dictionary<string, Dictionary<string, long>> _seen = new(); // 接続ID → 回路 → 最後に踏んでいた時刻（Tick の中だけで使う）
    private int _ticking;
    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var occ = new HashSet<string>();
            var routes = new HashSet<string>();
            var now = Environment.TickCount64;
            var trains = new List<RelayTrain>();
            var players = _players.Snapshot();
            foreach (var p in players)
            {
                // 盤に出す在線・進路は、在線位置の画面・進路を決めるサーバーと同じ人（PlayerInfo.CountsAsOnTrack）だけ。共有していない人、
                // 運転画面にいない人、ゲームとつながっていない人、列番のない人の列車がいる回路が盤でだけ赤く光り、場内が引けなくなるのを防ぐ
                if (!p.CountsAsOnTrack) continue;
                occ.UnionWith(p.TrackCircuits);
                foreach (var (il, rt) in p.GameRoutes) routes.Add($"{il}/{rt}");
                // 列車ごとに、いまいる回路と、少し前（60秒以内）に踏んでいた回路（盤が転てつ器の向きを推す手がかり）
                if (p.TrackCircuits.Count == 0) continue;
                if (!_seen.TryGetValue(p.ConnectionId, out var seen)) _seen[p.ConnectionId] = seen = new();
                foreach (var c in p.TrackCircuits) seen[c] = now;
                foreach (var c in seen.Where(kv => now - kv.Value > 60_000).Select(kv => kv.Key).ToList()) seen.Remove(c);
                trains.Add(new RelayTrain(p.TrackCircuits.ToHashSet(), seen.Keys.ToHashSet(), p.ConnectionId, RailData.NormalizeTrain(p.CountedTrainNumber)));
            }
            foreach (var id in _seen.Keys.Where(id => players.All(p => p.ConnectionId != id)).ToList()) _seen.Remove(id);
            var auto = _central.AutoRouteRequests(); // ロックの外で（RouteEngine のロックの中から盤を読むので、盤のロックの中では呼ばない）
            var held = _central.AutoHeldRoutes();
            var owned = _central.AutoOwnedRoutes();
            var open = _central.AutoOpenRoutes();
            // 隣の駅の進路が開通しているか（接近区間の条件）: ゲームの一覧・サーバーが持っている進路・盤が進行にしている進路のどれかにあるもの
            var anyOpen = routes.Concat(open.Select(o => $"{o.Interlock}/{o.Route}"))
                .Concat(_stations.Values.SelectMany(st => st.GameRoutes).Select(r => $"{r.Interlocking}/{r.RouteName}")).ToHashSet();
            var points = _stations.SelectMany(kv => kv.Value.TidPoints().Select(p => (Key: $"{kv.Key}_{p.Key}", p.Value))).ToDictionary(p => p.Key, p => p.Value);
            // 自動・司令員が取っている、単線区間へ出る出発進路の区間と向き（盤の出発と向かい合わせないため）。
            // 列車が駅間に入ったあとは、在線と区間の向きで止める（SectionOk）
            var byAuto = auto.Concat(owned).Concat(open).Concat(_central.DispatchRoutes().Select(r => (Interlock: r.Interlocking, Route: r.RouteName))).ToHashSet();
            var departing = _stations.Values.SelectMany(s => s.Data.Directions.Where(d => d.Section.Count == 2 && d.Out.Any(n => byAuto.Contains((s.Data.Interlock, n))))
                .Select(d => (SectionClaims.Norm(d.Key), d.DirOf(d.OutSide)))).ToHashSet();
            // 進路の記録がなくても、出発進路の内方に列車がいる区間（引き継ぎ・列番の変更などで記録が消えた列車）
            departing.UnionWith(_central.LeavingSections().Select(s => (SectionClaims.Norm(s.Section), s.Dir)));
            var pairHeld = _central.PairRoutesHeld();
            // 1駅が例外を出しても、ほかの駅は続ける（後ろに並ぶ駅が毎回飛ばされないように）
            foreach (var (id, s) in _stations)
            {
                try { s.Tick(occ, routes, trains, auto, held, owned, open, anyOpen, points, departing, pairHeld); }
                catch (Exception e) { LogError(id, e); }
            }
        }
        catch (Exception e) { LogError("", e); /* 次の回でやり直す */ }
        finally { Interlocked.Exchange(ref _ticking, 0); }
    }

    // 例外の記録は、駅ごとに1分に1回まで（0.2秒ごとに同じ例外を出し続けないように）。間に飛ばした回数も添える
    private readonly Dictionary<string, (long At, int Skipped)> _errorLogged = new();   // Tick の中だけで使う
    private void LogError(string station, Exception e)
    {
        var now = Environment.TickCount64;
        if (_errorLogged.TryGetValue(station, out var last) && now - last.At < 60_000)
        {
            _errorLogged[station] = (last.At, last.Skipped + 1);
            return;
        }
        _errorLogged[station] = (now, 0);
        var skipped = last.Skipped > 0 ? $"（前の記録のあと {last.Skipped} 回）" : "";
        if (station == "") _logger.LogError(e, "信号制御盤の時間の経過で例外{Skipped}", skipped);
        else _logger.LogError(e, "信号制御盤 {Station} の時間の経過で例外{Skipped}", station, skipped);
    }

    /// <summary>盤のある駅（駅ID と駅名）。内線電話の駅の一覧に使う。</summary>
    public List<(string Id, string Name)> StationList() =>
        _stations.Values.Where(s => !s.CtcOnly).Select(s => (s.Data.Id, s.Data.Name.Length > 0 ? s.Data.Name : s.Data.Id)).OrderBy(s => s.Id, StringComparer.Ordinal).ToList();

    public void Dispose() => _timer.Dispose();
}
