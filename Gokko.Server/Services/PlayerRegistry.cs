using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Text;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>参加中のプレイヤー1人分の状態。読むときは <see cref="PlayerRegistry.Snapshot"/> の複製を使う。</summary>
public sealed class PlayerInfo
{
    public required string ConnectionId { get; set; }

    /// <summary>ログインしている乗務員の社員番号。</summary>
    public string CrewId { get; set; } = "";
    public DateTime JoinedUtc { get; init; }
    public string TrainNumber { get; set; } = "";
    public bool TrainCrewConnected { get; set; }
    public bool InGame { get; set; }

    /// <summary>
    /// 信号制御盤・在線位置の画面・進路の判断が「在線している列車」として数える人か。在線を共有していて（踏切だけは除く）、運転画面にいて、
    /// ゲームとつながり、列番があり、連結で消えていない。数える条件をここ1か所にして、画面ごとに在線が食い違わないようにする。
    /// </summary>
    public bool CountsAsOnTrack => Mode == ShareMode.Shared && InGame && TrainCrewConnected && TrainNumber.Length > 0 && CoupledInto == null;
    public List<string> TrackCircuits { get; set; } = new();

    /// <summary>踏んでいる軌道回路から求めた、路線上の位置（駅=偶数、駅間=奇数）。</summary>
    public List<int> Zones { get; set; } = new();

    /// <summary>進行方向: 1=ゾーンの番号が大きくなる向き、-1=小さくなる向き、0=不明。</summary>
    public int Direction { get; set; }

    public double? LastCenter { get; set; }
    public DateTime LastReportUtc { get; set; }

    /// <summary>クライアントが測った通信状況（最後の報告。報告ごとに新しいものに置き換えるので、複製で共有してよい）。</summary>
    public LinkHealth? Link { get; set; }

    // ---- 在線共有モード ----
    public ShareMode Mode { get; set; }
    /// <summary>車両ごとの形式（運転士のクライアントが送る。列車走行位置の編成に出す）。</summary>
    public string[] CarModels { get; set; } = [];
    /// <summary>車両ごとの乗車率（%。CarModels と同じ並び）。</summary>
    public float[] CarLoads { get; set; } = [];
    /// <summary>編成平均乗車率（%、表示用の丸め前）。取得できないときは null。</summary>
    public decimal? AverageOccupancy { get; set; }
    public List<StopInfo> Stops { get; set; } = new();
    public float TraveledDistance { get; set; }
    /// <summary>踏んでいる軌道回路が最後に変わった報告での、走った距離（m）と速度（km/h）。在線の記録に書き、回路の長さを出すのに使う。</summary>
    public float? CircuitsChangedDistance { get; set; }
    public float CircuitsChangedSpeed { get; set; }
    public float NextStationDistance { get; set; }

    /// <summary>駅係員の放送の範囲を決める位置: 近づいている駅（停目の表の駅名）・方向・番線と、先頭から6両停目までの残り（m）。駅名が空なら分からない。</summary>
    public string PlatformStation { get; set; } = "";
    public string PlatformDir { get; set; } = "";
    public string PlatformTrack { get; set; } = "";
    public float PlatformRemaining { get; set; }

    /// <summary>先頭から、この列車の両数の停止位置までの残り（m）。引き継ぎの会話の範囲に使う。分からなければ null。</summary>
    public float? StopRemaining { get; set; }

    /// <summary>引き継ぎの会話に対応したクライアントか（最後の報告）。</summary>
    public bool HandoverTalk { get; set; }

    /// <summary>ブレーキが入っているか（最後の報告）。</summary>
    public bool BrakeOn { get; set; }

    /// <summary>交代ボタンで運転を引き継ぎ、まだ動き出していない（停止位置が分からなくても、会話の範囲にいるとみなす）。</summary>
    public bool TookOver { get; set; }
    public bool DoorsOpen { get; set; }

    public float Speed { get; set; }
    /// <summary>報告された速度（km/h。モードによらずいつも入れる。内線電話で、運転士が止まっているかを見る）。</summary>
    public float ReportedSpeed { get; set; }
    public HashSet<(string Interlock, string Route)> GameRoutes { get; set; } = new();
    public Dictionary<string, int> TrackChoices { get; set; } = new();
    public Dictionary<string, int> EndChoices { get; set; } = new();

    // ---- 継続乗務 ----

    /// <summary>継続乗務ボタンが押されているか（最後の報告）。</summary>
    public bool ContinueDuty { get; set; }

    /// <summary>列車番号を手入力したか（最後の報告）。ダイヤ運転中は、手入力していない列車を出現させない。</summary>
    public bool TrainNumberTyped { get; set; }


    /// <summary>出現待ちの理由（継続乗務の開始番線が違う）。あれば、サーバーの列車として扱わない。</summary>
    public string? AppearReason { get; set; }

    /// <summary>位置（ゾーン）が分かっていた最後の時刻。データにない回路を踏んでいる間は、前の位置を保つ。</summary>
    public DateTime ZonesUpdatedUtc { get; set; }

    /// <summary>
    /// 連結された増結車（ユーザーが運転している 連777 など）なら、連結した列車の列番（777）。親の列車が同じ軌道回路に入った時点で入る。
    /// この間は在線を出さない（<see cref="PlayerRegistry.Snapshot"/> で踏んでいる回路を空にする。その回路には親の列番が出る）。
    /// 運転画面を出る・列番が変わると外す。
    /// </summary>
    public string? CoupledInto { get; set; }

    /// <summary>運転士が「無視して続ける」を選んだ受け付けの確かめ（ワープの疑い・交代前）。運転画面を出る・列番が変わると外す。</summary>
    public bool IgnoreWarp { get; set; }
    public bool IgnoreHandover { get; set; }
    /// <summary>「無視して続ける」を、自動運転の列車を待っているとき（<see cref="PlayerRegistry.AiArrivalPrefix"/>）に選んだ。</summary>
    public bool IgnoreAiArrival { get; set; }

    /// <summary>この列車が引き継いだ在線の接続ID（継続乗務の在線を自動運転の列車が引き継いだとき）。進路・駅の状態をそこから移す。</summary>
    public string? TakesOver { get; set; }

    // ---- 入換で動かす（X線入換など） ----

    /// <summary>入換で動かす状態（<see cref="ShuntMoveState"/>）。</summary>
    public ShuntMoveState ShuntMove { get; set; }

    /// <summary>入換で動かす場所の名前（"X線" など。<see cref="PlayerRegistry.ShuntSpots"/>）。</summary>
    public string? ShuntSpot { get; set; }

    /// <summary>
    /// 残した在線につなぎ直したあと、この時刻まで、ゲームの中だけで動かすのに使った進路（藤江13L・大道寺32LE）がゲームに残っていれば消す
    /// （残すと、そこから出る入換の進路が競合で開通しない）。
    /// </summary>
    public DateTime ShuntCleanupUntilUtc { get; set; }

    /// <summary>
    /// 入換で動かしている人の、残した在線の列番（<see cref="PlayerRegistry.Snapshot()"/> の複製にだけ入れる）。
    /// ゲームの中だけで走っている間、ゲームに入れた列番は残した在線と違うことがあるので、ユーザーの列車はこの列番で数える。
    /// </summary>
    public string? ShuntTrain { get; set; }

    /// <summary>ユーザーの列車として数える列番（入換で動かしている人は、残した在線の列番）。</summary>
    public string CountedTrainNumber => ShuntTrain ?? TrainNumber;

    /// <summary>自動運転の列車が引上線で折り返し作業を終える時刻（ロープレ時刻）。それまで入換の進路を要求しない。</summary>
    public TimeSpan? TurnbackWorkUntil { get; set; }

