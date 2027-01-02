using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// にぎやかしの列車（サーバーだけで走る列車）。ゲームを持たない参加者として <see cref="PlayerRegistry"/> に載せる。
///
/// ・進路は、プレイヤーの列車と同じく <see cref="RouteEngine"/> が決める。決まった進路は、すぐ開通したものとして扱う
///   （本物のゲームの代わり。開通の判断は RouteEngine が在線・ほかの進路を見て済ませている）。開けた進路は、ほかのプレイヤーのゲームにも写る
/// ・在線は、ほかのプレイヤーへの信号（SignalCalculator の R）・TID・信号制御盤に、ふつうの列車として出る
/// ・自分の信号は、プレイヤーに配るのと同じもの（<see cref="StateBroadcaster"/> の ClientState）を受け取る。
///   閉塞信号機は R でなければ進む。駅の信号機は、自分の進路が開いていて R でなければ進む
/// ・走る道筋は、信号機の「次の信号機」（Signals.json の next）と進路の軌道回路（Interlockings.json）をつないで作る
/// ・距離は Data/AiTrains.json（ゲームの自動運転で走ったときの信号機の位置・番線ごとの停止位置・軌道回路の長さの見込み）。
///   ない所は、軌道回路の長さを決め打ちにする
/// ・速さは、次の停車駅の時刻に間に合うように決める（残り距離 ÷ 残り時分 × 1.1）。上限は <see cref="LimitCap"/>（区間の最高・線路の制限・分岐 40km/h）
///
/// 決まり（2026-11-20 ユーザー。使うのは基本的にダイヤ運転モード）
/// ・自動進路構成（RouteEngine）とは切り離す。自動進路構成は、列車番号ごとに決められたタイミングで決められたように進路・信号を出すだけで、
///   にぎやかしのために変えない。にぎやかしは、時刻・司令員の指示・信号に従って運転するだけ（番線・順序・抑止は、信号と進路に表れる）
/// ・自分で番線を選ぶのは出すときだけ。ダイヤ運転モードではダイヤの番線にだけ出し、空いていなければ待つ。時刻を過ぎた駅には出さない（順序を崩さない）
/// ・ユーザーが運転画面で運転している列車は出さない。出勤した行路の列車・列番を入れただけの列車は、本人が運転画面に入るまで自動運転で走らせる（2026-12-23 ユーザー）
/// ・ユーザーがその列番で運転画面に入ったら引き継ぐ。その駅・番線へこれから着く（着いている）なら、着くまで出現待ちにして引き継がせる。
///   もう過ぎている・違う番線なら、自動運転の列車を消して、ユーザーはその場所から始める
/// </summary>
public sealed partial class AiTrains : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(200);
    private const double Accel = 0.65;          // m/s²（約 2.3km/h/s）
    private const double Decel = 0.70;          // m/s²（約 2.5km/h/s）
    private const double ProtectionDecel = 1.1; // m/s²（防護受信時、約4 km/h/s）
    private const double OvershootMax = 30;     // 停止位置をこれだけ過ぎて止まっても、その駅に着いたとする
    private const double SignalMargin = 8;      // R の信号機の何 m 手前で止まるか
    private const double CarLength = 20;
    private const double DefaultStationCircuit = 150;
    private const double DefaultLineCircuit = 450;
    private const int MinDwellSeconds = 15;
    private const double ShuntSpeed = 25 / 3.6; // 入換の速さ
    /// <summary>折り返した列車を、遅れて着いても番線に止めておく時間（ロープレ時刻の秒）の下限と上限。乗務員が交代できるように。</summary>
    private const int TurnbackHoldMin = 90, TurnbackHoldMax = 180;
    /// <summary>車内点検がある折り返し: 特急が館浜に着いたときは、上限の時間を止める。</summary>
    private const string InspectionStation = "TH76", InspectionType = "特急";

    /// <summary>折り返しの停車時間を下限〜上限（秒。両端を含む）から選ぶ。テストでは固定の値に差し替える。</summary>
    public Func<int, int, int> PickTurnbackSeconds { get; set; } = (min, max) => Random.Shared.Next(min, max + 1);

    /// <summary>
    /// 番線で折り返すときの停車時間（秒）。折り返しごとに1回だけ決める。arrived は着いた列車、nextDep は次の列車の発時刻。
    /// ダイヤ上の折り返し時間のほうが短ければそれにする（定刻に着いた列車を遅らせない）が、下限は下回らない
    /// </summary>
    private int TurnbackSeconds(DiaTrain arrived, string stationId, TimeSpan? nextDep)
    {
        if (stationId == InspectionStation && arrived.Type == InspectionType) return TurnbackHoldMax;
        var seconds = PickTurnbackSeconds(TurnbackHoldMin, TurnbackHoldMax);
        if (nextDep is { } dep && DiaTime.TimeOfDay(arrived.Stops.LastOrDefault(s => s.StationId == stationId)?.Arr) is { } arr
            && DiaTime.Wrap(dep - arr).TotalSeconds is var planned && planned < seconds)
            seconds = (int)Math.Max(TurnbackHoldMin, planned);
        return seconds;
    }

    /// <summary>
    /// 引上線で折り返すときの停車時間（秒。引上線の奥に止まった時刻から）。次の列車の発車時刻から番線への入換と乗降の見込みを
    /// 引いた時刻までに引上線を出られるよう短くするが、下限は下回らない。
    /// </summary>
    private int SidingTurnbackSeconds(DiaTrain arrived, StationDef st, TimeSpan? nextDep, string circuit, int? track)
    {
        if (st.Id == InspectionStation && arrived.Type == InspectionType) return TurnbackHoldMax;
        var seconds = PickTurnbackSeconds(TurnbackHoldMin, TurnbackHoldMax);
        if (nextDep is { } dep && _clock.Now is { } now)
        {
            var row = st.DiagramRows.FirstOrDefault(r => r.Circuit == circuit).Label;
            var move = row != null && track != null && st.ShuntSeconds.TryGetValue($"{row}>{track}", out var sec) ? sec : RouteEngine.DefaultShuntMoveSeconds;
            var room = DiaTime.Wrap(dep - now).TotalSeconds - move - MinDwellSeconds;
            if (room < seconds) seconds = (int)Math.Max(TurnbackHoldMin, room);
        }
        return seconds;
    }

    // ---- 三郷（ゲームの線区の新大路方の端。上りは1番線、下りは2番線） ----
    /// <summary>上りがここに入ったら、ExitSeconds（ロープレ時刻の秒）で消す: 13RT（1番線の先、新大路方の出口）。</summary>
    private static readonly HashSet<string> ExitCircuits = new() { "TH57_13RT" };
    private const double ExitSeconds = 20;
    /// <summary>三郷を通過する下り（新大路方から入ってくる）は、通過時刻の EntryLeadSeconds 前に 2番線に出す。</summary>
    private const string EntryStation = "TH57";
    /// <summary>
    /// 赤山町: ゲームは三郷から始められないので、三郷から来る下りの列車は、ユーザーが赤山町で始める。そのときは、自動運転の同じ列番の列車を
    /// 三郷から走らせ、赤山町に着いて止まったら、ユーザーの列車に置き換える（それまでユーザーの列車は出現待ち。PlayerRegistry.StandInPrefix）
    /// </summary>
    private const string StandInStation = "TH58";
    private readonly ConcurrentDictionary<(string Conn, string Number), byte> _handedOver = new(); // 引き継ぎ済み（もう待たせない）
    /// <summary>
    /// 自動運転の列車がこれから止まる（止まっている）番線。列番 → 番線の並び。終点で折り返す列番は、その終点の番線も入れる。
    /// ユーザーがここで始めたら、着くまで待たせて引き継がせる（赤山町の引き継ぎを、ほかの駅にも広げたもの。周期ごとに作り直す）
    /// </summary>
    private volatile Dictionary<string, List<HandPoint>> _handPoints = new();
    private sealed record HandPoint(string Station, int Track, string Circuit);
    private readonly ConcurrentDictionary<string, (string Number, string Circuit)> _waitAt = new(); // 上で待たせている接続 → 列番と番線の回路
    private volatile HashSet<string> _standInPassed = new(); // 自動運転の列車がもう赤山町を過ぎた列番（ユーザーを待たせても着かない）
    private HashSet<string> _standInExpected = new(); // 赤山町でユーザーが始めるはずの列番（確定した列番・出勤した行路で赤山町から乗る列車）。自動運転の列車は赤山町で待つ
    // 赤山町でユーザーを待つのは、ダイヤの発車時刻から WaitLimits.StandInWait まで。過ぎたら自動運転のまま先へ行く（3番線をふさぎ続けない）
    /// <summary>ユーザーが赤山町で始める、赤山町を通過する列車（特急）は、赤山町3番線に臨時停車させる（ユーザーは3番線からしか始められない）。</summary>
    private const int StandInTrack = 3;
    private readonly HashSet<string> _standInStopSet = new(); // 上の臨時停車・番線を、ここで入れた列番（戻す候補。戻すのは出所が自分のものだけ）
    private readonly HashSet<string> _standInBlockedNoted = new(); // 人の指示のため臨時停車にできないと、記録に出した列番（1回だけ出す）
    private const double EntryLeadSeconds = 20;
    private static readonly TimeSpan TerminalLinger = TimeSpan.FromSeconds(60);
    // 継続乗務の在線: WaitLimits.GhostTakeOver（3分）残ったら自動運転の列車として引き継ぐ。引き継げないまま WaitLimits.GhostGiveUp（6分）たったら在線を消す
    // （進路・鎖錠は、列車がいなくなったものとして RouteEngine が解く。引き継げない在線を残し続けると、番線・駅間をふさいで後ろの列車が詰まる。
    // 本番で大きな渋滞のきっかけになった）。入換で残した在線は、持ち主が参加していないまま WaitLimits.ParkedGhostOrphan（15分）たったら消す

    private readonly RailData _rail;
    private readonly PlayerRegistry _players;
    private readonly GameClock _clock;
    private readonly RouteEngine _routes;
    private readonly CentralControl _central;
    private readonly IncidentManager _log;
    private readonly CrewRoster _crew;
    private readonly DutyRosters _duties;
    private readonly ProtectionRadio _protectionRadio;
    private readonly DispatcherProtection _dispatcherProtection;

    /// <summary>駅の非常停止ボタン。ホームの表がこのクラスから作る停目の表を使うので、起動のあとで入れる。</summary>
    public StationEmergency? StationEmergency { get; set; }

    /// <summary>速度規制。起動のあとで入れる。</summary>
    public SpeedRestrictions? Speeds { get; set; }
    private readonly ILogger<AiTrains>? _logger;

    private readonly Dictionary<string, HashSet<string>> _adj;
    private readonly Dictionary<string, List<RouteDef>> _routesBySignal;
    private readonly List<Dictionary<string, double>> _signalRuns = new();
    private readonly List<List<(double Pos, double Kmh)>> _limitRuns = new(); // _signalRuns と同じ並び。制限速度が変わった地点
    private readonly List<Dictionary<string, int>> _trackRuns = new(); // _signalRuns と同じ並び。その走りで止まった駅の番線
    // 読み込んだあとで作り置くもの（LoadDistances。毎周期、列車ごとに探し直さない）
    private readonly List<double> _signalRunEnds = new(); // _signalRuns と同じ並び。その走りのいちばん先の信号機の位置
    private readonly Dictionary<string, List<int>> _limitRunsBySignal = new(); // 信号機 → その信号機があり、制限の記録がある走り（並びの順）
    private readonly Dictionary<(string Station, Dir Dir, int Track), StopSpec> _stopByTrack = new(); // _stops の、駅・向き・番線ごとの最初のもの
    private readonly Dictionary<(string Station, Dir Dir), StopSpec> _stopByStation = new(); // _stops の、駅・向きごとの最初のもの
    private readonly Dictionary<(string, string), double?> _chainCache = new(); // ChainDistance の答え
    private Dictionary<string, List<(string To, double D)>>? _chainEdges; // ChainDistance の道（記録の隣どうしの信号機）
    private readonly List<StopSpec> _stops = new();
    private readonly Dictionary<string, double> _circuitLengths = new();
    private readonly UnyoCars _unyoCars; // 運行番号ごとの両数（Data/UnyoCars.csv。ない運行は6両）
    private readonly StopMarkers _markers; // 停止位置目標（両数に合った停目に止める。Data/StopMarkers.*.csv）
    private Dictionary<string, Dictionary<string, string>> _couplePartners = new(); // 連結: 列車ID → 駅ID → 番線で待つ増結車（RouteEngine から周期ごとに写す）
    private static readonly TimeSpan CoupleStopB = TimeSpan.FromSeconds(5); // 連結: 停B で止まっている時間
    private readonly List<(string Child, int Cars, string Station, int Track, string Parent)> _pendingSplits = new(); // 解放: これから出す車両
    private readonly List<((string Child, int Cars, string Station, int Track, string Parent) Split, string ParentId, string Circuit)> _splitsAfterLeave = new(); // 解放: 元の列車が番線から出るのを待つ車両

    private readonly object _lock = new();
    private readonly Dictionary<string, Train> _trains = new();
    private int _seq;

    // ---- 自動運転列車アリ/ナシ（アリなら、ダイヤの列車を時刻に合わせて自動で出す） ----
    private bool _enabled;
    private readonly HashSet<string> _errorLogged = new(); // 例外を記録した列車（同じ列車で何度も書かない）
    /// <summary>
    /// 自動で出した・続けて走った列番 → そのロープレ時刻（同じ列車を二度出さない）。12時間たったら忘れる（ForgetOld）: 終夜運転で日をまたいで
    /// 続けて走らせると、次の日も同じ列番の列車を出すため（忘れないと、2日目は自動運転列車が1本も出なかった）
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _spawned = new();

    /// <summary>
    /// ユーザーが運転画面で走らせた列番 → 最後に走っているのを見たロープレ時刻（自動運転で同じ列車をもう一度出さない）。
    /// 入庫した・次の列番に変えたあとは、その列番はユーザーの列車でなくなる。続きの列番を走っていれば LaterPartActive で分かるが、
    /// 行路でほかの運用の列車に乗り継ぐと分からず、始発駅の発車から10分の間なら自動運転でまた出していた
    /// （館浜→駒野の入庫の 回2220A を走らせ、駒野で 回2299 に変えると、自動運転の 回2220A が館浜に出た）。
    /// 走ったと見るのは、運転画面で動いたとき（列番を入れただけ・打ち直す前の列番で止まっているだけでは覚えない）。
    /// _spawned と同じく12時間で忘れ、ロープレ時刻を飛ばした・戻したら消す。自動運転列車のアリ/ナシでは消さない（ユーザーが走らせたのは変わらない）
    /// </summary>
    private readonly Dictionary<string, TimeSpan> _userRan = new();

    // 遅れで消した列番 → 消したロープレ時刻（続きの列車は時刻どおり出すので、打ち切りの続きに数えない）
    private readonly Dictionary<string, TimeSpan> _lateRemoved = new();
    // 打ち切りの指定があって、もう走った列番（_spawned は12時間で忘れるので、別に持つ。打ち切りを外したら消す）
    private readonly HashSet<string> _cutRan = new();
    // 受け持つ車両がないので出さない列番（SkippedTrains の答え。出発順序の予定からも外す）
    private volatile IReadOnlySet<string> _skipped = new HashSet<string>();
    // 出さない続きの列車を、出来事の記録に書いたもの（同じことを何度も書かない。出さない理由がなくなったら消す）
    private readonly HashSet<string> _skipNoted = new();

    /// <summary>この速さ（km/h）より速く動いたら、ユーザーがその列番を走らせたと見る。</summary>
    private const float UserRanKmh = 3f;

    /// <summary>出した列番と、それに付く記録を全部忘れる（_lock の中で）。</summary>
    private void ForgetSpawned()
    {
        _spawned.Clear();
        _lateRemoved.Clear();
        _cutRan.Clear();
    }

    /// <summary>出した・続けて走った列番を覚える（_lock の中で）。</summary>
    private void NoteSpawned(string number)
    {
        number = RailData.NormalizeTrain(number);
        _spawned[number] = _clock.Now ?? TimeSpan.Zero;
        _lateRemoved.Remove(number); // 遅れで消したあと、手で出し直した
    }

    /// <summary>
    /// 覚えてから12時間たった列番を忘れる（_lock の中で。周期ごとに呼ぶので、12時間を過ぎた所で「これから先の時刻」に見える）。
    /// ロープレ時刻を飛ばした・戻したときは、周期の側で全部忘れる。時計の細かい合わせ直しで消さないように、1時間の余裕をみる
    /// </summary>
    private static void ForgetOld(Dictionary<string, TimeSpan> seen, TimeSpan now)
    {
        foreach (var number in seen.Where(x => DiaTime.Wrap(now - x.Value) < -TimeSpan.FromHours(1)).Select(x => x.Key).ToList()) seen.Remove(number);
    }
    private HashSet<string> _unplaced = new();         // 運転画面に入った直後で、位置がまだ分からないユーザーの列番
    private static readonly TimeSpan UnplacedHold = TimeSpan.FromSeconds(10); // その列番の前の列車を、終点で待たせる長さ（位置が届かないままなら、待たずに終える）
    private HashSet<string> _waitNumbers = new();      // 自動運転の列車が着くのを、赤山町のほかの駅で待っているユーザーの列番（_waitAt のうち、いま待っている人）
    private HashSet<string> _userTrains = new();       // ユーザーの列車（運転画面で運転している列番。UserTrains）
    private HashSet<string> _userInGame = new();       // 運転画面に出ているユーザーの列番
    private DateTime _lastSpawnUtc;
    private TimeSpan? _lastGame;
    /// <summary>
    /// 途中の駅から出してよい列車の目安のロープレ時刻（自動運転列車をアリにした・ロープレ時刻を飛ばしたときの時刻）。
    /// このとき、もう始発駅を出ているはずの列車だけ、このとき走っているはずの所から出す。それ以外の列車は始発駅にだけ出す
    /// </summary>
    private TimeSpan? _catchUpAt;
    private bool _catchUpNext = true; // 次に AutoSpawn をまわすときに _catchUpAt を決める
    /// <summary>
    /// _catchUpAt を使う長さ（ロープレ時刻）。過ぎたら消す。その時刻に走っているはずだった列車は、これより前に線区を走り終えている
    /// （所定の列車で線区の中を走る時間はいちばん長くて約70分。始発駅で待つ 10分を足しても足りる。Gokko.Tests の --data で確かめる）。
    /// 消さないと、時刻の差は ±12時間で比べるので、12時間たつと、これから出る列車がみな「もう始発駅を出ている」ことになって1本も出なくなる
    /// （22:29 にアリにして、翌 10:29 から自動で出なくなった）。出す予定は 60分先まで見るので、11時間より短くする
    /// </summary>
    public static readonly TimeSpan CatchUpWindow = TimeSpan.FromHours(6);
    // 始発駅で出せないまま、発車時刻を WaitLimits.GiveUp（10分）過ぎたら出すのをやめる（走っている列車を遅れで消すのと同じ時間）
    /// <summary>出現前の列車として、ダイヤグラムに出す先の長さ（始発駅の発車時刻まで）。</summary>
    private static readonly TimeSpan PendingHorizon = TimeSpan.FromMinutes(60);
    private readonly Dictionary<string, TimeSpan> _heldSeen = new(); // 出現前に抑止されていた列番 → 最後に抑止を見たロープレ時刻
    private volatile IReadOnlyList<PendingTrain> _pending = [];

    /// <summary>
    /// 出現前の列車（これから始発駅に自動で出す列車）。Station・Track は出す駅と番線、Due は出すときの発車時刻（ロープレ時刻。
    /// ダイヤグラムの◆で発車時刻を決めていれば、その時刻）、Held は抑止中で出さない、Late は時刻を過ぎても出せていない。
    /// User は、自動では出さないユーザーの列車（まだ乗っていない後運用・行路の列車）。走行順にダイヤの時刻で入れるためだけの一覧（UserPending）で、
    /// 出す時刻を UserPendingGiveUp 過ぎたら入れない（Late にはしない）
    /// After は、自動運転列車の後運用（FollowPending）の、前の列車の列番。前の列車がその駅に着いてから、続けて・折り返して走る
    /// </summary>
    public sealed record PendingTrain(string Number, string Station, int? Track, bool TrackFixed, TimeSpan Due, bool Held, bool Late, bool User = false, string? After = null);

    /// <summary>
    /// 走っている・出現前の自動運転列車の後運用（続けて・折り返して走る列番。いくつ先でも）。別の列車としては出さない。走行順にだけ、ダイヤの時刻で入れる。
    /// 前の列車がいる間は必ず走るので、時刻を過ぎても外さない（前の列車が消えれば一覧からもなくなる）。ロックを取らずに読める
    /// </summary>
    public IReadOnlyList<PendingTrain> FollowPending => _followPending;
    private volatile IReadOnlyList<PendingTrain> _followPending = [];

    /// <summary>
    /// ユーザーがまだ乗っていないユーザーの列車（折り返して次になる後運用・行路のこの先の列車・ユーザーの運行番号のこの先の列車）を、
    /// 走行順に入れておく長さ（始発駅のダイヤの発車時刻から）。これを過ぎてもユーザーが乗らなければ、走行順から外す（対向列車をずっと待たせない）
    /// </summary>
    public static readonly TimeSpan UserPendingGiveUp = WaitLimits.GiveUp;

    /// <summary>
    /// 発車時刻 due が、今（now）から12時間より先か。ダイヤグラムの1日（3時〜翌3時）の中で比べる。
    /// 時刻を過ぎて WaitLimits.GiveUp たっていない列車（3時をまたいで、始発駅で待っている列車）は、先の列車としない
    /// </summary>
    public static bool IsFarAhead(TimeSpan due, TimeSpan now) =>
        DiaTime.Mod(due.TotalSeconds - DiaTime.DiagramStart) - DiaTime.Mod(now.TotalSeconds - DiaTime.DiagramStart) > DiaTime.Day / 2
        && DiaTime.Mod((now - due).TotalSeconds) > WaitLimits.GiveUp.TotalSeconds;
    private volatile IReadOnlyList<PendingTrain> _userPending = [];

    /// <summary>まだ乗っていないユーザーの列車（AutoSpawn が作り直す。ロックを取らずに読める）。自動では出さない。</summary>
    public IReadOnlyList<PendingTrain> UserPending => _userPending;

    /// <summary>出現前の列車（AutoSpawn が2秒ごとに作り直す。ロックを取らずに読める）。</summary>
    public IReadOnlyList<PendingTrain> Pending => _pending;

    /// <summary>実際の時刻（UTC）を、そのときのロープレ時刻にする（now は今のロープレ時刻）。</summary>
    private TimeSpan GameAt(DateTime utc, TimeSpan now) =>
        now + TimeSpan.FromTicks((long)((utc - DateTime.UtcNow).Ticks * (_clock.Speed > 0 ? _clock.Speed : 1)));
    private readonly HashSet<string> _takeOverLogged = new(); // 引き継げなかったことを記録した継続乗務の在線（同じものを何度も書かない）
    private const long StatusLogMaxBytesPerDay = 20L * 1024 * 1024; // 状態の記録の1日の上限
    private readonly DailyLog _statusFile = new("ai", StatusLogMaxBytesPerDay);

    public AiTrains(string dataDir, RailData rail, PlayerRegistry players, GameClock clock, RouteEngine routes, CentralControl central,
        IncidentManager log, CrewRoster crew, DutyRosters duties, CrewRelay relay, ProtectionRadio protectionRadio,
        DispatcherProtection dispatcherProtection, StopMarkers markers, ILogger<AiTrains>? logger = null)
    {
        _crew = crew;
        _duties = duties;
        _relay = relay;
        _protectionRadio = protectionRadio;
        _dispatcherProtection = dispatcherProtection;
        _markers = markers;
        _rail = rail;
        _players = players;
        _clock = clock;
        _routes = routes;
        _central = central;
        _log = log;
        _logger = logger;
        _adj = TrackAdjacency.Load(Path.Combine(dataDir, "TrackCircuits.json"));
        _routesBySignal = rail.Routes.Values.Where(r => r.Signal.Length > 0).GroupBy(r => r.Signal).ToDictionary(g => g.Key, g => g.ToList());
        LoadDistances(Path.Combine(dataDir, "AiTrains.json"));
        _unyoCars = UnyoCars.Load(dataDir, rail.BaseDia.Values.Select(d => d.Unyo).OfType<string>().ToHashSet());
        foreach (var p in _unyoCars.Problems) { _logger?.LogWarning("両数の表: {Problem}", p); _log.Note($"両数の表: {p}"); }
        _crossingStops = CrossingStops.Load(dataDir, rail.Signals.Keys.ToHashSet());
        foreach (var p in _crossingStops.Problems) { _logger?.LogWarning("踏切の止まる所: {Problem}", p); _log.Note($"踏切の止まる所: {p}"); }
        players.VirtualTrains = Snapshot;
        players.StandInHold = StandInReason;
        players.RunsOnFromExit = RunsOnToMisato;
        routes.PendingTrains = () => _pending;
        routes.UserPendingTrains = () => _userPending;
        routes.FollowPendingTrains = () => _followPending;
        routes.SkippedTrains = () => _skipped;
        routes.CarsOfTrain = CarsOf; // 運転整理の案で、入りきらない番線を候補から外す
        routes.StopMarkerTable = markers;
        players.GhostDeleted += OnGhostDeleted;
    }

    /// <summary>特発臨（司令員がその場で立てる臨時列車）。元の列車が発駅に止まったら、特発臨の列番に変える。</summary>
    public TokuhatsuRinji? Rinji { get; set; }

    /// <summary>走っている自動運転の列車の両数（特発臨に引き継ぐ）。走っていなければ null。</summary>
    public int? CarsNow(string number)
    {
        var key = RailData.NormalizeTrain(number);
        lock (_lock) return _trains.Values.FirstOrDefault(t => t.Number == key)?.Cars;
    }

    // =========================================================================================
    // 遅れた自動運転列車を消す（消す決まりは、これ1つ）
    // =========================================================================================

    private readonly HashSet<string> _cancelNoted = new(); // 「運休の候補」と記録に出した列番（同じ列番で何度も書かない）

    /// <summary>
    /// 遅れた自動運転列車を消す（ユーザーが決めた。2026-11-30）。ダイヤからの遅れ（<see cref="LateSeconds"/>）が <see cref="WaitLimits.GiveUp"/>（10分）を超えたら、
    /// 司令員がいなければ消す。司令員の出勤中は消さず、「運休の候補」として司令用管理画面に列番と遅れを出す（<see cref="Train.CancelCandidate"/>。
    /// 司令員は、今ある自動運転列車を消す操作で消せる）。消したら true。
    ///
    /// 前は、進路待ち・信号の手前で止まったまま10分動かない列車だけを消していた（RemoveIfStuck）。動いていれば何時間遅れても消えず、
    /// 何時間も遅れた列車の上に新しい列車が時刻どおり出続けて、単線区間があふれた（2026-11-30 本番）。止まったままの列車も、
    /// 止まっている間に遅れが増えて10分を超えるので、この1つの決まりで消える（消す決まりを2つにしない）。
    ///
    /// 消さない列車（<see cref="KeepFromLateRule"/>）: ユーザーに引き継ぐ列車、次の列番がユーザーの列車になる列車、入換の途中の列車、
    /// 増結車（連結の相手を待つ決まりが別にある）、特発臨に変わる元の列車、終わりの印が付いた列車、防護無線で止まっている列車。
    ///
    /// 消したときは、サーバーの記録（警告）にも出す。折り返しの次の列番は、まだ出していない列番なので、その駅の始発として時刻どおり出る（AutoSpawn）。
    /// </summary>
    private bool RemoveIfLate(Train t, double gameDt, bool protectedStop, bool shielded, IReadOnlyDictionary<string, string> standIn)
    {
        t.LateSeconds = LateSeconds(t, gameDt, protectedStop, shielded);
        var over = t.LateSeconds is { } late && late > WaitLimits.GiveUp.TotalSeconds && !protectedStop && !KeepFromLateRule(t, standIn);
        if (!over) { t.CancelCandidate = false; _cancelNoted.Remove(t.Number); return false; }
        var minutes = (int)Math.Floor(t.LateSeconds!.Value / 60);
        // 司令員の出勤中は、サーバーは黙って列車を消さない（司令員が見て決める）。運休の候補として出すだけ
        if (!AutoInstructionRule.MayOverridePerson(_crew))
        {
            t.CancelCandidate = true;
            if (_cancelNoted.Add(t.Number))
                _log.Note($"にぎやかし: {t.Number} は {minutes}分遅れています（運休の候補。司令員の出勤中なので消しません）");
            return false;
        }
        _trains.Remove(t.Id);
        _lateRemoved[t.Number] = _clock.Now ?? TimeSpan.Zero;
        _cancelNoted.Remove(t.Number);
        var text = $"にぎやかし: {t.Number} は {minutes}分遅れたので消しました（司令員不在。遅れが{WaitLimits.GiveUp.TotalMinutes:0}分を超えた自動運転列車は消す。消したときの状態: 「{t.Status}」）";
        _log.Note(text);
        _logger?.LogWarning("遅れた自動運転列車を消しました: {Text}", text);
        return true;
    }

    /// <summary>
    /// 自動運転列車のダイヤからの遅れ（ロープレ時刻の秒。早ければ負）。ダイヤの時刻がこの先になければ null。
    ///
    /// 測り方: 次に出る所（駅に止まっていればその駅、走っていれば次に通る・止まる所）のダイヤの発（なければ着・通過）の時刻から、今どれだけ過ぎたか。
    /// まだそこを出ていないので、本当の遅れはこれより小さくならない。司令員がダイヤグラムの◆で発車時刻をずらしていれば、ずらした時刻から数える。
    /// 人が止めている・待てば動く分は数えない（<see cref="Train.ExcusedSeconds"/> に足して、遅れから引く）:
    /// 抑止・開通指示待ち（集中扱い）・盤で扱っている駅・時刻の待ち・防護無線、それに、遅いユーザーの列車のすぐ後ろ・ユーザーの列車を待っている間（shielded）。
    /// 引く分は、そのときの遅れより大きくしない（あとで遅れを取り戻したら、引く分も一緒に減る。早く着いた列車の待ちは貯めない）。
    /// </summary>
    private double? LateSeconds(Train t, double gameDt, bool protectedStop, bool shielded)
    {
        if (_clock.Now is not { } now) return null;
        PlanStop? at = null;
        TimeSpan due = default;
        for (var i = t.Dwelling ? t.DwellIndex : t.PlanIndex; i < t.Plan.Count && at == null; i++)
            if ((t.Plan[i].Dep ?? t.Plan[i].Arr) is { } d) (at, due) = (t.Plan[i], d);
        if (at == null) return null;
        foreach (var number in new[] { t.Number, t.Dia.Number }.Distinct())
            if (_central.OpenAt(number, at.StationId) is { } openAt && DiaTime.Wrap(GameAt(openAt, now) - due) > TimeSpan.Zero) due = GameAt(openAt, now);
        var raw = DiaTime.Wrap(now - due).TotalSeconds;

        // 人が止めている・待てば動く待ちは、止まっている間だけ数えない（走っている間の理由の文は、この先の駅のことなので見ない）。
        // ユーザーの列車のせいの待ち（shielded）は、遅いユーザーの列車の後ろをゆっくり走っている間も数えない
        var why = (t.PlanDetail ?? t.RouteMessage ?? "") + " " + t.Status;
        var stopped = t.Speed <= 0;
        var excused = protectedStop || shielded || t.TurnHolding
                      || stopped && (_central.IsHeld(t.Number, at.StationId)
                                     || why.Contains("抑止") || why.Contains("集中扱い") || why.Contains("盤") || why.Contains("時刻"));
        if (excused) t.ExcusedSeconds += gameDt;
        else t.ExcusedSeconds += gameDt * t.RestrictionSlow; // 速度規制で遅くなった分
        t.ExcusedSeconds = Math.Min(t.ExcusedSeconds, Math.Max(0, raw));
        return raw - t.ExcusedSeconds;
    }

    /// <summary>
    /// 遅れても消さない自動運転列車か。
    /// ・ユーザーに引き継ぐ列車: 赤山町の代わりの列車（赤山町でユーザーが始める・待っている列番）、列番がユーザーの列車のもの（継続乗務の在線を引き継いだ列車で、
    ///   次の乗務員がユーザーのもの など）。連結を待つ増結車（列番が「連」。相手が来ない決まり <see cref="WaitLimits.GiveUp"/> が別にある）
    /// ・次の列番（続けて走る・折り返す列番）がユーザーの列車になる列車（消すと、ユーザーの列車の前の運用が途切れる）
    /// ・入換の途中の列車（引上げ中・引上線で折り返して番線へ入る前・途中の線で向きを変えた。消すと入換の進路の途中に穴があく）。
    ///   番線に入って止まった列車は、途中で向きを変えた列車も含めて、入換の途中とはみなさない
    /// ・特発臨に変わる元の列車（特発臨は自動では出さないので、消すと特発臨が走らない）
    /// ・終わりの印が付いた列車（もうすぐ消える）
    /// </summary>
    private bool KeepFromLateRule(Train t, IReadOnlyDictionary<string, string> standIn)
    {
        if (t.FinishedUtc != null) return true;
        if (t.Shunting || t.FromShunt && !t.Dwelling && !StoppedAfterShunt(t) || t.StableTurned || t.Dia.IsShuntOnly) return true;
        if (t.Number.StartsWith("連")) return true;
        if (IsUserTrain(t.Number) || _standInExpected.Contains(t.Number) || standIn.ContainsKey(t.Number)) return true;
        var nextNo = t.Dia.Next?.Number ?? (_rail.Turns.TurnOf(t.Dia) is { Kind: "折返", Number: { Length: > 0 } tn } ? tn : null);
        if (nextNo != null && IsUserTrain(nextNo)) return true;
        if (Rinji?.PendingFor(t.Number) != null) return true;
        return false;
    }

    /// <summary>
    /// ユーザーの列車のせいで待っている自動運転列車（列車ID）。遅れから引く（<see cref="LateSeconds"/> の shielded）。
    /// 遅いユーザーの列車のすぐ後ろの自動運転列車が、つぎつぎ10分を超えて消えないようにするため（ユーザーの列車は消せないので、後ろを消しても前は詰まったまま）。
    /// ・同じ向きで、すぐ前（先頭から2ゾーン先＝次の駅間と次の駅まで）にユーザーの列車（継続乗務の在線も）がいる
    /// ・止まっている理由（進路待ちの理由・状態）に、ユーザーの列車の列番が出ている（単線区間の対向列車・出発順序で先 など）
    /// ・上の形の自動運転列車が、さらにすぐ前にいる・理由に出ている（後ろに並んだ列車も、つながっていれば同じ。10段まで）
    /// 自分の遅れ（ユーザーの列車がいないところで遅れた分）は、これまでどおり数える。
    /// </summary>
    private HashSet<string> ShieldedByUsers(List<PlayerInfo> snapshot)
    {
        var shielded = new HashSet<string>();
        var blockers = new List<(string Number, Dir? Dir, List<int> Zones)>();
        foreach (var p in snapshot.Where(p => !p.ConnectionId.StartsWith(PlayerRegistry.AiPrefix) && p.Zones.Count > 0 && p.TrainNumber.Length > 0))
        {
            var number = RailData.NormalizeTrain(p.CountedTrainNumber.Length > 0 ? p.CountedTrainNumber : p.TrainNumber);
            blockers.Add((number, RouteEngine.TrainInfo(number)?.Dir, p.Zones));
        }
        if (blockers.Count == 0) return shielded;
        var trains = _trains.Values.Where(t => t.Info.Zones.Count > 0).ToList();
        for (var round = 0; round < 10; round++)
        {
            var added = false;
            foreach (var t in trains)
            {
                if (shielded.Contains(t.Id)) continue;
                var step = t.Dir.Step();
                var front = t.Dir == Dir.Down ? t.Info.Zones.Max() : t.Info.Zones.Min();
                var why = (t.PlanDetail ?? t.RouteMessage ?? "") + " " + t.Status;
                if (!blockers.Any(b => b.Dir == t.Dir && b.Number != t.Number && b.Zones.Any(z => (z - front) * step is >= 1 and <= 2) || RouteEngine.MentionsTrain(why, b.Number))) continue;
                shielded.Add(t.Id);
                blockers.Add((t.Number, t.Dir, t.Info.Zones));
                added = true;
            }
            if (!added) break;
        }
        return shielded;
    }

    // =========================================================================================
    // 出す・消す・一覧（管理画面から）
    // =========================================================================================

    /// <summary>LateMinutes はダイヤからの遅れ（分。人が止めている分は除く）、CancelCandidate は運休の候補（遅れが10分を超えたが、司令員の出勤中なので消していない）。</summary>
    public sealed record View(string Id, string Train, int Cars, string Where, double SpeedKmh, string Status, bool Auto, int? LateMinutes, bool CancelCandidate);

    /// <summary>自動運転列車アリか（ダイヤの列車を時刻に合わせて自動で出す）。</summary>
    public bool Enabled
    {
        get { lock (_lock) return _enabled; }
    }

    /// <summary>自動運転列車のアリ/ナシ。ナシにしたら、走っている列車も全部消す。</summary>
    public void SetEnabled(bool on)
    {
        lock (_lock)
        {
            if (_enabled == on) return;
            _enabled = on;
            _spawned.Clear(); // 打ち切って走り終えた列車（_cutRan）は、アリにし直しても続きを出さない
            _catchUpNext = on;
            if (!on) ClearTrains();
        }

        _log.Note(on ? "にぎやかし: 自動運転列車アリにしました（ダイヤの列車を時刻に合わせて出します）" : "にぎやかし: 自動運転列車ナシにしました（走っていた列車は消しました）");
    }

    /// <summary>試運転の運行番号ごとの列車（列番・最初の駅と発車時刻・最後の駅と着時刻）。司令用管理画面などのプルダウンの項目。</summary>
    public sealed record TrialView(string Unyo, List<string> Trains, string From, string? Dep, string To, string? Arr);

    public List<TrialView> Trials()
    {
        var list = new List<TrialView>();
        foreach (var unyo in _rail.TrialUnyos())
        {
            var trains = _rail.Dia.Values.Where(d => RailData.IsTrial(d) && d.Unyo == unyo && d.Stops.Count > 0)
                .OrderBy(d => DayTime(d.Stops[0].Dep ?? d.Stops[0].Arr) ?? TimeSpan.MaxValue).ToList();
            if (trains.Count == 0) continue;
            var (first, last) = (trains[0].Stops[0], trains[^1].Stops[^1]);
            list.Add(new TrialView(unyo, trains.Select(d => d.Number).ToList(), first.Name, Hm(first.Dep ?? first.Arr), last.Name, Hm(last.Arr ?? last.Dep)));
        }
        return list;

        static TimeSpan? DayTime(string? hms) => DiaTime.TimeOfDay(hms) is { } t ? TimeSpan.FromSeconds(DiaTime.DaySec(t.TotalSeconds)) : null;
        static string? Hm(string? hms) => hms is { Length: >= 5 } ? hms[..5] : hms;
    }

    /// <summary>手で出せる列車の候補（列番・種別・出す駅と発車時刻・行き先・両数・自動で出る予定か）。</summary>
    public sealed record CandidateView(string Train, string Type, string Station, string Dep, string Dest, int Cars, bool Pending);

    /// <summary>
    /// 手で出せる列車の候補: 走っていないダイヤの列車で、これから発車する駅（手で出すときに列番だけで選ばれる駅）の時刻が
    /// 今から PendingHorizon までのもの。発車の早い順。ユーザーの列車・走っている列車が続けて走る列番・特発臨・走らせない試運転は入れない。
    /// </summary>
    public List<CandidateView> Candidates()
    {
        var list = new List<(TimeSpan Dep, CandidateView View)>();
        if (_clock.Now is not { } now) return [];
        var users = new HashSet<string>(_userTrains);
        users.UnionWith(_userInGame);
        HashSet<string> running, covered, pending;
        lock (_lock)
        {
            running = _trains.Values.Select(t => t.Number).ToHashSet();
            covered = new HashSet<string>();
            foreach (var t in _trains.Values) CoverChain(t.Dia, covered);
            pending = _pending.Select(p => p.Number).ToHashSet();
        }

        foreach (var dia in _rail.Dia.Values)
        {
            var number = RailData.NormalizeTrain(dia.Number);
            if (running.Contains(number) || users.Contains(number) || covered.Contains(number) || number.StartsWith('解')) continue;
            if (Rinji?.IsConversion(number) == true || _rail.IsIdleTrial(dia)) continue; // 列番を変えて走る特発臨は出さない（出庫の特発臨は出す）
            var stops = dia.Stops.Where(s => s.StationId != null && _rail.Stations.TryGetValue(s.StationId, out var sd) && sd.RouteControl).ToList();
            // 今から PendingHorizon までに発車する駅のない列車（ほとんどの列車）は、列番の解析と進路のロックが要る DirOfTrain の前に外す
            if (!stops.Take(Math.Max(0, stops.Count - 1)).Any(s => DiaTime.TimeOfDay(s.Dep ?? s.Arr) is { } t && DiaTime.Wrap(t - now) is var ahead && ahead >= TimeSpan.Zero && ahead <= PendingHorizon)) continue;
            if (_routes.DirOfTrain(number) is not { } dir) continue;
            // 出す駅は Add で駅を指定しなかったときと同じ選び方
            var start = stops.Take(Math.Max(0, stops.Count - 1))
                .FirstOrDefault(s => DiaTime.TimeOfDay(s.Dep ?? s.Arr) is { } t && DiaTime.Wrap(t - now) >= TimeSpan.Zero && !PassesWithoutTrack(s, dir));
            if (start == null || DiaTime.TimeOfDay(start.Dep ?? start.Arr) is not { } dep || DiaTime.Wrap(dep - now) > PendingHorizon) continue;
            var hms = start.Dep ?? start.Arr ?? "";
            list.Add((DiaTime.Wrap(dep - now), new CandidateView(number, dia.TypeLabel, start.Name, hms.Length >= 5 ? hms[..5] : hms,
                dia.Dest.Length > 0 ? dia.Dest : dia.Stops[^1].Name, CarsOf(number), pending.Contains(number))));
        }

        return list.OrderBy(c => c.Dep).ThenBy(c => c.View.Train, StringComparer.Ordinal).Select(c => c.View).ToList();
    }

    /// <summary>走っている列車 d が、このあと続けて・折り返して走る列番（と切り離す車両）を covered に足す。</summary>
    /// <summary>
    /// この列車の続き（途中で変わる列番・折り返しの列番）のどれかが、もう走っているか（active にある）。
    /// 続きが走っていれば、この列車はもう走り終えている（ユーザーが列番を変えて走り続けている など）。
    /// </summary>
    private bool LaterPartActive(DiaTrain? d, HashSet<string> active)
    {
        for (var k = 0; k < 10 && d != null; k++)
        {
            var nextNo = d.Next?.Number ?? (_rail.Turns.TurnOf(d) is { Kind: "折返", Number: { Length: > 0 } tn } ? tn : null);
            if (nextNo == null) return false;
            if (active.Contains(RailData.NormalizeTrain(nextNo))) return true;
            d = _rail.DiaOf(nextNo);
        }
        return false;
    }

    /// <param name="after">後運用の列番 → 前の列車の列番（要るときだけ）。first は、最初の列車の今の列番（d の列番と違うとき）</param>
    private void CoverChain(DiaTrain? d, HashSet<string> covered, Dictionary<string, string>? after = null, string? first = null)
    {
        // 最初の列車の発車から先へ進んだ時間。1周して翌日の列車（同じ列番）に戻る所で止める: 終夜運転で、最後の列車から最初の列車へつなぐと、
        // 続きが輪になる。止めないと、出現前の2本がお互いを「もう1本の続き」として消し合い、どちらも出なくなる
        static TimeSpan? DepOf(DiaTrain x) => x.Stops.Select(s => DiaTime.TimeOfDay(s.Dep ?? s.Arr)).FirstOrDefault(t => t != null);
        var total = 0.0;
        var last = d != null ? DepOf(d) : null;
        for (var k = 0; k < 10 && d != null; k++)
        {
            if (_rail.DiaOf("解" + d.Number) is { } split && covered.Add(split.Number)) { after?.TryAdd(split.Number, k == 0 && first != null ? first : d.Number); CoverChain(split, covered, after); }
            var nextNo = d.Next?.Number ?? (_rail.Turns.TurnOf(d) is { Kind: "折返", Number: { Length: > 0 } tn } ? tn : null);
            if (nextNo == null) break;
            var nd = _rail.DiaOf(nextNo);
            if (nd != null && DepOf(nd) is { } dep)
            {
                if (last is { } l) total += ((dep - l).TotalSeconds % DiaTime.Day + DiaTime.Day) % DiaTime.Day;
                if (total > 20 * 3600) break;
                last = dep;
            }
            covered.Add(RailData.NormalizeTrain(nextNo));
            after?.TryAdd(RailData.NormalizeTrain(nextNo), k == 0 && first != null ? first : d.Number);
            d = nd;
        }
    }

    /// <summary>
    /// 試運転を走らせる運行番号を決める（空なら1本も出さない）。外した運行番号の試運転が自動運転で走っていれば消す。
    /// ユーザーが運転している試運転はそのまま（ユーザーの列車は自動運転で出さない、の決まりは変えない）。
    /// </summary>
    public string SetTrials(IEnumerable<string> unyos)
    {
        _rail.SetTrialsOn(unyos);
        var on = _rail.TrialsOn.Order(Gokko.Common.Unyo.Comparer).ToList();
        List<string> removed = new();
        lock (_lock)
        {
            foreach (var t in _trains.Values.Where(t => RailData.IsTrial(t.Dia) && _rail.IsIdleTrial(t.Dia)).ToList())
            {
                _trains.Remove(t.Id);
                removed.Add(t.Shown ?? t.Number);
            }
            // 選び直したら、時刻の範囲の中ならもう一度出せるように
            foreach (var n in _spawned.Keys.Where(n => n.StartsWith("試")).ToList()) _spawned.Remove(n);
        }

        var message = on.Count == 0 ? "試運転: なし（1本も出しません）" : $"試運転: 運行 {string.Join("・", on)} を走らせます";
        if (removed.Count > 0) message += $"（走っていた {string.Join("・", removed)} は消しました）";
        _log.Note(message);
        return message;
    }

    public List<View> List()
    {
        lock (_lock)
            return _trains.Values.OrderBy(t => t.Seq).Select(t => new View(t.Id, t.Shown ?? t.Number, t.Cars,
                _rail.Line.DescribeZones(t.Info.Zones) ?? string.Join(" ", t.Info.TrackCircuits), Math.Round(t.Speed * 3.6, 1), t.Status, t.Auto,
                t.LateSeconds is { } ls ? (int)Math.Floor(Math.Max(0, ls) / 60) : null, t.CancelCandidate)).ToList();
    }

    /// <summary>ダイヤの列車を、これから発車する最初の駅（時刻が来ていない、進路を扱う駅）に出す。</summary>
    /// <param name="siding">引上げ線・留置線の軌道回路（<see cref="StationDef.ShuntStarts"/>）。番線の代わりにそこへ出し、入換で番線へ入れる。</param>
    public (bool Ok, string Message) Add(string number, int cars, string? stationName, string? siding = null) => Add(number, cars, stationName, false, siding: siding);

    private (bool Ok, string Message) Add(string number, int cars, string? stationName, bool auto, int? forceTrack = null, PlayerInfo? takesOver = null, bool standIn = false, string? siding = null)
    {
        number = RailData.NormalizeTrain(number);
        if (!auto && UserTrains(_players.SnapshotWithoutVirtualTrains()).Contains(number)) return (false, $"{number} はプレイヤーが運転しています");
        if (_rail.DiaOf(number) is not { } dia) return (false, $"{number}: ダイヤにない列車です");
        if (!auto && takesOver == null && _rail.IsIdleTrial(dia)) return (false, $"{number} は走らせない試運転です（試運転のプルダウンで運行 {dia.Unyo} を選んでください）");
        var dir = _routes.DirOfTrain(number);
        if (dir == null) return (false, $"{number}: 列車番号の形が違います");
        cars = Math.Clamp(cars <= 0 ? CarsOf(number) : cars, 1, 10);
        var now = _clock.Now;
        (StationDef St, string Label)? yard = null;
        if (siding is { Length: > 0 })
        {
            foreach (var s in _rail.ControlStations)
                if (s.ShuntStarts.FirstOrDefault(x => x.Circuit == siding) is { Label: not null } hit) yard = (s, hit.Label);
            if (yard == null) return (false, "その引上げ線はありません");
        }
        // 自動進路構成が要求している進路の回路（ゲームにはまだ開いていない進路も。RouteEngine のロックを取るので、自分のロックの外で集める）。
        // 引き継ぐ在線・切り離した車両は、元の列車の進路の上に出るので見ない
        var reserved = takesOver == null && !number.StartsWith("解") ? _routes.ReservedCircuits() : new HashSet<string>();
        var ownRoutes = takesOver != null ? _routes.OwnRoutes(takesOver.ConnectionId) : new(); // これも自分のロックの外で

        lock (_lock)
        {
            if (_trains.Values.Any(t => Runs(t, number))) return (false, $"{number} はもう走っています");
            // 運転画面の外で同じ列番を入れただけの人は見ない（本人が運転画面に入るまで、自動運転で走らせる）。
            // 継続乗務の在線を引き継ぐときは、出現待ちの人（在線を残した本人が、離れた駅で始めたときなど）も見ない。見ると、在線を引き継げずに番線をふさぎ続ける
            // 引き継ぐ在線そのもの（赤山町1番線に着いた列車は、引き継いでから外す）も見ない
            if (!standIn && _players.Snapshot().Any(p => RailData.NormalizeTrain(p.TrainNumber) == number && !p.ConnectionId.StartsWith(PlayerRegistry.AiPrefix)
                    && p.ConnectionId != takesOver?.ConnectionId
                    && p.InGame && (takesOver == null ? p.AppearReason != PlayerRegistry.NeedTypedNumber : p.TrackCircuits.Count > 0 && p.AppearReason == null)))
                return (false, $"{number} はプレイヤーが運転しています");

            // 出す駅: 指定があればその駅、なければ時刻がまだ来ていない最初の駅（進路を扱う駅で、番線が分かる所）
            var stops = dia.Stops.Where(s => s.StationId != null && _rail.Stations.TryGetValue(s.StationId, out var sd) && sd.RouteControl).ToList();
            DiaStop? start = null;
            foreach (var s in stops)
            {
                if (yard != null)
                {
                    if (s.StationId != yard.Value.St.Id) continue;
                    if (s != stops[^1]) start = s;
                    break;
                }
                // 駅の設定の名前でも選べる（ダイヤの駅名は 江原検 など）
                if (stationName is { Length: > 0 } && s.Name != stationName && _rail.Stations[s.StationId!].Name != stationName) continue;
                if (stationName is not { Length: > 0 } && now is { } n && DiaTime.TimeOfDay(s.Dep ?? s.Arr) is { } t && DiaTime.Wrap(t - n) < TimeSpan.Zero) continue;
                if (s == stops.LastOrDefault() && stationName is not { Length: > 0 }) continue; // 終着には出さない
                if (stationName is not { Length: > 0 } && PassesWithoutTrack(s, dir.Value)) continue;
                start = s;
                break;
            }

            if (start == null && yard is { } none) return (false, $"{number} は {none.St.Name} から発車しません");
            if (start == null) return (false, stationName is { Length: > 0 } ? $"{number} は {stationName} を通りません" : $"{number}: これから発車する駅がありません（ロープレ時刻を確かめてください）");
            var st = _rail.Stations[start.StationId!];
            // 番線: ダイヤの番線。ほかの列車がいる・ほかの列車の進路がかかっていれば、同じ向きに出られるほかの番線
            // （ほかの列車の進路の上に出すと、その列車も自分も動けなくなる。RouteEngine も「出現待ち」にする）
            // 切り離した車両（解2076C）は、元の列車（2076C）がいる番線に出す
            // 継続乗務の在線を引き継ぐときは見ない: 在線はもうその番線にいる。ほかの人のゲームに写ったこの列車自身の場内の進路や、
            // その番線で出現待ちの人のためにふさがって見えて引き継げず、6分で在線ごと消していた
            var others = takesOver != null ? [] : _players.Snapshot().Where(p => !(number.StartsWith("解") && RailData.NormalizeTrain(p.TrainNumber) == number[1..])).ToList();
            var occupied = others.SelectMany(p => p.TrackCircuits).ToHashSet();
            foreach (var p in others)
            foreach (var key in p.GameRoutes)
                if (_rail.Routes.TryGetValue(key, out var rd)) occupied.UnionWith(rd.Circuits);
            // 遅れて入ってくる列車の場内のように、要求したがまだゲームに開いていない進路の番線にも出さない
            // （出すと出現待ちになり、入ってくる列車が番線に入れない）
            occupied.UnionWith(reserved);
            if (yard is { } y)
            {
                var to = _central.TrackOverride(number, st.Id) ?? start.Track;
                var can = st.ShuntMoves.Where(m => m.Dir == dir && !m.Out && m.FromCircuit == siding && m.ToTrack is { } k && st.Routes[dir.Value].Depart.ContainsKey(k)).Select(m => m.ToTrack!.Value).Order().ToList();
                if (can.Count == 0) return (false, $"{st.Name} {y.Label}からは{dir.Value.Label()}の列車が出られません");
                if (to is { } want && !can.Contains(want)) return (false, $"{st.Name} {y.Label}から入換で入れるのは {string.Join("・", can)}番線です（{number} は {want}番線発）");
                if (occupied.Contains(siding!)) return (false, $"{st.Name} {y.Label}には出せません（ほかの列車・進路があります）");
                var placed = NewTrain(number, dia, dir.Value, cars, st, auto);
                PlaceForShunt(placed, dia, siding!, dia.Stops.IndexOf(start), null);
                placed.Info.Stops = StopInfos(placed.Plan);
                placed.Status = $"{st.Name} {y.Label}で入換待ち";
                Enter(placed);
                _log.Note($"にぎやかし: {number}（{cars}両）を {st.Name} {y.Label}に出しました");
                return (true, $"{number} を {st.Name} {y.Label}に出しました");
            }
            var options = new List<int>();
            if (forceTrack is { } ft) options.Add(ft);
            else if (start.Track is { } dt) options.Add(dt);
            // ダイヤ運転モードでは、ダイヤの番線だけ（番線を変えない。空くまで待つ）。番線の指定があれば、その番線だけ
            if (forceTrack == null && (!_central.DiaMode || options.Count == 0)) options.AddRange(st.Routes[dir.Value].Depart.Keys.Order().Where(k => !options.Contains(k)));
            if (options.Count == 0) options.AddRange(st.Routes[dir.Value].Arrive.Keys.Order());
            var track = options.FirstOrDefault(k => st.TrackCircuit.TryGetValue(k, out var c) && !occupied.Contains(c), -1);
            if (track < 0) return (false, $"{st.Name}: 出せる番線がありません（ほかの列車・進路があります）");
            if (!TrackFitsDir(st, dir.Value, track)) return (false, $"{st.Name} {track}番線は{dir.Value.Label()}の列車が使わない番線です");
            var platform = st.TrackCircuit[track];

            var train = new Train
            {
                Id = $"{PlayerRegistry.AiPrefix}{++_seq}", Seq = _seq, Number = number, Dia = dia, Dir = dir.Value, Cars = cars,
                Length = cars * CarLength, StartStation = st.Name, Auto = auto
            };
            // 停車・通過の一覧（出す駅から先。出す駅は、通過の駅でも止まって発車時刻を待つ）
            var from = dia.Stops.IndexOf(start);
            foreach (var s in dia.Stops.Skip(from))
            {
                if (s.StationId == null || !InArea(s.StationId)) continue;
                train.Plan.Add(s == start ? new PlanStop(s.Name, s.StationId, true, s.Track, DiaTime.TimeOfDay(s.Arr), DiaTime.TimeOfDay(s.Dep), dia, s) : PlanOf(dia, s));
            }

            // 最初の道筋: 出す番線の軌道回路。停止位置は、番線ごとの表（出発信号機の手前）から
            // 表の駅名はダイヤの駅名（江原検など、駅の設定の名前と違う所がある）。なければ駅の設定の名前
            var stopSpec = FindStop(start.Name, dir.Value, track) ?? FindStop(st.Name, dir.Value, track);
            // 両数に合った停目に出す（表の位置は6両停目）
            var before = (stopSpec?.Before ?? 20) + MarkerOffset(train, start.Name, dir.Value, track, train.Plan.Count <= 1);
            var len = Math.Max(LengthOf(platform), train.Length + before + 10);
            train.Path.Add(new Seg(null, null, 0, len, [new SegCircuit(platform, 0, len)]));
            train.Head = len - before;
            train.StartHead = train.Head;
            train.StartTrack = track;
            // 出す前に抑止で止めていた分は、遅れに数えない（RemoveIfLate。抑止を外してすぐ、遅れで消さないように）
            if (auto && _heldSeen.TryGetValue(number, out var heldAt) && DiaTime.TimeOfDay(start.Dep ?? start.Arr) is { } startDue)
                train.ExcusedSeconds = Math.Max(0, DiaTime.Wrap(heldAt - startDue).TotalSeconds);
            // ユーザーが運転していた間の遅れは数えない（遅れて着いた列車を、引き継いですぐ RemoveIfLate で消さないように）
            if (takesOver != null && now is { } takenAt && DiaTime.TimeOfDay(start.Dep ?? start.Arr) is { } exitDue)
                train.ExcusedSeconds = Math.Max(0, DiaTime.Wrap(takenAt - exitDue).TotalSeconds);
            train.Info = new PlayerInfo
            {
                ConnectionId = train.Id, Mode = ShareMode.Shared, InGame = true, TrainCrewConnected = true, TrainNumber = number,
                TrainNumberTyped = true, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow, TakesOver = takesOver?.ConnectionId,
                // 引き継いだ在線の進路（ゲームに開通している進路）も引き継ぐ。空のまま始めると、RouteEngine が「ゲームで解除された」と見て、その進路を捨てる
                GameRoutes = takesOver != null ? new HashSet<(string, string)>(takesOver.GameRoutes) : new HashSet<(string, string)>(),
                Stops = StopInfos(train.Plan)
            };
            train.Status = $"{st.Name} {track}番線で発車待ち";
            train.PanelRoutes.UnionWith(train.Info.GameRoutes.Where(k => !ownRoutes.Contains(k)));
            UpdateInfo(train);
            _trains[train.Id] = train;
            _handPoints = HandPoints(); // 次の周期を待たずに、ユーザーを待たせられるように
            NoteSpawned(number);
            _log.Note($"にぎやかし: {number}（{cars}両）を {st.Name} {track}番線に出しました" + (takesOver != null ? "（継続乗務の在線を引き継ぎ）" : auto ? "（自動）" : ""));
            return (true, $"{number} を {st.Name} {track}番線に出しました");
        }
    }

    private Train NewTrain(string number, DiaTrain dia, Dir dir, int cars, StationDef st, bool auto)
    {
        var id = $"{PlayerRegistry.AiPrefix}{++_seq}";
        return new Train
        {
            Id = id, Seq = _seq, Number = number, Dia = dia, Dir = dir, Cars = cars, Length = cars * CarLength, StartStation = st.Name, Auto = auto,
            Info = new PlayerInfo
            {
                ConnectionId = id, Mode = ShareMode.Shared, InGame = true, TrainCrewConnected = true, TrainNumber = number,
                TrainNumberTyped = true, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow
            }
        };
    }

    /// <summary>作った列車を走らせ始める。ロックの中で呼ぶ。</summary>
    private void Enter(Train t)
    {
        UpdateInfo(t);
        _trains[t.Id] = t;
        _handPoints = HandPoints(); // 次の周期を待たずに、ユーザーを待たせられるように
        NoteSpawned(t.Number);
    }

    /// <summary>
    /// 引上げ線など（circuit）に止まっていて、番線への入換を待つ列車にする（<see cref="ShuntReverse"/> で折り返したあとと同じ）。
    /// 停車駅は nd の i 番目から。入換の進路は、自動進路構成が始発の入換として開ける。
    /// </summary>
    private void PlaceForShunt(Train t, DiaTrain nd, string circuit, int i, TimeSpan? depFallback)
    {
        t.Plan.Clear();
        foreach (var s in nd.Stops.Skip(i))
        {
            if (s.StationId == null || !InArea(s.StationId)) continue;
            t.Plan.Add(t.Plan.Count == 0 ? new PlanStop(s.Name, s.StationId, true, s.Track, null, DiaTime.TimeOfDay(s.Dep) ?? depFallback, nd, s) : PlanOf(nd, s));
        }
        var len = Math.Max(LengthOf(circuit), t.Length + 10);
        t.Path.Clear();
        t.Path.Add(new Seg(null, null, 0, len, [new SegCircuit(circuit, 0, len)]));
        t.Head = t.StartHead = len;
        t.Speed = 0;
        t.StartTrack = -1;
        (t.PlanIndex, t.DwellIndex, t.Dwelling, t.DepartureAsked) = (0, 0, false, false);
        (t.FromShunt, t.ShuntMoved, t.MidTurned, t.ShuntOrigin, t.AskShunt) = (true, false, false, circuit, true);
        (t.Shunting, t.StableTurned, t.Parked, t.PlatformShunt, t.PlatformShifted) = (false, false, false, false, false);
        t.Blocked = true;
        t.EndSignal = null;
        t.Info.GameRoutes.Clear();
        t.Info.LastCenter = null;
        t.Info.TurnbackWorkUntil = null;
        t.PlanVersion = null; // 時刻表にない駅の臨時停車を足し直す
    }

    /// <summary>止まっている所（引上げ線・番線）で列番を変え、そこから入換で出る列車（特発臨）になる。</summary>
    private void BecomeForShunt(Train t, string number, DiaTrain nd, Dir dir, StationDef st, string circuit, int i)
    {
        NoteSpawned(number);
        if (dir != t.Dir) (t.TurnHoldSeconds, t.ArrivedGame) = (0, null);
        (t.Number, t.Dia, t.Dir, t.Shown, t.StartStation) = (number, nd, dir, null, st.Name);
        (t.CutStation, t.CutRest, t.CutWasStop) = (null, null, false);
        (t.FinishedUtc, t.ExitUtc, t.CoupleStage) = (null, null, 0);
        PlaceForShunt(t, nd, circuit, i, null);
        t.Info.TrainNumber = number;
        t.Info.Stops = StopInfos(t.Plan);
    }

    public bool Remove(string id)
    {
        Train? t;
        lock (_lock)
            if (!_trains.Remove(id, out t)) return false;
        _log.Note($"にぎやかし: {t.Number} を消しました");
        return true;
    }

    /// <summary>ダイヤから外した列番（臨時列車の取消）の列車を消す。また出せるように、出した印も外す。</summary>
    public void RemoveNumbers(IReadOnlyCollection<string> numbers)
    {
        var set = numbers.Select(RailData.NormalizeTrain).ToHashSet();
        List<string> gone;
        lock (_lock)
        {
            gone = _trains.Where(x => set.Contains(x.Value.Number)).Select(x => x.Key).ToList();
            foreach (var id in gone) _trains.Remove(id);
            foreach (var n in set) { _spawned.Remove(n); _userRan.Remove(n); _lateRemoved.Remove(n); _cutRan.Remove(n); }
        }
        if (gone.Count > 0) _log.Note($"にぎやかし: 臨時列車の取消で {gone.Count}本を消しました");
    }

    public void RemoveAll()
    {
        lock (_lock) ClearTrains();
    }

    /// <summary>
    /// 走っている列車を全部消す（ナシにした・全部消した・ロープレ時刻を飛ばした）。ロックの中で呼ぶ。
    /// 切り離しを待っている車両（<see cref="_splitsAfterLeave"/>・<see cref="_pendingSplits"/>）も一緒に捨てる。残すと、元の列車がもういないので
    /// 「番線から出た」とみなされ、切り離した車両だけが次の周期に出てしまう
    /// </summary>
    private void ClearTrains()
    {
        _trains.Clear();
        _splitsAfterLeave.Clear();
        _pendingSplits.Clear();
    }

    private IEnumerable<PlayerInfo> Snapshot()
    {
        lock (_lock) return _trains.Values.Select(t => t.Info.Clone()).ToList();
    }

    // =========================================================================================
    // サーバーからの「配信」（プレイヤーのクライアントが受け取るものと同じ）
    // =========================================================================================

    public void Receive(string id, ClientState state, string? planDetail)
    {
        // 信号制御盤で開通させている進路（プレイヤーには OtherRoutes で写して届く。自動運転列車は OtherRoutes を受け取らないので、ここで入れる）。
        // 盤のロックを取るので、自分のロックの外で読む
        var panel = _central.PanelRoutes().Select(r => (r.Interlocking, r.RouteName)).ToHashSet();
        lock (_lock)
        {
            if (!_trains.TryGetValue(id, out var t)) return;
            t.Received = true;
            t.RedSignals = state.Signals.Where(s => s.Phase == "R").Select(s => s.Name).ToHashSet();
            // 自分の今の列番の進路だけを受け取る。終着で折り返して列番を変えた直後は、進路の判断（RouteEngine）がまだ前の列番の列車として
            // 作った配信が1回届くことがあり、その進路（着いたときの場内など）を受け取ると、もう誰も消さないまま手元に残る。
            // 残った進路は、前の信号が赤で進めないときに「開いている自分の進路」として拾われ、来た道を引き返してしまう
            // （日野森で 1250 → 1251 に折り返した列車が、出発したあと上り場内 2RA で1番線へ戻り、単線区間が詰まった）。
            // 途中駅で列番が変わる列車（592C → 592）は、列番は元のまま、進路の判断が次の列番に読み替える（進路には次の列番が付く）。
            // 読み替える前（次の列番はダイヤの Next）と、読み替えたあと（ダイヤはもう次の列番のもの）の、どちらの進路も受け取る
            var mine = new HashSet<string> { RailData.NormalizeTrain(t.Number), RailData.NormalizeTrain(t.Dia.Number) };
            if (t.Dia.Next?.Number is { } nextNumber) mine.Add(RailData.NormalizeTrain(nextNumber));
            var sent = new HashSet<(string, string)>();
            foreach (var r in state.Routes)
            {
                var forTrain = RailData.NormalizeTrain(r.TrainNumber);
                if (forTrain.Length > 0 && !mine.Contains(forTrain)) continue;
                var key = (r.Interlocking, r.RouteName);
                sent.Add(key);
                // 最後尾が抜けて解いた進路は、進路の判断が送らなくなるまで受け取らない（Train.PassedRoutes）
                if (t.PassedRoutes.Contains(key)) continue;
                t.Info.GameRoutes.Add(key);
            }
            t.PassedRoutes.IntersectWith(sent);
            SyncPanelRoutes(t, panel);
            foreach (var r in state.DeleteRoutes)
            {
                // 入ってしまった進路は消さない（ゲームの接近鎖錠の代わり）。まだ入っていなければ、道筋もそこまでに縮める
                var i = t.Path.FindIndex(s => s.Route is { } d && d.Interlock == r.Interlocking && d.Name == r.RouteName);
                if (i >= 0 && t.Path[i].Start <= t.Head) continue;
                // 接近の区間にいる進路も消さない（ゲームなら接近鎖錠で断られる）。駒野の第二出発2L は、手前の 6LT が駒野〜館浜の区間の回路なので、
                // 最後尾が 9LCT を出ると自動進路構成は駒野を抜けたとして消しにくるが、列車はまだ 6LT を走っていて、これから 2L に入る
                // 駅で停車中なら消す（ホームで出発を待つ列車は、出発の進路の接近の区間にいる。自動進路構成が先行列車に譲らせた進路を
                // 持ち続けると、先行列車がその進路を取れない）
                if (i >= 0 && !t.Dwelling && t.Path[i].Route is { Approach.Count: > 0 } ap && t.Info.TrackCircuits.Any(ap.Approach.Contains)) continue;
                if (i > 0) t.Path.RemoveRange(i, t.Path.Count - i);                t.Info.GameRoutes.Remove((r.Interlocking, r.RouteName));
            }
            t.CanRequestDeparture = state.CanRequestDeparture;
            t.RouteMessage = state.RouteMessage;
            // この先の駅の状態（進路待ちの理由など。プレイヤーには出さない詳しい状態）。止まっているときの理由に出す
            t.PlanDetail = planDetail;
        }
    }

    /// <summary>
    /// 信号制御盤の進路を、自動運転列車の「自分のゲームの進路」に写す。盤の一覧から外れたもの（盤で取り消した・ほかの列車が入った）は消す。
    /// 列車がもう入った進路は消さない（盤の一覧からは、列車が入ると外れる）。
    /// </summary>
    private static void SyncPanelRoutes(Train t, HashSet<(string, string)> panel)
    {
        foreach (var key in panel)
            if (t.Info.GameRoutes.Add(key)) t.PanelRoutes.Add(key);
        foreach (var key in t.PanelRoutes.Where(k => !panel.Contains(k)).ToList())
        {
            t.PanelRoutes.Remove(key);
            var i = t.Path.FindIndex(s => s.Route is { } d && (d.Interlock, d.Name) == key);
            if (i >= 0 && t.Path[i].Start <= t.Head) continue;
            if (i > 0) t.Path.RemoveRange(i, t.Path.Count - i);
            t.Info.GameRoutes.Remove(key);
        }
    }

    // =========================================================================================
    // 周期の処理
    // =========================================================================================

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        HashSet<(int First, int Last)> activeProtection = new();
        var last = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TickInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var now = DateTime.UtcNow;
            var dt = Math.Clamp((now - last).TotalSeconds, 0, 1);
            last = now;
            try
            {
                // ユーザーの列車（RouteEngine などのロックの中から呼ばないように、自分のロックの外で集める）
                // 自動運転の列車（自分の列車）は要らないので、複製しない
                var snapshot = _players.SnapshotWithoutVirtualTrains();
                var users = UserTrains(snapshot);
                // 出現待ち（手入力していない・ワープの疑い・交代前など）の人は、まだ始めていないので数えない。自動運転の列車を待っている人は数える
                var inGame = snapshot.Where(p => IsDriving(p) && (p.AppearReason == null || PlayerRegistry.IsStandInWaiting(p)))
                    .Select(p => RailData.NormalizeTrain(p.CountedTrainNumber)).ToHashSet(); // 入換で動かしている人は、残した在線の列番
                // 運転画面に入った直後で位置がまだ分からない人は数えない（待つか、すぐ始めるかを、位置が分かってから決める）
                var driving = snapshot.Where(p => IsDriving(p) && p.AppearReason == null && p.TrackCircuits.Count > 0).Select(p => RailData.NormalizeTrain(p.CountedTrainNumber)).ToHashSet();
                var unplaced = snapshot.Where(p => IsDriving(p) && p.AppearReason == null && p.CoupledInto == null && p.TrackCircuits.Count == 0).Select(p => RailData.NormalizeTrain(p.CountedTrainNumber)).ToHashSet();
                // 運転画面で動いているユーザーの列番（走らせた列番として覚える。_userRan）。出現待ち・赤山町で待っている列車は数えない
                var userMoving = snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && p.AppearReason == null && !PlayerRegistry.IsStandInWaiting(p)
                        && p.TrackCircuits.Count > 0 && p.CountedTrainNumber.Length > 0 && Math.Abs(p.ReportedSpeed) >= UserRanKmh)
                    .Select(p => RailData.NormalizeTrain(p.CountedTrainNumber)).ToList();
                // 赤山町で、三郷から来る自動運転の列車を待っているユーザーの列車（列番 → 接続ID）
                var standIn = new Dictionary<string, string>();
                foreach (var p in snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && PlayerRegistry.IsEdgeWaiting(p)))
                    standIn.TryAdd(RailData.NormalizeTrain(p.TrainNumber), p.ConnectionId);
                // そのほかの駅で、自動運転の列車が着くのを待っているユーザーの列車（列番・番線の回路 → 接続ID。同じ列番を別の駅で待つ人がいてもよい）
                var waits = new Dictionary<(string Number, string Circuit), string>();
                foreach (var p in snapshot.Where(p => IsDriving(p) && PlayerRegistry.IsStandInWaiting(p) && !PlayerRegistry.IsEdgeWaiting(p)))
                    if (_waitAt.TryGetValue(p.ConnectionId, out var w) && w.Number == RailData.NormalizeTrain(p.TrainNumber)) waits.TryAdd(w, p.ConnectionId);
                var expected = StandInExpected(snapshot);
                List<(string Conn, Train From, string Note)> handOvers = new();
                string? Waiter(Train t) => waits.Count == 0 || !t.Dwelling ? null : waits.FirstOrDefault(w =>
                    t.Info.TrackCircuits.Contains(w.Key.Circuit) && (t.FinishedUtc == null ? Runs(t, w.Key.Number) : t.NextUser == w.Key.Number)).Value;
                var passedEdge = new HashSet<string>();
                var pastMisato = new HashSet<string>();

                // 防護無線（運転士の発報・司令の区間防護）の範囲。自分のロックの外で集める
                activeProtection.Clear();
                _protectionRadio.CopyActiveRangesTo(activeProtection);
                _dispatcherProtection.CopyActiveRangesTo(activeProtection);
                StationEmergency?.CopyActiveRangesTo(activeProtection);
                // 自動運転列車が踏切の特発で出した発報（列番 → 範囲。出した列車は、踏切の手前で止まるまで自分の発報では止まらない）
                var ownProtection = _protectionRadio.AutoTransmissions().ToDictionary(a => a.Train, a => (a.First, a.Last));
                // 作動中の踏切の特発（自分のロックの外で集める。AiTrains.Crossing.cs）
                var activeCrossings = _log.Snapshot().GroupBy(i => i.Crossing).ToDictionary(g => g.Key, g => g.First());

                List<string> departures = new();
                List<string>? statusLines = null;
                _routes.UpdateStalledUsers(); // 止まったままのユーザーの列車の時間を数える（順序の待ちで待たない。RouteEngine.Stalled.cs）
                var couplePartners = _routes.CouplePartners();
                var coupled = _routes.TakeCoupled();
                var splits = _routes.TakeSplits();
                List<(string Child, int Cars, string Station, int Track, string Parent)> splitSpawns = new();
                lock (_lock)
                {
                    _userTrains = users;
                    _userInGame = inGame;
                    _unplaced = unplaced;
                    _waitNumbers = waits.Keys.Select(k => k.Number).ToHashSet();
                    if (_clock.Now is { } ranAt)
                        foreach (var number in userMoving) _userRan[number] = ranAt;
                    _standInExpected = expected;
                    _couplePartners = couplePartners;
                    _activeCrossings = activeCrossings;
                    // ユーザーの列車が連結を終えたら、番線で待っていた増結車（自動運転）を消す
                    foreach (var (partner, train) in coupled)
                        foreach (var p in _trains.Values.Where(x => x.Number == partner).ToList())
                        {
                            _trains.Remove(p.Id);
                            _log.Note($"にぎやかし: {partner} は {train} に連結したので消しました");
                        }
                    // 解放: 元の列車（自動運転）の両数を減らし、切り離した車両を同じ番線に出す（ユーザーが運転するなら出さない）
                    foreach (var (child, parent, station, track) in splits)
                    {
                        var childCars = CarsOf(child);
                        foreach (var p in _trains.Values.Where(x => x.Number == parent))
                        {
                            p.Cars = p.Dia.Cars != null ? Math.Max(1, p.Cars - childCars) : Math.Max(CarsOf(parent), p.Cars - childCars);
                            p.Length = p.Cars * CarLength;
                        }
                        if (users.Contains(RailData.NormalizeTrain(child)) || _trains.Values.Any(x => x.Number == child)) continue;
                        splitSpawns.Add((child, childCars, station, track, parent));
                    }
                    // ユーザーの列車のせいで待っている自動運転列車（遅れに数えない。RemoveIfLate）。動かす前の位置・理由で決める
                    var shielded = ShieldedByUsers(snapshot);
                    foreach (var t in _trains.Values.ToList())
                    {
                        if (_trains.ContainsKey(t.Id) && t.Plan.FirstOrDefault(x => x.StationId == StandInStation) is { } edgeStop && Passed(t, edgeStop)) passedEdge.Add(t.Number);
                        if (_trains.ContainsKey(t.Id) && (t.Plan.FirstOrDefault(x => x.StationId == EntryStation) is not { } misatoStop || Passed(t, misatoStop))) pastMisato.Add(t.Number);
                        if (!_trains.ContainsKey(t.Id)) continue; // この周期の中で消えた（連結した増結車）
                        // ユーザーがその列番で出てきたら、自動運転の列車は消して、ユーザーに運転してもらう（途中駅からでも）
                        // 上りが三郷の 13RT（新大路方の出口）に入ったら、20秒で消す（その先はゲームの線区の外）
                        var protectedStop = ShouldStopForProtection(t, activeProtection, ownProtection);
                        if (protectedStop) t.ExitUtc = null;
                        else if (t.Dir == Dir.Up && t.ExitUtc == null && t.Info.TrackCircuits.Any(ExitCircuits.Contains))
                            t.ExitUtc = now + TimeSpan.FromSeconds(ExitSeconds / Math.Max(0.1, _clock.Speed));
                        if (t.ExitUtc is { } ex && now >= ex)
                        {
                            _trains.Remove(t.Id);
                            _log.Note($"にぎやかし: {t.Number} は三郷から線区の外へ出たので消しました");
                            continue;
                        }

                        // ユーザーが運転を始めた列番は消す（途中で次の列番に変わった列車は、どちらの列番でも）
                        if (driving.Contains(t.Number) || driving.Contains(RailData.NormalizeTrain(t.Dia.Number)))
                        {
                            _trains.Remove(t.Id);
                            _log.Note($"にぎやかし: {t.Number} はユーザーが運転を始めたので消しました");
                            continue;
                        }

                        // 赤山町で待っているユーザーの列車の代わりに、三郷から走っている: 赤山町に着いて止まったら、ユーザーに引き継ぐ
                        if (standIn.TryGetValue(t.Number, out var waitingConn))
                        {
                            if (t.Dwelling && t.Plan[t.DwellIndex].StationId == StandInStation)
                            {
                                handOvers.Add((waitingConn, t, $"にぎやかし: {t.Number} は赤山町に着いたので、待っていたユーザーの列車に引き継ぎました"));
                                continue;
                            }
                        }
                        // ほかの駅で待っているユーザーの列車: 待っている番線に止まったら引き継ぐ（終点で待っている後運用の列番は、終点で終わってから）
                        else if (Waiter(t) is { } waiter)
                        {
                            handOvers.Add((waiter, t, $"にぎやかし: {t.Number} は {t.Plan[t.DwellIndex].Name} で、待っていたユーザーの列車に引き継ぎました"));
                            continue;
                        }

                        // 終わりの印が付いて時間がたった列車は、動かす前に消す（Step が例外を出し続ける列車も、消し損ねない）
                        if (!protectedStop && t.FinishedUtc is { } f0 && now - f0 > TerminalLinger)
                        {
                            _trains.Remove(t.Id);
                            _log.Note($"にぎやかし: {t.Number} は {t.Status}。在線を消しました");
                            continue;
                        }

                        // 1本の列車で例外が出ても、ほかの列車は動かし続ける（周期ごと止まると、後ろに並ぶ列車がすべて動かなくなる）
                        try
                        {
                            Step(t, dt * _clock.Speed, now, protectedStop);
                        }
                        catch (Exception stepError)
                        {
                            if (_errorLogged.Add(t.Id)) _logger?.LogError(stepError, "にぎやかしの列車 {Train} でエラー", t.Number);
                            // 動かせない列車も、遅れで消す決まりは飛ばさない（飛ばすと、例外を出し続ける列車がいつまでも残り、番線・駅間をふさぐ）
                            try
                            {
                                RemoveIfLate(t, _clock.IsRunning ? dt * _clock.Speed : 0, protectedStop || t.CrossingHold != null || t.VoiceHold, shielded.Contains(t.Id), standIn);
                            }
                            catch (Exception lateError)
                            {
                                if (_errorLogged.Add(t.Id + " 遅れ")) _logger?.LogError(lateError, "にぎやかしの列車 {Train} の遅れの判断でエラー", t.Number);
                            }
                            continue;
                        }
                        if (t.Status != t.LoggedStatus)
                        {
                            t.LoggedStatus = t.Status;
                            var where = _rail.Line.DescribeZones(t.Info.Zones) ?? string.Join(" ", t.Info.TrackCircuits);
                            (statusLines ??= new()).Add($"{t.Number} {t.Status}（{where}）");
                        }
                        if (t.WantDeparture) { departures.Add(t.Id); t.WantDeparture = false; }
                        if (!protectedStop && t.FinishedUtc is { } f && now - f > TerminalLinger && Waiter(t) == null) // 待っているユーザーには、次の周期で引き継ぐ
                        {
                            _trains.Remove(t.Id);
                            _log.Note($"にぎやかし: {t.Number} は {t.Status}。在線を消しました");
                            continue;
                        }
                        // 踏切の特発で止まっている（復帰を確かめている）間も、防護無線と同じく人・出来事が止めている分として遅れに数えない
                        if (RemoveIfLate(t, _clock.IsRunning ? dt * _clock.Speed : 0, protectedStop || t.CrossingHold != null || t.VoiceHold, shielded.Contains(t.Id), standIn)) continue;
                    }
                    _standInPassed = passedEdge;
                    _handPoints = HandPoints();
                }

                // 駅に着いた自動運転の列車を、待っていたユーザーの列車に引き継がせる（参加者のロックは、自分のロックの外で）
                // 引き継がせてから外す: 先に外すと、どちらの列車もいない瞬間ができ、止めていた対向列車の進路が開く（両方いる間は、PlayerRegistry.Snapshot がユーザーの列車だけを数える）
                foreach (var (conn, from, note) in handOvers)
                {
                    var taken = _players.HandOver(conn, from.Id);
                    // 引き継いだ記録（赤山町で待たせない印）は、引き継がせてから付ける: 先に付けると、その間に届いた報告が、引き継がずに待ちを解く
                    if (taken)
                    {
                        if (standIn.GetValueOrDefault(from.Number) == conn) _handedOver[(conn, from.Number)] = 0;
                        _log.Note(note);
                    } // 待つのをやめていたら、自動運転の列車が走り続ける
                    lock (_lock)
                    {
                        if (taken) _trains.Remove(from.Id);
                        _handPoints = HandPoints();
                    }
                }
                // 踏切の深刻な特発で出す・止める防護無線と、司令への報告（ProtectionRadio のロックは、自分のロックの外で。AiTrains.Crossing.cs）
                SyncCrossingProtection();
                // 赤山町を通過する列車をユーザーが赤山町で始める: 三郷を出る前なら、赤山町3番線に臨時停車させる（司令員のロックは、自分のロックの外で）
                StandInStops(expected, standIn, pastMisato);
                if (statusLines != null) StatusLog(now, statusLines);

                // 切り離した車両を出す（Add はほかの参加者の在線を見るので、自分のロックの外で）
                lock (_lock)
                {
                    // 元の列車が番線から出た（消えた）ら、跡地に出す
                    foreach (var w in _splitsAfterLeave.Where(w => !_trains.TryGetValue(w.ParentId, out var pt) || !pt.Info.TrackCircuits.Contains(w.Circuit)).ToList())
                    {
                        _splitsAfterLeave.Remove(w);
                        _pendingSplits.Add(w.Split);
                    }
                    splitSpawns.AddRange(_pendingSplits);
                    _pendingSplits.Clear();
                }
                foreach (var (child, cars, station, track, parent) in splitSpawns)
                {
                    var (ok, msg) = Add(child, cars, station, true, track);
                    _log.Note(ok ? $"にぎやかし: {parent} から {child}（{cars}両）を切り離しました（{station} {track}番線）" : $"にぎやかし: {child} を出せませんでした（{msg}）");
                }

                // 駅係員の画面に映す列車の一覧と送信（AiTrains.Motion.cs）
                PublishMotion(now);

                // 出発要求（RouteEngine のロックの中から呼ばないように、外で）
                foreach (var id in departures) _routes.RequestDeparture(id);

                // 自動運転列車アリ: 時刻が近づいたダイヤの列車を出す（2秒ごと）
                if (now - _lastSpawnUtc > TimeSpan.FromSeconds(2))
                {
                    _lastSpawnUtc = now;
                    AutoSpawn(users, snapshot, standIn);
                    TakeOverStaleGhosts();
                    PruneNotes(snapshot);
                }
            }
            catch (Exception ex)
            {
                LogCycleError(ex, now);
            }
        }
    }

    private string? _cycleErrorKey;   // 最後に記録した周期全体の例外（種類と文）
    private DateTime _cycleErrorUtc;  // それを記録した時刻
    private int _cycleErrorSkipped;   // 同じ例外で記録しなかった回数

    /// <summary>
    /// 周期全体の例外を記録に出す。同じ例外（種類と文が同じ）は1分に1回だけ書き、その間に書かなかった回数を添える
    /// （200ms ごとの周期で同じ例外が続くと、記録が同じ行で埋まる）。
    /// </summary>
    private void LogCycleError(Exception ex, DateTime now)
    {
        var key = ex.GetType().FullName + ": " + ex.Message;
        if (key == _cycleErrorKey && now - _cycleErrorUtc < TimeSpan.FromMinutes(1)) { _cycleErrorSkipped++; return; }
        var skipped = key == _cycleErrorKey ? _cycleErrorSkipped : 0;
        (_cycleErrorKey, _cycleErrorUtc, _cycleErrorSkipped) = (key, now, 0);
        _logger?.LogError(ex, "にぎやかしの列車でエラー（同じエラーをこの前の記録から {Skipped}回、記録せずにいました）", skipped);
    }

    /// <summary>
    /// 「1回だけ記録する」ための覚えのうち、もういない列車・接続の分を消す（2秒ごと）。消さないと、列車を出し入れするたびに増え続ける。
    /// 列車ID は出すたびに新しくなるので、消した列車の分を消しても、同じ列車の記録が二度出ることはない
    /// </summary>
    private void PruneNotes(List<PlayerInfo> snapshot)
    {
        lock (_lock)
        {
            _errorLogged.RemoveWhere(k => !_trains.ContainsKey(k.Split(' ')[0]));
            _placeRefused.RemoveWhere(k => !_trains.ContainsKey(k.Id));
            _jumpRefused.RemoveWhere(k => !_trains.ContainsKey(k.Id));
            var numbers = _trains.Values.Select(t => t.Number).ToHashSet();
            _cancelNoted.RemoveWhere(n => !numbers.Contains(n));
        }
        // 引き継ぎ済みの印は、その接続が参加している間だけ要る（入り直すと接続ID が変わる）
        var conns = snapshot.Select(p => p.ConnectionId).ToHashSet();
        foreach (var key in _handedOver.Keys)
            if (!conns.Contains(key.Conn)) _handedOver.TryRemove(key, out _);
        foreach (var conn in _waitAt.Keys)
            if (!conns.Contains(conn)) _waitAt.TryRemove(conn, out _);
    }

    /// <summary>
    /// 自動運転の列車の状態（画面の「状態」と同じ文）が変わったら、日ごとのファイル logs/ai-yyyyMMdd.log に1行ずつ書く。
    /// 在線の記録では回路しかわからず、止まっている理由（進路待ち・信号の手前・連結待ちなど）があとから追えないため。
    /// 1行に実際の日時・ロープレ時刻・列番・状態・いる場所を書く。1日のファイルが上限を超えたら、その日はもう書かない。
    /// </summary>
    private void StatusLog(DateTime now, List<string> lines)
    {
        // 書けなくても列車は動かし続ける（DailyLog は例外を出さない）
        var local = now.ToLocalTime();
        var game = _clock.TextAt(now);
        var sb = new StringBuilder();
        foreach (var l in lines) sb.Append($"{local:yyyy-MM-dd HH:mm:ss} {game} {l}{Environment.NewLine}");
        _statusFile.Append(now, sb.ToString(),
            () => $"{local:yyyy-MM-dd HH:mm:ss} {game} この日の状態の記録が {_statusFile.MaxMb}MB を超えたので、ここで書くのをやめます{Environment.NewLine}");
    }

    private static bool ShouldStopForProtection(Train t, HashSet<(int First, int Last)> active, IReadOnlyDictionary<string, (int First, int Last)> own)
    {
        // 制動中に範囲を抜けても、その発報が解除されるまで停車を保つ。
        if (t.ReceivedRanges.Count > 0) t.ReceivedRanges.IntersectWith(active);
        // 踏切の特発で自分が出した発報は、踏切の手前で止まるまで（特発で止まっている・確かめている間）受けない（AiTrains.Crossing.cs）
        (int First, int Last)? mine = t.CrossingHold != null && own.TryGetValue(t.Number, out var r) ? r : null;
        foreach (var range in active)
        {
            if (range == mine) continue;
            foreach (var zone in t.Info.Zones)
            {
                if (zone < range.First || zone > range.Last) continue;
                t.ReceivedRanges.Add(range);
                break;
            }
        }
        return t.ReceivedRanges.Count > 0 || t.BrakingForProtection;
    }

    private void Step(Train t, double dt, DateTime utcNow, bool protectedStop)
    {
        if (!_clock.IsRunning) dt = 0; // ロープレ時刻が止まっている間は止まる
        // ダイヤの表が差し替わったら（臨時停車の時刻・臨時列車の適用で「終点のあと」を差し替えた列車など）、新しい表の列車を読む。
        // 進路の判断（RouteEngine）は毎周期読み直しているので、こちらだけ古い「終点のあと」で折り返さないようにする
        if (_rail.Dia.TryGetValue(t.Dia.Number, out var curDia) && !ReferenceEquals(curDia, t.Dia)) t.Dia = curDia;
        t.TurnHolding = false;
        t.RestrictionSlow = 0;
        // 駅係員の画面に映すための控え（AiTrains.Motion.cs）。走りには使わない
        (t.MotionTarget, t.MotionTargetIsStop, t.MotionEmergency) = (null, false, protectedStop || t.VoiceHold);
        Extend(t);
        if (!t.Shunting) RefreshEventStops(t);
        if (!t.Shunting) ApplyCut(t);
        var nowGame = _clock.Now;

        // 引上線で折り返し作業中: 進路が開いていても動かない（遅れには数えない）
        if (t.Info.TurnbackWorkUntil is { } workUntil)
        {
            var left = nowGame is { } wn ? DiaTime.Wrap(workUntil - wn) : TimeSpan.Zero;
            if (left > TimeSpan.Zero && left <= TimeSpan.FromSeconds(t.SidingHoldSeconds))
            {
                t.TurnHolding = true;
                t.Status = $"引上線で折り返し作業中（{workUntil:hh\\:mm\\:ss} まで）";
                UpdateInfo(t);
                return;
            }
            t.Info.TurnbackWorkUntil = null;
        }

        // 次に止まる駅
        var next = t.Shunting ? null : t.Plan.Skip(t.PlanIndex).FirstOrDefault(p => p.Stops);
        double? stopX = next != null ? StopX(t, next) : null;
        var target = t.PathEnd - (t.Blocked ? SignalMargin : 2);
        if (stopX is { } sx && sx < target + 0.01) target = sx;

        // 踏切の特発: 道筋の先の踏切に特発が出ていれば、踏切の手前で止まる所を決める。復帰したら確かめてから動く（AiTrains.Crossing.cs）
        UpdateCrossingHold(t, dt, stopX);
        NoteMotionTarget(t, stopX, target);

        if (protectedStop)
        {
            // 発車・折返しを進めず、走行中なら現在の進路内で停止する。
            var brakingRoom = Math.Max(0, target - t.Head);
            var brakeTime = Math.Min(dt, t.Speed / ProtectionDecel);
            var brakingDistance = (t.Speed - 0.5 * ProtectionDecel * brakeTime) * brakeTime;
            t.Head += Math.Min(brakingRoom, brakingDistance);
            t.Speed = brakingDistance >= brakingRoom || dt >= t.Speed / ProtectionDecel ? 0 : t.Speed - ProtectionDecel * dt;
            t.BrakingForProtection = t.Speed > 0;
            t.Status = t.BrakingForProtection ? "防護無線受信・制動中" : "防護無線により停車中";
            Release(t);
            UpdateInfo(t);
            return;
        }

        // 司令員の「その場で待機」: 走っていれば非常停車し、止まっていれば（駅に停車中・防護無線で止まった など）その場で、運転再開の指示まで動かない（AiTrains.Voice.cs）
        if (t.VoiceHold)
        {
            var holdRoom = Math.Max(0, target - t.Head);
            var holdTime = Math.Min(dt, t.Speed / VoiceHoldDecel);
            var holdDistance = (t.Speed - 0.5 * VoiceHoldDecel * holdTime) * holdTime;
            t.Head += Math.Min(holdRoom, holdDistance);
            t.Speed = holdDistance >= holdRoom || dt >= t.Speed / VoiceHoldDecel ? 0 : t.Speed - VoiceHoldDecel * dt;
            t.Status = t.Speed > 0 ? "司令員の指示で非常停車中（制動中）" : "司令員の指示でその場で待機中";
            Release(t);
            UpdateInfo(t);
            return;
        }

        // 特発臨: 発駅の番線に止まっていれば、特発臨の列番に変わる
        if (t.Speed == 0 && (!t.Shunting || t.Parked) && ToRinji(t, utcNow))
        {
            UpdateInfo(t);
            return;
        }

        // 引上げ線に出した・引上げ線から出る特発臨: 番線への入換を要求する（ダイヤ運転中は自動で要求される）
        // 列番を変えた直後は、進路の側がまだ前の列番で見ていて要求が効かないことがあるので、動き出すまで2秒ごとに要求し直す
        if (t.ShuntMoved || t.Speed > 0) t.AskShunt = false;
        if (t.AskShunt && !_central.DiaMode && t.Received && utcNow - t.ShuntAskedUtc >= TimeSpan.FromSeconds(2) && (nowGame is not { } askNow || !t.Dia.IsShuntOnly || t.Plan[0].Dep is not { } askDue || DiaTime.IsLater(askNow, askDue)))
            (t.WantDeparture, t.ShuntAskedUtc) = (true, utcNow);

        // 番線への入換が出発と反対向きだった（大道寺の X線 → 1番線）: 番線に入って止まったら、向きを変える
        if (!t.Dwelling && t.FromShunt && t.ShuntMoved && t.Speed == 0 && t.PlanIndex == 0 && next != null && ReverseInPlatform(t, next, utcNow))
        {
            UpdateInfo(t);
            return;
        }
        // 留置線から番線への入換で、途中の線（大道寺の X線・Y線）まで来た: 向きを変える
        if (!t.Dwelling && t.FromShunt && t.ShuntMoved && t.Speed == 0 && t.PlanIndex == 0 && next != null && MidShuntReverse(t, next))
        {
            UpdateInfo(t);
            return;
        }

        // 始発の番線で発車を待つ間に、駅扱いで別の番線への入換（駒野の 5・6番線 → 1番線）が開いた: 発車時刻を待たずに動く
        if (t.Dwelling && t.DwellIndex == 0 && t.PlanIndex == 0 && t.Speed == 0 && t.Received && PlatformShuntAhead(t))
        {
            (t.Dwelling, t.Shunting, t.PlatformShunt, t.ShuntStartHead, t.ShuntStation) = (false, true, true, t.Head, t.Plan[0]);
            t.Status = "番線を移る入換中";
            UpdateInfo(t);
            return;
        }

        // 番線を移ったあと: 出発する番線への入換を、発車の少し前に要求する（ダイヤ運転中は自動で要求される）
        if (t.PlatformShifted && !t.ShuntMoved && !t.DepartureAsked && !_central.DiaMode
            && (nowGame is not { } shiftNow || t.Plan[0].Dep is not { } shiftDep || DiaTime.IsLater(shiftNow, shiftDep - TimeSpan.FromSeconds(RouteEngine.ManualShuntReturnSeconds))))
            t.WantDeparture = t.DepartureAsked = true;

        // 止まっている（駅で）
        if (t.Dwelling)
        {
            // 終点で、後運用の列番のユーザーが運転画面に入った直後（位置がまだ分からない）: 終えずに待つ。先に終えて消えると、そのユーザーが
            // この番線で始めても引き継げず、進路も移らない。位置が分かれば、引き継ぎを待つ（StandInReason）か、別の所で始める
            if (t.FinishedUtc == null && t.CutStation == null && !t.Plan.Skip(t.DwellIndex + 1).Any() && NextNumber(t.Dia) is { } nextNo && _unplaced.Contains(RailData.NormalizeTrain(nextNo)))
            {
                t.UnplacedSince ??= utcNow;
                if (utcNow - t.UnplacedSince < UnplacedHold)
                {
                    t.Status = $"{t.Plan[t.DwellIndex].Name} に到着（{nextNo} のユーザーの位置を待っています）";
                    UpdateInfo(t);
                    return;
                }
            }
            else t.UnplacedSince = null;
            // 終着で、ダイヤの「次の列番」（大道寺で 1651 → 回1651 など）があれば、その列番の停車駅を続ける。
            // 進路は RouteEngine が列番を読み替えて作る（番線に入りきって止まったら）
            if (!t.Plan.Skip(t.DwellIndex + 1).Any()) ChainNext(t);
            var stopNow = t.Plan[t.DwellIndex];
            var depAt = stopNow.Dep ?? stopNow.Arr;
            var ready = (utcNow - t.ArrivedUtc).TotalSeconds * _clock.Speed >= MinDwellSeconds && (depAt == null || nowGame == null || DiaTime.IsLater(nowGame.Value, depAt.Value));
            // 折り返した列車: 遅れて着いても、着いてから決めた時間は止める
            if (t.TurnHoldSeconds > 0 && nowGame is { } held)
            {
                var until = (t.ArrivedGame ??= held) + TimeSpan.FromSeconds(t.TurnHoldSeconds);
                var left = DiaTime.Wrap(until - held);
                if (left > TimeSpan.Zero && left <= TimeSpan.FromSeconds(t.TurnHoldSeconds))
                {
                    t.TurnHolding = ready;
                    ready = false;
                    if (depAt == null || DiaTime.IsLater(until, depAt.Value)) depAt = TimeSpan.FromSeconds(until.TotalSeconds % DiaTime.Day);
                }
            }
            var terminal = !t.Plan.Skip(t.DwellIndex + 1).Any();
            if (terminal)
            {
                // ダイヤではまだ先へ行く（線区の外へ出ていく）: 出発の進路が開いたら出ていく（三郷は 13RT に入って20秒で消える）。
                // 進路が開かないまま発車時刻から60秒たったら消す
                if (t.Dia.Stops.LastOrDefault()?.StationId != stopNow.StationId && t.CutStation != stopNow.StationId)
                {
                    if (ready && !t.DepartureAsked && !_central.DiaMode) { t.WantDeparture = true; t.DepartureAsked = true; }
                    if (ready && t.PathEnd - (t.Blocked ? SignalMargin : 2) > t.Head + 5)
                    {
                        t.Dwelling = false;
                        t.PlanIndex = t.DwellIndex + 1;
                        t.Status = $"{stopNow.Name} から線区の外へ";
                        UpdateInfo(t);
                        return;
                    }

                    if (ready && (depAt == null || nowGame == null || DiaTime.Wrap(nowGame.Value - depAt.Value) > TimeSpan.FromSeconds(60))) t.FinishedUtc ??= utcNow - TerminalLinger;
                    t.Status = ready ? $"{stopNow.Name} で出発の進路待ち（この先は線区の外）" : $"{stopNow.Name} に停車中（{(depAt is { } d0 ? d0.ToString(@"hh\:mm\:ss") : "")}発。この先は線区の外）";
                    UpdateInfo(t);
                    return;
                }

                // 引上げ線へ入る構内入換だけの特発臨: 入換時刻に進路が開いたら入る。入ったあとは ShuntReverse
                if (t.Dia.ShuntsOut)
                {
                    if (ready && !t.DepartureAsked && !_central.DiaMode) { t.WantDeparture = true; t.DepartureAsked = true; }
                    if (t.Received && t.PathEnd - (t.Blocked ? SignalMargin : 2) > t.Head + 5 && ShuntOutAhead(t, stopNow.StationId))
                    {
                        (t.Dwelling, t.Shunting, t.ShuntStartHead, t.ShuntStation) = (false, true, t.Head, stopNow);
                        t.Status = $"{stopNow.Name} {t.Dia.Turn!.Via}への入換中";
                    }
                    else t.Status = $"{stopNow.Name} で{t.Dia.Turn!.Via}への入換待ち" + (t.PlanDetail is { } pd2 ? $"（{pd2}）" : "");
                    UpdateInfo(t);
                    return;
                }

                // 折返が「入換」: 自動進路構成が開ける入換（引上げ）の進路で引上線へ入り、そこで折り返しの列番になる
                // 次の列番が着いた番線のまま始まる（大道寺3番線の 回832 → 連875C）なら引き上げない（下の TurnBack で、その番線で列番を変える）
                if (t.CutStation != stopNow.StationId && _rail.Turns.TurnOf(t.Dia) is { Kind: "折返", How: "入換", Number: { Length: > 0 } sn } && _rail.DiaOf(sn) != null
                    && !_rail.StaysOnTrack(t.Dia))
                {
                    if (IsUserTrain(sn)) { HandOver(t, sn); return; }

                    // 着いた番線から引上げの入換がなく、次の列番の始発の入換がその番線から出る（江ノ原信号場10番線など）:
                    // 引き上げずに、この番線で列番を変える。入換は次の列番の始発の入換として、自動進路構成が入換時刻に開ける
                    if (_routes.TurnsInPlace(t.Dia))
                    {
                        if (!ready)
                        {
                            t.Status = $"{stopNow.Name} {stopNow.Track}番線に到着（{sn} に列番を変えます）";
                            UpdateInfo(t);
                            return;
                        }
                        t.ShuntStation = stopNow;
                        ShuntReverse(t, inPlace: true);
                        UpdateInfo(t);
                        return;
                    }

                    if (!t.DepartureAsked && !_central.DiaMode) { t.WantDeparture = true; t.DepartureAsked = true; } // 入換要求（ダイヤ運転中は自動）
                    // 道筋の先に入換（引上げ）の進路が入ってから動く。停止位置が出発信号機より手前の番線（新野崎1番線）では、
                    // 出発信号機までの残りを引上げと取り違え、番線の上で折り返しの列番になっていた
                    if (t.PathEnd - (t.Blocked ? SignalMargin : 2) > t.Head + 5 && ShuntOutAhead(t, stopNow.StationId))
                    {
                        t.Dwelling = false;
                        t.Shunting = true;
                        t.ShuntStartHead = t.Head;
                        t.ShuntStation = stopNow;
                        t.Status = "入換（引上げ）中";
                        UpdateInfo(t);
                        return;
                    }

                    // 自動進路構成が扱う駅がもうない（入換の進路を開けない）まま、
                    // 次の列番の発車1分前になったら、この列車は消す（次の列番は、その時刻にダイヤの番線へ出す）
                    if (t.PlanDetail == null && nowGame is { } ng1 && _rail.DiaOf(sn)?.Stops.FirstOrDefault(s => s.StationId == stopNow.StationId) is { } ns
                        && DiaTime.TimeOfDay(ns.Dep ?? ns.Arr) is { } nsDep && DiaTime.Wrap(ng1 - nsDep) >= -TimeSpan.FromSeconds(60))
                    {
                        t.FinishedUtc ??= utcNow - TerminalLinger;
                        t.Status = $"{stopNow.Name} で入換の進路が開かないので終わり（{sn} は {stopNow.Name} の番線に出します）";
                        UpdateInfo(t);
                        return;
                    }

                    t.Status = $"{stopNow.Name} で入換（引上げ）の進路待ち" + (t.PlanDetail is { } pd1 ? $"（{pd1}）" : "");
                    UpdateInfo(t);
                    return;
                }

                // 増結車（列番が「連」＋連結する列車の列番。連777）: 番線で連結を待つ。連結する列車が来なければ、その列車の発車から WaitLimits.GiveUp（10分）で消す
                if (t.Number.StartsWith("連") && t.Number[1..] is { Length: > 0 } cn)
                {
                    if (nowGame is { } ng2 && _rail.DiaOf(cn)?.Stops.FirstOrDefault(s => s.StationId == stopNow.StationId) is { } cs
                        && DiaTime.TimeOfDay(cs.Dep ?? cs.Arr) is { } cdep && DiaTime.Wrap(ng2 - cdep) > WaitLimits.GiveUp)
                    {
                        t.FinishedUtc ??= utcNow - TerminalLinger;
                        t.Status = $"{stopNow.Name} で {cn} が来ないので終わり";
                        return;
                    }
                    t.Status = $"{stopNow.Name} で {cn} の連結待ち";
                    UpdateInfo(t);
                    return;
                }

                // ダイヤの「折返」があれば、その列番に変えて、反対向きに同じ番線から出る
                if (TurnBack(t, utcNow))
                {
                    UpdateInfo(t);
                    return;
                }

                // 構内入換で番線に入った特発臨: 司令員が次の指示（特発臨・取消）を出すまで残す。司令員がいなければ、ほかの終着の列車と同じ
                if (t.Dia.IsShuntOnly && !AutoInstructionRule.MayOverridePerson(_crew))
                {
                    t.FinishedUtc = null;
                    t.Status = $"{stopNow.Name} {t.Dia.Dest}への入換を終えました";
                    UpdateInfo(t);
                    return;
                }

                t.FinishedUtc ??= utcNow;
                t.Status = $"{stopNow.Name} に到着（終着）";
                return;
            }

            // 赤山町で始めるはずのユーザーがまだ来ていない（三郷から来る下り）: 発車時刻から WaitLimits.StandInWait まで待つ。来たら Tick で引き継ぐ
            if (ready && stopNow.StationId == StandInStation && _standInExpected.Contains(t.Number) && nowGame is { } ngw && depAt is { } dw && !DiaTime.IsLater(ngw, dw + WaitLimits.StandInWait))
            {
                t.Status = $"{stopNow.Name} でユーザーの列車（{t.Number}）を待っています（{(dw + WaitLimits.StandInWait).ToString(@"hh\:mm")} まで。来なければ自動運転のまま先へ）";
                UpdateInfo(t);
                return;
            }
            if (ready && !t.DepartureAsked && !_central.DiaMode) { t.WantDeparture = true; t.DepartureAsked = true; }
            // 出発の進路が開いて、道筋が延びたら発車
            // 信号をまだ受け取っていなければ待つ（道筋が出した番線だけのまま、出発信号機の先まで出てしまう）
            if (ready && t.Received && t.PathEnd - (t.Blocked ? SignalMargin : 2) > t.Head + 5)
            {
                // 次の周期から走る（この周期の「次に止まる駅」は今の駅なので、ここで動かすと、また着いたことになる）
                t.Dwelling = false;
                t.PlanIndex = t.DwellIndex + 1;
                t.FromShunt = false;
                t.CoupleStage = 0;
                (t.TurnHoldSeconds, t.ArrivedGame) = (0, null);
                t.Status = "走行中";
                UpdateInfo(t);
                return;
            }
            else
            {
                t.Status = ready ? $"{stopNow.Name} で出発の進路待ち" + (t.PlanDetail is { } pd0 ? $"（{pd0}）" : "") : $"{stopNow.Name} に停車中（{(depAt is { } d ? d.ToString(@"hh\:mm\:ss") : "")}発）";
                UpdateInfo(t);
                return;
            }
        }

        // 最初の駅: 発車時刻まで待つ
        if (t.PlanIndex == 0 && t.Speed == 0 && t.Plan.Count > 0 && Math.Abs(t.Head - t.StartHead) < 0.5 && !t.FromShunt && !t.MidLine && !t.Shunting) // 入換（引上げ）を始めた列車は除く（出したばかりの番線から、すぐ引き上げる 解2076C など）
        {
            t.Dwelling = true;
            t.DwellIndex = 0;
            t.ArrivedUtc = utcNow.AddSeconds(-MinDwellSeconds);
            UpdateInfo(t);
            return;
        }

        // 速さ: 次の停車駅の時刻に間に合うように
        // 区間の中にもう停車駅がない（赤山町を通過して出ていく上りの特急など）ときは、残りの通過駅の時刻だけで決める
        var cruise = 75 / 3.6;
        if (nowGame is { } ng && (next != null ? (next.Arr ?? next.Dep) != null : !t.Shunting))
        {
            if (next != null && (next.Arr ?? next.Dep) is { } due)
            {
                var remain = DiaTime.Wrap(due - ng).TotalSeconds;
                var dist = stopX is { } x ? x - t.Head : EstimateDistance(t, next);
                if (dist is { } dd && dd > 0)
                    cruise = remain <= 10 ? 110 / 3.6 : Math.Clamp(dd / remain * 1.1, 35 / 3.6, 110 / 3.6);
            }
            else cruise = 110 / 3.6;

            // その手前の通過駅にも時刻があれば、そこにも早く着きすぎないように（通過の進路は、ダイヤの時刻になってから開く）
            foreach (var pass in t.Plan.Skip(t.PlanIndex).TakeWhile(p => p != next).Where(p => !p.Stops))
            {
                if ((pass.Dep ?? pass.Arr) is not { } pdue || EstimateDistance(t, pass) is not { } pd || pd <= 0) continue;
                var prem = DiaTime.Wrap(pdue - ng).TotalSeconds;
                if (prem > 10) cruise = Math.Min(cruise, Math.Max(35 / 3.6, pd / prem * 1.1));
            }
        }

        // 線路の制限速度（走ったときの記録がある所だけ）
        cruise = Math.Min(cruise, LimitCap(t));
        var unrestricted = t.Shunting ? Math.Min(cruise, ShuntSpeed) : cruise;
        cruise = Math.Min(cruise, SpeedCap(t, dt));
        if (t.Shunting) cruise = Math.Min(cruise, ShuntSpeed);

        var room = Math.Max(0, target - t.Head);
        var allowed = Math.Sqrt(2 * Decel * room);
        // 踏切の特発で止まる: 踏切の手前の止まる所までで止まる（見えたのが近ければ、強めのブレーキで）
        if (t.CrossingHold != null)
        {
            if (_activeCrossings.ContainsKey(t.CrossingHold)) cruise = Math.Min(cruise, CrossingApproachSpeed);
            var crossRoom = Math.Max(0, t.CrossingStopX - t.Head);
            room = Math.Min(room, crossRoom);
            allowed = Math.Min(allowed, Math.Sqrt(2 * t.CrossingDecel * crossRoom));
        }
        var v = Math.Min(Math.Min(t.Speed + Accel * dt, cruise), allowed);
        if (t.Speed > cruise) v = Math.Max(cruise, t.Speed - Decel * dt);
        v = Math.Min(v, allowed);
        var move = Math.Min(v * dt, room);
        t.Head += move;
        t.Speed = room - move < 0.05 && v < 1 ? 0 : v;
        // 速度規制が効いている間（止まる所の手前で抑えられているときは除く）
        if (cruise < unrestricted && cruise < allowed && t.Speed > 0) t.RestrictionSlow = 1 - cruise / unrestricted;

        // 入換（引上げ）: 引上線の奥で止まったら、折り返しの列番になる
        if (t.Shunting && t.Speed == 0 && t.Head - t.ShuntStartHead > 20 && t.PathEnd - t.Head < SignalMargin + 3)
        {
            if (t.PlatformShunt) PlatformShuntDone(t);
            else ShuntReverse(t);
            UpdateInfo(t);
            return;
        }

        // 駅に着いた（停止位置の表がなく、線路の終わり（先に信号機がない）で止まったときも、次の停車駅に着いたとする）
        // 停止位置が線路の終わりより先にある（回路の長さの見込みが短い行き止まりなど）ときも、線路の終わりで止まったら着いたとする
        var atEnd = next != null && (stopX == null || stopX > t.PathEnd - 2) && !t.Blocked && t.Speed == 0 && t.PathEnd - t.Head < 5 && !(t.FromShunt && !t.ShuntMoved); // 引上線で折り返した直後（まだ番線へ動いていない）は除く
        // 停止位置を少し過ぎて止まったときも、着いたとする
        // （大道寺の引上線から番線へ入った 1881C: 入換が遅れ、止まりかけた所で出発の 6L が開いて道筋が延び、停止位置を 1.3m 過ぎて止まった。
        //  先へは進めず、着いたことにもならず、出発の進路を開けたまま止まり続けて、後ろの列車が詰まった）
        // 番線の中で止まっていれば、どれだけ行き過ぎていても着いたとする（先へ進めるのは着いてからなので、着いたことにしないと動けない）
        var inPlatform = next != null && TrackOf(t, next).Platform is { } pf && t.Head > pf.Start;
        if (next != null && (stopX is { } at && t.Speed == 0 && (Math.Abs(t.Head - at) < 0.5 || t.Head > at && (t.Head - at < OvershootMax || inPlatform)) || atEnd)
            && !(t.PlatformShifted && !t.ShuntMoved)) // 番線を移っただけ。ここは出発する番線ではない（着いたことにすると、出発する番線に戻っても発車待ちにならない）
        {
            // 番線への入換で番線に入って止まり、出発の進路が入換で来た道を戻る（江ノ原信号場の 13番線 → 12番線 → 4L）:
            // 着いたことにする前に向きを変える（停止位置の表がない駅は、番線の回路の終わりで着いたことになり、向きを変えないまま出発の進路を待ち続ける）
            if (t.FromShunt && t.ShuntMoved && t.PlanIndex == 0 && DepartGoesBack(t, next) && ReverseInPlatform(t, next, utcNow))
            {
                UpdateInfo(t);
                return;
            }
            // 連結: 停B（停止位置目標のない駅は、連結位置の 4m 手前）で一度止まり（完全に止まってから）、連結位置まで進む
            if (t.CoupleStage < 2 && CouplePartnerAt(t, next) != null && CouplePos(t, next) is { } cpos)
            {
                if (t.CoupleStage == 0) (t.CoupleStage, t.CoupleStopUtc) = (1, utcNow);
                else if ((utcNow - t.CoupleStopUtc).TotalSeconds * _clock.Speed >= CoupleStopB.TotalSeconds) t.CoupleStage = 2;
                t.Status = cpos.Marker ? $"{next.Name} 停B で停止（連結の前）" : $"{next.Name} 連結位置の4m手前で一旦停止（駅係員の合図で連結）";
                Release(t);
                UpdateInfo(t);
                return;
            }
            if (t.CoupleStage == 2) CoupleWith(t, next);
            SplitAt(t, next);
            t.Dwelling = true;
            t.DwellIndex = t.Plan.IndexOf(next);
            t.DepartureAsked = false;
            t.PlatformShifted = false;
            t.ArrivedUtc = utcNow;
            t.ArrivedGame = _clock.Now;
        }

        // 通り過ぎた駅（通過）は、次の停車駅までの一覧から外す
        while (t.PlanIndex < t.Plan.Count && !t.Plan[t.PlanIndex].Stops && Passed(t, t.Plan[t.PlanIndex])) t.PlanIndex++;

        t.Status = t.Shunting ? "入換（引上げ）中" : t.Speed > 0 ? "走行中" : t.Blocked ? $"{t.EndSignal} の手前で停止" + ((t.PlanDetail ?? t.RouteMessage) is { Length: > 0 } why ? $"（{why}）" : "") : "停止";
        if (!t.Dwelling && CrossingStatus(t) is { } crossingStatus) t.Status = crossingStatus;
        Release(t);
        UpdateInfo(t);
    }

    /// <summary>
    /// 入換（引上げ）で引上線の奥に止まったら、折り返しの列番（ダイヤの「折返」）になる。向きを変え、道筋は今いる軌道回路から作り直す。
    /// ホームへの入換の進路は、自動進路構成が新しい列番の始発の入換として、時刻に合わせて開ける（開いたら、その進路で番線に入る）。
    /// inPlace は、引き上げずに着いた番線で列番を変えるとき（<see cref="RouteEngine.TurnsInPlace"/>）。
    /// </summary>
    private void ShuntReverse(Train t, bool inPlace = false)
    {
        var here = t.ShuntStation ?? t.Plan[t.DwellIndex];
        var turn = _rail.Turns.TurnOf(t.Dia);

        // 留置線へ入れる引上げ（大道寺 3番線 → X線 → 5番線）: 引き上げた線では列番を変えず、向きを変えて留置線への進路を待つ。
        // 留置線に入って止まったら（もう一度ここに来る）、そこで列番を変える。
        // 引き上げた線・留置線のほかで止まったとき（番線の中で、引上げの進路が開く前に止まった）は、何もしない（進路を待つ）
        if (!inPlace && turn?.Via is { } via && _rail.Stations.TryGetValue(here.StationId, out var sst)
            && sst.Routes[t.Dir].ShuntOuts.FirstOrDefault(o => o.Label == via && o.ThenRoutes.Count > 0) is { } stable)
        {
            var at = t.Path.SelectMany(s => s.Circuits).LastOrDefault(c => c.Start < t.Head)?.Name;
            var mid = stable.Routes.LastOrDefault()?.Circuits.LastOrDefault();
            var dest = stable.ThenRoutes.LastOrDefault()?.Circuits.LastOrDefault();
            if (at != (t.StableTurned ? dest : mid))
            {
                t.Status = t.StableTurned ? $"{here.Name} {via}への入換中" : $"{here.Name} で入換（引上げ）の進路待ち";
                return;
            }
            if (!t.StableTurned)
            {
                Reverse(t);
                t.StableTurned = true;
                t.ShuntStartHead = t.Head;
                t.Status = $"{here.Name} の引上げた線で向きを変えました。{via}への入換待ち";
                _log.Note($"にぎやかし: {t.Number} は {here.Name} の引上げた線で向きを変えました（{via}へ）");
                return;
            }
        }
        var headCircuit = t.Path.SelectMany(s => s.Circuits).LastOrDefault(c => c.Start < t.Head)?.Name ?? t.Info.TrackCircuits.LastOrDefault() ?? "";
        // 引き上げた先（入換の進路の終わりの回路）に着いていなければ、列番を変えない（進路を待つ）
        if (!inPlace && !t.StableTurned && _rail.Stations.TryGetValue(here.StationId, out var sost) && sost.Routes[t.Dir].ShuntOuts.Count > 0
            && !sost.Routes[t.Dir].ShuntOuts.Any(o => o.Routes.LastOrDefault()?.Circuits.LastOrDefault() == headCircuit))
        {
            t.Status = $"{here.Name} で入換（引上げ）の進路待ち";
            return;
        }
        // 止まった回路に収まらず、その回路を通ってさらに先へ行く引上げがある（大道寺のE線は2両まで。長い列車はY線まで行く）:
        // はみ出したまま折り返さず、先の進路を待つ。先へ行けない回路は、はみ出していてもそこで折り返す（江ノ原信号場13番線）
        if (!inPlace && !t.StableTurned && t.Length > LengthOf(headCircuit) && _rail.Stations.TryGetValue(here.StationId, out var lst)
            && lst.Routes[t.Dir].ShuntOuts.Any(o => o.Routes.LastOrDefault()?.Circuits.LastOrDefault() != headCircuit
                                                    && o.Routes.Any(r => r.Circuits.Contains(headCircuit))))
        {
            t.Status = $"{here.Name} で入換（引上げ）の進路待ち";
            return;
        }

        if (turn?.Number is { Length: > 0 } tn && _routes.DirOfTrain(tn) is { } tdir && _rail.Stations.TryGetValue(here.StationId, out var tst)
            && WrongTrack(tst, tdir, headCircuit) is { } wrong)
        {
            t.Status = $"{here.Name} で入換（引上げ）の進路待ち（{wrong}）";
            if (_placeRefused.Add((t.Id, tn))) _log.Note($"にぎやかし: {t.Number} は {tn} に変わりません（{wrong}。{headCircuit}）");
            return;
        }

        // 引上げ線へ入る構内入換だけの特発臨: 次の特発臨（折返）が立つか取り消すまで、入った線に残る
        if (t.Dia.ShuntsOut && (turn?.Number is not { Length: > 0 } after || _rail.DiaOf(after) == null))
        {
            t.Parked = true;
            t.Status = $"{here.Name} {t.Dia.Turn!.Via}に留置中";
            return;
        }

        var stabled = t.StableTurned;
        t.StableTurned = false;
        t.Shunting = false;
        t.Parked = false;
        if (turn?.Number is not { Length: > 0 } number || _rail.DiaOf(number) is not { } nd || _routes.DirOfTrain(number) is not { } dir)
        {
            t.FinishedUtc ??= DateTime.UtcNow;
            t.Status = "入換（引上げ）を終えました";
            return;
        }

        var i = nd.Stops.FindIndex(s => s.StationId == here.StationId);
        var old = t.Number;
        NoteSpawned(number);
        var arrived = t.Dia;
        t.Number = number;
        t.Dia = nd;
        (t.CutStation, t.CutRest, t.CutWasStop) = (null, null, false);
        var wasDir = t.Dir;
        t.Dir = dir;
        t.Shown = null;
        t.StartTrack = -1;
        t.FromShunt = true;
        t.ShuntMoved = false;
        t.AskShunt = arrived.IsShuntOnly;
        // 番線で列番を変えた（引き上げない）: 番線に入ってから止める（着いた時刻は、番線に入ったときに入れ直す）
        if (inPlace && dir != wasDir) (t.TurnHoldSeconds, t.ArrivedGame) = (TurnbackSeconds(arrived, here.StationId, null), null);
        else if (!inPlace) (t.TurnHoldSeconds, t.ArrivedGame) = (0, null); // 引上線で止めたら、番線では重ねて止めない
        t.Plan.Clear();
        foreach (var s in nd.Stops.Skip(Math.Max(0, i)))
        {
            if (s.StationId == null || !InArea(s.StationId)) continue;
            var isFirst = t.Plan.Count == 0;
            t.Plan.Add(isFirst ? new PlanStop(s.Name, s.StationId, true, s.Track, null, DiaTime.TimeOfDay(s.Dep) ?? DiaTime.TimeOfDay(turn.Time), nd, s) : PlanOf(nd, s));
        }

        // 今いる軌道回路（引上線）から、反対向きに道筋を作り直す
        t.ShuntOrigin = Reverse(t);
        t.MidTurned = false;
        t.PlanIndex = 0;
        t.Dwelling = false;
        t.Info.TrainNumber = number;
        t.Info.Stops = StopInfos(t.Plan);
        t.PlanVersion = null; // 時刻表にない駅の臨時停車を足し直す
        t.Info.LastCenter = null;
        // 引上線で折り返す: 折り返し作業の時間がたつまで、ここに止める（入換の進路の要求も RouteEngine がそれまで待つ）
        if (!inPlace && dir != wasDir && _clock.Now is { } stoppedAt && _rail.Stations.TryGetValue(here.StationId, out var hst))
        {
            var dep = t.Plan.Count > 0 ? DiaTime.TimeOfDay(nd.Stops[Math.Max(0, i)].Dep) : null;
            t.SidingHoldSeconds = SidingTurnbackSeconds(arrived, hst, dep, t.ShuntOrigin, t.Plan.FirstOrDefault()?.Track);
            t.Info.TurnbackWorkUntil = TimeSpan.FromSeconds((stoppedAt.TotalSeconds + t.SidingHoldSeconds) % DiaTime.Day);
        }
        if (stabled)
        {
            t.Status = $"{here.Name} の留置線に入りました（{old} → {number}）。番線への入換待ち";
            _log.Note($"にぎやかし: {old} は {here.Name} の留置線に入って {number} になりました");
            return;
        }
        if (inPlace)
        {
            t.Status = $"{here.Name} {here.Track}番線で列番変更（{old} → {number}）。入換待ち";
            _log.Note($"にぎやかし: {old} は {here.Name} {here.Track}番線で列番を変えて {number} になりました");
            return;
        }
        t.Status = $"引上線で折り返し（{old} → {number}）。番線への入換待ち";
        _log.Note($"にぎやかし: {old} は {here.Name} の引上線で折り返して {number} になりました");
    }

    /// <summary>列番を変えなかった・出さなかったことを一度だけ記録するため（列車ID・列番）。</summary>
    private readonly HashSet<(string Id, string Number)> _placeRefused = new();

    /// <summary>道筋の先（まだ通っていない所）に、その駅の入換（引上げ）の進路（TrackRoutes.json の shuntOut）が入っているか。</summary>
    private bool ShuntOutAhead(Train t, string stationId)
    {
        if (!_rail.Stations.TryGetValue(stationId, out var st)) return false;
        var keys = st.Routes[t.Dir].ShuntOuts.SelectMany(o => o.Routes).Select(r => (r.Interlock, r.Name)).ToHashSet();
        return t.Path.Any(s => s.End > t.Head && s.Route is { } r && keys.Contains((r.Interlock, r.Name)));
    }

    /// <summary>
    /// その向きの列車が使う番線か（着く・出る・入換で入る・入換で出る番線）。
    /// 上りしか使わない番線に下りの列車を出したり、そこで下りの列番に変えたりしないため（新野崎1番線に下りの 1865 が出た）。
    /// </summary>
    private static bool TrackFitsDir(StationDef st, Dir dir, int track)
    {
        var r = st.Routes[dir];
        // 入換は、番線の回路で書いたもの（大道寺5番線の上りの入換は「TH65_5T から」）も数える。数えないと、5番線で 1653 が上りの 2152 に変われない
        var circuit = st.TrackCircuit.GetValueOrDefault(track);
        return r.Depart.ContainsKey(track) || r.Arrive.ContainsKey(track)
               || r.Shunts.Any(s => s.From == track || s.To == track || circuit != null && s.FromCircuit == circuit)
               || r.ShuntOuts.Any(o => o.From == track);
    }

    /// <summary>軌道回路がその駅の番線の回路で、その番線がその向きの列車の使わない番線なら、その理由。番線でない回路（引上線の分岐など）は null。</summary>
    private static string? WrongTrack(StationDef st, Dir dir, string circuit)
    {
        var tracks = st.TrackCircuit.Where(kv => kv.Value == circuit).Select(kv => kv.Key).ToList();
        return tracks.Count > 0 && !tracks.Any(k => TrackFitsDir(st, dir, k)) ? $"{st.Name} {tracks[0]}番線は{dir.Label()}の列車が使わない番線" : null;
    }

    /// <summary>道筋の次の区間が、始発の駅の、駅扱いで番線を移る入換（TrackRoutes.json の shunt の manual）の進路か。</summary>
    private bool PlatformShuntAhead(Train t) =>
        t.Path.FirstOrDefault(s => s.Start > t.Head)?.Route is { } next && t.Plan.Count > 0 && _rail.Stations.TryGetValue(t.Plan[0].StationId, out var st)
        && st.Routes.Values.SelectMany(r => r.Shunts).Any(s => s.Manual && s.Routes.Contains(next));

    /// <summary>
    /// 番線を移る入換を終えて止まった: 列番はそのままで向きを変え、出発できる番線への入換を待つ（引上線で折り返したあとと同じ）。
    /// 着いた駅の扱いにすると、次の停車駅（館浜）に着いたと取り違えて、そこで列番が変わる。
    /// </summary>
    private void PlatformShuntDone(Train t)
    {
        (t.Shunting, t.PlatformShunt, t.FromShunt, t.ShuntMoved, t.MidTurned, t.PlanIndex) = (false, false, true, false, false, 0);
        t.PlatformShifted = true;
        t.DepartureAsked = false;
        // 通った入換の進路は、進路の判断が送らなくなるまで受け取り直さない（向きを変えたあとに入り直すと、解けずに残る）
        foreach (var key in t.Info.GameRoutes) t.PassedRoutes.Add(key);
        t.ShuntOrigin = Reverse(t);
        t.Status = $"{t.Plan[0].Name} で番線を移りました。出発する番線への入換待ち";
        _log.Note($"にぎやかし: {t.Number} は {t.Plan[0].Name} で番線を移りました（{t.ShuntOrigin}）");
    }

    /// <summary>今いる軌道回路から、反対向きに道筋を作り直す（列番・停車駅はそのまま）。その軌道回路を返す。</summary>
    private string Reverse(Train t)
    {
        var circuit = t.Path.SelectMany(s => s.Circuits).LastOrDefault(c => c.Start < t.Head)?.Name ?? t.Info.TrackCircuits.LastOrDefault() ?? "";
        var len = Math.Max(LengthOf(circuit), t.Length + 10);
        t.Path.Clear();
        t.Path.Add(new Seg(null, null, 0, len, [new SegCircuit(circuit, 0, len)]));
        t.Head = len;
        t.StartHead = t.Head;
        t.Speed = 0;
        t.Blocked = true;
        t.EndSignal = null;
        t.Info.GameRoutes.Clear();
        t.Info.LastCenter = null;
        return circuit;
    }

    /// <summary>
    /// 留置線から番線への入換の途中（大道寺 5番線 → X線 → 2番線 の X線）で止まったら、向きを変える。
    /// 番線への2つ目の進路は、自動進路構成が開ける（開いたら、その進路で番線に入る）。
    /// </summary>
    private bool MidShuntReverse(Train t, PlanStop p)
    {
        if (t.MidTurned || t.ShuntOrigin is not { } origin || t.PathEnd - t.Head > SignalMargin + 3) return false;
        if (!_rail.Stations.TryGetValue(p.StationId, out var st)) return false;
        var here = t.Path.SelectMany(s => s.Circuits).LastOrDefault(c => c.Start < t.Head)?.Name;
        if (here == null) return false;
        var via = st.Routes[t.Dir].Shunts.Where(s => s.ThenRoutes.Count > 0 && s.FromCircuit == origin && s.Routes.LastOrDefault()?.Circuits.LastOrDefault() == here).ToList();
        if (via.Count == 0) return false;
        // 向きを変える前に、2つ目の進路がもう開いていることがある（止まった直後に進路の判断が開ける）。消すと、進路の判断は
        // ゲームから消えた進路を使い終わりとして、二度と開けない
        var then = via.SelectMany(s => s.ThenRoutes).Select(r => (r.Interlock, r.Name)).ToHashSet();
        var opened = t.Info.GameRoutes.Where(then.Contains).ToList();
        Reverse(t);
        t.Info.GameRoutes.UnionWith(opened);
        t.MidTurned = true;
        t.ShuntMoved = false;
        t.Status = $"{st.Name} の入換の途中で向きを変えました。番線への入換待ち";
        return true;
    }

    /// <summary>
    /// 引上線などから番線への入換が、出発と反対向きだったとき（大道寺の X線 → 1番線。X線は出発していく側の本線にある）、
    /// 番線に入って止まったら向きを変え、出発の停止位置にいることにする。道筋は番線の回路から作り直す（<see cref="TurnBack"/> と同じ）。
    /// 出発信号機が道筋の先にあれば（入換と出発が同じ向き。大道寺の Y線 → 番線）、何もしない。
    /// </summary>
    /// <summary>
    /// 今いる番線から出る出発の進路が、ここまで来た道筋の回路を通るか（＝入換と反対向きに出る。番線で向きを変える必要がある）。
    /// 江ノ原信号場の 13番線 → 12番線（13RB）のあと 4L で出るときなど。
    /// </summary>
    private bool DepartGoesBack(Train t, PlanStop p)
    {
        if (!_rail.Stations.TryGetValue(p.StationId, out var st)) return false;
        var here = t.Path.SelectMany(s => s.Circuits).LastOrDefault(c => c.Start < t.Head)?.Name;
        if (here == null || st.TrackCircuit.FirstOrDefault(kv => kv.Value == here) is not { Value: not null } hit) return false;
        if (!st.Routes[t.Dir].Depart.TryGetValue(hit.Key, out var depart)) return false;
        var came = t.Path.SelectMany(s => s.Circuits).Select(c => c.Name).Where(c => c != here).ToHashSet();
        return depart.SelectMany(r => r.Circuits).Any(came.Contains);
    }

    private bool ReverseInPlatform(Train t, PlanStop p, DateTime utcNow)
    {
        if (!_rail.Stations.TryGetValue(p.StationId, out var st) || t.PathEnd - t.Head > SignalMargin + 3) return false;
        var here = t.Path.SelectMany(s => s.Circuits).LastOrDefault(c => c.Start < t.Head)?.Name;
        if (here == null || st.TrackCircuit.FirstOrDefault(kv => kv.Value == here) is not { Value: not null } hit) return false;
        var track = hit.Key;
        if (StopOf(p.Name, t.Dir, track) is { } spec && StopBoundary(t, p, spec, TrackOf(t, p).Platform) != null) return false;

        var before = ((FindStop(p.Name, t.Dir, track) ?? FindStop(st.Name, t.Dir, track))?.Before ?? 20)
                     + MarkerOffset(t, p.Name, t.Dir, track, t.Plan.Count > 0 && t.Plan[^1].StationId == p.StationId);
        var len = Math.Max(LengthOf(here), t.Length + before + 10);
        t.Path.Clear();
        t.Path.Add(new Seg(null, null, 0, len, [new SegCircuit(here, 0, len)]));
        t.Head = len - before;
        t.StartHead = t.Head;
        t.Plan[0] = p with { Track = track };
        t.StartTrack = track;
        t.PlanIndex = 0;
        t.DwellIndex = 0;
        t.Dwelling = true;
        t.ArrivedUtc = utcNow;
        t.ArrivedGame = _clock.Now;
        t.DepartureAsked = false;
        t.Blocked = true;
        t.EndSignal = null;
        t.FromShunt = false;
        t.Info.LastCenter = null;
        t.Status = $"{st.Name} {track}番線で向きを変えました（入換を終えて出発待ち）";
        return true;
    }

    /// <summary>
    /// 終着で、ダイヤの「折返」の列車に変わる。列番・向き・停車駅を入れ替え、道筋は今の番線の軌道回路から作り直す
    /// （停止位置は、反対向きの出発信号機の手前）。進路は、列番が変わったので RouteEngine が新しい列車として作る。
    /// </summary>
    private bool TurnBack(Train t, DateTime utcNow)
    {
        var here = t.Plan[t.DwellIndex];
        // 途中折返し・直接折返の指定があれば、その駅でだけ折り返す。打ち切りの駅で、そこでの折返しの指定がなければ、ここで終わり
        var turnAt = _rail.Turns.DirectOf(t.Dia.Number)?.Station;
        if (t.CutStation == here.StationId ? turnAt != here.StationId : turnAt != null && turnAt != here.StationId) return false;
        if (_rail.Turns.TurnOf(t.Dia) is not { Kind: "折返", Number: { Length: > 0 } number } || _rail.DiaOf(number) is not { } nd) return false;
        if (IsUserTrain(number)) { HandOver(t, number); return false; }
        if (_routes.DirOfTrain(number) is not { } dir || !_rail.Stations.TryGetValue(here.StationId, out var st)) return false;
        var i = nd.Stops.FindIndex(s => s.StationId == here.StationId);
        // 増結車に変わる（特発臨の 臨回1186 → 連1185C。連の列車は、この駅だけの列車）: 着いた番線でそのまま列番を変え、連結を待つ
        if (i == 0 && nd.Stops.Count == 1 && number.StartsWith("連"))
        {
            if (st.TrackCircuit.Where(kv => t.Info.TrackCircuits.Contains(kv.Value)).Select(kv => (int?)kv.Key).FirstOrDefault() is not { } ct
                || !st.TrackCircuit.TryGetValue(ct, out var cc)) return false;
            var was = t.Number;
            Become(t, number, nd, dir, st, ct, cc, 0, null, utcNow);
            t.Status = $"{st.Name} {ct}番線で増結車に変わりました（{was} → {number}）";
            _log.Note($"にぎやかし: {was} は {st.Name} {ct}番線で {number} になりました（連結を待ちます）");
            return true;
        }
        // 番線から入換で出る特発臨（駒野 1番線 → 5番線 など）に折り返す
        if (i >= 0 && Rinji?.ShuntStartOf(number) is { } sc)
        {
            if (!t.Info.TrackCircuits.Contains(sc)) return false;
            var from = t.Number;
            BecomeForShunt(t, number, nd, dir, st, sc, i);
            t.Status = $"{st.Name} で {number} になりました。入換待ち";
            _log.Note($"にぎやかし: {from} は {st.Name} で {number} になりました（入換）");
            return true;
        }
        if (i < 0 || i == nd.Stops.Count - 1 && !nd.ShuntsOut) return false;
        // 番線は、いまいる番線の回路から（直接折返などで、ダイヤと違う番線に着いていることがある。大道寺は 2番線の代わりに 3番線）。
        // 回路から分からなければダイヤの番線
        var dt = here.Track is { } ht && st.TrackCircuit.ContainsKey(ht) ? ht : (int?)null;
        var track = dt is { } d0 && t.Info.TrackCircuits.Contains(st.TrackCircuit[d0]) ? d0
            : st.TrackCircuit.Where(kv => t.Info.TrackCircuits.Contains(kv.Value)).Select(kv => (int?)kv.Key).FirstOrDefault() ?? dt ?? -1;
        if (!st.TrackCircuit.TryGetValue(track, out var platform)) return false;
        if (nd.ShuntsOut && nd.Stops[i].Track != track) return false; // 決めた番線からしか入換できない
        if (!TrackFitsDir(st, dir, track))
        {
            if (_placeRefused.Add((t.Id, number))) _log.Note($"にぎやかし: {t.Number} は {st.Name} {track}番線で {number} に折り返しません（{dir.Label()}の列車が使わない番線）");
            return false;
        }

        var old = t.Number;
        Become(t, number, nd, dir, st, track, platform, i, DiaTime.TimeOfDay(_rail.Turns.TurnOf(t.Dia)?.Time), utcNow);
        t.Status = $"{st.Name} {track}番線で折り返し（{old} → {number}）";
        _log.Note($"にぎやかし: {old} は {st.Name} で折り返して {number} になりました");
        return true;
    }

    /// <summary>
    /// 特発臨（<see cref="TokuhatsuRinji"/>）: 元の列車が、特発臨の発駅の番線に止まったら、特発臨の列番に変わる。
    /// 向き・停車駅を入れ替え、道筋は今の番線の軌道回路から作り直す（<see cref="TurnBack"/> と同じ）。途中駅でも、終点でなくても変わる。
    /// </summary>
    private bool ToRinji(Train t, DateTime utcNow)
    {
        if (Rinji is not { } rinji || rinji.PendingFor(t.Number) is not { } r || _rail.DiaOf(r.Number) is not { } nd) return false;
        if (!_rail.Stations.TryGetValue(r.StationId, out var st)) return false;
        // 引上げ線・番線から、入換で出る
        if (rinji.ShuntStartOf(r.Number) is { } origin)
        {
            if (!t.Info.TrackCircuits.Contains(origin) || _routes.DirOfTrain(r.Number) is not { } sdir) return false;
            var si = nd.Stops.FindIndex(s => s.StationId == r.StationId);
            if (si < 0) return false;
            var was = t.Number;
            BecomeForShunt(t, r.Number, nd, sdir, st, origin, si);
            rinji.MarkStarted(r.Number);
            t.Status = $"{st.Name} で特発臨に変わりました（{was} → {r.Number}）。入換待ち";
            _log.Note($"にぎやかし: {was} は {st.Name} で特発臨 {r.Number} になりました（入換）");
            return true;
        }
        // 発駅の番線（決めた番線にいなければ、止まった番線。決めた番線に入れなかったときも、着いた所で変わる）
        var track = r.Track is { } rt && st.TrackCircuit.TryGetValue(rt, out var rc) && t.Info.TrackCircuits.Contains(rc) ? rt
            : st.TrackCircuit.Where(kv => t.Info.TrackCircuits.Contains(kv.Value)).Select(kv => (int?)kv.Key).FirstOrDefault() ?? -1;
        if (!st.TrackCircuit.TryGetValue(track, out var platform) || !t.Info.TrackCircuits.Contains(platform)) return false; // まだ発駅の番線に着いていない
        if (nd.ShuntsOut && track != r.Track) return false; // 決めた番線からしか入換できない
        if (_routes.DirOfTrain(r.Number) is not { } dir) return false;
        var i = nd.Stops.FindIndex(s => s.StationId == r.StationId);
        if (i < 0 || i == nd.Stops.Count - 1 && !nd.ShuntsOut) return false;

        var old = t.Number;
        t.Shunting = false;
        t.FromShunt = false;
        t.Info.TurnbackWorkUntil = null;
        (t.PlatformShunt, t.PlatformShifted) = (false, false);
        t.CoupleStage = 0;
        // 終着・線区の外へ出る列車として「終わり」の印が付いていたら外す（残すと、特発臨に変わったあと、しばらくして消してしまう）
        t.FinishedUtc = null;
        t.ExitUtc = null;
        Become(t, r.Number, nd, dir, st, track, platform, i, null, utcNow);
        rinji.MarkStarted(r.Number, track);
        t.Status = $"{st.Name} {track}番線で特発臨に変わりました（{old} → {r.Number}）";
        _log.Note($"にぎやかし: {old} は {st.Name} {track}番線で特発臨 {r.Number} になりました");
        return true;
    }

    /// <summary>
    /// 駅の番線で、別の列番（折り返しの列車・特発臨）に変わる。列番・向き・停車駅を入れ替え、道筋は番線の軌道回路から作り直す
    /// （停止位置は、新しい向きの出発信号機の手前）。i は新しい列番の時刻表で、この駅の位置。
    /// </summary>
    private void Become(Train t, string number, DiaTrain nd, Dir dir, StationDef st, int track, string platform, int i, TimeSpan? depFallback, DateTime utcNow)
    {
        NoteSpawned(number);
        // 向きが変わる（折り返し）なら、着いてからしばらく止める。着いた時刻と種別は変わる前の列車のもの
        if (dir != t.Dir)
            (t.TurnHoldSeconds, t.ArrivedGame) = (TurnbackSeconds(t.Dia, st.Id, DiaTime.TimeOfDay(nd.Stops[i].Dep) ?? depFallback), t.ArrivedGame ?? _clock.Now);
        t.Number = number;
        t.Dia = nd;
        // 前の列番の打ち切り（特発臨の元の列車は発駅で打ち切り）の印は外す。残すと、打ち切りが外れたときに、前の列番の打ち切った先の駅を
        // 新しい列番の停車駅のあとに足し戻してしまう（浜園で特発臨 9684C（新野崎行）に変わった 1684C が、新野崎で折り返さず江ノ原へ向かった）
        (t.CutStation, t.CutRest, t.CutWasStop) = (null, null, false);
        t.Dir = dir;
        t.Shown = null;
        t.StartStation = st.Name;
        t.StartTrack = track;
        t.AskShunt = false;
        t.Plan.Clear();
        var first = nd.Stops[i];
        t.Plan.Add(new PlanStop(first.Name, st.Id, true, track, null, DiaTime.TimeOfDay(first.Dep) ?? depFallback));
        foreach (var s in nd.Stops.Skip(i + 1))
        {
            if (s.StationId == null || !InArea(s.StationId)) continue;
            t.Plan.Add(PlanOf(nd, s));
        }

        var before = ((FindStop(first.Name, dir, track) ?? FindStop(st.Name, dir, track))?.Before ?? 20)
                     + MarkerOffset(t, first.Name, dir, track, t.Plan.Count <= 1);
        var len = Math.Max(LengthOf(platform), t.Length + before + 10);
        t.Path.Clear();
        t.Path.Add(new Seg(null, null, 0, len, [new SegCircuit(platform, 0, len)]));
        t.Head = len - before;
        t.StartHead = t.Head;
        t.Speed = 0;
        t.PlanIndex = 0;
        t.DwellIndex = 0;
        t.Dwelling = true;
        t.ArrivedUtc = utcNow;
        t.DepartureAsked = false;
        t.Blocked = true;
        t.EndSignal = null;
        t.Info.TrainNumber = number;
        t.Info.GameRoutes.Clear();
        t.Info.Stops = StopInfos(t.Plan);
        t.PlanVersion = null; // 時刻表にない駅の臨時停車を足し直す
        t.Info.LastCenter = null;
    }

    /// <summary>ゲームの線区（進路を扱う駅のいちばん端からいちばん端まで）の中の駅か。</summary>
    private bool InArea(string stationId)
    {
        var zone = _rail.Line.ZoneOfStation(stationId);
        if (zone < 0) return false;
        var zones = _rail.ControlStations.Select(st => _rail.Line.ZoneOfStation(st.Id)).Where(z => z >= 0).ToList();
        return zones.Count > 0 && zone >= zones.Min() && zone <= zones.Max();
    }

    private void ChainNext(Train t)
    {
        var here = t.Plan[t.DwellIndex];
        if (t.CutStation == here.StationId) return;
        if (t.Dia.Next is not { } nx || nx.StationId != here.StationId || _rail.DiaOf(nx.Number) is not { } nd) return;
        if (IsUserTrain(nx.Number)) { HandOver(t, nx.Number); return; }
        var i = nd.Stops.FindIndex(s => s.StationId == here.StationId);
        if (i < 0 || i == nd.Stops.Count - 1) return;
        var first = nd.Stops[i];
        t.Plan[t.DwellIndex] = here with { Dep = DiaTime.TimeOfDay(first.Dep) ?? here.Dep };
        foreach (var s in nd.Stops.Skip(i + 1))
        {
            if (s.StationId == null || !InArea(s.StationId)) continue;
            t.Plan.Add(PlanOf(nd, s));
        }

        t.Dia = nd;
        NoteSpawned(nd.Number);
        t.Info.Stops = StopInfos(t.Plan);
        t.PlanVersion = null; // 時刻表にない駅の臨時停車を足し直す
        t.Shown = $"{t.Number} → {nd.Number}";
    }

    /// <summary>道筋の先へ、進める信号機の先を足していく（R・進路なしの信号機で止める）。</summary>
    private void Extend(Train t)
    {
        if (!t.Received) return; // 信号をまだ受け取っていない

        // 先に延ばした道筋のうち、まだ入っていない区間の信号機が R になった・進路が消えたら、そこで縮める
        for (var i = 1; i < t.Path.Count; i++)
        {
            var s = t.Path[i];
            if (s.Start <= t.Head + 1) continue;
            var red = s.Signal != null && t.RedSignals.Contains(s.Signal);
            var gone = s.Route is { } r && !t.Info.GameRoutes.Contains((r.Interlock, r.Name));
            if (!red && !gone) continue;
            t.Path.RemoveRange(i, t.Path.Count - i);
            break;
        }

        for (var guard = 0; guard < 20; guard++)
        {
            var last = t.Path[^1];
            var lastCircuit = last.Circuits[^1].Name;
            var candidates = NextSignals(t, last);
            t.EndSignal = candidates.FirstOrDefault();
            t.Blocked = candidates.Count > 0;
            // 道筋が十分先まであれば、それ以上は延ばさない
            if (last.End - t.Head > 3000) return;
            if (candidates.Count == 0)
            {
                // 信号機のつながりに出てこない進路（入換信号機など）: 開いている自分の進路で、今の軌道回路につながるもの
                if (OpenRouteFrom(t, last) is { } os) { t.Path.Add(os); if (t.FromShunt) t.ShuntMoved = true; continue; }
                return; // 線路の終わり
            }

            Seg? seg = null;
            foreach (var name in candidates)
            {
                if (t.RedSignals.Contains(name)) continue;
                if (_routesBySignal.TryGetValue(name, out var defs))
                {
                    // 駅の信号機: 開いている自分の進路
                    var open = defs.FirstOrDefault(d => t.Info.GameRoutes.Contains((d.Interlock, d.Name)) && d.Circuits.Count > 0 && Adjacent(lastCircuit, d.Circuits));
                    open ??= defs.FirstOrDefault(d => t.Info.GameRoutes.Contains((d.Interlock, d.Name)) && d.Circuits.Count > 0);
                    if (open == null) continue;
                    // 進路の回路が、もう道筋に入っている（新野崎の入換25LD は 22L の先の 5LT まで。22L の回路は 5LT だけ）なら、
                    // 長さ 0 の区間にして、その信号機を過ぎたことにする（その先へ道筋を延ばせるように）
                    var path = RoutePath(open, lastCircuit);
                    // 今いる回路から続かない進路（信号機は同じでも別の所から出る進路。盤で開けた進路はどの列車にも写る）は使わない。
                    // 使うと、在線がその進路の回路へ飛ぶ（大道寺5番線の 1653 が、盤で開けた 27L の 11LT へ飛んだ）
                    if (!Continues(t, lastCircuit, open, path)) continue;
                    seg = path.Count > 0 ? MakeSeg(name, open, path, last.End)
                        : new Seg(name, open, last.End, last.End, [new SegCircuit(lastCircuit, last.End, last.End)]);
                }
                else if (_rail.Signals.TryGetValue(name, out var sig) && sig.Protects.Count > 0 && Order(sig.Protects, lastCircuit) is { Count: > 0 } protects)
                {
                    seg = MakeSeg(name, null, protects, last.End);
                }

                if (seg != null) break;
            }

            seg ??= OpenRouteFrom(t, last, candidates);
            if (seg == null)
            {
                // 止める信号機: 自分の進路の信号機（並んで建つものから）を選ぶ
                t.EndSignal = candidates.FirstOrDefault(c => _routesBySignal.TryGetValue(c, out var ds) && ds.Any(d => Adjacent(lastCircuit, d.Circuits))) ?? candidates[0];
                return;
            }

            t.Path.Add(seg);
            t.Blocked = false;
            if (t.FromShunt) t.ShuntMoved = true;
        }
    }

    /// <summary>開いている自分の進路のうち、道筋の最後の軌道回路につながっていて、まだ道筋にないもの（入換など）。R の信号機のものは除く。</summary>
    // ahead: 道筋の先に建つ信号機（信号機のつながりから）。出発・場内信号機の進路は、この中の信号機のものだけ使う。
    // 前の信号機が赤で進めないときに、隣から始まる別の信号機の進路を拾って赤を越えないように（新野崎の 4番線の列車が、
    // 3L が赤なのに、盤で開けた 2L（3番線から出る。回路は同じ 31T・TST）に入って出ていった）
    private Seg? OpenRouteFrom(Train t, Seg last, IReadOnlyCollection<string>? ahead = null)
    {
        var lastCircuit = last.Circuits[^1].Name;
        if (!_adj.TryGetValue(lastCircuit, out var near)) return null;
        var inPath = t.Path.SelectMany(s => s.Circuits).Select(c => c.Name).ToHashSet();
        foreach (var key in t.Info.GameRoutes)
        {
            if (!_rail.Routes.TryGetValue(key, out var d) || d.Circuits.Count == 0 || t.RedSignals.Contains(d.Signal)) continue;
            // 先の信号機にない出発・場内の進路は、今いる回路を接近の区間に持つ（ここから出る）ものだけ。
            // 江ノ原の 13番線は、信号機のつながりでは入換11R の次が入換13R だけで、出発2R が出てこない。2R の接近の区間は 13T
            if (ahead is { Count: > 0 } && d.Kind is "出発信号機" or "場内信号機" && !ahead.Contains(d.Signal) && !d.Approach.Contains(lastCircuit)) continue;
            if (t.Path.Any(s => s.Route == d) || d.Circuits.Any(inPath.Contains)) continue;
            if (!near.Contains(d.Circuits[0]) || !EntersFrom(d, lastCircuit)) continue;
            if (RoutePath(d, lastCircuit) is not { Count: > 0 } path || !Continues(t, lastCircuit, d, path)) continue;
            return MakeSeg(d.Signal, d, path, last.End);
        }

        return null;
    }

    /// <summary>
    /// from が、進路の始まりの側の回路か。進路の回路は始まりから順に書いてあり、接近の区間は始まりの側にだけある。
    /// 終わりの側からは入らない（大道寺の4番線で 6L を待つ 1199C が、盤で開けた 13LD に着点の 44T から入って戻った）。
    /// 1回路の進路は両側が最初の回路の隣なので、接近の区間で見分ける。接近の区間が書かれていない進路は見分けられないので、入れるとみなす
    /// </summary>
    private static bool EntersFrom(RouteDef route, string from) => route.Approach.Count == 0 || route.Approach.Contains(from);

    /// <summary>道筋に足す進路の回路が、今の最後の回路の隣から始まっているか（足す回路がなければ続いているとみなす）。続かなければ一度だけ記録する。</summary>
    private bool Continues(Train t, string from, RouteDef route, List<string> path)
    {
        if (path.Count == 0) return true;
        if (_adj.TryGetValue(from, out var near) && near.Contains(path[0]))
        {
            // 隣につながっていても、別の番線から出る進路なら使わない。同じ回路から始まる進路がいくつかあり、今いる回路を接近の区間に持つ
            // 別の進路があれば、それが自分の進路（新野崎の 2L は 3番線、3L は 4番線から出る。回路はどちらも 31T・TST。
            // 盤で 2L を開けたら、4番線の列車が 2L を自分の出発進路と取って出た。軌道回路のつながりだけでは転てつ器の向きが分からない）
            if (route.Approach.Count == 0 || route.Approach.Contains(from) || !_otherFromHere(route, from)) return true;
            if (_jumpRefused.Add((t.Id, route.Interlock, route.Name)))
                _log.Note($"にぎやかし: {t.Number} は {route.Name}（{route.Interlock}）に入りません（{from} から出る進路ではない）");
            return false;
        }
        if (_jumpRefused.Add((t.Id, route.Interlock, route.Name)))
            _log.Note($"にぎやかし: {t.Number} は {route.Name}（{route.Interlock}）に入りません（{from} から続いていない。{string.Join(" ", path)}）");
        return false;
    }

    /// <summary>同じ連動装置で、route と同じ回路から始まり、from を接近の区間に持つ別の進路があるか（あれば route は from から出る進路ではない）。</summary>
    private bool _otherFromHere(RouteDef route, string from) =>
        _rail.Routes.Values.Any(d => d != route && d.Interlock == route.Interlock && d.Circuits.Count > 0 && route.Circuits.Count > 0
            && d.Circuits[0] == route.Circuits[0] && d.Approach.Contains(from));

    /// <summary>続かない進路を使わなかったことを一度だけ記録するため（列車ID・連動装置・進路）。</summary>
    private readonly HashSet<(string Id, string Interlock, string Route)> _jumpRefused = new();

    private Seg MakeSeg(string signal, RouteDef? route, List<string> circuits, double start)
    {
        // 長さ: 次の信号機までの距離（走ったときの記録）。なければ軌道回路の長さの合計
        var weights = circuits.Select(LengthOf).ToList();
        var total = weights.Sum();
        var probe = new Seg(signal, route, start, start + total, circuits.Select(c => new SegCircuit(c, 0, 0)).ToList());
        var nextSig = NextSignals(null, probe).FirstOrDefault();
        if (nextSig != null && Distance(signal, nextSig) is { } d && d > 5) total = d;
        var scale = total / Math.Max(1, weights.Sum());
        var list = new List<SegCircuit>();
        var x = start;
        for (var i = 0; i < circuits.Count; i++)
        {
            var len = weights[i] * scale;
            list.Add(new SegCircuit(circuits[i], x, x + len));
            x += len;
        }

        return new Seg(signal, route, start, start + total, list);
    }

    /// <summary>道筋の最後の区間の先にある信号機（並んで建つものは全部）。</summary>
    private List<string> NextSignals(Train? t, Seg last)
    {
        if (last.Circuits.Count == 0) return new List<string>();
        var lastCircuit = last.Circuits[^1].Name;
        IEnumerable<string> raw;
        if (last.Signal != null && _rail.Signals.TryGetValue(last.Signal, out var sig)) raw = sig.Next;
        else if (t != null && last.Signal == null)
        {
            // 出した番線から: その番線の出発の進路の信号機
            var st = _rail.Stations.Values.FirstOrDefault(s => s.Name == t.StartStation);
            raw = st != null && st.Routes[t.Dir].Depart.TryGetValue(t.StartTrack, out var deps) ? deps.Take(1).Select(d => d.Signal) : [];
        }
        else raw = [];

        var list = raw.Where(n => n.Length > 0).Distinct().ToList();
        // 進路が何本もある信号機の「次」は、行き先の番線ごとの出発が並ぶ。今の区間の最後の軌道回路につながるものだけにする
        var near = list.Where(n => FirstCircuits(n).Any(c => c == lastCircuit || (_adj.TryGetValue(lastCircuit, out var a) && a.Contains(c)))).ToList();
        return near.Count > 0 ? near : list;
    }

    private IEnumerable<string> FirstCircuits(string signal)
    {
        if (_routesBySignal.TryGetValue(signal, out var defs)) return defs.Where(d => d.Circuits.Count > 0).Select(d => d.Circuits[0]);
        return _rail.Signals.TryGetValue(signal, out var s) ? s.Protects : [];
    }

    private bool Adjacent(string from, IReadOnlyList<string> circuits) =>
        circuits.Count > 0 && (circuits.Contains(from) || (_adj.TryGetValue(from, out var a) && circuits.Any(a.Contains)));

    /// <summary>軌道回路を、from につながる順に並べる（つながりが分からなければ、書いてある順）。</summary>
    /// <summary>
    /// 進路の軌道回路のうち、列車が実際に通るものを、通る順に。入る所（from につながる回路）から出る所までを、回路のつながりでたどる。
    /// 出る所は、行き先が番線ならその番線の回路、そうでなければ次の信号機の回路につながる回路。
    /// 進路のデータには、列車が通らない回路が入っていることがある（水越の 12R・12L の 21ロT）。
    /// それも在線にすると、その回路を守る信号機（水越の 13L）が停止になり、ほかの列車が動けなくなる。
    /// たどれなければ、全部をつながる順に並べる（<see cref="Order"/>）。
    /// </summary>
    private List<string> RoutePath(RouteDef def, string from)
    {
        var all = Joined(def.Circuits);
        var set = all.Where(c => c != from).ToHashSet();
        if (set.Count == 0) return new List<string>();
        bool Near(string a, string b) => _adj.TryGetValue(a, out var n) && n.Contains(b);

        // 出る所
        var targets = new HashSet<string>();
        var m = System.Text.RegularExpressions.Regex.Match(def.To, @"^(\d+)番線$");
        if (m.Success && _rail.Stations.TryGetValue(def.StationId, out var st) && st.TrackCircuit.TryGetValue(int.Parse(m.Groups[1].Value), out var tc) && set.Contains(tc))
            targets.Add(tc);
        else if (ToCircuit(def, set) is { } toCircuit)
            // 行き先が軌道回路（大道寺の 1RC は「42ﾛT」）: その回路まで。1RB と同じ信号機で、41T の先に 3R も 4R もあるので、
            // 次の信号機の手前の回路で探すと、近い 41T（3R の手前）で切れて、開いていない 3R で止まってしまう
            targets.Add(toCircuit);
        else if (_rail.Signals.TryGetValue(def.Signal, out var sig))
        {
            var after = sig.Next.SelectMany(FirstCircuits).Where(c => !set.Contains(c)).ToHashSet();
            foreach (var c in set)
                if (after.Any(a => Near(c, a))) targets.Add(c);
        }

        // 入る所から出る所まで（いちばん短い道）
        var starts = set.Where(c => Near(from, c)).ToList();
        if (targets.Count > 0 && starts.Count > 0)
        {
            var prev = new Dictionary<string, string?>();
            var q = new Queue<string>();
            foreach (var c in starts) { prev[c] = null; q.Enqueue(c); }
            while (q.Count > 0)
            {
                var c = q.Dequeue();
                if (targets.Contains(c))
                {
                    var path = new List<string>();
                    for (string? x = c; x != null; x = prev[x]) path.Add(x);
                    path.Reverse();
                    return path;
                }

                foreach (var n in set.Where(n => !prev.ContainsKey(n) && Near(c, n)))
                {
                    prev[n] = c;
                    q.Enqueue(n);
                }
            }
        }

        return Order(all, from);
    }

    /// <summary>
    /// 進路の軌道回路がつながっていないとき、両側に接する回路を間に足す。進路のデータには、列車が通るのに書かれていない回路がある
    /// （駒野の 1RD5・1RD6 の 43ロT）。足さないと、列車がその上にいても在線にならない。
    /// 足せる回路が1つに決まらなければ、書いてあるままにする。
    /// </summary>
    private List<string> Joined(IReadOnlyList<string> circuits)
    {
        var list = circuits.Distinct().ToList();
        while (list.Count > 0)
        {
            // 初めの回路からたどれる回路と、残り
            var reach = new HashSet<string> { list[0] };
            var q = new Queue<string>(reach);
            while (q.Count > 0)
                foreach (var n in _adj.GetValueOrDefault(q.Dequeue()) ?? [])
                    if (list.Contains(n) && reach.Add(n)) q.Enqueue(n);
            if (reach.Count == list.Count) break;
            var gaps = _adj.Where(kv => !list.Contains(kv.Key) && kv.Value.Overlaps(reach) && kv.Value.Any(c => list.Contains(c) && !reach.Contains(c)))
                .Select(kv => kv.Key).ToList();
            if (gaps.Count != 1) break;
            list.Insert(list.FindLastIndex(reach.Contains) + 1, gaps[0]);
        }

        return list;
    }

    /// <summary>進路の行き先が軌道回路の名前なら、その回路（データには半角の「ﾛ」もあるので、全角にそろえて比べる）。</summary>
    private static string? ToCircuit(RouteDef def, HashSet<string> set)
    {
        var to = def.To.Normalize(System.Text.NormalizationForm.FormKC);
        if (to.Length == 0) return null;
        return set.FirstOrDefault(c => c == to || c.EndsWith("_" + to, StringComparison.Ordinal));
    }

    private List<string> Order(IReadOnlyList<string> circuits, string from)
    {
        var rest = circuits.Where(c => c != from).Distinct().ToList();
        var result = new List<string>();
        var prev = from;
        while (rest.Count > 0)
        {
            var n = rest.FirstOrDefault(c => _adj.TryGetValue(prev, out var a) && a.Contains(c)) ?? rest[0];
            result.Add(n);
            rest.Remove(n);
            prev = n;
        }

        return result;
    }

    /// <summary>
    /// 次の停車駅の停止位置（道筋の上で分かれば）。
    /// ・番線ごとの表（AiTrains.json の stops）にあれば、その信号機からの距離
    /// ・表にない番線・駅は、とりあえず列車が軌道回路の中に収まる位置: 進路を扱う駅はその番線の軌道回路、
    ///   進路を扱わない駅はその駅の区間の軌道回路の、終わりの 5m 手前（最後尾が分岐などにはみ出さないように）
    /// </summary>
    private double? StopX(Train t, PlanStop p)
    {
        var st = _rail.Stations.TryGetValue(p.StationId, out var sd) ? sd : null;
        var (track, platform) = TrackOf(t, p);
        var spec = SpecOf(t, p, track);
        const double Margin = 5;
        if (spec != null && StopBoundary(t, p, spec, platform) is { } b)
        {
            // 連結: 番線に増結車がいれば、停B（停止位置目標のない駅は連結位置の4m手前）、そのあと連結位置（増結車の後ろ）
            if (CouplePartnerAt(t, p) != null && CouplePos(t, p) is { } cp)
                return t.CoupleStage >= 2 ? b - cp.Couple : b - cp.StopB;
            // 両数に合った停目（4両停目など）は、表の位置（6両停目）から手前
            var x = (spec.After is { } after ? b + after : b - spec.Before)
                    - MarkerOffset(t, p.Name, t.Dir, spec.Track, t.Plan.Count > 0 && t.Plan[^1].StationId == p.StationId);
            // 表の位置だと最後尾が番線の回路の手前（分岐の回路）に残るなら、番線の回路に収まるところまで前へ出す（番線の回路の終わりは越えない）。
            // 残したままだと、分岐を通るほかの進路（日野森で 2番線に着いた上りの最後尾が 22T に残り、3番線の下りの 4L が出られなかった）をふさぐ
            // 前へ出すのは、出発が停止でも止まれる所（信号機の手前）まで。越えると、出発が開くまで着いたことにならない（江ノ原信号場13番線の6両）
            if (platform != null && x < platform.End && x - t.Length < platform.Start + 0.5)
                x = Math.Max(x, Math.Min(platform.Start + t.Length + Margin, platform.End - SignalMargin));
            return x;
        }

        // 表にない: 軌道回路の中に収める。出発信号機が停止なら、その手前（止まれる所）を越えない
        // （越えると、信号機の手前で止まったまま着いたことにならない。赤山町の下り 1番線に着く 2351 が、3L の手前で止まり続けた）
        if (platform != null) return Math.Min(Math.Max(platform.Start + 1, platform.End - Margin), t.Blocked ? t.PathEnd - SignalMargin : double.MaxValue);
        if (st == null || !st.RouteControl)
        {
            var zone = _rail.Line.ZoneOfStation(p.StationId);
            var inZone = t.Path.SelectMany(s => s.Circuits).Where(c => c.End > t.Head - 1 && _rail.Line.ZoneOfCircuit(c.Name) == zone).ToList();
            // その駅の区間のうち、いちばん手前から続いている回路の終わり
            if (inZone.Count > 0)
            {
                var last = inZone[0];
                var all = t.Path.SelectMany(s => s.Circuits).ToList();
                for (var i = all.IndexOf(last) + 1; i < all.Count && _rail.Line.ZoneOfCircuit(all[i].Name) == zone; i++) last = all[i];
                // 道筋がまだ駅の区間の先まで延びていなければ（先の信号機が停止）、決めずに待つ（その手前では信号で止まる）
                var idx = all.IndexOf(last);
                if (idx < all.Count - 1 || !t.Blocked) return Math.Max(last.Start + 1, last.End - Margin);
            }
        }

        // 出発信号機の手前で止まっている（番線の回路が分からない）: 20m 手前
        if (t.Blocked && t.EndSignal is { } e && e.StartsWith(p.Name) && e.Contains("出発")) return t.PathEnd - 20;
        return null;
    }

    /// <summary>番線: 道筋に入っているその駅の番線の回路から（自動進路構成が番線を変えていれば、そちら）。なければダイヤの番線。</summary>
    private (int? Track, SegCircuit? Platform) TrackOf(Train t, PlanStop p)
    {
        if (_rail.Stations.TryGetValue(p.StationId, out var st))
            foreach (var c in t.Path.SelectMany(s => s.Circuits))
            {
                // 先頭がもう終わりまで来ている回路は除く（引上線で折り返した直後は、今いる引上線の回路も「番線の回路」なので）
                if (c.End <= t.Head + 1) continue;
                var k = st.TrackCircuit.FirstOrDefault(kv => kv.Value == c.Name);
                if (k.Value != null) return (k.Key, c);
            }

        return (p.Track, null);
    }

    /// <summary>停止位置の表の、その駅の行（進路を扱う駅は番線ごと）。表になければ null。</summary>
    private StopSpec? SpecOf(Train t, PlanStop p, int? track) =>
        _rail.Stations.TryGetValue(p.StationId, out var st) && st.RouteControl
            ? StopOf(p.Name, t.Dir, track ?? -1)
            : FindStop(p.Name, t.Dir, 0);

    /// <summary>連結: その駅の番線で止まって待っている増結車の列番（RouteEngine が見つけたもの）。いなければ null。</summary>
    private string? CouplePartnerAt(Train t, PlanStop p) =>
        _couplePartners.TryGetValue(t.Id, out var m) && m.TryGetValue(p.StationId, out var partner) ? partner : null;

    /// <summary>
    /// 連結位置と、その前に一旦止まる位置（信号機の手前 m）。AiTrains.json の stops に couple があればそれ（大道寺: 併B・停B の停止位置目標がある）。
    /// 書いていなければ（臨時増結の新野崎など。併A・併B の停止位置目標はなく、駅係員の停止位置合図に合わせて止まる）、
    /// その番線の停止位置から増結車の長さぶん手前を連結位置とし（大道寺の測った値と同じ考え方）、その 4m 手前で一旦止まる。停止位置の表がなければ null。
    /// Marker は、停止位置目標（停B）がある駅か
    /// </summary>
    private (double Couple, double StopB, bool Marker)? CouplePos(Train t, PlanStop p)
    {
        var spec = StopOf(p.Name, t.Dir, p.Track ?? -1);
        if (spec == null) return null;
        if (spec.CoupleBefore is { } cb) return (cb, spec.StopBBefore ?? cb, true);
        if (spec.After != null || CouplePartnerAt(t, p) is not { } partner) return null;
        var cars = _trains.Values.FirstOrDefault(x => x.Number == partner)?.Cars ?? CarsOf(partner);
        var c = spec.Before + cars * CarLength;
        return (c, c + 4, false);
    }

    /// <summary>
    /// 連結位置に着いた: 増結車（自動運転）を消し、両数を足す。先頭は増結車の先頭まで進める（連結位置は増結車の最後尾）。
    /// 増結車がユーザーの列車なら消せないので、両数だけ足す（ユーザーが運転を終えれば在線も消える）。
    /// </summary>
    private void CoupleWith(Train t, PlanStop p)
    {
        t.CoupleStage = 3;
        if (CouplePartnerAt(t, p) is not { } partner) return;
        var cars = CarsOf(partner);
        foreach (var pt in _trains.Values.Where(x => x.Number == partner).ToList())
        {
            cars = pt.Cars;
            _trains.Remove(pt.Id);
        }
        t.Cars += cars;
        t.Length = t.Cars * CarLength;
        t.Head = Math.Min(t.Head + cars * CarLength, t.PathEnd - 1);
        _log.Note($"にぎやかし: {t.Number} に {partner}（{cars}両）を連結しました（{p.Name}。{t.Cars}両）");
    }

    /// <summary>
    /// 解放: ダイヤに「解」＋この列番の列車があり、その最初の駅に着いたら、両数を減らし、切り離した車両を出す
    /// （出すのは周期の終わりに、自分のロックの外で）。
    /// </summary>
    private void SplitAt(Train t, PlanStop p)
    {
        if (_rail.DiaOf("解" + t.Number) is not { } child || child.Stops.FirstOrDefault(s => s.StationId != null) is not { } cs
            || cs.StationId != p.StationId || _trains.Values.Any(x => x.Number == child.Number) || _userTrains.Contains(child.Number)) return;
        var cars = CarsOf(child.Number);
        // 臨時列車で両数を決めた列車は、決めた両数から切り離した分を引く（運行番号の既定の両数で下を止めると、減らなくなる）
        t.Cars = t.Dia.Cars != null ? Math.Max(1, t.Cars - cars) : Math.Max(CarsOf(t.Number), t.Cars - cars);
        t.Length = t.Cars * CarLength;
        var split = (child.Number, cars, p.Name, cs.Track ?? p.Track ?? -1, t.Number);
        // 元の列車がこの駅から先へ進むなら、番線から出たあと、その跡地に出す（終わって折り返すなら、切り離した車両が先に出るので、すぐ）
        var goesOn = t.Plan.Skip(t.Plan.IndexOf(p) + 1).Any() || t.Dia.Stops.LastOrDefault()?.StationId != p.StationId;
        if (goesOn && _rail.Stations.TryGetValue(p.StationId, out var sd) && sd.TrackCircuit.TryGetValue(split.Item4, out var circuit))
            _splitsAfterLeave.Add((split, t.Id, circuit));
        else _pendingSplits.Add(split);
    }

    /// <summary>
    /// 停止位置の表の信号機の位置（道筋の上）。入換の進路には「次の信号機」がないので、番線への入換では、出発が開くまで出発信号機が
    /// 道筋に出てこない。出発信号機は番線の回路の終わりに建つ（開いたときも、番線の回路の終わりから道筋を延ばす）ので、番線の回路の終わりとする。
    /// こうしないと、出発が開いたときに停止位置が手前へ変わり、止まる直前なら行き過ぎて動けなくなる（新野崎4番線の4両）。
    /// 番線に入ってから向きを変えて出る入換（<see cref="ReverseInPlatform"/>）では、出発信号機は反対の端にあるので null。
    /// </summary>
    private double? StopBoundary(Train t, PlanStop p, StopSpec spec, SegCircuit? platform)
    {
        if (BoundaryOf(t, spec.Signal) is { } b) return b;
        if (platform == null || spec.After != null || !_rail.Stations.TryGetValue(p.StationId, out var st)) return null;
        if (!st.Routes[t.Dir].Depart.TryGetValue(spec.Track, out var depart) || !depart.Any(d => SamePlace(d.Signal, spec.Signal))) return null;
        return DepartPassesPath(t, platform.Name, depart) ? null : platform.End;
    }

    /// <summary>出発の進路が、番線 platform まで来た道筋の回路を通るか（＝入ってきた側へ出る）。</summary>
    private static bool DepartPassesPath(Train t, string platform, List<RouteDef> depart)
    {
        var came = t.Path.SelectMany(s => s.Circuits).Select(c => c.Name).TakeWhile(c => c != platform).ToHashSet();
        return depart.SelectMany(r => r.Circuits).Any(came.Contains);
    }

    /// <summary>番線への入換を終えて、その駅の出発する番線に止まっているか（最後尾まで番線に入っているか、停止位置まで来ている）。引上線・途中の線にいる間は false。</summary>
    private bool StoppedAfterShunt(Train t)
    {
        if (!t.FromShunt || !t.ShuntMoved || t.Speed > 0 || t.PlanIndex != 0 || t.Plan.Count == 0) return false;
        var p = t.Plan[0];
        if (!_rail.Stations.TryGetValue(p.StationId, out var st) || TrackOf(t, p) is not ({ } track, { } platform)) return false;
        if (!st.Routes[t.Dir].Depart.ContainsKey(track) || t.Head <= platform.Start) return false;
        return t.Head - t.Length >= platform.Start || StopX(t, p) is { } at && t.Head >= at - 0.5;
    }

    private double? BoundaryOf(Train t, string signal)
    {
        foreach (var s in t.Path)
            if (s.Signal == signal) return s.Start;
        if (t.EndSignal == signal || (t.Blocked && t.EndSignal != null && SamePlace(t.EndSignal, signal))) return t.PathEnd;
        // 並んで建つ信号機（同じ位置）
        foreach (var s in t.Path)
            if (s.Signal != null && SamePlace(s.Signal, signal)) return s.Start;
        return null;
    }

    private bool SamePlace(string a, string b) => a == b || (Distance(a, b) is { } d && Math.Abs(d) < 3) || (Distance(b, a) is { } e && Math.Abs(e) < 3);

    /// <summary>次の停車駅までの距離の見込み（最後に過ぎた信号機から、走ったときの記録で）。</summary>
    private double? EstimateDistance(Train t, PlanStop p)
    {
        var spec = FindStop(p.Name, t.Dir, p.Track ?? 0) ?? StopOf(p.Name, t.Dir);
        if (spec == null) return null;
        var passed = t.Path.LastOrDefault(s => s.Signal != null && s.Start <= t.Head);
        if (passed?.Signal is not { } from) return null;
        if (ChainDistance(from, spec.Signal) is not { } d) return null;
        return d - (t.Head - passed.Start) + (spec.After ?? -spec.Before)
               - MarkerOffset(t, p.Name, t.Dir, spec.Track, t.Plan.Count > 0 && t.Plan[^1].StationId == p.StationId);
    }

    /// <summary>
    /// 信号機 a から b までの距離。1本の記録に両方がなくても、記録どうしを同じ信号機でつないで引く
    /// （館浜から大道寺1番のように、1本の記録では届かない所。届かないと速さが決め打ちの 75km/h になる）。
    /// 記録ごとに、信号機を位置の順に並べた隣どうしを道としてつなぎ、いちばん短い道のりを取る。
    /// </summary>
    private double? ChainDistance(string a, string b)
    {
        if (a == b) return 0;
        lock (_chainCache)
        {
            if (_chainCache.TryGetValue((a, b), out var cached)) return cached;
            if (_chainEdges == null)
            {
                _chainEdges = new Dictionary<string, List<(string To, double D)>>();
                foreach (var run in _signalRuns)
                {
                    var order = run.OrderBy(x => x.Value).ToList();
                    for (var k = 0; k + 1 < order.Count; k++)
                    {
                        if (!_chainEdges.TryGetValue(order[k].Key, out var list)) _chainEdges[order[k].Key] = list = new();
                        list.Add((order[k + 1].Key, order[k + 1].Value - order[k].Value));
                    }
                }
            }

            double? result = null;
            var best = new Dictionary<string, double> { [a] = 0 };
            var queue = new PriorityQueue<string, double>();
            queue.Enqueue(a, 0);
            while (queue.TryDequeue(out var s, out var d))
            {
                if (d > best[s]) continue;
                if (s == b) { result = d; break; }
                if (!_chainEdges.TryGetValue(s, out var list)) continue;
                foreach (var (to, len) in list)
                    if (!best.TryGetValue(to, out var old) || d + len < old)
                    {
                        best[to] = d + len;
                        queue.Enqueue(to, d + len);
                    }
            }
            _chainCache[(a, b)] = result;
            return result;
        }
    }

    private bool Passed(Train t, PlanStop p)
    {
        var zone = _rail.Line.ZoneOfStation(p.StationId);
        if (zone < 0) return true;
        var rear = t.Info.Zones.Count == 0 ? (int?)null : t.Dir == Dir.Down ? t.Info.Zones.Min() : t.Info.Zones.Max();
        return rear is { } r && (r - zone) * t.Dir.Step() > 0;
    }

    /// <summary>
    /// 速さの上限（m/s）。
    /// ・区間の最高速度: 館浜〜新野崎 110km/h、新野崎〜大路（赤山町方）100km/h
    /// ・線路の制限: 道筋の信号機を目印に、ゲームの自動運転で走ったときの記録の位置へ置き換えて、今いる所（最後尾まで）の制限と、
    ///   この先 1500m の制限の手前で減速するための速さ。記録の制限は、前の信号機が G の間の値だけ（信号の現示による制限は除いてある）
    ///   当てはまる記録が何本もあれば、いちばん高いものを取る（同じ線路なら制限は同じはず。低い記録は、信号などで抑えられた値が残ったもの。
    ///   羽衣橋〜江ノ原で、ある記録だけ 55km/h が続いていた）。記録の走った範囲の外は使わない
    /// ・分岐: 記録が当てはまらない駅の進路（記録の走りと違う番線に入る・出る、記録がない）は 40km/h
    /// </summary>
    private double LimitCap(Train t)
    {
        var cap = SectionMax(t);
        const double Turnout = 40 / 3.6;

        // 目印の信号機: 過ぎた信号機のうちいちばん新しいもの、なければ前の信号機
        Seg? refSeg = t.Path.LastOrDefault(s => s.Signal != null && s.Start <= t.Head) ?? t.Path.FirstOrDefault(s => s.Signal != null);
        var refSignal = refSeg?.Signal ?? t.EndSignal;
        var refX = refSeg?.Start ?? t.PathEnd;
        // 使う記録: 目印の信号機がある記録のうち、この先 1500m の駅の進路（番線）に当てはまるもの。なければ目印の信号機がある記録すべて
        var routesAhead = t.Path.Where(s => s.Route != null && s.End > t.Head - t.Length && s.Start <= t.Head + 1500).Select(s => s.Route!).ToList();
        var candidates = refSignal != null && _limitRunsBySignal.TryGetValue(refSignal, out var withSignal) ? withSignal : new List<int>();
        var covering = candidates.Where(i => routesAhead.All(d => RecordCovers(i, d, t))).ToList();
        var use = covering.Count > 0 ? covering : candidates;

        double? recordCap = null;
        foreach (var i in use)
        {
            var at = _signalRuns[i][refSignal!];
            var lims = _limitRuns[i];
            var p0 = at + (t.Head - refX);
            var end = Math.Max(_signalRunEnds[i], lims[^1].Pos) + 300; // 記録の走った範囲の終わり（最後の信号機・制限の少し先まで）
            if (p0 > end) continue;
            double LimitAt(double p)
            {
                var v = double.PositiveInfinity;
                foreach (var (pos, kmh) in lims)
                    if (pos <= p) v = kmh; else break;
                return v;
            }

            // 今の制限: 先頭から最後尾までのうち、いちばん低いもの（上がるのは最後尾が抜けてから）
            var now = LimitAt(p0);
            foreach (var (pos, kmh) in lims)
                if (pos > p0 - t.Length && pos <= p0) now = Math.Min(now, kmh);
            now = Math.Min(now, LimitAt(p0 - t.Length));
            var c = now / 3.6;
            foreach (var (pos, kmh) in lims)
            {
                if (pos <= p0) continue;
                if (pos > p0 + 1500) break;
                var l = kmh / 3.6;
                c = Math.Min(c, Math.Sqrt(l * l + 2 * Decel * (pos - p0)));
            }
            recordCap = recordCap is { } rc ? Math.Max(rc, c) : c;
        }
        if (recordCap is { } r) cap = Math.Min(cap, r);

        // 分岐: 記録が当てはまらない駅の進路は 40km/h（列車がその進路にいる間と、その手前からの減速）
        foreach (var s in t.Path)
        {
            // 進路に駅間の回路（三郷の 12L の AS2T など。名前が TH で始まらない）が入っていれば、40km/h は駅の回路の終わりまで
            var end = s.Circuits.LastOrDefault(c => c.Name.StartsWith("TH"))?.End ?? s.End;
            if (s.Route is not { } def || end <= t.Head - t.Length || s.Start > t.Head + 1500) continue;
            // 入換の進路はいつも 25km/h
            var shunt = def.Kind.Contains("入換") || def.Category.Contains("入換");
            if (!shunt && use.Any(j => RecordCovers(j, def, t))) continue;
            var lim = shunt ? ShuntSpeed : Turnout;
            cap = s.Start <= t.Head ? Math.Min(cap, lim) : Math.Min(cap, Math.Sqrt(lim * lim + 2 * Decel * (s.Start - t.Head)));
        }

        return cap;
    }

    /// <summary>
    /// 速度規制の上限（m/s）。編成が規制の回路にかかっている間は規制の速度、手前では先頭が入るまでに落ちるように減速する。規制がなければ上限なし。
    /// </summary>
    private double SpeedCap(Train t, double dt)
    {
        var cap = double.PositiveInfinity;
        if (Speeds is not { HasAny: true } speeds) return cap;
        foreach (var s in t.Path)
            foreach (var c in s.Circuits)
            {
                if (c.End <= t.Head - t.Length || _rail.Line.ZoneOfCircuit(c.Name) is not { } zone || speeds.MaxKmh(zone, t.Dir) is not { } kmh) continue;
                var v = kmh / 3.6;
                cap = Math.Min(cap, t.Head > c.Start ? v : Math.Sqrt(v * v + 2 * Decel * Math.Max(0, c.Start - t.Head - 5 - t.Speed * dt)));
            }
        return cap;
    }

    /// <summary>区間の最高速度（m/s）。新野崎（TH67）から館浜方は 110km/h、それより赤山町方は 100km/h。</summary>
    private double SectionMax(Train t)
    {
        var z = _rail.Line.ZoneOfStation("TH67");
        return z >= 0 && t.Info.Zones.Count > 0 && t.Info.Zones.Min() >= z ? 110 / 3.6 : 100 / 3.6;
    }

    /// <summary>
    /// 走ったときの記録（run）の制限が、その駅の進路に当てはまるか。記録の走りがその駅に止まっていれば、同じ番線の進路だけ。
    /// 記録の走りが通過した駅（番線の記録がない）は、こちらも通過するときだけ（どちらも本線を通ったと見なす）。
    /// 記録の走りがその駅まで来ていなければ当てはまらない。
    /// </summary>
    private bool RecordCovers(int run, RouteDef def, Train t)
    {
        if (!_rail.Stations.TryGetValue(def.StationId, out var st)) return false;
        var m = System.Text.RegularExpressions.Regex.Match(def.To + " " + def.From, @"(\d+)番線");
        int? track = m.Success ? int.Parse(m.Groups[1].Value) : null;
        // 記録の走りがその駅まで来ていない（駅の信号機が載っていない）なら当てはまらない
        if (!_signalRuns[run].Keys.Any(k => k.StartsWith(st.Name, StringComparison.Ordinal))) return false;
        // 番線のない進路（江ノ原信号場の本線の通過など）は、記録の走りが番線に入った（江ノ原車庫へ入った）なら当てはまらない
        if (_trackRuns[run].TryGetValue(st.Name, out var rt)) return track == rt;
        // 一覧の駅名はダイヤの駅名（江原検など、駅の設定の名前と違う所がある）なので、駅ID で比べる
        return !t.Plan.Any(p => p.StationId == st.Id && p.Stops);
    }

    // =========================================================================================
    // 自動運転列車アリ: ダイヤの列車を時刻に合わせて出す・ユーザーの列車
    // =========================================================================================

    /// <summary>
    /// ユーザーの列車の列番: 参加者が運転画面で運転している列番。自動運転列車アリでも、これらは自動では出さない。
    /// 出勤した行路の列車・列番を入れただけの列車は、本人が運転画面に入るまでは入れない（自動運転で走らせておき、入ったら引き継ぐ。2026-12-23 ユーザー）
    /// </summary>
    private static HashSet<string> UserTrains(List<PlayerInfo> snapshot) =>
        snapshot.Where(IsDriving).Select(p => RailData.NormalizeTrain(p.CountedTrainNumber)).ToHashSet(); // 入換で動かしている人は、残した在線の列番

    /// <summary>運転画面に入って列車を運転しているユーザーか（ダイヤ運転中に列番を手入力していない人は、列車として扱われないので除く）。</summary>
    private static bool IsDriving(PlayerInfo p) =>
        !PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && p.CountedTrainNumber.Length > 0 && p.AppearReason != PlayerRegistry.NeedTypedNumber;

    /// <summary>自動運転の列車 t が、この列番の列車か（途中で次の列番に変わった列車は、前の列番でも次の列番でも）。</summary>
    private static bool Runs(Train t, string number) => t.Number == number || RailData.NormalizeTrain(t.Dia.Number) == number;

    /// <summary>自動運転の列車がこれから止まる番線（<see cref="_handPoints"/>）を作る。_lock の中で呼ぶ。引き継がせている途中の列車も、外すまで入れる
    /// （先に抜くと、その間に届いた報告が「待つ列車がいない」とみなして待ちを解き、次の周期まで在線が2本になる）</summary>
    private Dictionary<string, List<HandPoint>> HandPoints()
    {
        var map = new Dictionary<string, List<HandPoint>>();
        void Put(string number, HandPoint point)
        {
            if (!map.TryGetValue(number, out var list)) map[number] = list = new();
            list.Add(point);
        }
        foreach (var t in _trains.Values)
        {
            // 終点で終わった列車は、そこで後運用の列番を待っているユーザーに引き継ぐまで待たせる
            if (t is { FinishedUtc: not null, NextUser: { } user } && _waitNumbers.Contains(user))
            {
                foreach (var w in _waitAt.Values.Where(w => w.Number == user && t.Info.TrackCircuits.Contains(w.Circuit)).Distinct())
                    Put(user, new HandPoint(t.Plan[t.DwellIndex].Name, t.Plan[t.DwellIndex].Track ?? 0, w.Circuit));
                continue;
            }
            if (t.FinishedUtc != null || t.ExitUtc != null || t.Shunting) continue;
            var now = RailData.NormalizeTrain(t.Dia.Number);
            for (var i = t.Dwelling ? t.DwellIndex : t.PlanIndex; i < t.Plan.Count; i++)
            {
                var p = t.Plan[i];
                if (!p.Stops || !_rail.Stations.TryGetValue(p.StationId, out var st) || !st.RouteControl) continue;
                var track = t.Dwelling && i == t.DwellIndex
                    ? st.TrackCircuit.Where(kv => t.Info.TrackCircuits.Contains(kv.Value)).Select(kv => (int?)kv.Key).FirstOrDefault()
                    : _central.TrackOverride(now, st.Id) ?? p.Track;
                if (track is not { } k || !st.TrackCircuit.TryGetValue(k, out var circuit)) continue;
                var point = new HandPoint(st.Name, k, circuit);
                Put(t.Number, point);
                if (now != t.Number) Put(now, point);
                // 終点で折り返して・続けて走る列番: 終点に着いたら、ユーザーの列車なのでそこで消える（HandOver）。それまで待たせる
                if (i == t.Plan.Count - 1 && t.CutStation == null
                    && NextNumber(t.Dia) is { } next)
                    Put(RailData.NormalizeTrain(next), point);
            }
        }
        return map;
    }

    /// <summary>終点で、続けて・折り返して走る列番（なければ null）。</summary>
    private string? NextNumber(DiaTrain d) => d.Next?.Number ?? (_rail.Turns.TurnOf(d) is { Kind: "折返", Number: { Length: > 0 } tn } ? tn : null);

    private bool IsUserTrain(string number) => _userTrains.Contains(RailData.NormalizeTrain(number)) || _userInGame.Contains(RailData.NormalizeTrain(number));

    /// <summary>
    /// 続けて走る列番がユーザーの列車なら、着いたところで消す（ユーザーがその列番で出てくる）。
    /// 入換で引き上げてから折り返す列車（新野崎1番線など）も、引き上げずにここで消す。ユーザーは次の列番を、ゲームのその列車の始まる所
    /// （引上線など）から始めるので、自動運転の列車が引き上げると、その場所をふさぐ。
    /// 印は1回だけ付ける（毎周期「今−60秒」に付け直すと、消す条件の「60秒より前」に届かず、番線に止まったまま消えなかった）。
    /// </summary>
    private void HandOver(Train t, string number)
    {
        t.FinishedUtc ??= DateTime.UtcNow - TerminalLinger;
        t.NextUser = RailData.NormalizeTrain(number);
        t.Status = $"{t.Plan[t.DwellIndex].Name} に到着（{number} はユーザーの列車なので、ここで消します）";
    }

    // =========================================================================================
    // 継続乗務の在線の引き継ぎ（ダイヤ運転中、ユーザーが運転画面を出たあと）
    // =========================================================================================

    /// <summary>
    /// ダイヤ運転中、継続乗務の在線が3分残ったら、自動運転の列車として引き継ぐ（自動運転列車のアリ/ナシによらない）。
    /// 引き継げない在線は残し続けない（番線・駅間をふさいで、後ろの列車が詰まる）:
    /// ・試し直しても引き継げない理由（ダイヤにない列番・同じ列番の列車がもう走っている など）: すぐ消す
    /// ・番線がふさがっているなど、待てば引き継げるかもしれない理由: 2秒ごとに試し直し、残ってから <see cref="WaitLimits.GhostGiveUp"/>（6分）で消す
    /// 入換で動かすために残した在線（X線入換など）は引き継がない（ユーザーがゲームの中だけで動かしている間）。
    /// 持ち主が参加していないまま <see cref="WaitLimits.ParkedGhostOrphan"/> たったら消す（ダイヤ運転でなくても）。
    /// </summary>
    private void TakeOverStaleGhosts()
    {
        var now = DateTime.UtcNow;
        _players.DropSupersededGhosts(); // 同じ場所に同じ列番で出てきた列車がいれば、その列車に譲る（記録は PlayerRegistry が書く）
        var ghosts = _players.Ghosts();
        _takeOverLogged.RemoveWhere(id => ghosts.All(g => g.Id != id));
        foreach (var id in _parkedOrphanSince.Keys.Where(id => ghosts.All(g => g.Id != id)).ToList()) _parkedOrphanSince.Remove(id);

        foreach (var g in ghosts.Where(g => g.Info.ShuntMove == ShuntMoveState.Parked))
        {
            if (_players.ShuntOwnerJoined(g)) { _parkedOrphanSince.Remove(g.Id); continue; }
            if (!_parkedOrphanSince.TryGetValue(g.Id, out var since)) _parkedOrphanSince[g.Id] = since = now;
            if (now - since < WaitLimits.ParkedGhostOrphan || _players.TakeGhost(g.Id) is not { } dropped) continue;
            _parkedOrphanSince.Remove(g.Id);
            _log.Note($"にぎやかし: {dropped.Info.ShuntSpot}入換で残した {dropped.Info.TrainNumber} の在線を消しました（持ち主が {WaitLimits.ParkedGhostOrphan.TotalMinutes:0}分参加していないので）");
        }

        foreach (var g in ghosts.Where(g => g.RunOn)) RunOnToMisato(g);
        if (!_central.DiaMode) return;
        foreach (var g in ghosts.Where(g => !g.RunOn && g.Info.ShuntMove != ShuntMoveState.Parked && (g.TakeNow && _routes.HasRun(g.Id) || now - g.SinceUtc >= WaitLimits.GhostTakeOver)))
        {
            if (TakeOverGhost(g) is not var (ok, message, retry)) continue; // もう外れている
            if (ok) { _takeOverLogged.Remove(g.Id); continue; }
            if (!retry || now - g.SinceUtc >= WaitLimits.GhostGiveUp)
            {
                // 引き継げないまま消す（在線を戻さない）。進路・鎖錠は、列車がいなくなったものとして RouteEngine が解く
                _takeOverLogged.Remove(g.Id);
                _players.TakeGhost(g.Id);
                _log.Note($"にぎやかし: 継続乗務 {g.Info.TrainNumber} を引き継げないので、在線を消しました（{message}）");
                continue;
            }
            // 待てば引き継げるかもしれない: 在線は残したまま（2秒ごとに試し直す）
            if (_takeOverLogged.Add(g.Id))
                _log.Note($"にぎやかし: 継続乗務 {g.Info.TrainNumber} を引き継げません（{message}）。{(WaitLimits.GhostGiveUp - WaitLimits.GhostTakeOver).TotalMinutes:0}分試し直して引き継げなければ、在線を消します");
        }
    }

    /// <summary>
    /// 残した在線を自動運転の列車が引き継ぐ。在線が途切れて進路が解けないように、列車を出してから残した在線を外す。
    /// 引き継げなければ在線は残したまま。もう外れている（ほかの人が引き継いだ・消された）なら null
    /// </summary>
    private (bool Ok, string Message, bool Retry)? TakeOverGhost(PlayerRegistry.Ghost g)
    {
        // 残した在線の進路は RouteEngine が書き換えることがあるので、複製から引き継ぐ
        if (_players.SnapshotWithoutVirtualTrains().FirstOrDefault(p => p.ConnectionId == g.Id) is not { } info) return null;
        try
        {
            var result = TakeOver(g with { Info = info });
            if (result.Ok) _players.TakeGhost(g.Id);
            return result;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "継続乗務 {Train} の引き継ぎでエラー", info.TrainNumber);
            return (false, "引き継ぎでエラーが起きました", false);
        }
    }

    /// <summary>継続乗務の在線を、3分待たずに自動運転の列車に引き継ぐ（管理画面・司令用管理画面の操作）。引き継げなければ在線は残す。</summary>
    public (bool Ok, string Message) TakeOverNow(string id)
    {
        if (_players.Ghosts().FirstOrDefault(g => g.Id == id) is not { } g) return (false, "その継続乗務申請はもうありません");
        if (!_central.DiaMode) return (false, "自動運転に引き継げるのは、ダイヤ運転中だけです");
        if (g.Info.ShuntMove == ShuntMoveState.Parked) return (false, "入換で動かしている列車は引き継げません");
        // 進路・駅の状態が残した在線へ移る前に引き継ぐと、進路が解ける（残した直後の1周期だけ）
        if (!_routes.HasRun(g.Id) && DateTime.UtcNow - g.SinceUtc < TimeSpan.FromSeconds(5)) return (false, "在線を残した直後です。もう一度押してください");
        if (TakeOverGhost(g) is not var (ok, message, _)) return (false, "その継続乗務申請はもうありません");
        return (ok, ok ? $"{g.Info.TrainNumber} を自動運転に引き継ぎました" : $"引き継げません（{message}）");
    }

    /// <summary>
    /// 赤山町1番線に着いてゲームを終えたユーザーの上り列車を、同じ番線・同じ両数の自動運転の列車にして、三郷まで走らせる。
    /// ユーザーの列車を自動運転で出すのは、線区の端のこの場面だけ。在線が途切れないように、列車を出してから残した在線を外す。
    /// 引き継げなければ在線を消す（引き継ぐ前と同じ）
    /// </summary>
    private void RunOnToMisato(PlayerRegistry.Ghost g)
    {
        // 進路・駅の状態は、RouteEngine が残した在線へ移してから引き継ぐ（先に引き継ぐと、どちらにも移らずに捨てられる）
        if (!_routes.HasRun(g.Id) && DateTime.UtcNow - g.SinceUtc < WaitLimits.GhostTakeOver) return;
        var number = RailData.NormalizeTrain(g.Info.TrainNumber);
        // 残してから引き継ぐまでの間に、打ち切り・運休・フリー運転に変わったら走らせない
        var (ok, message) = (false, "三郷へ行かない列車になりました");
        try
        {
            // 残した在線の進路は RouteEngine が書き換えることがあるので、複製から引き継ぐ
            if (_players.SnapshotWithoutVirtualTrains().FirstOrDefault(p => p.ConnectionId == g.Id) is not { } info) return; // もう外れている
            if (RunsOnToMisato(number)) (ok, message) = Add(number, info.CarModels.Length, _rail.Stations[StandInStation].Name, true, RunOnTrack, info);
        }
        finally
        {
            _players.TakeGhost(g.Id); // 引き継ぎで例外が出ても、番線に在線を残さない
        }
        if (!ok) _log.Note($"にぎやかし: {g.Info.TrainNumber} を赤山町から引き継げないので、在線を消しました（{message}）");
    }

    private const int RunOnTrack = 1; // 赤山町で、三郷へ向かう上りが止まる番線

    /// <summary>
    /// 赤山町に着いてゲームを終えたら、三郷まで自動運転で走らせる列車か: ダイヤ運転中で、ダイヤで赤山町のあと三郷へ行く上り。
    /// 赤山町で打ち切り・そこから先が運休の列車は除く。参加者のロックの中から呼ばれるので、参加者・自分のロックを取らない
    /// </summary>
    private bool RunsOnToMisato(string train)
    {
        var number = RailData.NormalizeTrain(train);
        if (!_central.DiaMode || _rail.DiaOf(number) is not { } dia || RouteEngine.TrainInfo(number)?.Dir != Dir.Up) return false;
        var akayama = dia.Stops.FindIndex(s => s.StationId == StandInStation);
        if (akayama < 0 || dia.Stops.FindIndex(s => s.StationId == EntryStation) <= akayama) return false;
        return _central.StopOverride(number, StandInStation) != "打ち切り" && !_rail.IsCancelledAt(number, StandInStation, true);
    }

    private readonly Dictionary<string, DateTime> _parkedOrphanSince = new(); // 入換で残した在線の、持ち主がいなくなった時刻

    /// <summary>ダイヤ運転中、継続乗務の在線が消されたとき、自動運転列車アリなら、自動運転の列車として引き継ぐ。</summary>
    private void OnGhostDeleted(PlayerRegistry.Ghost g)
    {
        if (!_central.DiaMode || !Enabled) return;
        try
        {
            var (ok, message, _) = TakeOver(g);
            if (!ok) _log.Note($"にぎやかし: 継続乗務 {g.Info.TrainNumber} を引き継げません（{message}）");
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "継続乗務 {Train} の引き継ぎでエラー", g.Info.TrainNumber);
        }
    }

    /// <summary>
    /// 継続乗務の在線（レジストリから外したもの）を、自動運転の列車として、その場所から走らせる。進路・駅の状態は RouteEngine が引き継ぐ。
    /// ・進路を扱う駅の番線にいる: その駅・番線に出したのと同じ（ダイヤの発車時刻まで待って発車）
    /// ・それ以外（駅間・進路を扱わない駅など）: 踏んでいる軌道回路から、最後に過ぎた信号機の先として走り出す。
    ///   ダイヤで止まる駅にいれば、そこに止まっていることにする
    /// 両数は分からないので6両にする。
    /// </summary>
    private (bool Ok, string Message, bool Retry) TakeOver(PlayerRegistry.Ghost g)
    {
        var info = g.Info;
        var number = RailData.NormalizeTrain(info.TrainNumber);
        if (_rail.DiaOf(number) is not { } dia) return (false, $"{number}: ダイヤにない列車です", false);
        if (_routes.DirOfTrain(number) is not { } dir) return (false, $"{number}: 列車番号の形が違います", false);
        if (info.TrackCircuits.Count == 0) return (false, "在線の位置が分かりません", false);
        // 入換の途中・留置（引上線・Y線・検車区・駒野の留置線など、本線・旅客ホーム側の回路を1つも踏んでいない）:
        // その駅が始発の列番（始発の入換でホームへ出る列車）なら引き継ぐ（11/28 本番: 新野崎5番線の 1975 は、引き継いだあと入換でホームへ出た）。
        // 着いた列番のまま入換の線に残った在線は、この駅で折り返す次の列番が決まっていれば、その列番の列車にして引き継ぐ（12/25 本番: 大道寺Y線の
        // 1880C を消したら、後続の引上げがY線へ開き、次の 1981C が3番線に別に出た）。着いた列番のままでは引き継がない。その列番の入換の道筋から
        // 外れた所からは先へ進めず、その線をふさぎ続ける（11/29 本番: 新野崎5番線 TH67_23RT に、着いた列番のまま引き上げて残った在線で、後ろの列車が
        // 引上げ待ちのまま止まった）。次の列番がない・決まらない・その線から番線へ出られないときも引き継がない
        if (!_rail.Line.HasPassengerCircuit(info.TrackCircuits))
        {
            var yard = info.TrackCircuits[0] is var c0 && c0.IndexOf('_') is var us and > 0 ? c0[..us] : "";
            var origin = dia.Stops.FirstOrDefault(s => s.StationId != null && _rail.Stations.TryGetValue(s.StationId, out var sd) && sd.RouteControl)?.StationId;
            if (origin != yard)
            {
                var refused = (false, $"入換の途中・留置の線（{string.Join(" ", info.TrackCircuits)}）にいる在線は、{number} の始発の駅ではないので引き継げません", false);
                // 入換で動かすために残した在線は、管理画面で消されても次の列番にしない（持ち主がゲームの中で動かしている）
                if (info.ShuntMove == ShuntMoveState.Parked || TurnInYard(dia, number, yard) is not { } turn) return refused;
                if (NextInUse(turn.Number!) is var (why, wait)) return (false, why, wait);
                if (turn.How == "入換" && !_routes.TurnsInPlace(dia)) return TakeOverInSiding(info, dia, number, dir, _rail.Stations[yard], turn.Number!) ?? refused;
                // 着いた番線のまま折り返す（駒野5・6番線など）: 下の「番線にいる」で、着いた列番の列車として出すと、その番線で次の列番に変わる
                if (!TurnsOnTrack(info, dia, _rail.Stations[yard], turn)) return refused;
            }
        }
        // 同じ列番の自動運転の列車がもう走っている（在線を残している間に、ダイヤの時刻で出した など）: 在線は残っても引き継げない
        lock (_lock)
            if (_trains.Values.Any(t => Runs(t, number))) return (false, $"{number} はもう自動運転の列車が走っています", false);

        // 進路を扱う駅の番線にいる
        foreach (var st in _rail.Stations.Values.Where(s => s.RouteControl))
        {
            var k = st.TrackCircuit.FirstOrDefault(kv => info.TrackCircuits.Contains(kv.Value));
            if (k.Value == null) continue;
            if (dia.Stops.FirstOrDefault(s => s.StationId == st.Id) is not { } ds) break; // ダイヤで通らない駅（番線を変えて逃がした先など）: 駅間と同じ扱い
            // 番線がふさがっている（ほかの列車・進路）などは、待てば出せるかもしれないので試し直す
            var (ok, message) = Add(number, CarsOf(number), ds.Name, true, k.Key, info);
            return (ok, message, true);
        }

        var ownRoutes = _routes.OwnRoutes(info.ConnectionId); // 自分のロックの外で
        lock (_lock)
        {
            if (_trains.Values.Any(t => Runs(t, number))) return (false, $"{number} はもう走っています", false);
            var step = dir.Step();
            // 踏んでいる軌道回路を、後ろから前へ
            var sorted = info.TrackCircuits.OrderBy(c => (_rail.Line.ZoneOfCircuit(c) ?? 0) * step).ToList();
            var ordered = new List<string> { sorted[0] };
            ordered.AddRange(Order(sorted.Skip(1).ToList(), sorted[0]));

            // 最後に過ぎた信号機: 前の回路から、その回路を通る自分の進路の信号機、なければその回路を守る同じ向きの信号機
            string? signal = null;
            RouteDef? route = null;
            for (var i = ordered.Count - 1; i >= 0 && signal == null; i--)
            {
                var c = ordered[i];
                foreach (var key in info.GameRoutes)
                    if (_rail.Routes.TryGetValue(key, out var d) && d.Signal.Length > 0 && d.Circuits.Contains(c)) { signal = d.Signal; route = d; break; }
                if (signal != null) break;
                signal = _rail.Signals.Values
                    .Where(s => s.Protects.Contains(c) && !_routesBySignal.ContainsKey(s.Name) && (s.Direction == null || s.Direction == dir))
                    .OrderByDescending(s => s.Direction == dir).FirstOrDefault()?.Name;
            }

            if (signal == null) return (false, $"{string.Join(" ", info.TrackCircuits)} の手前の信号機が分かりません", false);

            var train = new Train
            {
                Id = $"{PlayerRegistry.AiPrefix}{++_seq}", Seq = _seq, Number = number, Dia = dia, Dir = dir, Cars = CarsOf(number),
                Length = CarsOf(number) * CarLength, StartStation = "", Auto = true, MidLine = true
            };
            var x = 0.0;
            var circuits = new List<SegCircuit>();
            foreach (var c in ordered)
            {
                var len = LengthOf(c);
                circuits.Add(new SegCircuit(c, x, x + len));
                x += len;
            }

            train.Path.Add(new Seg(signal, route, 0, x, circuits));
            train.Head = x - 1;
            train.StartHead = train.Head;

            // 停車・通過の一覧（今いる所から先）
            var front = info.Zones.Count > 0 ? (dir == Dir.Down ? info.Zones.Max() : info.Zones.Min()) : _rail.Line.ZoneOfCircuit(ordered[^1]) ?? -1;
            foreach (var s in dia.Stops)
            {
                if (s.StationId == null || !InArea(s.StationId)) continue;
                var zone = _rail.Line.ZoneOfStation(s.StationId);
                if (front >= 0 && (zone - front) * step < 0) continue;
                train.Plan.Add(PlanOf(dia, s));
            }

            train.Info = new PlayerInfo
            {
                ConnectionId = train.Id, Mode = ShareMode.Shared, InGame = true, TrainCrewConnected = true, TrainNumber = number,
                TrainNumberTyped = true, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow, TakesOver = info.ConnectionId,
                GameRoutes = new HashSet<(string, string)>(info.GameRoutes), // 進路も引き継ぐ（Add と同じ）
                Stops = StopInfos(train.Plan)
            };

            // ダイヤで止まる駅にいる: そこに止まっていることにする（発車時刻が来て、出発の進路が開いたら発車）
            var here = train.Plan.FindIndex(p => p.Stops && _rail.Line.ZoneOfStation(p.StationId) == front);
            if (here >= 0)
            {
                train.Dwelling = true;
                train.DwellIndex = here;
                train.PlanIndex = here;
                train.ArrivedUtc = DateTime.UtcNow.AddSeconds(-MinDwellSeconds);
            }
            // ユーザーが運転していた間の遅れは数えない（Add と同じ。引き継いですぐ RemoveIfLate で消さないように）
            if (_clock.Now is { } takenAt && train.Plan.Skip(train.PlanIndex).Select(p => p.Dep ?? p.Arr).FirstOrDefault(d => d != null) is { } takenDue)
                train.ExcusedSeconds = Math.Max(0, DiaTime.Wrap(takenAt - takenDue).TotalSeconds);

            train.PanelRoutes.UnionWith(train.Info.GameRoutes.Where(k => !ownRoutes.Contains(k)));
            var where = _rail.Line.DescribeZones(info.Zones) ?? string.Join(" ", info.TrackCircuits);
            train.Status = here >= 0 ? $"{train.Plan[here].Name} に停車中" : "停止";
            UpdateInfo(train);
            _trains[train.Id] = train;
            _handPoints = HandPoints(); // 次の周期を待たずに、ユーザーを待たせられるように
            NoteSpawned(number);
            _log.Note($"にぎやかし: 継続乗務 {number} の在線を、自動運転の列車として {where} から走らせます");
            return (true, $"{number} を {where} から走らせます", false);
        }
    }

    /// <summary>
    /// 着いた列番のまま yard の入換の線・留置線にいる列車の「終点のあと」（後運用の差し替え・直接折返・途中折返しを反映）。
    /// その駅で別の列番に折り返さない（打ち切り・特発臨に変わる・後運用がない・次の列番がこの駅から運休か打ち切り）なら null
    /// </summary>
    private DiaTurn? TurnInYard(DiaTrain dia, string number, string yard)
    {
        if (!_rail.Stations.TryGetValue(yard, out var st) || !st.RouteControl) return null;
        var direct = _rail.Turns.DirectOf(dia.Number)?.Station;
        if ((direct ?? dia.Stops.LastOrDefault(s => s.StationId != null)?.StationId) != yard) return null;
        if (dia.Stops.Any(s => s.StationId is { } id && id != direct && _central.StopOverride(number, id) == "打ち切り") || Rinji?.PendingFor(number) != null) return null;
        if (_rail.Turns.TurnOf(dia) is not { Kind: "折返", Number: { Length: > 0 } next } turn || _rail.DiaOf(next) is not { } nd) return null;
        var i = nd.Stops.FindIndex(s => s.StationId == yard);
        return i < 0 || i == nd.Stops.Count - 1 || _rail.IsCancelledAt(next, yard, departure: true) || _central.StopOverride(RailData.NormalizeTrain(next), yard) == "打ち切り" ? null : turn;
    }

    /// <summary>
    /// 次の列番の列車がもういる（自動運転・ユーザー・継続乗務の在線）なら、その理由（同じ列番の列車を2本出さない）。いなければ null。
    /// 列番を入れただけで運転画面にいない人・行路の予定は数えない（<see cref="UserTrains"/> と同じ。運転画面に入ったときに譲る）。
    /// Wait は、運転画面に入った直後で位置がまだ分からないとき（分かるまで待つ）
    /// </summary>
    private (string Why, bool Wait)? NextInUse(string next)
    {
        next = RailData.NormalizeTrain(next);
        lock (_lock)
            if (_trains.Values.Any(t => Runs(t, next))) return ($"次の列番 {next} はもう自動運転の列車が走っています", false);
        var others = _players.SnapshotWithoutVirtualTrains();
        if (others.Any(p => p.ConnectionId.StartsWith(PlayerRegistry.GhostPrefix) && RailData.NormalizeTrain(p.TrainNumber) == next))
            return ($"次の列番 {next} の継続乗務の在線があります", false);
        var users = others.Where(p => IsDriving(p) && RailData.NormalizeTrain(p.CountedTrainNumber) == next).ToList();
        return users.Count > 0 ? ($"次の列番 {next} はユーザーが運転しています", users.All(p => p.TrackCircuits.Count == 0)) : null;
    }

    /// <summary>着いた番線のまま次の列番になれるか: 次の列番の始発の入換がその番線から出る（<see cref="RouteEngine.TurnsInPlace"/>）か、その番線から出発できる。</summary>
    private bool TurnsOnTrack(PlayerInfo info, DiaTrain dia, StationDef st, DiaTurn turn)
    {
        var track = st.TrackCircuit.Where(kv => info.TrackCircuits.Contains(kv.Value)).Select(kv => (int?)kv.Key).FirstOrDefault();
        if (track is not { } k || _routes.DirOfTrain(turn.Number!) is not { } nextDir) return false;
        return turn.How == "入換" ? dia.Stops.LastOrDefault()?.Track == k : st.Routes[nextDir].Depart.ContainsKey(k);
    }

    /// <summary>
    /// 着いた列番のまま引上線・留置線に残った在線を、自動運転の列車が引き上げて止まったのと同じにして、次の列番に変える（<see cref="ShuntReverse"/>）。
    /// 引上げの行き先の線にいない・2つの線にまたがっている・その線から次の列番の番線への入換がないなら null（出しても先へ進めない）。
    /// 後ろが手前の分岐にかかっているだけなら、その線に入りきったことにする
    /// </summary>
    private (bool Ok, string Message, bool Retry)? TakeOverInSiding(PlayerInfo info, DiaTrain dia, string number, Dir dir, StationDef st, string next)
    {
        if (_routes.DirOfTrain(next) is not { } nextDir || _rail.DiaOf(next)?.Stops.FirstOrDefault(s => s.StationId == st.Id) is not { } start) return null;
        static string? EndOf(ShuntOutDef o) => (o.ThenRoutes.Count > 0 ? o.ThenRoutes : o.Routes).LastOrDefault()?.Circuits.LastOrDefault();
        var ends = st.Routes[dir].ShuntOuts.Where(o => EndOf(o) is { } c && info.TrackCircuits.Contains(c)).ToList();
        if (ends.Select(EndOf).Distinct().ToList() is not [{ } circuit]) return null;
        var to = _central.TrackOverride(RailData.NormalizeTrain(next), st.Id) ?? start.Track;
        if (!st.Routes[nextDir].Shunts.Any(s => (s.FromCircuit ?? (s.From is { } f ? st.TrackCircuit.GetValueOrDefault(f) : null)) == circuit && (to == null || s.To == to)
                                                   && (_rail.DiaOf(next)!.Stops.Count == 1 || st.Routes[nextDir].Depart.ContainsKey(s.To)))) return null; // 5・6番線（留置線）からは発車できない

        lock (_lock)
        {
            if (_trains.Values.Any(t => Runs(t, number) || Runs(t, RailData.NormalizeTrain(next)))) return (false, $"{number}・{next} はもう自動運転の列車が走っています", false);
            var cars = CarsOf(number);
            var len = Math.Max(LengthOf(circuit), cars * CarLength + 10);
            var here = PlanOf(dia, dia.Stops.First(s => s.StationId == st.Id));
            var train = new Train
            {
                Id = $"{PlayerRegistry.AiPrefix}{++_seq}", Seq = _seq, Number = number, Dia = dia, Dir = dir, Cars = cars, Length = cars * CarLength,
                StartStation = st.Name, Auto = true, Shunting = true, ShuntStation = here, Head = len, StartHead = len,
                StableTurned = ends.Any(o => o.ThenRoutes.Count > 0 && o.Label == _rail.Turns.TurnOf(dia)?.Via) // 留置線に入り終わっている
            };
            train.Path.Add(new Seg(null, null, 0, len, [new SegCircuit(circuit, 0, len)]));
            train.Plan.Add(here);
            train.Info = new PlayerInfo
            {
                ConnectionId = train.Id, Mode = ShareMode.Shared, InGame = true, TrainCrewConnected = true, TrainNumber = number,
                TrainNumberTyped = true, JoinedUtc = DateTime.UtcNow, LastReportUtc = DateTime.UtcNow, TakesOver = info.ConnectionId
            };
            ShuntReverse(train);
            if (train.Number != next) return null;
            // ユーザーが運転していた間の遅れは数えない（Add と同じ）
            if (_clock.Now is { } now && train.Plan[0].Dep is { } due) train.ExcusedSeconds = Math.Max(0, DiaTime.Wrap(now - due).TotalSeconds);
            UpdateInfo(train);
            _trains[train.Id] = train;
            _handPoints = HandPoints(); // 次の周期を待たずに、ユーザーを待たせられるように
            _log.Note($"にぎやかし: 継続乗務 {number} の在線を、折り返しの {next} として {st.Name} の入換の線（{circuit}）から走らせます");
            return (true, $"{next} を {st.Name} の入換の線から走らせます", false);
        }
    }

    /// <summary>
    /// まだ乗っていないユーザーの列車を、走行順に入れる一覧（UserPending）に足す（_lock の中）。駅は始発駅（線区の外から来るなら線区に入る最初の駅）、
    /// 時刻はダイヤの発車時刻（◆で発車時刻を決めていればその時刻）。抑止中は Held。発車時刻を UserPendingGiveUp 過ぎた・PendingHorizon より先なら足さない
    /// </summary>
    private void AddUserPending(List<PendingTrain> list, string number, DiaStop start, TimeSpan n)
    {
        if (start.StationId is not { } startId || DiaTime.TimeOfDay(start.Dep ?? start.Arr) is not { } due) return;
        if (_central.OpenAt(number, startId) is { } openAt && DiaTime.Wrap(GameAt(openAt, n) - due) > TimeSpan.Zero) due = GameAt(openAt, n);
        if (DiaTime.Wrap(n - due) > UserPendingGiveUp || DiaTime.Wrap(due - n) > PendingHorizon) return;
        var track = _central.TrackOverride(number, startId);
        list.Add(new PendingTrain(number, startId, track ?? start.Track, track != null, due, _central.IsHeld(number, startId), false, User: true));
    }

    /// <summary>
    /// 前の列車（さらに前の列車も）が、打ち切りか特発臨で、後運用につながらないか（_lock の中）。打ち切った駅で折り返す指定があれば、つながる（TurnBack と同じ）
    /// </summary>
    private bool NoFollow(string? number, Dictionary<string, string> after)
    {
        for (var k = 0; k < 10 && number != null; k++, number = after.GetValueOrDefault(number))
        {
            var t = _trains.Values.FirstOrDefault(x => x.Number == number);
            var dia = t?.Dia ?? _rail.DiaOf(number);
            var cut = t != null ? t.CutStation
                : dia?.Stops.FirstOrDefault(s => s.StationId is { } id && _central.StopOverride(number, id) == "打ち切り")?.StationId;
            if (cut != null && _rail.Turns.DirectOf(dia!.Number)?.Station != cut || Rinji?.PendingFor(number) != null) return true;
            if (t != null) return false;
        }
        return false;
    }

    /// <summary>
    /// 受け持つ車両がないので出さない列番（_lock の中）。出発順序・走行順・ダイヤグラムの出現前の一覧にも入れない。
    /// ・後運用の差し替えで飛ばした列車の輪（<see cref="TurnChanges.SkippedLoops"/>）。もう走っている列車は消さず、輪の最後の列車の終点まで走る
    /// ・打ち切った列車が走り終えたあとの、続きの列車のうち、打ち切った駅より先から出るもの。手前から出る列車に戻ったら、そこからは今までどおり出す。
    ///   打ち切った駅で折り返す指定（途中折返し）があれば、そのつながりに従う。遅れで消した列車の続きは、時刻どおり出す
    /// 出さないことは、出来事の記録に1回だけ書く。
    /// </summary>
    private HashSet<string> SkippedTrains(HashSet<string> users, HashSet<string> running)
    {
        var skipped = new HashSet<string>();
        var reasons = new HashSet<string>();
        foreach (var loop in _rail.Turns.SkippedLoops())
        {
            var numbers = loop.Select(RailData.NormalizeTrain).ToList();
            skipped.UnionWith(numbers);
            var key = "輪 " + string.Join(" ", numbers);
            reasons.Add(key);
            if (!_skipNoted.Add(key)) continue;
            var now = numbers.FirstOrDefault(running.Contains);
            _log.Note($"にぎやかし: {string.Join("・", numbers)} は、後運用の差し替えで前の列車がなくなったので出しません"
                + (now != null ? $"（走っている {now} は、{numbers[^1]} の終点まで走って終わります）" : ""));
        }

        var cuts = _central.Cuts();
        _cutRan.RemoveWhere(x => _lateRemoved.ContainsKey(x) || !cuts.Any(c => c.Train == x));
        foreach (var (train, station) in cuts)
        {
            if ((_spawned.ContainsKey(train) || _userRan.ContainsKey(train)) && !_lateRemoved.ContainsKey(train)) _cutRan.Add(train);
            // 走っている間の続きは CoverChain が受け持つ
            if (!_cutRan.Contains(train) || running.Contains(train) || _rail.DiaOf(train) is not { } d) continue;
            if (_rail.Turns.DirectOf(train)?.Station == station) continue;
            if (RouteEngine.TrainInfo(train)?.Dir is not { } dir || _rail.Line.ZoneOfStation(station) is not (>= 0 and var cutZone)) continue;
            // 続き（切り離す車両とその先も）を、打ち切った駅より先から出る間だけたどる
            var rest = new List<string>();
            var queue = new Queue<DiaTrain>([d]);
            while (queue.TryDequeue(out var from) && rest.Count < 20)
                foreach (var nextNo in new[] { "解" + from.Number, NextNumber(from) })
                {
                    if (nextNo == null || _rail.DiaOf(nextNo) is not { } nd) continue;
                    var next = RailData.NormalizeTrain(nextNo);
                    // もう走った・ユーザーが運転する列車からは、その列車の車両が続きを受け持つ
                    if (next == train || rest.Contains(next) || _spawned.ContainsKey(next) || _userRan.ContainsKey(next) || running.Contains(next) || users.Contains(next)) continue;
                    var zone = nd.Stops.Select(s => s.StationId is { } id ? _rail.Line.ZoneOfStation(id) : -1).FirstOrDefault(z => z >= 0, -1);
                    if (zone >= 0 && (dir == Dir.Down ? zone <= cutZone : zone >= cutZone)) continue;
                    rest.Add(next);
                    queue.Enqueue(nd);
                }
            if (rest.Count == 0) continue;
            skipped.UnionWith(rest);
            var key = $"打ち切り {train} {station}";
            reasons.Add(key);
            if (_skipNoted.Add(key))
                _log.Note($"にぎやかし: {train} を {_rail.Stations.GetValueOrDefault(station)?.Name ?? station} で打ち切ったので、続きの {string.Join("・", rest)} は出しません");
        }
        _skipNoted.IntersectWith(reasons);
        return skipped;
    }

    /// <summary>自動運転列車の後運用を、走行順に入れる一覧（FollowPending）に足す（_lock の中）。駅・時刻は AddUserPending と同じ。</summary>
    private void AddFollowPending(List<PendingTrain> list, string number, DiaStop start, TimeSpan n, string after)
    {
        if (start.StationId is not { } startId || DiaTime.TimeOfDay(start.Dep ?? start.Arr) is not { } due) return;
        if (_central.OpenAt(number, startId) is { } openAt && DiaTime.Wrap(GameAt(openAt, n) - due) > TimeSpan.Zero) due = GameAt(openAt, n);
        if (DiaTime.Wrap(due - n) > PendingHorizon) return;
        var track = _central.TrackOverride(number, startId);
        list.Add(new PendingTrain(number, startId, track ?? start.Track, track != null, due, _central.IsHeld(number, startId), false, After: after));
    }

    /// <summary>
    /// ダイヤの列車のうち、始発駅（進路を扱う駅で最初の駅）の発車時刻が近い（2分前から）ものを、その駅に出す。
    /// 出さないもの: ユーザーの列車、もう出した・走っている列番、走っている列車がこのあと続けて・折り返して走る列番。
    /// 番線にほかの列車がいるなどで出せなければ、始発駅で2秒ごとに試し直す（発車時刻から WaitLimits.GiveUp まで。先の駅には出さない）。
    /// 司令員がダイヤグラムの◆で入れた指示に従う: 発車時刻を決めていればその時刻に合わせて出し、抑止していれば外すまで出さない、番線を決めていればその番線に出す。
    /// これから出す列車の一覧（Pending）も、ここで作り直す（ダイヤグラムに出現前の列車として出す）。
    /// </summary>
    private void AutoSpawn(HashSet<string> users, List<PlayerInfo> snapshot, IReadOnlyDictionary<string, string> standIn)
    {
        var now = _clock.Now;
        List<(string Number, string Station, int? Track, TimeSpan Due)> todo = new();
        var jumpRemoved = 0;

        // ユーザーが運転している列車（継続乗務で残した在線も）の運行番号と、その列車の最初の時刻。
        // 同じ運行番号で、それより後に走る列車は出さない（ユーザーの列車が遅れていても、その後の列番はユーザーが続けて走る。回1750 が遅れているのに 1751 が出た）
        var userUnyo = new Dictionary<string, TimeSpan>();
        foreach (var p in snapshot.Where(p => IsDriving(p) || p.ConnectionId.StartsWith(PlayerRegistry.GhostPrefix)))
        {
            if (_rail.DiaOf(p.TrainNumber) is not { Unyo: { } u } ud || ud.Stops.Select(s => DiaTime.TimeOfDay(s.Arr ?? s.Dep)).FirstOrDefault(t => t != null) is not { } first) continue;
            userUnyo[u] = userUnyo.TryGetValue(u, out var old) && !DiaTime.IsLater(old, first) ? old : first;
        }
        lock (_lock)
        {
            if (!_enabled || now is null) { _pending = []; _userPending = []; _followPending = []; _skipped = new HashSet<string>(); }
            if (!_enabled || now is not { } n || !_clock.IsRunning) return;
            // ロープレ時刻を戻したら、出した記録を消す（もう一度出せるように）
            if (_lastGame is { } lg && DiaTime.Wrap(n - lg) < -TimeSpan.FromMinutes(2)) { ForgetSpawned(); _heldSeen.Clear(); _userRan.Clear(); }
            // アリにした直後と、ロープレ時刻を飛ばした（2分より大きく進めた・戻した）ときだけ、途中を走っているはずの列車を途中の駅から出す
            // 日付をまたいだだけ（23:59 → 0:00）は、飛ばしたことにしない
            var jumped = _lastGame is { } lg2 && Math.Abs(DiaTime.Wrap(n - lg2).TotalMinutes) > 2;
            if (jumped)
            {
                // 飛ばす前から走っていた列車は消して、新しい時刻で出し直す（ナシ → アリにしたときと同じ）。
                // 残すと、前の時刻のダイヤのまま大きく遅れた列車として走り続け、新しい時刻の列車と重なって詰まる
                // （17:35 から 19:00 へ飛ばしたら、17時台の 13本が残り、大道寺・江ノ原信号場のまわりで 11本が動けなくなった）
                if (_trains.Count > 0) jumpRemoved = _trains.Count;
                ClearTrains();
                ForgetSpawned();
                _heldSeen.Clear();
                _userRan.Clear();
            }
            if (_catchUpNext || jumped)
            {
                _catchUpAt = n;
                _catchUpNext = false;
            }
            else if (_catchUpAt is { } cuOld && DiaTime.Wrap(n - cuOld) >= CatchUpWindow) _catchUpAt = null;
            _lastGame = n;
            ForgetOld(_spawned, n);
            ForgetOld(_heldSeen, n);
            ForgetOld(_userRan, n);
            ForgetOld(_lateRemoved, n);

            // 走っている列車が、このあと続けて・折り返して走る列番
            // 切り離す列車（解874 など）と、その先の列番（回933）も、元の列車（874）が走っていれば出さない（切り離したときに出る）
            var covered = new HashSet<string>();
            var after = new Dictionary<string, string>(); // 後運用の列番 → 前の列車の列番
            foreach (var t in _trains.Values) CoverChain(t.Dia, covered, after, t.Number);
            // ユーザーの列車が切り離す車両も（ユーザーの列車の折り返しは、今までどおり自動で出す）
            foreach (var u in users)
                if (_rail.DiaOf("解" + u) is { } usplit && covered.Add(usplit.Number)) CoverChain(usplit, covered);

            // ユーザーが着くのを待っている列車（自動運転が走らせている間）と、その後運用。ユーザーが走らせる列車なので、待っている間も走行順に入れる
            var waiting = new HashSet<string>(_waitNumbers);
            foreach (var w in _waitNumbers) CoverChain(_rail.DiaOf(w), waiting);

            var pending = new List<PendingTrain>();
            var userPending = new List<PendingTrain>();
            var followPending = new List<PendingTrain>();
            var runningNumbers = _trains.Values.Select(t => t.Number).ToHashSet();
            // 継続乗務の在線を残している列番も出さない（出すと同じ列番が2本になり、在線を引き継げなくなる。在線は3分で引き継ぐ）
            foreach (var g in snapshot.Where(p => p.ConnectionId.StartsWith(PlayerRegistry.GhostPrefix) && p.TrainNumber.Length > 0)) runningNumbers.Add(RailData.NormalizeTrain(g.TrainNumber));
            // いま走っている列番（自動運転・継続乗務の在線・運転画面に出ているユーザー）。この列番が続きにある列車は、もう走り終えているので出さない。
            // ユーザーが臨時列車の 回1181 を走らせ、浜園で 1181B に変えると、回1181 はユーザーの列車でなくなり、江ノ原の発車から10分以内なら
            // 自動運転の 回1181 を江ノ原にまた出していた。列番を入れただけで運転画面にいない人・行路の先の列番は数えない
            // （数えると、その人に引き継ぐ前の列車まで出なくなる）
            var activeNow = new HashSet<string>(runningNumbers);
            foreach (var p in snapshot.Where(p => !PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && p.TrackCircuits.Count > 0 && p.CountedTrainNumber.Length > 0))
                activeNow.Add(RailData.NormalizeTrain(p.CountedTrainNumber));
            var skipped = SkippedTrains(users, runningNumbers);
            _skipped = skipped.Where(x => !users.Contains(x)).ToHashSet();
            foreach (var (dia, number, startDir, cands, firstDep) in SpawnPlans())
            {
                // ユーザーが運転している列車は出さない。ただし三郷から来る下り（ユーザーは赤山町からしか始められない）は、ユーザーが赤山町で待っていれば
                // 三郷から時刻どおり走らせ、赤山町でユーザーに引き継ぐ
                var standing = standIn.ContainsKey(number);
                var standInDia = IsStandInDia(dia, number);
                if (standInDia && !standing && users.Contains(number)) continue;
                if (_spawned.ContainsKey(number) || _userRan.ContainsKey(number) || runningNumbers.Contains(number)) continue;
                if (covered.Contains(number))
                {
                    if (waiting.Contains(number) && !_trains.Values.Any(t => Runs(t, number)) && !LaterPartActive(dia, activeNow)) AddUserPending(userPending, number, cands[0], n);
                    else if (after.TryGetValue(number, out var prev)) AddFollowPending(followPending, number, cands[0], n, prev);
                    continue;
                }
                var userTrain = users.Contains(number) && !standInDia;
                if (LaterPartActive(dia, activeNow)) continue;
                if (Rinji?.IsConversion(number) == true) continue; // 特発臨は出さない（元の列車が発駅で列番を変えて走る。出庫の特発臨は、ふつうの出庫と同じく出す）
                if (_rail.IsIdleTrial(dia)) continue; // 選ばれていない運行番号の試運転は走らない
                // ユーザーの列車は出さない。走行順にだけ、ダイヤの時刻で入れておく（AddUserPending）
                if (userTrain) { AddUserPending(userPending, number, cands[0], n); continue; }
                if (skipped.Contains(number)) continue; // 受け持つ車両がない（差し替えで飛ばした・前の列車を手前で打ち切った）
                // 出す駅は始発駅（線区の外から来る列車は、線区に入る最初の駅）だけ。終着と、番線を使わずに通過する駅には出さない。
                // 始発駅で出せなければ、出せるまでそこで待つ（遅れた列車として出す）。先の駅に飛ばして出すと、単線区間を越えて急に現れ、
                // ほかの列車との順番が崩れて詰まる。
                // アリにした・ロープレ時刻を飛ばした時刻（_catchUpAt）に、もう始発駅を出ているはずの列車だけは、そのとき走っているはずの所の次の駅を始発駅とみなす
                // （始発駅の候補と最初の発車時刻は、ダイヤが変わるまで変わらないので SpawnPlans で作り置く）
                // 赤山町でユーザーが待っている列車は、いつも線区に入る最初の駅（三郷）から出す。途中の駅から出すと、赤山町を通らず、
                // ユーザーが待ちっぱなしになる（待っている間にロープレ時刻を飛ばして、走ってきていた列車が消えたとき）
                var start = !standing && _catchUpAt is { } cu && DiaTime.Wrap(firstDep - cu) < -TimeSpan.FromSeconds(30)
                    ? cands.FirstOrDefault(s => DiaTime.TimeOfDay(s.Dep ?? s.Arr) is { } t && DiaTime.Wrap(t - cu) >= -TimeSpan.FromSeconds(30))
                    : cands[0];
                if (start?.StationId is not { } startId || DiaTime.TimeOfDay(start.Dep ?? start.Arr) is not { } dep) continue;
                if (start != cands[0] && _cutRan.Contains(number)) continue; // 打ち切って走り終えた列車を、打ち切った駅の先から出し直さない
                if (!standInDia && dia.Unyo is { } du && userUnyo.TryGetValue(du, out var userFirst) && DiaTime.IsLater(dep, userFirst))
                {
                    AddUserPending(userPending, number, cands[0], n); // ユーザーの運行番号のこの先の列車（赤山町で待っている列車そのものは除く）。走行順にだけ入れる
                    continue;
                }

                // 司令員の指示（ダイヤグラムの◆）は、出現前でも列番で入れておける: 発車時刻（その時刻に合わせて出す）・抑止（外すまで出さない）・番線
                var due = dep;
                if (_central.OpenAt(number, startId) is { } openAt && DiaTime.Wrap(GameAt(openAt, n) - due) > TimeSpan.Zero) due = GameAt(openAt, n);
                // 発車が12時間より先の列車（朝に見た夜の列車）は、まだ扱わない。時刻の差は ±12時間に収めて比べるので、そのままだと「もう過ぎた」と読み、
                // 先の列車の抑止（ダイヤグラムでは終日の列車に入れられる）を、時刻を過ぎて抑止中と数えて、外したときにすぐ出してしまう。
                if (!standing && !_heldSeen.ContainsKey(number) && IsFarAhead(due, n)) continue;
                var held = _central.IsHeld(number, startId);
                if (held) _heldSeen[number] = n;
                // 始発駅で長く出せなかった列車は、もう出さない（抑止していた間は数えない）
                var lateFrom = _heldSeen.TryGetValue(number, out var hs) && DiaTime.Wrap(hs - due) > TimeSpan.Zero ? hs : due;
                if (DiaTime.Wrap(n - lateFrom) > WaitLimits.GiveUp && !standing) continue; // ユーザーが赤山町で待っている列車は、遅れても出す
                if (DiaTime.Wrap(due - n) > PendingHorizon) continue;

                // 三郷を通過する下り（新大路方から入ってくる）: 通過時刻の20秒前に2番線に出す（早く出すと、通過列車がホームで長く待つ）
                var entryPass = startId == EntryStation && start.Stop != "停" && startDir == Dir.Down;
                var track = _central.TrackOverride(number, startId);
                pending.Add(new PendingTrain(number, startId, track ?? start.Track, track != null, due, held, DiaTime.Wrap(n - due) > TimeSpan.Zero));
                if (held || DiaTime.Wrap(due - n) > (entryPass ? TimeSpan.FromSeconds(EntryLeadSeconds) : TimeSpan.FromMinutes(2))) continue;
                todo.Add((number, start.Name, track, due));
            }
            // 出現前の列車が、このあと続けて・折り返して走る列番は、出さない（その列車が出れば、走っている列車の続きとして covered に入る）。
            // 出現前の 回1680 の折り返しの 1781C を別の列車として一覧に出すと、ダイヤグラムで 回1680 → 1781C のつなぎが切れ、
            // 回1680 が出るのが遅れれば 1781C が先に別に出てしまう
            var chained = new HashSet<string>();
            foreach (var p in pending)
            {
                var c = new HashSet<string>();
                CoverChain(_rail.DiaOf(p.Number), c, after);
                c.Remove(p.Number);
                chained.UnionWith(c);
            }
            if (chained.Count > 0)
            {
                // 出現前の列車の後運用も、走行順には入れておく
                foreach (var p in pending.Concat(userPending).Where(p => chained.Contains(p.Number) && after.ContainsKey(p.Number)).ToList())
                    followPending.Add(p with { Late = false, User = false, After = after[p.Number] });
                pending.RemoveAll(p => chained.Contains(p.Number));
                todo.RemoveAll(x => chained.Contains(x.Number));
            }
            _pending = pending;
            userPending.RemoveAll(p => chained.Contains(p.Number));
            _userPending = userPending;
            followPending.RemoveAll(p => NoFollow(p.After, after));
            _followPending = followPending;
        }

        if (jumpRemoved > 0) _log.Note($"にぎやかし: ロープレ時刻が飛んだので、走っていた自動運転列車 {jumpRemoved}本を消して、新しい時刻で出し直します");
        // 発車時刻の早い順に出す。同じ駅・同じ番線から出る列車が2本あると、先に出した方が番線をふさぎ、もう1本は空くまで出られない。
        // アリにした・時刻を飛ばした直後は、もう発車時刻を少し過ぎた列車（浜園 09:54:40 発の 984C）と、これから着く列車（浜園 09:56:20 着の 960）が
        // 同じ番線になることがある。ダイヤの表の並びで出すと、あとの列車が先に番線に入り、先の列車がその後ろを遅れて走る（984C が約4分遅れ、
        // 大道寺で 984C の接続を待つ 1050 も遅れた）
        if (now is { } spawnNow) todo.Sort((a, b) => DiaTime.Wrap(a.Due - spawnNow).CompareTo(DiaTime.Wrap(b.Due - spawnNow)));
        foreach (var (number, station, track, _) in todo) Add(number, CarsOf(number), station, true, track, standIn: _rail.DiaOf(number) is { } sd && IsStandInDia(sd, number));
    }

    /// <summary>
    /// 運転画面に入ったユーザーの列車を、自動運転の列車が着くまで待たせるか（PlayerRegistry.StandInHold。参加者のロックの中から呼ばれるので、ロックを取らない）。
    /// ダイヤ運転中、始めた番線へ同じ列番の自動運転の列車がこれから着く・着いていれば待たせる（_handPoints。着いていれば次の周期で引き継ぐ）。
    /// 赤山町で待たせるのは、自動運転の列車をまだ出していなくても、ダイヤ運転・自動運転列車アリで、三郷から来る下りの列車（ダイヤで三郷のあと赤山町に入る）を、赤山町の構内で始めたとき。
    /// 一度引き継いだ・自動運転の列車がもう赤山町を過ぎていれば待たせない
    /// </summary>
    private string? StandInReason(string conn, string number, IReadOnlyList<string> circuits)
    {
        number = RailData.NormalizeTrain(number);
        if (!_central.DiaMode || number.Length == 0) return null;
        if (_enabled && circuits.Any(c => c.StartsWith(StandInStation + "_", StringComparison.Ordinal))
            && !_handedOver.ContainsKey((conn, number)) && !_standInPassed.Contains(number)
            && _rail.DiaOf(number) is { } dia && IsStandInDia(dia, number))
            return $"{PlayerRegistry.StandInPrefix}{number} が赤山町に着くまで待っています（三郷から走ってきて止まったら、この列車に引き継ぎます）";
        if (_handPoints.TryGetValue(number, out var points) && points.FirstOrDefault(p => circuits.Contains(p.Circuit)) is { } point)
        {
            _waitAt[conn] = (number, point.Circuit);
            return $"{PlayerRegistry.AiArrivalPrefix}{number} が{point.Station}{point.Track}番線に着くまで待っています（着いたら引き継ぎます）";
        }
        _waitAt.TryRemove(conn, out _);
        return null;
    }

    /// <summary>
    /// ユーザーが赤山町で始める（列番を確定した・出勤した行路で赤山町から乗る・赤山町で待っている）、赤山町を通過する三郷から来る下り（特急）を、
    /// 赤山町3番線に臨時停車させる（ダイヤのまま通過では、ユーザーが3番線で始められず、自動運転の列車も止まらないので引き継げない）。
    /// 自動運転の列車が三郷を過ぎたら変えない。ユーザーが来なくなったら（三郷を出る前なら）、自分が入れた分だけ戻す。
    /// 司令員（か駅扱い）が先に番線か停車を入れていれば、その値は変えず、足りない片方だけ補う。3番線以外の番線・通過・打ち切りを指示されていれば何もしない
    /// </summary>
    private void StandInStops(HashSet<string> expected, IReadOnlyDictionary<string, string> standIn, HashSet<string> pastMisato)
    {
        if (!_enabled || !_central.DiaMode) return;
        var want = new HashSet<string>();
        foreach (var number in expected.Concat(standIn.Keys))
            if (_rail.DiaOf(number) is { } dia && IsStandInDia(dia, number) && dia.Stops.FirstOrDefault(s => s.StationId == StandInStation) is { Stop: not "停" })
                want.Add(number);
        foreach (var number in want)
        {
            if (pastMisato.Contains(number)) continue;
            // 自分が入れたものかは、値ではなく出所で見る（司令員が同じ 3番線・停車を入れ直したら、司令員のもの）
            // 人（司令員・駅扱い）が入れた値は変えない・消さない。足りない片方だけを自動の出所で補う
            // （人の番線が3番線で停車がなければ停車を、人の停車だけで番線がなければ3番線を足す）
            var track = _central.TrackOverride(number, StandInStation);
            var stop = _central.StopOverride(number, StandInStation);
            var trackMine = track != null && AutoInstructionRule.Owns(InstructionSource.StandIn, _central.TrackMark(number, StandInStation));
            var stopMine = stop != null && AutoInstructionRule.Owns(InstructionSource.StandIn, _central.StopMark(number, StandInStation));
            string? blocked = null;
            if (track != null && !trackMine && track != StandInTrack) blocked = $"赤山町の番線が {track}番線に指示されている";
            else if (stop != null && !stopMine && stop != "停車") blocked = $"赤山町が「{stop}」に指示されている";
            if (blocked != null)
            {
                // 人の指示に従って何もしない（ユーザーは赤山町3番線からしか始められないので、引き継げない）。記録は1回だけ
                if (_standInBlockedNoted.Add(number))
                    _log.Note($"にぎやかし: {number} は{blocked}ので、赤山町{StandInTrack}番線の臨時停車にできません（赤山町で待っているユーザーに引き継げません）");
                continue;
            }
            _standInBlockedNoted.Remove(number);
            if (track != null && stop != null) continue; // そろっている（自分のもの・人のもの・その組み合わせ）
            if (track == null) _central.SetTrack(number, StandInStation, StandInTrack, InstructionSource.StandIn);
            if (stop == null) _central.SetStop(number, StandInStation, "停車", InstructionSource.StandIn);
            _standInStopSet.Add(number);
            var what = track == null && stop == null ? "臨時停車にしました" : track == null ? $"番線を{StandInTrack}番線にしました（臨時停車は司令員の指示）" : $"臨時停車にしました（{StandInTrack}番線は司令員の指示）";
            _log.Note($"にぎやかし: {number} はユーザーが赤山町で始めるので、赤山町{StandInTrack}番線に{what}");
        }
        foreach (var number in _standInStopSet.Where(n => !want.Contains(n)).ToList())
        {
            if (pastMisato.Contains(number)) continue; // もう三郷を過ぎた: そのまま
            _standInStopSet.Remove(number);
            _standInBlockedNoted.Remove(number);
            // 戻すのは自分が入れたものだけ（AutoInstructionRule）
            if (AutoInstructionRule.Owns(InstructionSource.StandIn, _central.TrackMark(number, StandInStation))) _central.SetTrack(number, StandInStation, null, InstructionSource.StandIn);
            if (AutoInstructionRule.Owns(InstructionSource.StandIn, _central.StopMark(number, StandInStation))) _central.SetStop(number, StandInStation, null, InstructionSource.StandIn);
            _log.Note($"にぎやかし: {number} を赤山町で始めるユーザーがいなくなったので、赤山町の臨時停車を戻しました");
        }
    }

    /// <summary>三郷から来る下り（ダイヤで三郷のあと赤山町に入る）か。ユーザーはこの列車を赤山町からしか始められない。</summary>
    private static bool IsStandInDia(DiaTrain dia, string number)
    {
        if (RouteEngine.TrainInfo(number)?.Dir != Dir.Down) return false;
        var misato = dia.Stops.FindIndex(s => s.StationId == EntryStation);
        var akayama = dia.Stops.FindIndex(s => s.StationId == StandInStation);
        return misato >= 0 && akayama > misato;
    }

    /// <summary>
    /// 赤山町でユーザーが始めるはずの、三郷から来る下りの列番: 列番を確定して、まだ運転画面に入っていない人の列番と、
    /// 出勤した行路で赤山町から（乗る駅が書かれていなければ、それも）乗務する列車。ロックの外で呼ぶ
    /// </summary>
    private HashSet<string> StandInExpected(List<PlayerInfo> snapshot)
    {
        var set = new HashSet<string>();
        void Try(string raw)
        {
            var number = RailData.NormalizeTrain(raw);
            if (number.Length > 0 && _rail.DiaOf(number) is { } dia && IsStandInDia(dia, number)) set.Add(number);
        }
        foreach (var p in snapshot)
            if (!PlayerRegistry.IsVirtual(p.ConnectionId) && !p.InGame && p.TrainNumber.Length > 0) Try(p.TrainNumber);
        var akayamaName = _rail.Stations.TryGetValue(StandInStation, out var st) ? st.Name : "赤山町";
        var roster = _duties.Current;
        foreach (var duty in _crew.AttendedDuties())
        {
            if (roster.DutyById(duty) is not { } d) continue;
            foreach (var item in d.Items)
                if (item.Kind == "乗務" && (string.IsNullOrEmpty(item.From) || item.From == akayamaName)) Try(item.Train);
        }
        // もう運転画面に出ている（ほかの駅で始めた）列番は待たない
        foreach (var p in snapshot)
            if (!PlayerRegistry.IsVirtual(p.ConnectionId) && p.InGame && !PlayerRegistry.IsStandInWaiting(p)) set.Remove(RailData.NormalizeTrain(p.CountedTrainNumber));
        return set;
    }

    // ダイヤの列車ごとの、出す駅の候補（進路を扱う駅のうち、終着と、番線を使わずに通過する駅を除いたもの）と、最初の候補の発車時刻。
    // 列番・駅の並び・時刻の文字はダイヤが変わるまで同じなので、2秒ごとに全ダイヤを読み直さないよう、ダイヤ（臨時列車の足し外し）が
    // 変わったときだけ作り直す。出せない列車（進路を扱う駅が2つない・候補がない・時刻が書かれていない）は入れない
    private (Dictionary<string, DiaTrain>? Dia, List<(DiaTrain Dia, string Number, Dir? StartDir, List<DiaStop> Cands, TimeSpan FirstDep)> List) _spawnPlans = (null, new());

    private List<(DiaTrain Dia, string Number, Dir? StartDir, List<DiaStop> Cands, TimeSpan FirstDep)> SpawnPlans()
    {
        var all = _rail.Dia;
        if (ReferenceEquals(_spawnPlans.Dia, all)) return _spawnPlans.List;
        var list = new List<(DiaTrain, string, Dir?, List<DiaStop>, TimeSpan)>();
        foreach (var dia in all.Values)
        {
            var number = RailData.NormalizeTrain(dia.Number);
            var stops = dia.Stops.Where(s => s.StationId != null && _rail.Stations.TryGetValue(s.StationId, out var sd) && sd.RouteControl).ToList();
            if (stops.Count < 2) continue;
            var startDir = RouteEngine.TrainInfo(number)?.Dir; // 列車の向きは列番で決まる（走っている列車の向きも同じ）
            var cands = stops.Take(stops.Count - 1).Where(s => !(startDir is { } sd2 && PassesWithoutTrack(s, sd2))).ToList();
            if (cands.Count == 0 || DiaTime.TimeOfDay(cands[0].Dep ?? cands[0].Arr) is not { } firstDep) continue;
            list.Add((dia, number, startDir, cands, firstDep));
        }
        _spawnPlans = (all, list);
        return list;
    }

    /// <summary>
    /// 最後尾が抜けた進路は、ゲームと同じく解く（道筋からも外す）。
    /// 解いた進路は、進路の判断（RouteEngine）が抜けたのを見て送らなくなるまで、また受け取らない（<see cref="Train.PassedRoutes"/>）。
    /// </summary>
    private void Release(Train t)
    {
        var tail = t.Head - t.Length;
        while (t.Path.Count > 1 && t.Path[0].End < tail - 1)
        {
            if (t.Path[0].Route is { } r)
            {
                t.Info.GameRoutes.Remove((r.Interlock, r.Name));
                t.PassedRoutes.Add((r.Interlock, r.Name));
            }
            t.Path.RemoveAt(0);
        }
    }

    private void UpdateInfo(Train t)
    {
        var tail = t.Head - t.Length;
        // 先頭が境を越えたら、その回路にいるとする。進路に入ったとみなす条件（SyncPanelRoutes・Receive の Path[i].Start <= Head）と同じ境にそろえる。
        // 境の手前から在線にすると、盤が「列車が入った」として進路を一覧から外し、まだ入っていないとみなした列車が道筋をそこまでに縮めて在線が消える。
        // てこが倒れたままなら進路ができ直し、在線と信号が点滅する（新野崎 4L の 1541・大道寺 7R の 2210A・6L の 2095C。本番 2026-12-21）
        var circuits = t.Path.SelectMany(s => s.Circuits).Where(c => c.End > tail && c.Start < t.Head).Select(c => c.Name).Distinct().ToList();
        if (circuits.Count == 0) circuits = [t.Path[0].Circuits[^1].Name];
        var p = t.Info;
        p.TrackCircuits = circuits;
        p.Zones = _rail.Line.ZonesOf(circuits);
        if (p.Zones.Count > 0)
        {
            var center = p.Zones.Average();
            if (p.LastCenter is { } lc && Math.Abs(center - lc) > 1e-9) p.Direction = center > lc ? 1 : -1;
            p.LastCenter = center;
            p.ZonesUpdatedUtc = DateTime.UtcNow;
        }

        p.Speed = (float)(t.Speed * 3.6);
        p.ReportedSpeed = p.Speed;
        p.TraveledDistance = (float)(t.Head - t.StartHead);
        // 停車駅までの距離（走った距離で数える）。ゲームの列車と同じく、駅間のどこにいるかをダイヤグラムの線に出すため（RouteEngine の Fraction）。
        // これから行く駅（3つまで）だけ、走ったときの記録から見込み直す。過ぎた駅は、最後に見込んだ値のまま
        var ahead = 0;
        foreach (var ps in t.Plan)
        {
            if (ahead >= 3) break;
            if (Passed(t, ps)) continue;
            ahead++;
            if (EstimateDistance(t, ps) is not { } est) continue;
            if (p.Stops.FirstOrDefault(x => x.Name == ps.Name) is { } si) si.Distance = (float)(t.Head - t.StartHead + est);
        }
        p.LastReportUtc = DateTime.UtcNow;
    }

    // =========================================================================================
    // 距離の表
    // =========================================================================================

    /// <summary>
    /// 自動で出す列車の両数。ダイヤに両数が書いてあれば（運転課の臨時列車）それ。なければ列番の表（Data/TrainCars.csv）、
    /// それもなければダイヤの運行番号から両数の表（Data/UnyoCars.csv）で引く（ない運行は6両）。
    /// </summary>
    private int CarsOf(string number) =>
        _rail.DiaOf(number) is { Cars: { } dc } ? dc : _unyoCars.Of(number, _rail.DiaOf(number)?.Unyo);

    /// <summary>ダイヤに重ねる前の臨時列車の両数（<see cref="CarsOf"/> と同じ決め方。cars は指定した両数。0 は未指定）。</summary>
    public int CarsFor(string number, string unyo, int cars) => cars > 0 ? cars : _unyoCars.Of(number, unyo);

    /// <summary>その軌道回路に収まる両数。長さの表（AiTrains.json の circuitLengths）にない回路は null。</summary>
    public int? MaxCarsOn(string circuit) => _circuitLengths.TryGetValue(circuit, out var l) ? (int)(l / CarLength) : null;

    /// <summary>両数の表を読んだときのおかしな所（管理画面に出す）。</summary>
    public IReadOnlyList<string> CarsProblems => _unyoCars.Problems;

    /// <summary>軌道回路の長さ（m）。表になければ決め打ち。</summary>
    public double LengthOf(string circuit) =>
        _circuitLengths.TryGetValue(circuit, out var l) ? l : circuit.StartsWith("TH") ? DefaultStationCircuit : DefaultLineCircuit;

    /// <summary>信号機 a から b までの距離（同じ走りの記録に両方あれば）。</summary>
    private double? Distance(string a, string b)
    {
        foreach (var run in _signalRuns)
            if (run.TryGetValue(a, out var x) && run.TryGetValue(b, out var y) && y >= x) return y - x;
        return null;
    }

    /// <summary>
    /// 番線を使わずに本線を通過する駅（江ノ原信号場の通過など。ダイヤに番線がなく、駅にそのまま通る進路がある）。
    /// ここには列車を出さない。出すと、通過する列車を行き止まりや出区用の番線（江ノ原信号場の下りなら11番線）に置いて、そこから発車させてしまう
    /// （手前の駅で番線がふさがって出せないまま時刻を過ぎると、次の駅として選ばれる）
    /// </summary>
    private bool PassesWithoutTrack(DiaStop s, Dir dir) =>
        s.Stop == "通" && s.Track == null && s.StationId != null
        && _rail.Stations.TryGetValue(s.StationId, out var st) && st.Routes[dir].Through.Count > 0;

    /// <summary>番線ごとの6両停目（AiTrains.json の stops。信号機の Before m 手前、After があれば After m 先）。停目までの距離の表（/api/stop-targets）に使う。</summary>
    public IEnumerable<(string Station, Dir Dir, int Track, string Signal, double Before, double? After)> StopSignals() =>
        _stops.Select(s => (s.Station, s.Dir, s.Track, s.Signal, s.Before, s.After));

    /// <summary>
    /// その駅・番線に入るときの制限速度の変わり目（ゲームの自動運転でその番線に入った記録から）。Before は6両停目から手前への距離（m。先はマイナス）、
    /// Kmh はそこからの制限。6両停目の 800m 手前から 400m 先まで（最初の1つは 800m 手前で効いている制限）。記録がなければ空。
    /// クライアントの自動運転が、シナリオと違う番線に入るとき、ゲームの制限（シナリオの番線の進路のもの）の代わりに使う。
    /// </summary>
    public List<(double Before, double Kmh)> ApproachLimits(string station, Dir dir, int track, string signal, double before, double? after)
    {
        // 走行記録の番線は駅の設定の名前（江ノ原信号場）で書いてある。停止位置の表の駅名はダイヤの名前（江原検）なので、読み替えて探す
        var runStation = StationIdOfName(station) is { } sid && _rail.Stations.TryGetValue(sid, out var sd) ? sd.Name : station;
        for (var i = 0; i < _signalRuns.Count; i++)
        {
            if (!(_trackRuns[i].TryGetValue(station, out var tr) || _trackRuns[i].TryGetValue(runStation, out tr)) || tr != track || !_signalRuns[i].TryGetValue(signal, out var at) || _limitRuns[i].Count == 0) continue;
            var marker = after is { } a ? at + a : at - before;
            var lims = _limitRuns[i];
            var result = new List<(double, double)>();
            var from = marker - 800;
            var before0 = lims.LastOrDefault(l => l.Pos <= from);
            if (before0.Kmh > 0) result.Add((800, before0.Kmh));
            foreach (var (p, kmh) in lims)
                if (p > from && p <= marker + 400) result.Add((Math.Round(marker - p, 1), kmh));
            if (result.Count > 0) return result;
        }
        return new List<(double, double)>();
    }

    /// <summary>
    /// 駅名（駅の設定の名前か、ダイヤの駅名）から駅ID を求める。ダイヤの駅名は、駅の設定の名前と違う所がある（江原検 → 江ノ原信号場）。
    /// 分からなければ null。停目までの距離の表（<see cref="StopTargets"/>）も使う
    /// </summary>
    public string? StationIdOfName(string name)
    {
        if (_rail.Stations.Values.FirstOrDefault(s => s.Name == name) is { } st) return st.Id;
        var names = _diaStationIds; // ダイヤ（臨時列車の足し外し）が変わったら作り直す。作ったものは差し替えるだけなので、ロックなしで読める
        if (!ReferenceEquals(names.Dia, _rail.Dia))
        {
            var map = new Dictionary<string, string>();
            foreach (var d in _rail.Dia.Values)
                foreach (var s in d.Stops)
                    if (s.StationId != null) map.TryAdd(s.Name, s.StationId);
            _diaStationIds = names = new DiaStationIds(_rail.Dia, map);
        }
        return names.Map.TryGetValue(name, out var id) ? id : null;
    }

    private sealed record DiaStationIds(Dictionary<string, DiaTrain>? Dia, Dictionary<string, string> Map);
    private volatile DiaStationIds _diaStationIds = new(null, new());

    private StopSpec? FindStop(string station, Dir dir, int track) =>
        StopOf(station, dir, track) ?? (track == 0 ? StopOf(station, dir) : null);

    /// <summary>停止位置の表（_stops）の、その駅・向き・番線のもの（同じものが2つあれば先のもの）。</summary>
    private StopSpec? StopOf(string station, Dir dir, int track) => _stopByTrack.GetValueOrDefault((station, dir, track));

    /// <summary>停止位置の表（_stops）の、その駅・向きのもの（番線を問わない。いちばん先のもの）。</summary>
    private StopSpec? StopOf(string station, Dir dir) => _stopByStation.GetValueOrDefault((station, dir));

    /// <summary>
    /// 両数に合った停目が、停止位置の表（AiTrains.json の stops。6両の列車で測ったので6両停目）から何 m 手前にあるか（停止位置目標の表から）。
    /// 表にない駅・番線、その両数の停目がない（6両停目に止まる）ときは 0。
    /// 増結車がその駅で連結を待つときも 0（いちばん先の停目に止まり、後ろに列車が来て連結する。大道寺の連結位置は6両停目に止まった増結車で測った）。
    /// station はダイヤの駅名（江原検など）。track は番線（進路を扱わない駅は 0）。
    /// </summary>
    private double MarkerOffset(Train t, string station, Dir dir, int? track, bool terminal)
    {
        if (WaitsForCouple(t, terminal)) return 0;
        return _markers.Choose(dir, station, track is > 0 ? track.Value.ToString(CultureInfo.InvariantCulture) : null, t.Cars)?.Offset ?? 0;
    }

    /// <summary>増結車として連結を待つ列車か（列番が「連」で始まる、または終着で「連」の列番に折り返す。連777・連777 に折り返す 回730）。</summary>
    private bool WaitsForCouple(Train t, bool terminal) =>
        RailData.NormalizeTrain(t.Number).StartsWith('連')
        || (terminal && _rail.Turns.TurnOf(t.Dia) is { Kind: "折返", Number: { } n } && RailData.NormalizeTrain(n).StartsWith('連'));

    private void LoadDistances(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.TryGetProperty("signalRuns", out var runs))
                foreach (var r in runs.EnumerateArray())
                    if (r.TryGetProperty("signals", out var s))
                    {
                        _signalRuns.Add(s.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetDouble()));
                        _limitRuns.Add(r.TryGetProperty("limits", out var lim)
                            ? lim.EnumerateArray().Select(x => (x[0].GetDouble(), x[1].GetDouble())).ToList()
                            : new List<(double, double)>());
                        _trackRuns.Add(r.TryGetProperty("tracks", out var tr)
                            ? tr.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetInt32())
                            : new Dictionary<string, int>());
                    }
            if (root.TryGetProperty("stops", out var stops))
                foreach (var s in stops.EnumerateArray())
                    _stops.Add(new StopSpec(s.GetProperty("station").GetString()!, s.GetProperty("dir").GetString() == "down" ? Dir.Down : Dir.Up,
                        s.GetProperty("track").GetInt32(), s.GetProperty("signal").GetString()!,
                        s.TryGetProperty("before", out var b) ? b.GetDouble() : 0, s.TryGetProperty("after", out var a) ? a.GetDouble() : null,
                        s.TryGetProperty("couple", out var cp) ? cp.GetDouble() : null, s.TryGetProperty("stopB", out var sb) ? sb.GetDouble() : null));
            if (root.TryGetProperty("circuitLengths", out var lens))
                foreach (var c in lens.EnumerateObject())
                    _circuitLengths[c.Name] = c.Value.GetDouble();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "AiTrains.json を読めませんでした");
        }

        // 作り置き（読めたところまで）
        for (var i = 0; i < _signalRuns.Count; i++)
        {
            _signalRunEnds.Add(_signalRuns[i].Count > 0 ? _signalRuns[i].Values.Max() : double.NegativeInfinity);
            if (i >= _limitRuns.Count || _limitRuns[i].Count == 0) continue;
            foreach (var sig in _signalRuns[i].Keys)
                (_limitRunsBySignal.TryGetValue(sig, out var l) ? l : _limitRunsBySignal[sig] = new()).Add(i);
        }
        foreach (var s in _stops)
        {
            _stopByTrack.TryAdd((s.Station, s.Dir, s.Track), s);
            _stopByStation.TryAdd((s.Station, s.Dir), s);
        }
    }

    /// <summary>
    /// 時刻表の1駅 → 停車・通過の一覧の1駅。
    /// 列車ごとの指示（司令の臨時停車・臨時通過）が先。臨時停車は、着が書いてあれば着（臨時停車用に時刻を変えた列車）、
    /// なければ通過時刻 − 停車時間に着き、通過時刻に出る。打ち切りは <see cref="ApplyCut"/> で扱う。
    /// 指示がなければ、催物用臨停設定で臨時停車になる駅（時刻表では通過）は止まる（EventStops.Times）。
    /// 始発・終着の駅は、臨時通過にしない。
    /// </summary>
    private PlanStop PlanOf(DiaTrain dia, DiaStop s)
    {
        var ov = s.StationId != null ? _central.StopOverride(dia.Number, s.StationId) : null;
        if (ov == "停車" && s.Stop == "通")
        {
            var dep = DiaTime.TimeOfDay(s.Dep ?? s.Arr);
            return new PlanStop(s.Name, s.StationId!, true, s.Track, DiaTime.TimeOfDay(s.Arr) ?? dep - TimeSpan.FromSeconds(EventStops.DwellSeconds), dep, dia, s);
        }
        if (ov == "通過" && s != dia.Stops[0] && s != dia.Stops[^1])
            return new PlanStop(s.Name, s.StationId!, false, s.Track, null, DiaTime.TimeOfDay(s.Dep ?? s.Arr), dia, s);
        return ov == null && _routes.EventStops.Times(dia, dia.Stops.IndexOf(s)) is { } ev
            ? new PlanStop(s.Name, s.StationId!, true, s.Track, DiaTime.TimeOfDay(ev.Arr), DiaTime.TimeOfDay(ev.Dep), dia, s)
            : new PlanStop(s.Name, s.StationId!, s.Stop is "停" or "運停", s.Track, DiaTime.TimeOfDay(s.Arr), DiaTime.TimeOfDay(s.Dep), dia, s, OpStop: s.Stop == "運停" && ov != "停車");
    }

    /// <summary>
    /// 打ち切り（列車別設定の「打ち切り」。途中折返しでも入る）: その駅を終着にし、その先の駅を外す（通過する駅なら止まる駅にする。
    /// もう止まりきれなければ、そのまま）。打ち切りを外したら、外した駅を戻す。
    /// </summary>
    private void ApplyCut(Train t)
    {
        var from = t.Dwelling ? t.DwellIndex : t.PlanIndex;
        // 司令の打ち切りと、臨時列車のグループの運休（駅から先を運休）。運休は、走り出してから適用したときもその駅で終わる
        bool Cut(string station) => _central.StopOverride(t.Number, station) == "打ち切り"
            || _rail.Cancelled.TryGetValue(t.Dia.Number, out var c) && c.Kind == CancelInfo.After && c.StationId == station;
        if (t.CutStation is { } cs)
        {
            if (Cut(cs)) return;
            var ci = t.Plan.FindIndex(p => p.StationId == cs);
            if (ci >= 0 && t.CutRest != null)
            {
                t.Plan[ci] = t.Plan[ci] with { Stops = t.CutWasStop };
                t.Plan.AddRange(t.CutRest);
                _log.Note($"にぎやかし: {t.Number} の {t.Plan[ci].Name} での打ち切りを外しました");
            }
            (t.CutStation, t.CutRest, t.CutWasStop) = (null, null, false);
            t.Info.Stops = StopInfos(t.Plan);
            return;
        }
        for (var i = Math.Max(0, from); i < t.Plan.Count - 1; i++)
        {
            var p = t.Plan[i];
            if (!Cut(p.StationId)) continue;
            if (!p.Stops && !(t.Dwelling && i == t.DwellIndex))
            {
                var braking = t.Speed * t.Speed / (2 * Decel) + 10;
                if ((StopX(t, p with { Stops = true }) is { } x ? x - t.Head : EstimateDistance(t, p)) is { } dist && dist < braking) continue;
            }
            t.CutRest = t.Plan.Skip(i + 1).ToList();
            t.CutWasStop = p.Stops;
            t.CutStation = p.StationId;
            t.Plan.RemoveRange(i + 1, t.Plan.Count - i - 1);
            t.Plan[i] = p with { Stops = true };
            if (t.Info != null)
                t.Info.Stops = StopInfos(t.Plan);
            _log.Note($"にぎやかし: {t.Number} は {p.Name} で打ち切り");
            break;
        }
    }

    /// <summary>
    /// 催物用臨停設定・司令の臨時停車・臨時通過が変わったら、これから通る駅の停車・通過と時刻を作り直す。
    /// 時刻を変えた列車（浜園の特急の臨時停車の時刻など。<see cref="TempStopRetime"/>）は、新しい表の時刻を読む。
    /// 止まっている駅は、停車のまま発車時刻だけ読み直す。
    /// 新しく止まる駅が、今の速さではもう止まりきれない所なら、通過のままにする。
    /// </summary>
    private void RefreshEventStops(Train t)
    {
        var version = (_routes.EventStops.Version, _central.StopVersion, _rail.Turns.Version);
        if (t.PlanVersion == version) return;
        t.PlanVersion = version;
        var changed = false;
        var dia = _rail.Dia;
        for (var i = t.Dwelling ? t.DwellIndex : t.PlanIndex; i >= 0 && i < t.Plan.Count; i++)
        {
            var p = t.Plan[i];
            if (p.Dia is not { } pd || p.Src is not { } src) continue;
            if (dia.GetValueOrDefault(pd.Number) is { } cur && !ReferenceEquals(cur, pd)
                && cur.Stops.FirstOrDefault(x => x.StationId == src.StationId) is { } cs)
                (pd, src) = (cur, cs);
            if (t.Dwelling ? i == t.DwellIndex : i == 0 && t.PlanIndex == 0)
            {
                // 止まっている駅・まだ出ていない最初の駅: 発車時刻だけ（臨時停車の駅でも、書いてある発時刻＝通過時刻に出る）
                t.Plan[i] = p with { Dep = DiaTime.TimeOfDay(src.Dep) ?? p.Dep, Dia = pd, Src = src };
                continue;
            }
            var np = PlanOf(pd, src);
            if (np == p) continue;
            if (np.Stops && !p.Stops)
            {
                var braking = t.Speed * t.Speed / (2 * Decel) + 10;
                if ((StopX(t, np) is { } x ? x - t.Head : EstimateDistance(t, np)) is { } dist && dist < braking) continue;
            }
            t.Plan[i] = np;
            if (np.Stops == p.Stops && np.OpStop == p.OpStop) continue;
            changed = true;
            if (np.Stops != p.Stops) _log.Note($"にぎやかし: {t.Number} {p.Name} を{(np.Stops ? "臨時停車" : "通過")}にしました");
        }
        if (SyncExtraStops(t)) changed = true;
        if (changed && t.Info != null)
            t.Info.Stops = StopInfos(t.Plan);
    }

    /// <summary>
    /// 時刻表に載っていない駅（準急の羽衣橋など、進路を扱わない駅）の、司令の臨時停車（停車・運転停車）。
    /// これから通る隣どうしの駅の間にあれば、止まる駅として足す（時刻はないので、最低の停車時間だけ止まって出る）。外したら、まだ着いていなければ除く。
    /// 今の速さではもう止まりきれない所なら足さない。足した・除いたら true。
    /// </summary>
    private bool SyncExtraStops(Train t)
    {
        var from = t.Dwelling ? t.DwellIndex + 1 : t.PlanIndex;
        if (from < 0) return false;
        var changed = false;
        var chain = _rail.Line.StationIds;
        int Ci(string id) { for (var k = 0; k < chain.Count; k++) if (chain[k] == id) return k; return -1; }
        string NumberAt(int i) => t.Plan[Math.Min(i, t.Plan.Count - 1)].Dia?.Number ?? t.Dia.Number;
        bool Wanted(string number, string station) => _central.StopOverride(number, station) is "停車" or "運転停車";
        // 外した臨時停車を除く
        for (var i = t.Plan.Count - 1; i >= from; i--)
        {
            var p = t.Plan[i];
            if (!p.Extra || Wanted(NumberAt(i + 1), p.StationId)) continue;
            t.Plan.RemoveAt(i);
            changed = true;
            _log.Note($"にぎやかし: {t.Number} {p.Name} の臨時停車を外しました");
        }
        // 隣どうしの駅の間の、時刻表にない駅
        for (var i = Math.Max(from, 1); i < t.Plan.Count; i++)
        {
            var (a, b) = (Ci(t.Plan[i - 1].StationId), Ci(t.Plan[i].StationId));
            if (a < 0 || b < 0 || Math.Abs(a - b) < 2) continue;
            var number = NumberAt(i);
            var step = b > a ? 1 : -1;
            var add = new List<PlanStop>();
            for (var k = a + step; k != b; k += step)
            {
                var id = chain[k];
                if (_rail.Stations.TryGetValue(id, out var sd) && sd.RouteControl) continue;
                if (!InArea(id) || !Wanted(number, id) || t.Plan.Any(x => x.StationId == id)) continue;
                var np = new PlanStop(_rail.Line.StationName(id), id, true, null, null, null, Extra: true,
                    OpStop: _central.StopOverride(number, id) == "運転停車");
                if (i == from)
                {
                    var braking = t.Speed * t.Speed / (2 * Decel) + 10;
                    if ((StopX(t, np) is { } x ? x - t.Head : EstimateDistance(t, np)) is { } dist && dist < braking) continue;
                }
                add.Add(np);
            }
            if (add.Count == 0) continue;
            t.Plan.InsertRange(i, add);
            foreach (var np in add) _log.Note($"にぎやかし: {t.Number} {np.Name} を臨時停車にしました（時刻表にない駅）");
            i += add.Count;
            changed = true;
        }
        return changed;
    }

    // =========================================================================================
    // 型
    // =========================================================================================

    /// <summary>番線ごとの停止位置。CoupleBefore・StopBBefore は連結する列車の連結位置・停B（信号機の手前 m）。</summary>
    private sealed record StopSpec(string Station, Dir Dir, int Track, string Signal, double Before, double? After, double? CoupleBefore = null, double? StopBBefore = null);
    private sealed record SegCircuit(string Name, double Start, double End);
    private sealed record Seg(string? Signal, RouteDef? Route, double Start, double End, List<SegCircuit> Circuits);
    /// <summary>
    /// 停車・通過の一覧の1駅。Dia・Src は、時刻表のどの駅から作ったか（催物用臨停設定が変わったら作り直す。出す駅・折り返しの最初の駅は null）。
    /// Stops は止まる駅、OpStop はそのうち運転停車（客扱いをしない。ダイヤの「運停」。発車時刻になるまで出ないのは、ほかの停車と同じ）。
    /// Extra は、時刻表にない駅に足した司令の臨時停車（<see cref="SyncExtraStops"/>）。
    /// </summary>
    private sealed record PlanStop(string Name, string StationId, bool Stops, int? Track, TimeSpan? Arr, TimeSpan? Dep, DiaTrain? Dia = null, DiaStop? Src = null, bool OpStop = false, bool Extra = false);

    /// <summary>
    /// 停車・通過の一覧を、ほかの参加者と同じ形（ゲームの stopType）にする。運転停車は StopForOperation（プレイヤーの列車と同じく、進路の判断は
    /// 止まる駅として扱い、表示は「運転停車」）
    /// </summary>
    private static List<StopInfo> StopInfos(IEnumerable<PlanStop> plan) =>
        plan.Select(p => new StopInfo { Name = p.Name, StopType = !p.Stops ? "Passing" : p.OpStop ? "StopForOperation" : "StopForPassenger" }).ToList();

    private sealed class Train
    {
        public required string Id { get; init; }
        public int Seq { get; init; }
        public required string Number { get; set; }
        public required DiaTrain Dia { get; set; }
        public string? Shown { get; set; }
        public DateTime? UnplacedSince { get; set; } // 終点で、後運用の列番のユーザーの位置を待ち始めた時刻
        public string? NextUser { get; set; }     // 終点で終わったときの、ユーザーが走らせる次の列番（HandOver）
        public Dir Dir { get; set; }
        public int Cars { get; set; }
        public double Length { get; set; }
        public int CoupleStage { get; set; }      // 連結: 0 まだ・1 停B で停止中・2 連結位置へ・3 連結した
        public DateTime CoupleStopUtc { get; set; }
        public required string StartStation { get; set; }
        public int StartTrack { get; set; }
        public PlayerInfo Info { get; set; } = null!;
        public List<Seg> Path { get; } = new();
        public List<PlanStop> Plan { get; } = new();
        public int PlanIndex { get; set; }
        public double Head { get; set; }
        public double StartHead { get; set; }
        public double Speed { get; set; } // m/s
        public double PathEnd => Path[^1].End;
        public bool Blocked { get; set; }
        public string? EndSignal { get; set; }
        public HashSet<string> RedSignals { get; set; } = new();
        /// <summary>
        /// 信号制御盤から写した進路（Info.GameRoutes のうち、盤の一覧から入れたもの）。引き継いだ在線が持っていた、自分のものでない進路も入れる
        /// （盤の一覧になければ、次に SyncPanelRoutes が消す。入れないと、誰も消さないまま残る）
        /// </summary>
        public HashSet<(string Interlock, string Route)> PanelRoutes { get; } = new();
        /// <summary>
        /// 最後尾が抜けて解いた進路のうち、進路の判断がまだ送ってくるもの（送らなくなったら外す）。
        /// 進路の判断は在線の報告を見てから解くので、解いたあとも少しの間は送ってくる。その間に受け取ると「開いている自分の進路」として
        /// 道筋の先に足し直し、来た道を引き返してしまう（大道寺 Y線 → 4番線の 1881C: 番線で 6L を待つ間に、通り過ぎた入換 29LD の 44T へ戻り、
        /// 入換28L の手前で止まったまま 44T をふさいで、後ろの列車が詰まった）。
        /// </summary>
        public HashSet<(string Interlock, string Route)> PassedRoutes { get; } = new();
        public bool Received { get; set; }
        public HashSet<(int First, int Last)> ReceivedRanges { get; } = new();
        public bool BrakingForProtection { get; set; }
        /// <summary>踏切の特発で止まる・止まっている踏切（AiTrains.Crossing.cs）。止まる所は CrossingStopX、そこまでのブレーキは CrossingDecel。</summary>
        public string? CrossingHold { get; set; }
        public double CrossingStopX { get; set; }
        public double CrossingDecel { get; set; }
        /// <summary>特発が復帰してから、動き出すまでに確かめる残り（ロープレ時刻の秒）。</summary>
        public double CrossingConfirmLeft { get; set; }
        /// <summary>復帰を確かめ終え、列車無線で運転再開の許可を待っている（AiTrains.Voice.cs）。</summary>
        public bool CrossingReadySent { get; set; }
        /// <summary>司令員の「その場で待機」で止まっている（AiTrains.Voice.cs）。運転再開の指示まで動かない。</summary>
        public bool VoiceHold { get; set; }
        public bool Dwelling { get; set; }
        /// <summary>折り返した列車が、番線に着いてから発車しない時間（秒。折り返しでなければ 0）。</summary>
        public int TurnHoldSeconds { get; set; }
        /// <summary>今の番線に着いたロープレ時刻（折り返しの停車を数える）。</summary>
        public TimeSpan? ArrivedGame { get; set; }
        /// <summary>折り返しの停車で待っている（遅れに数えない）。</summary>
        public bool TurnHolding { get; set; }
        /// <summary>引上線で止める長さ（秒）。終わりの時刻は <see cref="PlayerInfo.TurnbackWorkUntil"/>。</summary>
        public int SidingHoldSeconds { get; set; }
        public int DwellIndex { get; set; }
        public DateTime ArrivedUtc { get; set; }
        public bool DepartureAsked { get; set; }
        public bool WantDeparture { get; set; }
        public bool CanRequestDeparture { get; set; }
        public string? RouteMessage { get; set; }
        public string? PlanDetail { get; set; }
        public DateTime? FinishedUtc { get; set; }
        /// <summary>遅れから引く、人が止めている・ユーザーの列車のせいで待っている分（ロープレ時刻の秒）。RemoveIfLate で使う。</summary>
        public double ExcusedSeconds { get; set; }
        /// <summary>ダイヤからの遅れ（ロープレ時刻の秒。人が止めている分は引いたもの）。分からなければ null。周期ごとに RemoveIfLate が決める。</summary>
        public double? LateSeconds { get; set; }
        /// <summary>この周期に速度規制で下がった速さの割合（0〜1）。遅れから引く分に使う。</summary>
        public double RestrictionSlow { get; set; }
        /// <summary>遅れが10分を超えたが、司令員の出勤中なので消していない（運休の候補。司令用管理画面に出す）。</summary>
        public bool CancelCandidate { get; set; }
        public string Status { get; set; } = "";
        public string LoggedStatus { get; set; } = ""; // 状態の記録（logs/ai-*.log）に最後に書いた状態
        public bool Auto { get; init; }
        public DateTime? ExitUtc { get; set; }    // 三郷から線区の外へ出て消す時刻
        public bool Shunting { get; set; }        // 入換（引上げ）中
        public double ShuntStartHead { get; set; }
        public PlanStop? ShuntStation { get; set; }
        public bool PlatformShunt { get; set; }   // 入換（Shunting）が、駅扱いで番線を移るもの（列番は変えない）
        public bool PlatformShifted { get; set; } // その入換を終え、出発する番線へ戻るのを待っている・戻っている
        public bool ShuntMoved { get; set; }      // 引上線から番線へ、道筋が延びた
        public bool FromShunt { get; set; }       // 引上線から折り返した（ホームへの入換を待つ。発車時刻まで止まらずに番線へ入る）
        public bool Parked { get; set; }          // 構内入換で引上げ線に入り、次の指示を待って留置中（Shunting のまま）
        public DateTime ShuntAskedUtc { get; set; }
        public bool AskShunt { get; set; }        // 番線への入換をこれから要求する（ダイヤ運転中でないとき）
        public bool StableTurned { get; set; }    // 留置線へ入れる引上げで、引き上げた線（大道寺の X線）で向きを変えた（次に止まった所で列番を変える）
        public string? ShuntOrigin { get; set; }  // 列番を変えた（入換を始める）軌道回路（大道寺の 5番線 TH65_5T）
        public bool MidTurned { get; set; }       // 留置線から番線への入換で、途中の線（X線・Y線）で向きを変えた
        public bool MidLine { get; set; }         // 駅間など、番線でない所から走り出した（継続乗務の在線を引き継いだ）。最初の駅で発車待ちにしない
        public (long, int, int)? PlanVersion { get; set; } // 停車・通過の一覧に入れた催物用臨停設定・司令の臨時停車・ダイヤの版
        public string? CutStation { get; set; }   // 打ち切り（列車別設定・途中折返し）の駅。そこを終着にしている
        public List<PlanStop>? CutRest { get; set; } // 打ち切りで外した、その先の駅（打ち切りを外したら戻す）
        public bool CutWasStop { get; set; }      // 打ち切りの駅は、もとは止まる駅だったか
        // ここから下は駅係員の画面に映すための控え（AiTrains.Motion.cs）。走りには使わない
        public double? MotionTarget { get; set; }     // 今めがけている止まる位置（道筋の上）
        public bool MotionTargetIsStop { get; set; }  // それが停車駅の停止位置
        public bool MotionEmergency { get; set; }     // 防護無線・「その場で待機」の強いブレーキ
        public MotionSpot? Spot { get; set; }         // 近づいている（止まっている・過ぎたばかりの）駅
    }
}
