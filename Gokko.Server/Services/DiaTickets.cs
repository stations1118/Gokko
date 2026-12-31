namespace Gokko.Server.Services;

/// <summary>
/// 運転通告券をタブレットに届ける（D4）。発行した通告（DiaNotices）のうち列車あて（kind "train"）を、乗務員の列車で引いて返し、
/// ［受領］を DiaChanges.db に残す（だれが・いつ）。司令用管理画面は <see cref="ReceiptView"/> で受領を確かめる。
/// 列車を運転している乗務員には、その列車あての券だけを出す。運転していなければ、次の列車を対象にする（<see cref="TrainsOf"/>）:
/// タブレットに出している列車・担当している行路のこれからの列車・直接折返や途中折返しで続けて走る列車。
/// 運転課で組んだダイヤは D3 が通告にしないので、ここでは出てきた通告をそのまま出す。
/// その運転日の通告はメモリに覚え、発行のたび（<see cref="OnIssued"/>）に読み直す（タブレットは数秒ごとに読むので、DB を毎回読まない）。
/// 自動運転列車（人の乗務員がいない列車）あての券は、サーバーが受領にする（<see cref="ReceiveForAiTrains"/>。2秒ごとの見回りと発行したとき）。
/// </summary>
public sealed class DiaTickets : BackgroundService
{
    /// <summary>自動運転列車の受領の印（受領の表の crew_id。社員番号とは重ならない）。</summary>
    public const string AutoCrewId = "(auto)";
    public const string AutoCrewName = "自動運転列車";
    private static readonly TimeSpan AutoInterval = TimeSpan.FromSeconds(2);
    private readonly HashSet<string> _autoDone = new(StringComparer.Ordinal); // 自動で受領にした（または、もう受領のあった）券の番号

    private readonly DiaChangeLog _log;
    private readonly GameClock _clock;
    private readonly RailData _rail;
    private readonly RouteEngine _engine;
    private readonly DutyRosters _rosters;
    private readonly CrewRoster _crew;
    private readonly PlayerRegistry _players;
    private readonly object _lock = new();
    private (string Day, int Version, List<DiaNotice> Notices)? _cache;
    private int _version;

    public DiaTickets(DiaChangeLog log, GameClock clock, RailData rail, RouteEngine engine, DutyRosters rosters, CrewRoster crew, PlayerRegistry players)
    {
        _log = log;
        _clock = clock;
        _rail = rail;
        _engine = engine;
        _rosters = rosters;
        _crew = crew;
        _players = players;
    }

    /// <summary>通告を発行した（DiaNotices.Issued を受ける）。覚えている通告を読み直させ、通告の消えた受領を片づける。</summary>
    public void OnIssued(DiaNotice n)
    {
        Interlocked.Increment(ref _version);
        _log.PruneReceipts();
        // 自動運転列車として走っている列車あてなら、すぐ受領に（発行の処理の中で参加者の一覧のロックを取らないよう、裏で）
        _ = Task.Run(() => { try { ReceiveForAiTrains(); } catch { /* 2秒ごとの見回りで */ } });
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { ReceiveForAiTrains(); } catch { /* 次の見回りで */ }
            try { await Task.Delay(AutoInterval, stop); } catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// 今走っている自動運転列車の列番（人が運転していない列番）。自動運転列車は、接続IDが AI/ の参加者として載っている。
    /// 同じ列番を人が運転していれば（引き継ぎの途中など）、人の列車とする。
    /// </summary>
    private HashSet<string> AiTrainNumbers()
    {
        var ai = new HashSet<string>(StringComparer.Ordinal);
        var human = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in _players.Snapshot())
        {
            var no = RailData.NormalizeTrain(p.TrainNumber);
            if (no.Length == 0) continue;
            if (p.ConnectionId.StartsWith(PlayerRegistry.AiPrefix)) ai.Add(no);
            else if (!PlayerRegistry.IsVirtual(p.ConnectionId)) human.Add(no);
        }
        ai.ExceptWith(human);
        return ai;
    }