    public PlayerInfo Clone()
    {
        var copy = (PlayerInfo)MemberwiseClone();
        copy.TrackCircuits = new List<string>(TrackCircuits);
        copy.Zones = new List<int>(Zones);
        copy.Stops = new List<StopInfo>(Stops);
        copy.GameRoutes = new HashSet<(string, string)>(GameRoutes);
        copy.TrackChoices = new Dictionary<string, int>(TrackChoices);
        copy.EndChoices = new Dictionary<string, int>(EndChoices);
        return copy;
    }
}

/// <summary>
/// 入換で動かす状態。シナリオのない場所（X線など）へは、在線をそこに残したまま、ゲームの中だけで別のシナリオから走って行く。
/// Leaving（ボタンを押した。運転画面を出ると在線を残す）→ 残した在線は Parked、ゲームの列車は Moving（サーバーの列車にしない・在線を出さない）
/// → 「X線停車中」を押すと、残した在線につなぎ直す。
/// </summary>
public enum ShuntMoveState { None, Leaving, Moving, Parked }

/// <summary>
/// 入換で動かす場所。Circuit に止まっている列車がボタンを押せる。Start は始めるシナリオ（お知らせ用）、StartShort はボタンに出す短い言い方。
/// Routes は、ゲームの中だけで走るときにこの人のゲームに開通させる進路。
/// </summary>
public sealed record ShuntSpot(string Name, string Circuit, string Start, string StartShort, (string Interlock, string Route)[] Routes);

/// <summary>入換で動かすボタンの表示。Label は改行で2行にすることがある。CanCancel なら入換の途中（取消ボタンも出す）。</summary>
public sealed record ShuntButton(string Label, bool Enabled, bool CanCancel = false);

/// <summary>参加中のプレイヤーの一覧。SignalR の接続ごとに1人。</summary>
public sealed class PlayerRegistry(GameData data, CentralControl central)
{
    /// <summary>ダイヤ運転中に列車番号を手入力していない列車の、出現待ちの理由。</summary>
    public const string NeedTypedNumber = "ダイヤ運転中は列車番号を手入力してください（シナリオの列番は使いません）";

    // ---- 強制切断（管理画面・ダイヤグラムの設定画面から） ----
    private readonly ConcurrentDictionary<string, bool> _kicked = new();

    /// <summary>参加者を強制的に切断する（次の報告のときに接続を切る）。参加していなければ false。</summary>
    public bool Kick(string connectionId)
    {
        if (!_players.ContainsKey(connectionId)) return false;
        _kicked[connectionId] = true;
        Changed?.Invoke($"強制切断: {(_players.TryGetValue(connectionId, out var p) ? p.TrainNumber : "")}（{connectionId[..Math.Min(6, connectionId.Length)]}）");
        return true;
    }

    public bool IsKicked(string connectionId) => _kicked.ContainsKey(connectionId);

    private const int MaxCircuits = 200;
    private const int MaxNameLength = 64;

    private readonly ConcurrentDictionary<string, PlayerInfo> _players = new();

    public int Count => _players.Count;

    /// <summary>参加している接続の ID（継続乗務の在線・自動運転の列車は入れない）。列車無線の音声の宛先を決めるのに使う（全員の複製を作らない）。</summary>
    public List<string> ConnectionIds() => _players.Keys.ToList();

    public void Add(string connectionId, ShareMode mode, string crewId = "")
    {
        var now = DateTime.UtcNow;
        _players[connectionId] = new PlayerInfo { ConnectionId = connectionId, CrewId = crewId, JoinedUtc = now, LastReportUtc = now, Mode = mode };
    }

    public bool IsJoined(string connectionId) => _players.ContainsKey(connectionId);

    /// <summary>退出。継続乗務ボタンを押したまま運転中だったら、在線を残す（つなぎ直して同じ番線から始めれば引き継ぐ）。</summary>
    /// <summary>
    /// 参加者を外す。ダイヤ運転中・継続乗務などでは、その場所に在線を残す（継続乗務の在線）。
    /// leaveGhost が false なら残さない（自動運転の車掌が車掌に戻るとき。列車はそのまま同じ列番で走り続けるので、残すと同じ列番が2本になる）。
    /// ダイヤ運転中に強制切断した人の在線は、次の乗務員を待たず、すぐに自動運転の列車が引き継ぐ（<see cref="Ghost.TakeNow"/>）。
    /// </summary>
    public void Remove(string connectionId, bool leaveGhost = true)
    {
        var kicked = _kicked.TryRemove(connectionId, out _);
        if (!_players.TryRemove(connectionId, out var p)) return;
        lock (p)
            if (leaveGhost && (!kicked || central.DiaMode) && (p.ContinueDuty || central.DiaMode || p.ShuntMove == ShuntMoveState.Leaving) && p.Mode == ShareMode.Shared && p.InGame && p.TrackCircuits.Count > 0 && p.TrainNumber.Length > 0
                && p.AppearReason == null && p.CoupledInto == null && !LeavesLine(p))
                AddGhost(p, !kicked && p.ShuntMove == ShuntMoveState.Leaving ? p.ShuntSpot : null, takeNow: kicked);
    }

    /// <summary>連結: 増結車（ユーザーが運転している列車）を、親の列車に連結したことにする（在線を消す）。参加していなければ false。</summary>
    public bool Couple(string connectionId, string parent)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return false;
        string child;
        lock (p)
        {
            if (p.CoupledInto != null) return false;
            p.CoupledInto = parent;
            child = p.TrainNumber;
        }

