namespace Gokko.Server.Services;

/// <summary>
/// 運転通告券をタブレットに届ける（D4）。発行した通告（DiaNotices）のうち列車あて（kind "train"）を、乗務員の列車で引いて返し、
/// ［受領］を DiaChanges.db に残す（だれが・いつ）。司令用管理画面は <see cref="ReceiptView"/> で受領を確かめる。
/// 乗務員の列車は、取りこぼさないように広めに取る（<see cref="TrainsOf"/>）:
/// タブレットに出している列車・ゲームで運転している列車（特発臨・入換の在線も）・担当している行路の列車・直接折返や途中折返しで続けて走る列車。
/// 運転課で組んだダイヤは D3 が通告にしないので、ここでは出てきた通告をそのまま出す。
/// その運転日の通告はメモリに覚え、発行のたび（<see cref="OnIssued"/>）に読み直す（タブレットは数秒ごとに読むので、DB を毎回読まない）。
/// </summary>
public sealed class DiaTickets
{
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
    /// 折返しで列番が変わっても取りこぼさないよう、行路の列車を全部と、直接折返・途中折返しで続けて走る列車も入れる。
    /// </summary>
    public HashSet<string> TrainsOf(string? crewId, string? shown)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? t)
        {
            var no = RailData.NormalizeTrain(t);
            if (no.Length > 0) set.Add(no);
        }
        Add(shown);
        if (crewId != null)
        {
            foreach (var (id, train) in _players.CrewTrains())
                if (id == crewId) Add(train);
            var roster = _rosters.Current;
            var duties = _crew.DutiesOf(crewId).Select(roster.DutyById).OfType<Duty>().ToList();
            foreach (var d in duties)
                foreach (var i in d.Items)
                    Add(i.Train);
            if (duties.Count > 0) Add(_engine.CurrentTrainOf(duties));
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
        if (!TrainsOf(crewId, shown).Contains(n.Train)) return (null, $"第 {number} 号は {n.Train}列車あてです（あなたの列車ではありません）");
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
        number = n.Number, title = n.Title, train = n.Train, issued = n.Issued, issuer = DiaNotice.Issuer,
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
                receipts = receipts[n.Number].Select(r => new { name = r.CrewName.Length > 0 ? r.CrewName : "（名前なし）", train = r.Train, gameTime = Hm(r.GameTime), at = r.Utc })
            })
        };
    }
}