    /// <summary>
    /// 自動運転列車あての運転通告券を、サーバーが受領にする（受領の欄では「自動運転列車（自動）」）。
    /// ・発行したときにその列番の自動運転列車が走っていればすぐ。まだ出ていなければ、自動運転列車として出たとき（折返しで列番が変わったときも、その列番になったとき）
    /// ・取り消された券は受領にしない（訂正の券は、新しい券として同じように受領にする）。D6 の発行待ちは、発行されるまで通告の表にないので、ここには来ない
    /// ・もうだれかが受領していれば、足さない
    /// ・人の列車に替わったら、自動の受領は残したまま、その人のタブレットでは受領していない券として出る（受領は人ごと）
    /// 受領にした数を返す。
    /// </summary>
    public int ReceiveForAiTrains()
    {
        var notices = Today();
        List<DiaNotice> cands;
        lock (_lock) cands = notices.Where(n => n.CancelledBy == null && !_autoDone.Contains(n.Number)).ToList();
        if (cands.Count == 0) return 0;
        var ai = AiTrainNumbers();
        cands = cands.Where(n => ai.Contains(n.Train!)).ToList();
        if (cands.Count == 0) return 0;
        var received = _log.ReceiptsOfDay(DiaChangeLog.DayOf(DateTime.UtcNow)).Select(r => r.Number).ToHashSet(StringComparer.Ordinal);
        var count = 0;
        foreach (var n in cands)
        {
            if (!received.Contains(n.Number))
            {
                var now = DateTime.UtcNow;
                if (_log.SaveReceipt(new DiaTicketReceipt(n.Number, AutoCrewId, AutoCrewName, n.Train, now, _clock.TextAt(now))) == null) continue;
                count++;
            }
            lock (_lock) _autoDone.Add(n.Number);
        }
        return count;
    }

    /// <summary>今の運転日の、列車あての通告（通し番の順）。</summary>
    public List<DiaNotice> Today()
    {
        var day = DiaChangeLog.DayOf(DateTime.UtcNow);
        var v = Volatile.Read(ref _version);
        lock (_lock)
        {
            if (_cache is { } c && c.Day == day && c.Version == v) return c.Notices;
            var list = _log.NoticesOfDay(day).Where(x => x.Kind == "train" && x.Train != null).ToList();
            _cache = (day, v, list);
            return list;
        }
    }