        Changed?.Invoke($"連結: {child} は {parent} に連結したので、在線を消しました");
        return true;
    }

    public PlayerInfo? Get(string connectionId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return null;
        lock (p) return p.Clone();
    }

    /// <summary>参加中のプレイヤーと、継続乗務で残している在線（接続IDが <see cref="GhostPrefix"/> で始まる）。</summary>
    public List<PlayerInfo> Snapshot() => Snapshot(virtualTrains: true);

    /// <summary>
    /// 参加者と、継続乗務で残した在線だけの複製（自動運転の列車は入れない）。
    /// 自動運転の列車の周期（0.2秒）が、ユーザーの列車を調べるためだけに、自分の列車まで毎回複製しないようにする。
    /// </summary>
    public List<PlayerInfo> SnapshotWithoutVirtualTrains() => Snapshot(virtualTrains: false);

    private List<PlayerInfo> Snapshot(bool virtualTrains)
    {
        var list = new List<PlayerInfo>();
        var parked = ParkedShuntGhosts();
        PlayerInfo Copy(PlayerInfo p)
        {
            PlayerInfo c;
            lock (p) c = p.Clone();
            c.ShuntTrain = ShuntGhostIn(parked, c)?.Info.TrainNumber;
            // 連結された増結車は在線を出さない（親の列車の在線だけにする）
            // 入換で動かしている列車（ゲームの中だけで X線へ走っている）も出さない。サーバーでは X線に残した在線のまま
            // 自動運転の列車が着くのを待っている列車（StandInPrefix・AiArrivalPrefix）も出さない。その間は自動運転の列車がその列車として走り、
            // その列車や先の列車がこの番線に入ってくる。在線を出すと、その列車の信号が R になって詰まる
            if (c.CoupledInto != null || c.ShuntMove == ShuntMoveState.Moving || IsStandInWaiting(c)) (c.TrackCircuits, c.Zones) = (new List<string>(), new List<int>());
            return c;
        }
        list.AddRange(_players.Values.Select(Copy));

        lock (_ghosts)
        {
            ExpireGhosts();
            list.AddRange(_ghosts.Values.Select(g => g.Info.Clone()));
        }

        if (virtualTrains && VirtualTrains?.Invoke() is { } ai)
        {
            // 自動運転の列車がもう引き継いだ在線は、外される前でも数えない（引き継ぎの瞬間に、在線が2本になったり途切れたりしない）
            var trains = ai.ToList();
            var taken = trains.Where(t => t.TakesOver != null).Select(t => t.TakesOver!).ToHashSet();
            if (taken.Count > 0) list.RemoveAll(p => p.ConnectionId.StartsWith(GhostPrefix) && taken.Contains(p.ConnectionId));
            // 駅で待っていたユーザーの列車が自動運転の列車を引き継ぐ瞬間も、どちらか1本だけにする。AiTrains は、引き継がせて（HandOver）から自動運転の列車を外す:
            // 参加者を複製したあとで引き継いでいたら、複製し直す（しないと、待っている人だけが残って在線が途切れ、対向列車の進路が開く）。
            // 引き継がれた自動運転の列車は、外される前でも数えない
            for (var i = 0; i < list.Count; i++)
                if (IsStandInWaiting(list[i]) && _players.TryGetValue(list[i].ConnectionId, out var waiting) && Copy(waiting) is { TakesOver: not null } now && !IsStandInWaiting(now)) list[i] = now;
            var handed = list.Where(p => p.TakesOver?.StartsWith(AiPrefix, StringComparison.Ordinal) == true).Select(p => p.TakesOver!).ToHashSet();
            if (handed.Count > 0) trains.RemoveAll(t => handed.Contains(t.ConnectionId));
            list.AddRange(trains);
        }
        return list;
    }

    /// <summary>
    /// ログインしている乗務員が、運転画面で運転している列車（社員番号, 入力している列番）。継続乗務で残した在線も含む。
    /// 並びは <see cref="Snapshot"/> と同じ。画面の API が、これだけのために全員ぶんの複製（Snapshot）を作らないようにする。
    /// </summary>
    public List<(string CrewId, string Train)> CrewTrains()
    {
        var list = new List<(string, string)>();
        var parked = ParkedShuntGhosts();
        foreach (var p in _players.Values)
            lock (p)
                // 入換で動かしている人（残した在線がある）は、ゲームに入れた列番ではなく、残した在線（下で足す）の列番で数える
                if (p.CrewId.Length > 0 && p.InGame && p.TrainNumber.Length > 0 && ShuntGhostIn(parked, p) == null) list.Add((p.CrewId, p.TrainNumber));
        lock (_ghosts)
        {
            ExpireGhosts();
            foreach (var g in _ghosts.Values)
                if (g.Info.CrewId.Length > 0 && g.Info.InGame && g.Info.TrainNumber.Length > 0) list.Add((g.Info.CrewId, g.Info.TrainNumber));
        }
        return list;
    }

    // ---- にぎやかしの列車（AiTrains。接続IDが AiPrefix で始まる） ----

    public const string AiPrefix = "AI/";

    /// <summary>にぎやかしの列車の在線（AiTrains が入れる）。Snapshot に混ぜる。</summary>
    public Func<IEnumerable<PlayerInfo>>? VirtualTrains { get; set; }

    /// <summary>人のいない参加者（継続乗務の残した在線・にぎやかしの列車）か。</summary>
    public static bool IsVirtual(string connectionId) => connectionId.StartsWith(GhostPrefix) || connectionId.StartsWith(AiPrefix);

    // ---- 継続乗務: 運転画面を出たあとも、最後の在線位置を5分間残す ----

    public const string GhostPrefix = "継続/";
    public static readonly TimeSpan GhostLife = TimeSpan.FromMinutes(5);

    public sealed record Ghost(string Id, string Owner, PlayerInfo Info, DateTime SinceUtc, DateTime UntilUtc)
    {
        /// <summary>赤山町1番線に着いてゲームを終えた、三郷へ向かう上り列車（<see cref="ArrivedAtExit"/>）。乗務員を待たず、すぐに自動運転の列車が引き継ぐ。</summary>
        public bool RunOn { get; init; }

        /// <summary>次の乗務員を待たず、すぐに自動運転の列車が引き継ぐ（強制切断した人の列車）。</summary>
        public bool TakeNow { get; init; }
    }

    private readonly Dictionary<string, Ghost> _ghosts = new();

    public event Action<string>? Changed;

    /// <summary>
    /// 出現待ちの理由の頭: 三郷から来る下りの列車を、ユーザーが赤山町で始めた（ゲームは三郷から始められない）。
    /// 自動運転の同じ列番の列車が三郷から走って赤山町に着くまで、出現待ちにして在線も出さない。着いたら AiTrains が引き継がせる（HandOver）
    /// </summary>
    public const string StandInPrefix = "三郷から来る自動運転の ";

    /// <summary>
    /// 出現待ちの理由の頭: ユーザーが始めた駅・番線へ、同じ列番（か、その番線で折り返してこの列番になる）自動運転の列車がこれから着く。
    /// 着いて止まるまで出現待ちにし、着いたら AiTrains が引き継がせる（HandOver）。「無視して続ける」を選べる
    /// </summary>
    public const string AiArrivalPrefix = "自動運転の ";

    /// <summary>自動運転の列車が着くのを待っている列車か（赤山町・そのほかの駅）。</summary>
    public static bool IsStandInWaiting(PlayerInfo p) => IsEdgeWaiting(p) || p.AppearReason?.StartsWith(AiArrivalPrefix, StringComparison.Ordinal) == true;

    /// <summary>赤山町で、三郷から来る自動運転の列車を待っている列車か。</summary>
    public static bool IsEdgeWaiting(PlayerInfo p) => p.AppearReason?.StartsWith(StandInPrefix, StringComparison.Ordinal) == true;

    /// <summary>
    /// 駅で始まるのを待っていて、まだ在線を出していない列車か（交代前・列番の手入力待ちで止まっている）。ほかの列車の信号の計算には在線を入れない:
    /// 入れると、引き継ぐ列車や着く列車の場内が停止のままになる（12/24 館浜3番で、交代を待つ 1382C が 1383C を止めた）。
    /// 位置がおかしい出現待ち（踏みつぶし・ワープの疑い・開始番線違いなど）と、走っている列車は、在線があるものとして入れる
    /// </summary>
    public static bool NotYetOnTrack(PlayerInfo p) =>
        (p.AppearReason == NeedTypedNumber || p.AppearReason?.StartsWith(HandoverPrefix, StringComparison.Ordinal) == true) && Math.Abs(p.ReportedSpeed) < 1;

    // ---- 在線の報告を受け付けない場合（同じ列番が2本になる・在線が飛ぶのを、入り口で止める） ----
    // 踏みつぶし（ほかの列車がいる回路に出た）と鎖錠中（ほかの列車の進路がかかった回路に出た）は RouteEngine が見る（AppearBlocker）。
    // ここでは、運番（列番から求めた運行番号）で見る2つ。どちらも運転士が「無視して続ける」を選べる

    /// <summary>出現待ちの理由の頭: 同じ運番の残した在線から離れた回路に出た。</summary>
    public const string WarpPrefix = "ワープの疑い: ";

    /// <summary>出現待ちの理由の頭: 同じ運番（同じ列番）の列車を、ほかの運転士がまだ動かしている。</summary>
    public const string HandoverPrefix = "交代前: ";

    /// <summary>運転士が「無視して続ける」を選べる出現待ちか。</summary>
    public static bool IsIgnorable(string? reason) =>
        reason != null && (reason.StartsWith(WarpPrefix, StringComparison.Ordinal) || reason.StartsWith(HandoverPrefix, StringComparison.Ordinal) || reason.StartsWith(AiArrivalPrefix, StringComparison.Ordinal));

    /// <summary>同じ運番でも別の編成で走る2つの列番か（特発臨で車両を交換した運行。Program.cs で CarAssign につなぐ）。</summary>
    public Func<string, string, bool>? DifferentCars { get; set; }

    /// <summary>
    /// ダイヤにある列番の運行番号（後運用の差し替え・途中折返しを反映。Program.cs で TurnChanges につなぐ）。ダイヤになければ null。
    /// 参加者のロックの中から呼ぶので、つなぐ先は参加者の一覧を呼ばないこと。
    /// </summary>
    public Func<string, string?>? DiaUnyo { get; set; }

    /// <summary>列番の運番。ダイヤにない列番は、列番の付け方から求める。解・連の列車など、読めなければ null。</summary>
    private string? UnyoOf(string number)
    {
        var n = NormalizeTrainNumber(number);
        if (n.Length == 0 || n.StartsWith('解') || n.StartsWith('連')) return null;
        return DiaUnyo?.Invoke(n) is { Length: > 0 } unyo ? unyo : Gokko.Common.Unyo.FromTrain(n);
    }

    private static string NormalizeTrainNumber(string number) => RailData.NormalizeTrain(number ?? "");

    /// <summary>2つの列番が、同じ列番か、同じ編成で走る同じ運番か（引き継ぎの会話の相手を探す）。</summary>
    public bool SameRun(string a, string b)
    {
        var (x, y) = (NormalizeTrainNumber(a), NormalizeTrainNumber(b));
        if (x.Length == 0 || y.Length == 0) return false;
        return x == y || UnyoOf(x) is { } unyo && UnyoOf(y) == unyo && DifferentCars?.Invoke(x, y) != true;
    }

    /// <summary>
    /// 交代前: ダイヤ運転中、同じ列番・同じ運番の列車を、ほかの運転士がまだ運転画面で動かしている（在線に出ている）なら、その理由。
    /// 同じ編成が2本になるので出さない（前の運転士が運転画面を出て在線を残せば、同じ番線で引き継げる）。参加者のロックの中から呼ぶ
    /// </summary>
    private string? HandoverReason(PlayerInfo p, string number)
    {
        if (!central.DiaMode || p.IgnoreHandover) return null;
        var mine = NormalizeTrainNumber(number);
        var unyo = UnyoOf(number);
        foreach (var q in _players.Values)
        {
            if (q == p || IsVirtual(q.ConnectionId) || !q.InGame || q.TrackCircuits.Count == 0 || q.AppearReason != null) continue;
            var other = NormalizeTrainNumber(q.CountedTrainNumber);
            if (other.Length == 0) continue;
            if (other == mine || unyo != null && UnyoOf(other) == unyo && DifferentCars?.Invoke(mine, other) != true)
                return $"{HandoverPrefix}{other} をほかの運転士がまだ動かしています（運番 {unyo ?? mine}。同じ番線で始めて、双方が交代ボタンを押すか、前の運転士が運転画面を出ると始まります）";
        }
        return null;
    }

    /// <summary>交代ボタンでの運転士の交代: 「交代前」で待っている人の出現待ちを解き、fromId の列車（進路・駅の状態）を引き継がせる。待っていなければ false。</summary>
    public bool TakeOver(string connectionId, string fromId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return false;
        lock (p)
        {
            if (!p.InGame || p.AppearReason?.StartsWith(HandoverPrefix, StringComparison.Ordinal) != true) return false;
            p.AppearReason = null;
            p.TakesOver = fromId;
            p.TookOver = true;
        }
        return true;
    }

    /// <summary>「無視して続ける」（ワープの疑い・交代前・自動運転の列車を待っている出現待ちのときだけ）。次の報告で、その確かめを飛ばして在線に出す。</summary>
    public string IgnoreAppearCheck(string connectionId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return "参加していません";
        lock (p)
        {
            if (p.AppearReason?.StartsWith(WarpPrefix, StringComparison.Ordinal) == true) p.IgnoreWarp = true;
            else if (p.AppearReason?.StartsWith(HandoverPrefix, StringComparison.Ordinal) == true) p.IgnoreHandover = true;
            else if (p.AppearReason?.StartsWith(AiArrivalPrefix, StringComparison.Ordinal) == true) p.IgnoreAiArrival = true;
            else return "いまは無視できる出現待ちではありません";
            Changed?.Invoke($"受け付けの確かめを無視: {p.TrainNumber}（{p.AppearReason}）");
        }
        return "確かめを無視して続けます";
    }

    /// <summary>
    /// 運転画面に入った列車を、その駅で自動運転の列車を待たせるか（AiTrains が入れる。接続ID・列番・踏んでいる回路 → 出現待ちの理由。待たせないなら null）。
    /// 参加者のロックの中から呼ぶので、ロックを取らずに答えること
    /// </summary>
    public Func<string, string, IReadOnlyList<string>, string?>? StandInHold { get; set; }

    /// <summary>駅で待っていた列車に、着いた自動運転の列車（fromId）を引き継がせる（出現待ちを解き、進路・駅の状態を移す）。もう待っていなければ false。</summary>
    public bool HandOver(string connectionId, string fromId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return false;
        string number;
        lock (p)
        {
            if (!IsStandInWaiting(p)) return false;
            p.AppearReason = null;
            p.TakesOver = fromId;
            number = p.TrainNumber;
        }
        Changed?.Invoke($"駅に着いた自動運転の列車を、ユーザーの列車 {number} が引き継ぎました");
        return true;
    }

    public List<Ghost> Ghosts()
    {
        lock (_ghosts)
        {
            ExpireGhosts();
            return _ghosts.Values.OrderBy(g => g.SinceUtc).ToList();
        }
    }

    /// <summary>継続乗務の在線が、管理画面・ダイヤグラムの設定画面から消されたとき（自動運転の列車が引き継ぐことがある）。</summary>
    public event Action<Ghost>? GhostDeleted;

    /// <summary>継続乗務の在線を消す（管理画面・ダイヤグラムの設定画面から）。</summary>
    public bool RemoveGhost(string id)
    {
        Ghost? g;
        lock (_ghosts)
            if (!_ghosts.Remove(id, out g)) return false;
        Changed?.Invoke($"継続乗務: {g.Info.TrainNumber} の在線を消しました");
        GhostDeleted?.Invoke(g);
        return true;
    }

    /// <summary>継続乗務の在線を、引き継ぐために外す（消したことにはしない）。</summary>
    public Ghost? TakeGhost(string id)
    {
        lock (_ghosts)
            return _ghosts.Remove(id, out var g) ? g : null;
    }

    /// <summary>
    /// 継続乗務の在線と同じ列番で、その在線の回路に運転画面で出ている人がいれば、その人が引き継いだものとして在線を外す（外した在線の列番）。
    /// 引き継ぎは運転画面に入ったとき（MatchGhost）にしか見ないので、つなぎ直した接続が先に出て、そのあと前の接続が切れて在線が残ると、
    /// 自分の残した在線にふさがれて出現待ちのままになっていた（11/28 本番、大道寺で15分）。
    /// </summary>
    public List<string> DropSupersededGhosts()
    {
        var driving = new List<(string Number, HashSet<string> Circuits)>();
        foreach (var p in _players.Values)
            lock (p)
                if (p.Mode == ShareMode.Shared && p.InGame && p.TrackCircuits.Count > 0 && p.AppearReason == null && p.ShuntMove != ShuntMoveState.Moving && p.TrainNumber.Length > 0)
                    driving.Add((NormalizeTrainNumber(p.TrainNumber), p.TrackCircuits.ToHashSet(StringComparer.Ordinal)));
        if (driving.Count == 0) return [];

        List<Ghost> dropped;
        lock (_ghosts)
        {
            dropped = _ghosts.Values.Where(g => g.Info.ShuntMove != ShuntMoveState.Parked
                && driving.Any(d => d.Number == NormalizeTrainNumber(g.Info.TrainNumber) && g.Info.TrackCircuits.Any(d.Circuits.Contains))).ToList();
            foreach (var g in dropped) _ghosts.Remove(g.Id);
        }

        foreach (var g in dropped) Changed?.Invoke($"継続乗務: {g.Info.TrainNumber} の在線を、同じ場所に同じ列番で出てきた列車が引き継ぎました（あとから在線が残った）");
        return dropped.Select(g => g.Info.TrainNumber).ToList();
    }

    /// <summary>入換で動かすために残した在線の持ち主（同じ接続、つなぎ直していれば同じ乗務員）が参加しているか。</summary>
    public bool ShuntOwnerJoined(Ghost g)
    {
        foreach (var p in _players.Values)
            lock (p)
                if (p.ConnectionId == g.Owner || p.CrewId.Length > 0 && p.CrewId == g.Info.CrewId) return true;
        return false;
    }

    /// <summary>
    /// 残した在線の「ゲームに開通している進路」から、routes を外す（ほかの列車・信号制御盤の進路を写したもの。RouteEngine）。
    /// 在線を残した人のゲームはもうないので、外さないと、写した元で取り消しても誰も消せない
    /// </summary>
    public void ForgetGhostRoutes(string id, IEnumerable<(string Interlock, string Route)> routes)
    {
        lock (_ghosts)
            if (_ghosts.TryGetValue(id, out var g)) g.Info.GameRoutes.ExceptWith(routes);
    }

    private void ExpireGhosts()
    {
        if (central.DiaMode) return; // ダイヤ運転中は時間で消さない（自動運転の列車が引き継ぐ。引き継げなければ AiTrains が消す）
        var now = DateTime.UtcNow;
        // ダイヤ運転中に残した在線（期限なし）も、ダイヤ運転をやめたら、残してから5分で消す（期限なしのまま、いつまでも残っていた）
        foreach (var g in _ghosts.Values.Where(g => (g.UntilUtc == DateTime.MaxValue ? g.SinceUtc + GhostLife : g.UntilUtc) <= now
                     && g.Info.ShuntMove != ShuntMoveState.Parked).ToList())
        {
            _ghosts.Remove(g.Id);
            Changed?.Invoke($"継続乗務: {g.Info.TrainNumber} は5分たったので在線を消しました");
        }
    }

    /// <summary>
    /// 線区の外（赤山町の先、三郷方面）へ出ていく列車か。上り列車（列番の数字の最後の桁が偶数）が、赤山町の1番線・2番線、
    /// またはそれより三郷寄り（赤山町〜三郷の駅間・三郷・路線データにない回路）にだけいるとき。
    /// こういう列車がシナリオを終えたときは、継続乗務の在線を残さない（ダイヤ運転中も。その先へ出て行った扱い）。
    /// 例外は、1番線に着いてゲームを終えた、三郷へ向かう列車（<see cref="ArrivedAtExit"/>。自動運転の列車が引き継ぐ）。
    /// 2番線は下りの通過（新大路方から入ってくる列車）も使うので、上り列車に限る
    /// </summary>
    private bool LeavesLine(PlayerInfo p)
    {
        if (p.TrackCircuits.Count == 0) return false;
        var body = Regex.Replace(Regex.Replace(p.TrainNumber.Trim(), @"#\d+$", ""), "[XYZ]$", "", RegexOptions.IgnoreCase);
        var digits = Regex.Match(body, @"(\d+)(?!.*\d)");
        if (!digits.Success || int.Parse(digits.Groups[1].Value[^1..]) % 2 != 0) return false; // 上り（偶数）だけ

        var exitZone = data.Line.ZoneOfStation(ExitStation);
        if (exitZone < 0) return false;
        return p.TrackCircuits.All(c => ExitTrackCircuits.Contains(c) || (data.Line.ZoneOfCircuit(c) is not { } z || z < exitZone));
    }

    /// <summary>線区の外へ出る駅（赤山町）と、出ていく列車が使う番線の回路（1番線・2番線）。</summary>
    private const string ExitStation = "TH58";
    private static readonly HashSet<string> ExitTrackCircuits = ["TH58_2RAT", "TH58_2RBT"];

    /// <summary>三郷へ向かう上り列車が使う、赤山町1番線の回路。</summary>
    private const string ExitPlatform = "TH58_2RAT";

    /// <summary>
    /// この列番は、赤山町から三郷まで自動運転で走らせる列車か（AiTrains が入れる）。
    /// 参加者のロックの中から呼ぶので、参加者・自動運転の列車のロックを取らずに答えること
    /// </summary>
    public Func<string, bool>? RunsOnFromExit { get; set; }

    /// <summary>
    /// 三郷へ向かう上り列車が、赤山町1番線に着いているか（最後の報告で、1番線に入りきって止まっている）。
    /// ゲームはここでシナリオを終える。走っている途中や駅の手前で抜けた・ここで打ち切る列車は入らない。
    /// ゲームの強制終了・接続が切れたときは、ゲームにつながっていない報告か退出になるので、呼ぶ側で除く
    /// </summary>
    private bool ArrivedAtExit(PlayerInfo p) =>
        p.TrackCircuits is [ExitPlatform] && Math.Abs(p.ReportedSpeed) < 0.5 && !p.EndChoices.ContainsKey(ExitStation)
        && p.TrainNumber.Length > 0 && RunsOnFromExit?.Invoke(p.TrainNumber) == true;

    /// <param name="shuntSpot">入換で動かすために残すなら、その場所の名前（X線など）。時間で消さず、自動運転の列車も引き継がない</param>
    /// <param name="runOn">赤山町1番線に着いてゲームを終えた列車（<see cref="Ghost.RunOn"/>）</param>
    /// <param name="takeNow">すぐに自動運転の列車が引き継ぐ（<see cref="Ghost.TakeNow"/>）</param>
    private void AddGhost(PlayerInfo from, string? shuntSpot = null, bool runOn = false, bool takeNow = false)
    {
        var now = DateTime.UtcNow;
        var id = $"{GhostPrefix}{from.ConnectionId}/{now.Ticks}";
        var info = from.Clone();
        info.ConnectionId = id;
        info.AverageOccupancy = null;
        info.InGame = true;
        info.TrainCrewConnected = true;
        info.Speed = 0;
        info.ContinueDuty = false;
        info.AppearReason = null;
        info.TakesOver = null;
        info.ShuntMove = shuntSpot != null ? ShuntMoveState.Parked : ShuntMoveState.None;
        info.ShuntSpot = shuntSpot;
        info.ShuntCleanupUntilUtc = default;
        lock (_ghosts)
        {
            foreach (var old in _ghosts.Values.Where(g => g.Owner == from.ConnectionId).ToList()) _ghosts.Remove(old.Id);
            _ghosts[id] = new Ghost(id, from.ConnectionId, info, now, central.DiaMode || shuntSpot != null ? DateTime.MaxValue : now + GhostLife) { RunOn = runOn, TakeNow = takeNow };
        }

        Changed?.Invoke(runOn ? $"赤山町: {info.TrainNumber} は1番線に着いてゲームを終えたので、三郷まで自動運転の列車が引き継ぎます" : shuntSpot != null ? $"{shuntSpot}入換: {info.TrainNumber} の在線を{shuntSpot}に残します（ゲームの中だけで{shuntSpot}へ動かす間）"
            : takeNow ? $"継続乗務: 切断した {info.TrainNumber} の在線を残します（すぐに自動運転の列車が引き継ぎます）"
            : central.DiaMode ? $"継続乗務: {info.TrainNumber} の在線を残します（ダイヤ運転中は消すまで残す）" : $"継続乗務: {info.TrainNumber} の在線を5分間残します");
    }

    // ---- 入換で動かす（X線入換など） ----

    /// <summary>
    /// 入換で動かす場所。シナリオのない場所へは、在線を残したまま、ほかのシナリオからゲームの中だけで走って行く。
    /// X線: 藤江2番から下りのシナリオを始め、藤江13L だけを開通させて、X線の入換信号機の手前まで走る（大道寺の第一場内はゲームの中で冒進して入る。13LD を開けると、ゲームに進路が残って 1番線などへの入換をふさぐ）
    /// E線: 入換Y線から始まるシナリオを始め、大道寺32LE（Y線→E線）を開通させて、E線の入換信号機の手前まで走る
    /// </summary>
    public static readonly ShuntSpot[] ShuntSpots =
    [
        new("X線", "TH65_XT", "藤江2番から下り", "藤江2番から開始", [("藤江連動装置", "13L")]),
        new("E線", "TH65_ET", "入換Y線から", "Y線から開始", [("大道寺連動装置", "32LE")])
    ];

    public static ShuntSpot? ShuntSpotOf(string? name) => name == null ? null : ShuntSpots.FirstOrDefault(s => s.Name == name);

    /// <summary>
    /// その場所にいる（その場所の軌道回路を踏んでいて、ほかに踏んでいるのが同じ駅の回路だけ）なら、その場所。
    /// 後ろが手前の分岐（大道寺 50イT など）にかかっていても出す（全部その場所のときだけにすると、入りきらずに止めた列車にボタンが出なかった）
    /// </summary>
    private static ShuntSpot? ShuntSpotAt(PlayerInfo p) => ShuntSpotAt(p.TrackCircuits);

    private static ShuntSpot? ShuntSpotAt(IReadOnlyCollection<string> circuits) =>
        circuits.Count == 0 ? null : ShuntSpots.FirstOrDefault(s => InSpot(s, circuits));

    private static bool InSpot(ShuntSpot s, IReadOnlyCollection<string> circuits)
    {
        var station = s.Circuit[..(s.Circuit.IndexOf('_') + 1)]; // "TH65_"
        return circuits.Contains(s.Circuit) && circuits.All(c => c.StartsWith(station, StringComparison.Ordinal));
    }

    /// <summary>入換で動かすために、この人が残した在線（接続し直していれば、同じ乗務員の在線）。</summary>
    private Ghost? ShuntGhostOf(PlayerInfo p) => ShuntGhostIn(ParkedShuntGhosts(), p);

    /// <summary>入換で動かすために残した在線（の複製の一覧）。</summary>
    private List<Ghost> ParkedShuntGhosts()
    {
        lock (_ghosts) return _ghosts.Values.Where(g => g.Info.ShuntMove == ShuntMoveState.Parked).ToList();
    }

    private static Ghost? ShuntGhostIn(List<Ghost> parked, PlayerInfo p) =>
        parked.Where(g => g.Owner == p.ConnectionId || p.CrewId.Length > 0 && g.Info.CrewId == p.CrewId)
            .OrderByDescending(g => g.Owner == p.ConnectionId).FirstOrDefault();

    private static string ShuntMovingReason(ShuntSpot s) =>
        $"{s.Name}入換中: ゲームの中だけで{s.Name}まで走ります（サーバーでは{s.Name}に止まったまま。ほかの列車の在線は見ません）。"
        + $"{s.Name}の入換信号機の手前で止まったら「{s.Name}停車中」を押してください";

    /// <summary>
    /// 入換で動かすボタンの表示（出さなければ null）。入換を始めてから終わる（つなぎ直す・取り消す・残した在線が消される）までは、
    /// 運転画面の外やシナリオの切り替えの間も出し続ける（押せないときは灰色で、次にすることを書く）。
    /// ・その場所に止まっている: 「X線入換」（止まっていれば押せる）
    /// ・押したあと、運転画面の中: 「X線入換中 / シナリオを終了」
    /// ・在線を残したあと（運転画面の外・ほかの番線から始める前）: 「X線入換中 / 藤江2番から開始」
    /// ・ゲームの中だけで走っている: その場所に入るまでは「X線入換中 / X線まで走る」、入ったら「X線停車中」（押せる）
    /// </summary>
    public ShuntButton? ShuntButtonOf(string connectionId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return null;
        lock (p)
        {
            if (p.Mode != ShareMode.Shared) return null;
            if (p.ShuntMove == ShuntMoveState.Leaving && ShuntSpotOf(p.ShuntSpot) is { } leaving)
                return new ShuntButton($"{leaving.Name}入換中\nシナリオを終了", false, true);
            if (ShuntGhostOf(p) is { } g && ShuntSpotOf(g.Info.ShuntSpot) is { } s)
            {
                if (p.ShuntMove != ShuntMoveState.Moving) return new ShuntButton($"{s.Name}入換中\n{s.StartShort}", false, true);
                return p.InGame && p.TrackCircuits.Contains(s.Circuit)
                    ? new ShuntButton($"{s.Name}停車中", true, true)
                    : new ShuntButton($"{s.Name}入換中\n{s.Name}まで走る", false, true);
            }

            if (p.InGame && p.TrainNumber.Length > 0 && p.AppearReason == null && p.CoupledInto == null && ShuntSpotAt(p) is { } here)
                return new ShuntButton($"{here.Name}入換", Math.Abs(p.ReportedSpeed) < 1);
            return null;
        }
    }

    /// <summary>入換で動かす状態のお知らせ（進路のお知らせの代わりに出す。なければ null）。ゲームの中だけで走っている間は RouteEngine のお知らせのまま。</summary>
    public string? ShuntMessageOf(string connectionId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return null;
        lock (p)
        {
            if (p.ShuntMove == ShuntMoveState.Leaving && ShuntSpotOf(p.ShuntSpot) is { } s)
                return $"{s.Name}入換: シナリオを終了して、{s.Start}のシナリオを始めてください（在線は{s.Name}に残します）";
            if (p.ShuntMove != ShuntMoveState.Moving && ShuntGhostOf(p) is { } g && ShuntSpotOf(g.Info.ShuntSpot) is { } parked)
                return $"{parked.Name}入換中: {parked.Start}のシナリオを始めてください（{g.Info.TrainNumber} の在線は{parked.Name}に残しています。やめるときは「取消」）";
            return null;
        }
    }

    /// <summary>
    /// 入換で動かすのを取り消す（取消ボタン）。押したあと・在線を残したあと・ゲームの中だけで走っている間に使える。
    /// 残した在線は、ふつうの継続乗務の在線に戻す（ダイヤ運転中は自動運転の列車が引き継ぐことがある。管理画面から消せる）。
    /// </summary>
    public string CancelShunt(string connectionId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return "参加していません";
        string message;
        string? changed = null;
        lock (p)
        {
            if (p.ShuntMove == ShuntMoveState.Leaving)
            {
                p.ShuntMove = ShuntMoveState.None;
                return $"{p.ShuntSpot}入換を取り消しました";
            }

            if (ShuntGhostOf(p) is not { } g) return "取り消す入換がありません";
            var spot = g.Info.ShuntSpot;
            lock (_ghosts)
            {
                if (!_ghosts.ContainsKey(g.Id)) return "取り消す入換がありません";
                var info = g.Info.Clone();
                info.ShuntMove = ShuntMoveState.None;
                info.ShuntSpot = null;
                var now = DateTime.UtcNow;
                _ghosts[g.Id] = g with { Info = info, SinceUtc = now, UntilUtc = central.DiaMode ? DateTime.MaxValue : now + GhostLife };
            }

            p.ShuntMove = ShuntMoveState.None; // ゲームの中だけで走っていた列車は、次の報告で、ふつうの列車として調べ直す（開始番線が違えば出現待ち）
            changed = $"{spot}入換: {g.Info.TrainNumber} の入換を取り消しました（在線は継続乗務の在線として残します）";
            message = $"{spot}入換を取り消しました。{g.Info.TrainNumber} の在線は、継続乗務の在線として{spot}に残っています";
        }

        Changed?.Invoke(changed);
        return message;
    }

    /// <summary>
    /// 入換で動かすボタン。
    /// ・その場所に止まっている: 押すと、運転画面を出たときに在線をそこに残す（もう一度押すと取り消す）
    /// ・ゲームの中だけで動かしている: その場所に入っていれば、残した在線につなぎ直す（サーバーの進路で運転を続ける）
    /// </summary>
    public string PressShunt(string connectionId)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return "参加していません";
        string? changed = null;
        string message;
        lock (p)
        {
            if (p.Mode != ShareMode.Shared) return "運転士として参加すると使えます";
            if (p.ShuntMove == ShuntMoveState.Leaving) return $"シナリオを終了してください（{p.ShuntSpot}入換をやめるときは「取消」）";
            if (p.ShuntMove != ShuntMoveState.Moving && ShuntGhostOf(p) is { } parked)
                return $"{parked.Info.ShuntSpot}入換中です。{ShuntSpotOf(parked.Info.ShuntSpot)?.Start}のシナリオを始めてください（やめるときは「取消」）";

            if (p.ShuntMove == ShuntMoveState.Moving)
            {
                if (ShuntSpotOf(p.ShuntSpot) is not { } s) return "入換で動かす場所が分かりません";
                var ghost = ShuntGhostOf(p);
                if (ghost == null)
                {
                    p.ShuntMove = ShuntMoveState.None;
                    return $"{s.Name}に残した在線がありません（消されました）";
                }

                if (!p.InGame || !p.TrackCircuits.Contains(s.Circuit)) return $"{s.Name}に入ってから押してください";
                if (p.TrainNumber != ghost.Info.TrainNumber) return $"列車番号を {ghost.Info.TrainNumber} にしてから押してください";
                lock (_ghosts) _ghosts.Remove(ghost.Id);
                p.ShuntMove = ShuntMoveState.None;
                p.AppearReason = null;
                p.TakesOver = ghost.Id; // 残した在線の列車（進路・駅の状態）を、この人の列車へ戻す（RouteEngine）
                p.ShuntCleanupUntilUtc = DateTime.UtcNow + ShuntCleanupTime;
                changed = $"{s.Name}入換: {p.TrainNumber} が{s.Name}の在線につなぎ直しました";
                message = $"{s.Name}に止まっている {p.TrainNumber} につなぎ直しました。サーバーの進路で運転できます";
            }
            else
            {
                if (!p.InGame || p.TrainNumber.Length == 0 || p.AppearReason != null || p.CoupledInto != null || ShuntSpotAt(p) is not { } here)
                    return $"入換で動かせる場所（{string.Join("・", ShuntSpots.Select(s => s.Name))}）に止まっていません";
                if (Math.Abs(p.ReportedSpeed) >= 1) return "止まってから押してください";
                p.ShuntMove = ShuntMoveState.Leaving;
                p.ShuntSpot = here.Name;
                message = $"{here.Name}入換: シナリオを終了して、{here.Start}のシナリオを始めてください。在線は{here.Name}に残します";
            }
        }

        if (changed != null) Changed?.Invoke(changed);
        return message;
    }

    /// <summary>つなぎ直したあと、ゲームの中だけで動かすのに使った進路を消し続ける時間。</summary>
    private static readonly TimeSpan ShuntCleanupTime = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 運転画面に入った列車が、継続乗務の在線を引き継ぐか。同じ番線（踏んでいる軌道回路が重なる）なら、残した在線を消して
    /// 新しいシナリオの列番の列車として始める（出現待ちにしない）。
    /// 自分が残した在線があるのに番線が違えば「開始番線が違う」として出現待ちにする。
    /// </summary>
    private void MatchGhost(PlayerInfo p, string number)
    {
        lock (_ghosts)
        {
            ExpireGhosts();
            // 三郷へ自動運転で走る在線（RunOn）は、次に始める列車とは関係がない。同じ列番で始めたときだけ、2本にならないように外す
            foreach (var g in _ghosts.Values.Where(g => g.RunOn && NormalizeTrainNumber(g.Info.TrainNumber) == NormalizeTrainNumber(number)).ToList())
                _ghosts.Remove(g.Id);
            // 入換で動かすために残した在線は、ボタンでつなぎ直すまで引き継がない
            var same = _ghosts.Values.Where(g => !g.RunOn && g.Info.ShuntMove != ShuntMoveState.Parked && g.Info.TrackCircuits.Any(p.TrackCircuits.Contains))
                .OrderByDescending(g => g.Owner == p.ConnectionId).FirstOrDefault();
            if (same != null)
            {
                _ghosts.Remove(same.Id);
                p.AppearReason = null;
                Changed?.Invoke($"継続乗務: {same.Info.TrainNumber} の在線を {number} が引き継ぎました");
                return;
            }

            // ワープの疑い（ダイヤ運転中）: 同じ運番（同じ列番）の残した在線があるのに、そこから離れた回路に出た（同じ番線なら上で引き継いでいる）。
            // 「無視して続ける」なら、残した在線を消して、ここから始める（残すと、自動運転の列車が引き継いで同じ列番が2本になる）
            var unyo = UnyoOf(number);
            var mineNumber = NormalizeTrainNumber(number);
            // フリー運転は、同じシナリオの列番で何人も走るので見ない
            var sameUnyo = !central.DiaMode ? new List<Ghost>() : _ghosts.Values.Where(g => !g.RunOn && g.Info.ShuntMove != ShuntMoveState.Parked
                                                     && (NormalizeTrainNumber(g.Info.TrainNumber) == mineNumber || unyo != null && UnyoOf(g.Info.TrainNumber) == unyo && DifferentCars?.Invoke(mineNumber, g.Info.TrainNumber) != true)).ToList();
            if (sameUnyo.Count > 0)
            {
                if (!p.IgnoreWarp)
                {
                    var g0 = sameUnyo[0];
                    var where = data.Line.DescribeZones(g0.Info.Zones) ?? string.Join(" ", g0.Info.TrackCircuits);
                    p.AppearReason = $"{WarpPrefix}{g0.Info.TrainNumber} の在線が {where} に残っています（その在線の番線で始めると引き継げます）";
                    return;
                }
                foreach (var g in sameUnyo) _ghosts.Remove(g.Id);
                p.AppearReason = null;
                Changed?.Invoke($"継続乗務: {string.Join("・", sameUnyo.Select(g => g.Info.TrainNumber))} の在線を消し、{number} を離れた回路から始めました（ワープの疑いを無視）");
                return;
            }

            var mine = _ghosts.Values.FirstOrDefault(g => !g.RunOn && g.Owner == p.ConnectionId && g.Info.ShuntMove != ShuntMoveState.Parked);
            p.AppearReason = mine != null ? $"開始番線が違う（継続乗務 {mine.Info.TrainNumber} の在線が残っています）" : null;
        }
    }

    /// <summary>クライアントの報告を反映する。参加していない接続なら false。</summary>
    public bool ApplyReport(string connectionId, ClientReport report)
    {
        if (!_players.TryGetValue(connectionId, out var p)) return false;

        var circuits = (report.TrackCircuits ?? new List<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => Truncate(c.Trim()))
            .Distinct()
            .Take(MaxCircuits)
            .ToList();
        var zones = report.InGame ? data.Line.ZonesOf(circuits) : new List<int>();

        lock (p)
        {
            // 継続乗務: ボタンを押したまま運転画面を出たら、最後の在線を残す。運転画面に入ったら、残した在線を引き継ぐか確かめる
            var wasIn = p.InGame && p.TrackCircuits.Count > 0;
            var circuitsChanged = !p.TrackCircuits.ToHashSet(StringComparer.Ordinal).SetEquals(circuits);
            var nowIn = report.InGame && circuits.Count > 0;
            // ダイヤ運転中は、継続乗務ボタンによらず残す（出現待ちだった列車は、在線がないので残さない）
            // 入換で動かす（X線入換のボタンを押した）: 運転画面を出たら、在線をその場所に残す
            var leaving = p.ShuntMove == ShuntMoveState.Leaving;
            if (wasIn && !nowIn && p.Mode == ShareMode.Shared && (leaving || p.ContinueDuty || report.ContinueDuty || central.DiaMode) && p.TrainNumber.Length > 0
                && p.AppearReason == null && p.CoupledInto == null && !LeavesLine(p))
                AddGhost(p, leaving ? p.ShuntSpot : null);
            // 赤山町1番線に着いてゲームが終わった、三郷へ向かう上り列車: 在線を残して、自動運転の列車に引き継ぐ
            else if (wasIn && !report.InGame && report.TrainCrewConnected && !leaving && p.Mode == ShareMode.Shared
                     && p.AppearReason == null && p.CoupledInto == null && ArrivedAtExit(p))
                AddGhost(p, runOn: true);
            // ボタンを押したあと、運転画面のまま動いてその場所を出たら取り消す
            if (leaving && nowIn && !(ShuntSpotOf(p.ShuntSpot) is { } ls && InSpot(ls, circuits))) p.ShuntMove = ShuntMoveState.None;
            p.ContinueDuty = report.ContinueDuty;
            p.TrainNumberTyped = report.TrainNumberTyped;
            var number = Truncate(NormalizeName(report.TrainNumber));
            // 連結された増結車: 運転画面を出た・列番が変わったら、ふつうの列車に戻す
            if (p.CoupledInto != null && (!nowIn || number != p.TrainNumber)) p.CoupledInto = null;
            // ダイヤ運転中に列車番号を手入力していなければ、出現待ち（残した在線は引き継がず、消しも踏みつぶしもしない）
            var mustType = central.DiaMode && p.Mode == ShareMode.Shared && !report.TrainNumberTyped;
            // 「無視して続ける」は、その列番で運転画面に入っている間だけ
            if (!nowIn || number != p.TrainNumber) p.IgnoreWarp = p.IgnoreHandover = p.IgnoreAiArrival = false;
            if (!nowIn)
            {
                p.AppearReason = null;
                p.TakesOver = null;
                if (p.ShuntMove is ShuntMoveState.Leaving or ShuntMoveState.Moving) p.ShuntMove = ShuntMoveState.None; // 残した在線はそのまま
            }
            // 入換で動かす: 在線を残したあと運転画面に入ったら、ゲームの中だけで走る（サーバーの列車にしない・在線を出さない）。
            // 残した在線が消されたら、ふつうの列車に戻す
            else if (p.Mode == ShareMode.Shared && (!wasIn || p.ShuntMove == ShuntMoveState.Moving) && ShuntGhostOf(p) is { } sg
                     && ShuntSpotOf(sg.Info.ShuntSpot) is { } spot)
            {
                if (p.ShuntMove != ShuntMoveState.Moving) Changed?.Invoke($"{spot.Name}入換: {sg.Info.TrainNumber} をゲームの中だけで{spot.Name}へ動かします");
                p.ShuntMove = ShuntMoveState.Moving;
                p.ShuntSpot = spot.Name;
                p.AppearReason = ShuntMovingReason(spot);
            }
            else if (p.ShuntMove == ShuntMoveState.Moving)
            {
                p.ShuntMove = ShuntMoveState.None;
                p.AppearReason = mustType ? NeedTypedNumber : null;
                p.TrackCircuits = circuits;
                if (!mustType) MatchGhost(p, number);
            }
            else if (mustType) p.AppearReason = NeedTypedNumber;
            else if (p.Mode == ShareMode.Shared && (!wasIn || p.AppearReason != null))
            {
                p.TrackCircuits = circuits;
                MatchGhost(p, number);
                if (p.AppearReason == null) p.AppearReason = HandoverReason(p, number);
                if (p.AppearReason == null && StandInHold?.Invoke(p.ConnectionId, number, circuits) is { } standIn && !(p.IgnoreAiArrival && IsIgnorable(standIn))) p.AppearReason = standIn;
            }

            p.TrainNumber = number;
            p.TrainCrewConnected = report.TrainCrewConnected;
            p.InGame = report.InGame;
            p.TrackCircuits = circuits;
            p.LastReportUtc = DateTime.UtcNow;
            p.Link = report.Link;
            p.ReportedSpeed = report.Speed;
            p.HandoverTalk = report.HandoverTalk;
            p.BrakeOn = report.BrakeOn;
            if (!nowIn || Math.Abs(report.Speed) > 5) p.TookOver = false;

            // データにない回路だけを踏んでいるときは、前の位置を保つ（運転画面を出たら消す）
            if (zones.Count > 0 || !report.InGame || circuits.Count == 0)
            {
                p.Zones = zones;
                p.ZonesUpdatedUtc = DateTime.UtcNow;
            }

            if (p.Mode == ShareMode.Shared)
            {
                p.CarModels = report.InGame && report.CarModels is { Length: <= 64 } cars ? cars : [];
                p.CarLoads = p.CarModels.Length > 0 && report.CarLoads is { Length: <= 64 } loads && loads.All(float.IsFinite) ? loads : [];
                p.AverageOccupancy = report.TrainCrewConnected && p.CarModels.Length > 0 && report.AverageOccupancy is >= 0
                    ? report.AverageOccupancy : null;
                p.Stops = (report.Stops ?? new List<StopInfo>()).Take(100).ToList();
                p.TraveledDistance = report.TraveledDistance;
                // 回路が変わった報告の距離（同じ報告の値なので、時計のずれがない）
                if (circuitsChanged) { p.CircuitsChangedDistance = report.TraveledDistance; p.CircuitsChangedSpeed = report.Speed; }
                p.NextStationDistance = report.NextStationDistance;
                p.PlatformStation = report.InGame && report.PlatformStation is { Length: > 0 and <= 32 } ps ? ps : "";
                p.PlatformDir = report.PlatformDir is "up" or "down" ? report.PlatformDir : "";
                p.PlatformTrack = report.PlatformTrack is { Length: <= 4 } pt ? pt : "";
                p.PlatformRemaining = float.IsFinite(report.PlatformRemaining) ? report.PlatformRemaining : 0;
                p.StopRemaining = p.PlatformStation.Length > 0 && report.StopRemaining is { } sr && float.IsFinite(sr) ? sr : null;
                p.DoorsOpen = report.DoorsOpen;
                p.Speed = report.Speed;
                p.GameRoutes = (report.GameRoutes ?? new List<RouteKey>()).Take(200)
                    .Select(r => (r.Interlocking, r.RouteName)).ToHashSet();
                p.TrackChoices = (report.TrackChoices ?? new Dictionary<string, int>())
                    .Take(50).ToDictionary(kv => kv.Key, kv => kv.Value);
                p.EndChoices = (report.EndChoices ?? new Dictionary<string, int>())
                    .Take(50).ToDictionary(kv => kv.Key, kv => kv.Value);
            }

            zones = p.Zones;

            // 位置が動いたら、その向きを進行方向とする。止まっている間は、直前の向きを保つ
            if (zones.Count > 0)
            {
                var center = zones.Average();
                if (p.LastCenter is { } last && Math.Abs(center - last) > 1e-9) p.Direction = center > last ? 1 : -1;
                p.LastCenter = center;
            }
        }

        return true;
    }

    private static string NormalizeName(string? name)
    {
        return (name ?? "").Normalize(NormalizationForm.FormKC).Trim();
    }

    private static string Truncate(string s) => s.Length <= MaxNameLength ? s : s[..MaxNameLength];
}