    /// <summary>
    /// その人（社員番号。ログインしていなければ null）と、タブレットに出している列車（なければ null）から、運転通告券を届ける列車。
    /// 列車を運転していれば、その列車だけ。運転していなければ、タブレットに出している列車・行路のこれからの列車と、直接折返・途中折返しで続けて走る列車。
    /// all は、運転している列車のほかに、行路の全列車も入れる（［受領］の確認用。画面に出したまま列車が替わった券も受領できるようにする）。
    /// </summary>
    public HashSet<string> TrainsOf(string? crewId, string? shown, bool all = false)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? t)
        {
            var no = RailData.NormalizeTrain(t);
            if (no.Length > 0) set.Add(no);
        }
        if (crewId != null)
        {
            var driving = _players.CrewTrains().Where(x => x.CrewId == crewId).Select(x => x.Train).ToList();
            foreach (var t in all ? driving : driving.Take(1)) Add(t); // 参加中の列車が、残した在線より前に並ぶ
            if (!all && set.Count > 0) return set;
        }
        Add(shown);
        if (crewId != null)
        {
            var roster = _rosters.Current;
            var duties = _crew.DutiesOf(crewId).Select(roster.DutyById).OfType<Duty>().ToList();
            foreach (var d in duties)
                foreach (var t in all ? d.Items.Select(i => i.Train) : _engine.RemainingTrainsOf(d))
                    Add(t);
            // いま乗る列車は、行路の途中で降りた列車が先へ走っている間はその列車になるので、ほかに今の列車が分からないときだけ使う
            if (duties.Count > 0 && (all || set.Count == 0)) Add(_engine.CurrentTrainOf(duties));
        }
        // 直接折返・途中折返しで、続けて走る列車（列番が変わる）
        foreach (var t in set.ToList())
            if (_rail.Turns.DirectOf(t) is { } turn) Add(turn.Next);
        return set;
    }

    /// <summary>その列車たちあての運転通告券（新しい順）。</summary>
    public List<DiaNotice> TicketsFor(IReadOnlySet<string> trains) =>
        Today().Where(n => trains.Contains(n.Train!)).OrderByDescending(n => n.Seq).ToList();

    /// <summary>受領を残す（同じ人が2度押したら、最初のもの）。通告がない・列車あてでない・その人の列車あてでなければ、断りの文。</summary>
    public (DiaTicketReceipt? Receipt, string? Error) Receive(string number, string crewId, string? shown)
    {
        var n = _log.Notice(number);
        if (n == null || n.Kind != "train" || n.Train == null) return (null, $"運転通告券 第 {number} 号はありません");
        if (!TrainsOf(crewId, shown, all: true).Contains(n.Train)) return (null, $"第 {number} 号は {n.Train}列車あてです（あなたの列車ではありません）");
        var now = DateTime.UtcNow;
        var name = _crew.InfoOf(crewId)?.Name ?? "";
        var saved = _log.SaveReceipt(new DiaTicketReceipt(n.Number, crewId, name, RailData.NormalizeTrain(shown) is { Length: > 0 } s ? s : n.Train, now, _clock.TextAt(now)));
        return saved == null ? (null, "受領を残せませんでした") : (saved, null);
    }

    /// <summary>その人の受領（通告の番号 → 受領）。今の運転日のもの。</summary>
    public Dictionary<string, DiaTicketReceipt> ReceiptsOf(string crewId) =>
        _log.ReceiptsOfDay(DiaChangeLog.DayOf(DateTime.UtcNow)).Where(r => r.CrewId == crewId).ToDictionary(r => r.Number);

    private static string Hm(string? time) => time is { Length: >= 5 } ? time[..5] : time ?? "";

    /// <summary>タブレットに返す運転通告券の形（受領はその人のもの。なければ null）。</summary>
    public static object TicketView(DiaNotice n, DiaTicketReceipt? mine) => new
    {
        number = n.Number, title = n.Title, train = n.Train, issued = n.Issued, issuer = n.IssuerLabel,
        received = Hm(n.GameTime), // 受信時間（発行したロープレ時刻）
        to = $"第{n.Train}列車 運転士",
        lines = n.Lines.Select(l => new { text = l.Ticket, head = l.Head, body = l.Body, note = l.Note }),
        cancels = n.Cancels, cancelled = n.CancelledBy != null, cancelledBy = n.CancelledBy,
        // この券で変えた番線（駅ID → 番線）。受領したら、タブレットのスタフの番線をこれに書き換える（所定に戻す行は番線なし）
        tracks = n.State.Where(s => s.Kind == "track" && s.Station != null && int.TryParse(s.After, out _))
            .Select(s => new { station = s.Station, track = int.Parse(s.After!) }),
        // この券の臨時停車・臨時通過・打ち切り（駅ID → 「停車」〔乗降扱い〕・「運転停車」・「通過」・「打ち切り」）。受領したら、タブレットのスタフに書く
        stops = n.State.Where(s => s.Kind == "stop" && s.Station != null && s.After is "停車" or "運転停車" or "通過" or "打ち切り")
            .Select(s => new { station = s.Station, kind = s.After }),
        receipt = mine == null ? null : new { gameTime = Hm(mine.GameTime), at = mine.Utc }
    };

    /// <summary>司令用管理画面の「運転通告券の受領」（その運転日の列車あての通告と、受領した人）。</summary>
    public object ReceiptView(string? day)
    {
        var d = string.IsNullOrWhiteSpace(day) ? DiaChangeLog.DayOf(DateTime.UtcNow) : day.Trim();
        var notices = d == DiaChangeLog.DayOf(DateTime.UtcNow) ? Today() : _log.NoticesOfDay(d).Where(x => x.Kind == "train" && x.Train != null).ToList();
        var receipts = _log.ReceiptsOfDay(d).ToLookup(r => r.Number);
        return new
        {
            day = d,
            tickets = notices.OrderByDescending(n => n.Seq).Select(n => new
            {
                number = n.Number, title = n.Title, train = n.Train, issued = n.Issued, gameTime = Hm(n.GameTime),
                lines = n.Lines.Select(l => l.Ticket), cancelled = n.CancelledBy != null, cancelledBy = n.CancelledBy,
                receipts = receipts[n.Number].Select(r => new
                {
                    name = r.CrewId == AutoCrewId ? $"{AutoCrewName}（自動）" : r.CrewName.Length > 0 ? r.CrewName : "（名前なし）",
                    auto = r.CrewId == AutoCrewId, // サーバーが受領にした（人が押したものではない）
                    train = r.Train, gameTime = Hm(r.GameTime), at = r.Utc
                })
            })
        };
    }
}
