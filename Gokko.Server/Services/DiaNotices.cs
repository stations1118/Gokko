using System.Text.RegularExpressions;

namespace Gokko.Server.Services;

/// <summary>
/// 通告の1行（変更1つ）。Field は運転通告書の欄（着発線・発車時刻・停車・通過・抑止・運休・打切・折返・出発順序・その他）。
/// Stations は、この行を載せる運転通告書の宛先の駅（駅ID。駅のない変更は空）。
/// Head は運転通告券の行の頭（「大道寺駅」。なければ null）、Body は変更の中身（「3番線に変更」）、Note は所定との違い（「（所定2番線）」。なければ null）。
/// 運転通告券の行は「Head Body Note」、運転通告書の行は「○○列車 Body Note」（出発順序・取消は Body だけ）。
/// </summary>
public sealed record DiaNoticeLine(string Field, IReadOnlyList<string> Stations, string? Head, string Body, string? Note, string LetterBody)
{
    /// <summary>運転通告券（列車あて）の1行。</summary>
    public string Ticket => (Head != null ? Head + " " : "") + Body + (Note ?? "");

    /// <summary>運転通告書（駅あて）の1行。</summary>
    public string Letter => LetterBody + (Note ?? "");
}

/// <summary>
/// 通告に載せた変更1つ（列車の1つの駅の番線・発車時刻・停車・折返し・運休など。Train は列番、出発順序は向き）。取消・訂正のためにも覚えておく。
/// 同じ変更をあとで変えたら、前の通告を取り消して、正しい中身を載せ直す。
/// </summary>
public sealed record DiaNoticeState(string Kind, string? Train, string? Station, string? Station2, string? Scheduled, string? Before, string? After, string Text);

/// <summary>
/// 発行した通告（運転整理の通告。D2 でユーザーと決めた書式）。
/// Number は通告番号（"261205-01"。運転日〔実際の時刻で4時区切り〕の年2桁・月・日＋その日の通し番）。Kind は "train"（列車ごと。
/// 運転通告券をその列車へ、運転通告書をかかわる駅へ）か "order"（出発順序・走行順。運転通告書だけ）。
/// Issued は発令（"2026年12月5日 21:03"。日付は運転日、時刻はロープレ時刻）。
/// IssuedBy は、司令員（人）が［発行］を押して出した通告の、その司令員の名前（名簿のユーザー名）。自動の司令（サーバー）が出した通告は null で、
/// 発行者は「館浜司令」（<see cref="IssuerLabel"/>。司令員なら「館浜司令　茄子」）。前に出した通告（この列がない）も「館浜司令」のまま。
/// Cancels はこの通告で取り消した通告の番号。CancelledBy は、この通告を取り消した通告の番号（「取消」の印。DB の列から入れる）。
/// DraftId・Ops は元になった下書きの番号と、運転整理の記録の番号。
/// </summary>
public sealed record DiaNotice(
    string Number, string Day, int Seq, DateTime Utc, string GameTime, string Issued, string Kind, string? Train, string Label,
    long DraftId, IReadOnlyList<long> Ops, IReadOnlyList<DiaNoticeLine> Lines, IReadOnlyList<string> Stations,
    IReadOnlyDictionary<string, string> StationNames, IReadOnlyList<string> Cancels, IReadOnlyList<DiaNoticeState> State,
    string? CancelledBy = null, string? IssuedBy = null)
{
    /// <summary>自動の司令（サーバー）の発行者の名前。</summary>
    public const string Issuer = "館浜司令";

    /// <summary>券・書・タブレット・履歴に出す発行者: 司令員が出したなら「館浜司令　茄子」（全角の空白で名前を続ける）、自動なら「館浜司令」。</summary>
    public string IssuerLabel => LabelOf(IssuedBy);

    /// <summary>発行者の表示（name は司令員の名前。null・空なら自動の司令で「館浜司令」だけ）。</summary>
    public static string LabelOf(string? name) => string.IsNullOrWhiteSpace(name) ? Issuer : $"{Issuer}　{name.Trim()}";

    /// <summary>表記「第 261205-01 号」。</summary>
    public string Title => $"第 {Number} 号";
}

/// <summary>
/// 運転整理の通告の発行（D3）。通告の下書き（DiaNoticeDrafts。最後の変更から20秒）を受けて、書式どおりの文面を作り、通告番号を振って
/// DiaChanges.db に残す。タブレットの運転通告券（D4）・信号制御盤の FAX の運転通告書（D5）は、ここが出した通告を読む。
/// ・下書き → 発行の間に段（<see cref="AutoIssue"/>）を置く（D6）。司令員の出勤中は下書きを待たせ、司令員が司令用管理画面で
///   発行（<see cref="IssueWaiting"/>）か発行しない（<see cref="DiscardWaiting"/>）かを選ぶ。司令員がいなければ、すぐ発行する。
///   待っている間に同じ列車（同じまとまり）の下書きがまた出たら、1つにまとめ直す（1列車1通告）。
///   司令員が退勤したら（30分操作なしの自動退勤を含む）、待っていた下書きはすぐ発行する（<see cref="ReleaseWaiting"/>。数秒ごとに見る）。
///   司令員が出勤したまま放っておいた下書きは、期限を切らずに待たせる（司令員が選ぶ。30分操作がなければ自動退勤で発行される）。
///   待たせた下書きはメモリだけ（再起動・ロープレ時刻の設定で消える。指示そのものもメモリだけなので、合わせる）
/// ・1列車1通告・1番号。券（その列車の運転士へ）と書（変更のある駅それぞれへ。その駅の行だけ）は同じ番号。出発順序・走行順は書だけで、番号も別
/// ・同じ列車の、前に通告した変更（番線・発車時刻・停車・折返し・運休）をまた変えたら、前の通告を「第○号を取消」にして、正しい中身を
///   載せ直す（訂正）。前の通告には「取消」の印が付く。抑止と解除は、それぞれ1つの通告（解除は取消にしない）
/// ・駅扱いだけで入った変更（駅が自分で決めたもの）、運転課で組んだ臨時列車のグループの運休・差し替え（あらかじめ決めたダイヤ。ユーザーの指示）、
///   催物用臨停設定（列車ごとでない）は通告にしない。特発臨（司令がその場で出す臨時列車）と後運用の差し替えは通告にする
/// ・取消・訂正のための「いま効いている通告」はメモリだけで持つ（指示と同じく、再起動・ロープレ時刻の設定で消える）
/// また、起動時と6時間ごとに、運転日が3か月より古い記録・通告を消す（DiaChangeLog.Prune）。
/// </summary>
public sealed class DiaNotices : BackgroundService
{
    private readonly DiaChangeLog _log;
    private readonly RailData _rail;
    private readonly GameClock _clock;
    private readonly ILogger<DiaNotices>? _logger;
    private readonly object _lock = new();

    // 列番 → いま効いている通告（取り消されていないもの）の、載せた変更
    private readonly Dictionary<string, List<Live>> _live = new(StringComparer.Ordinal);
    private readonly List<DiaNoticeDrafts.Ready> _waiting = new();
    private (string Day, int Seq)? _last;

    // State は訂正の対象の変更、Kept は訂正の対象でない変更（抑止）のうち、この通告でかけて、まだ外していないもの。
    // 訂正でこの通告を取り消すときは、Kept も新しい通告に載せ直す（載せ直さないと、効いている抑止が券で取り消し線になる）
    private sealed class Live(string number, IReadOnlyList<DiaNoticeState> state, List<DiaNoticeState> kept, IReadOnlyList<string> stations)
    {
        public readonly string Number = number;
        public readonly IReadOnlyList<DiaNoticeState> State = state;
        public readonly List<DiaNoticeState> Kept = kept;
        public readonly IReadOnlyList<string> Stations = stations;
    }

    public DiaNotices(DiaChangeLog log, RailData rail, GameClock clock, ILogger<DiaNotices>? logger = null)
    {
        _log = log;
        _rail = rail;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// 下書きをすぐ発行するか（false なら待たせる。待たせた下書きは <see cref="Waiting"/>）。
    /// Program.cs で「司令員がいなければ発行」（AutoInstructionRule.MayOverridePerson と同じ判定）にする。既定はいつも発行。
    /// 待っている下書きも数秒ごとにこれで見直し、true になったら発行する（司令員の退勤）。
    /// </summary>
    public Func<DiaNoticeDrafts.Ready, bool> AutoIssue { get; set; } = _ => true;

    /// <summary>待っている下書きを見直す間隔（司令員が退勤したら、これくらいで発行する）。</summary>
    public static readonly TimeSpan ReleaseInterval = TimeSpan.FromSeconds(2);

    /// <summary>通告を発行した（D4・D5 が配る）。</summary>
    public event Action<DiaNotice>? Issued;

    /// <summary>出所が駅扱いだけの変更は通告にしない（駅が自分で決めたもの）。</summary>
    public const string StationSourceLabel = "駅扱い";

    /// <summary>出所がこれらだけの変更は通告にしない: 駅扱い（駅が自分で決めたもの）・運転課の臨時列車（あらかじめ決めたダイヤ。運休・差し替え）。</summary>
    public static readonly HashSet<string> SilentSources = new(StringComparer.Ordinal) { StationSourceLabel, InstructionSource.Untenka.Label };

    // 取消・訂正の対象にする種類（所定のある変更・折返し・運休）。抑止は、かけると外すがそれぞれ通告になる
    private static readonly HashSet<string> Correctable = new(StringComparer.Ordinal) { "track", "openAt", "stop", "turn", "cancel" };

    /// <summary>DiaNoticeDrafts.Readied を受ける（期限の来た下書き）。</summary>
    /// 同じまとまり（列車など）の下書きが待っていれば、まず1つにまとめ直してから、発行するか待たせるかを決める。
    public void OnReady(DiaNoticeDrafts.Ready draft)
    {
        DiaNoticeDrafts.Ready? merged;
        lock (_lock)
        {
            var old = _waiting.FirstOrDefault(w => w.Key == draft.Key);
            if (old != null)
            {
                _waiting.Remove(old);
                merged = Merge(old, draft);
            }
            else merged = draft;
        }
        if (merged == null || !Issuable(merged)) return; // まとめたら差し引きで変更がなくなった（入れてから取りやめた）
        if (AutoIssue(merged)) Issue(merged, DateTime.UtcNow);
        else lock (_lock) _waiting.Add(merged);
    }

    /// <summary>
    /// 待っている下書き（older）に、あとから出た同じまとまりの下書き（newer）を重ねる。明細ごとに、始めの値は older、最後の値は newer。
    /// 差し引きで変わらなくなった明細は落とす（DiaNoticeDrafts.Sweep と同じ考え）。番号は newer のもの（画面の「発行」は中身の変わった下書きを指さない）。
    /// 何も残らなければ null。
    /// </summary>
    public static DiaNoticeDrafts.Ready? Merge(DiaNoticeDrafts.Ready older, DiaNoticeDrafts.Ready newer)
    {
        static (string, string?, string?, string?, string?) K(DiaNoticeDrafts.ReadyItem i) =>
            (i.Kind, i.Train, i.Station, i.Station2, i.Kind == "eventStop" ? i.After ?? i.Before : null);
        var items = older.Items.ToList();
        foreach (var n in newer.Items)
        {
            var at = items.FindIndex(o => K(o) == K(n));
            if (at < 0) { items.Add(n); continue; }
            var o = items[at];
            items.RemoveAt(at);
            if (n.Kind is "turn" or "eventStop")
            {
                // 値を持たない変更: 入れてあったものを取り消したなら消える（取り消しが「取消」の文になる折返しと、足して消す催物用臨停設定）
                var cleared = n.Kind == "turn" ? n.Text.Contains("取消") && !o.Text.Contains("取消") : o.Before == null && n.After == null;
                if (cleared) continue;
            }
            else if (o.Before == n.After) continue;
            items.Insert(at, n with { Before = o.Before, Sources = o.Sources.Union(n.Sources).ToList() });
        }
        if (items.Count == 0) return null;
        return new DiaNoticeDrafts.Ready(newer.Id, newer.Key, newer.Label, older.FirstUtc, newer.ReadyUtc, older.Ops.Union(newer.Ops).ToList(), items);
    }

    /// <summary>
    /// 待っている下書きのうち、いま発行してよくなったもの（<see cref="AutoIssue"/> が true。司令員が退勤した）を、出た順に発行する。
    /// 発行した数を返す。<see cref="ExecuteAsync"/> が <see cref="ReleaseInterval"/> ごとに呼ぶ。
    /// </summary>
    public int ReleaseWaiting()
    {
        // AutoIssue は名簿の鍵を取るので、こちらの鍵の外で見る
        var ready = Waiting().Where(d => AutoIssue(d)).ToList();
        var n = 0;
        foreach (var d in ready)
        {
            bool mine;
            lock (_lock) mine = _waiting.Remove(d); // その間に司令員が選んだものは除く
            if (!mine) continue;
            if (Issue(d, DateTime.UtcNow) is { } notice)
            {
                n++;
                _logger?.LogInformation("司令員がいないので、待っていた通告の下書き {Id}（{Label}）を第 {Number} 号で発行しました", d.Id, d.Label, notice.Number);
            }
        }
        return n;
    }

    /// <summary>DiaChangeLog.Saved を受ける。ロープレ時刻の設定でまとめて取り消したら、効いている通告・待たせた下書きを忘れる（指示が全部消えるため）。</summary>
    public void OnSaved(long opId, IReadOnlyList<DiaChangeItem> items)
    {
        if (!items.Any(i => i.Source.Name == DiaNoticeDrafts.ResetSourceName)) return;
        lock (_lock)
        {
            _live.Clear();
            _waiting.Clear();
        }
    }

    /// <summary>待たせている下書き（D6 で、司令員が発行するか選ぶもの）。</summary>
    public List<DiaNoticeDrafts.Ready> Waiting()
    {
        lock (_lock) return _waiting.ToList();
    }

    /// <summary>待たせている下書きを発行する（司令員が［発行］を押した）。issuedBy はその司令員の名前（分からなければ null で「館浜司令」）。なければ null。</summary>
    public DiaNotice? IssueWaiting(long draftId, string? issuedBy = null)
    {
        DiaNoticeDrafts.Ready? d;
        lock (_lock)
        {
            d = _waiting.FirstOrDefault(w => w.Id == draftId);
            if (d != null) _waiting.Remove(d);
        }
        return d == null ? null : Issue(d, DateTime.UtcNow, issuedBy);
    }

    /// <summary>待たせている下書きを、発行せずに捨てる（司令員が「発行しない」を選んだ）。なければ false。変更の記録はそのまま残る。</summary>
    public bool DiscardWaiting(long draftId)
    {
        DiaNoticeDrafts.Ready? d;
        lock (_lock)
        {
            d = _waiting.FirstOrDefault(w => w.Id == draftId);
            if (d != null) _waiting.Remove(d);
        }
        if (d == null) return false;
        _logger?.LogInformation("通告の下書き {Id}（{Label}）を、司令員が発行しないことにしました", d.Id, d.Label);
        return true;
    }

    // 通告にする明細（駅扱いだけの変更・運転課の臨時列車のグループの運休と差し替え・催物用臨停設定は除く）
    private static IEnumerable<DiaNoticeDrafts.ReadyItem> Included(DiaNoticeDrafts.Ready d) =>
        d.Items.Where(i => i.Kind != "eventStop" && !(i.Sources.Count > 0 && i.Sources.All(SilentSources.Contains)));

    private static bool Issuable(DiaNoticeDrafts.Ready d) => Included(d).Any();

    /// <summary>
    /// 下書きから通告を作って発行する（番号を振り、DB に残し、取り消した通告に印を付ける）。通告にするものがなければ null。
    /// issuedBy は司令員が出したときのその名前（自動の司令なら null）。
    /// </summary>
    public DiaNotice? Issue(DiaNoticeDrafts.Ready draft, DateTime now, string? issuedBy = null)
    {
        var items = Included(draft).ToList();
        if (items.Count == 0) return null;

        DiaNotice notice;
        lock (_lock)
        {
            var day = DiaChangeLog.DayOf(now);
            var seq = (_last is { } l && l.Day == day ? l.Seq : _log.LastNoticeSeq(day)) + 1;
            var number = NumberOf(day, seq);
            var game = _clock.TextAt(now);
            var isOrder = items.All(i => i.Kind is "order" or "section");
            var train = isOrder ? null : items.First(i => i.Train != null).Train;

            var lines = new List<DiaNoticeLine>();
            var cancels = new List<string>();
            List<DiaNoticeState> state, kept;
            var touchedOthers = new HashSet<(string, string?)>();
            if (isOrder)
            {
                foreach (var i in items) lines.AddRange(LinesOf(null, State(i)));
                state = new List<DiaNoticeState>();
                kept = new List<DiaNoticeState>();
            }
            else
            {
                (state, kept, cancels, touchedOthers) = Correct(train!, items, lines);
            }

            var stations = lines.SelectMany(x => x.Stations).Distinct().ToList();
            notice = new DiaNotice(number, day, seq, now, game, IssuedText(day, game), isOrder ? "order" : "train", train,
                isOrder ? draft.Label : $"{train}列車", draft.Id, draft.Ops, lines, stations,
                stations.ToDictionary(s => s, StationLabel), cancels, state, IssuedBy: string.IsNullOrWhiteSpace(issuedBy) ? null : issuedBy.Trim());

            // 保存できなかったら、番号も効いている通告も進めない（同じ番号を2度使わないよう、次は DB から数え直す）
            if (!_log.SaveNotice(notice))
            {
                _last = null;
                return null;
            }
            _last = (day, seq);
            if (train != null)
            {
                var list = _live.TryGetValue(train, out var ls) ? ls : _live[train] = new List<Live>();
                list.RemoveAll(x => cancels.Contains(x.Number));
                // 外した・かけ直した抑止は、前の通告の Kept から除く（効いているのは、いちばん新しい通告のもの）
                foreach (var x in list) x.Kept.RemoveAll(k => touchedOthers.Contains(KeyOf(k.Kind, k.Station)));
                if (state.Count > 0) list.Add(new Live(number, state, kept, stations));
            }
        }

        _logger?.LogInformation("運転整理の通告 {Number}（{Label}）: {Lines}", notice.Number, notice.Label, string.Join(" / ", notice.Lines.Select(x => x.Ticket)));
        Issued?.Invoke(notice);
        return notice;
    }

    /// <summary>
    /// 駅あての通告（kind "station"。運転通告書だけで、券はない）を発行する。司令員がいないときの駅扱いの開放の許可（StationRelease）に使う。
    /// 番号は運転整理の通告と通し。発行の段（AutoIssue）は通さない（司令員がいないときにだけ出すもの）。保存できなければ null。
    /// </summary>
    public DiaNotice? IssueStation(IReadOnlyList<string> stations, string label, string letter, DateTime now)
    {
        if (stations.Count == 0) return null;
        DiaNotice notice;
        lock (_lock)
        {
            var day = DiaChangeLog.DayOf(now);
            var seq = (_last is { } l && l.Day == day ? l.Seq : _log.LastNoticeSeq(day)) + 1;
            var game = _clock.TextAt(now);
            var line = new DiaNoticeLine("その他", stations, null, letter, null, letter);
            notice = new DiaNotice(NumberOf(day, seq), day, seq, now, game, IssuedText(day, game), "station", null, label,
                0, Array.Empty<long>(), [line], stations, stations.ToDictionary(s => s, StationLabel), Array.Empty<string>(), Array.Empty<DiaNoticeState>());
            if (!_log.SaveNotice(notice))
            {
                _last = null;
                return null;
            }
            _last = (day, seq);
        }
        _logger?.LogInformation("駅あての通告 {Number}（{Label}）: {Letter}", notice.Number, notice.Label, letter);
        Issued?.Invoke(notice);
        return notice;
    }

    /// <summary>
    /// 速度規制の通告（kind "train"。運転通告券だけで、運転通告書はない）を発行する。取消・訂正の対象にしない。保存できなければ null。
    /// </summary>
    public DiaNotice? IssueSpeed(string train, DiaNoticeLine bodyLine, DateTime now, string? issuedBy = null)
    {
        DiaNotice notice;
        lock (_lock)
        {
            var day = DiaChangeLog.DayOf(now);
            var seq = (_last is { } l && l.Day == day ? l.Seq : _log.LastNoticeSeq(day)) + 1;
            var game = _clock.TextAt(now);
            notice = new DiaNotice(NumberOf(day, seq), day, seq, now, game, IssuedText(day, game), "train", train, $"{train}列車",
                0, Array.Empty<long>(), [bodyLine], Array.Empty<string>(), new Dictionary<string, string>(), Array.Empty<string>(),
                Array.Empty<DiaNoticeState>(), IssuedBy: string.IsNullOrWhiteSpace(issuedBy) ? null : issuedBy.Trim());
            if (!_log.SaveNotice(notice))
            {
                _last = null;
                return null;
            }
            _last = (day, seq);
        }
        _logger?.LogInformation("速度規制の通告 {Number}（{Label}）: {Line}", notice.Number, notice.Label, bodyLine.Ticket);
        Issued?.Invoke(notice);
        return notice;
    }

    /// <summary>
    /// 列車の通告の中身を組み立てる（_lock の中で）。前に通告した変更を変えたら、その通告を取り消して、効いている中身を全部載せ直す。
    /// 取り消す通告にあった、訂正の対象でない変更（抑止）のうち、まだ外していないものも載せ直す。
    /// 返すのは、この通告で効いている変更（次の取消・訂正のため）・この通告でかけていて効いている抑止（載せ直したものを含む）・
    /// 取り消した通告の番号・この通告で触った訂正の対象でない変更のキー（かけた・外した。前の通告の Kept から除くため）。
    /// _live は変えない（保存できたら Issue が変える）。
    /// </summary>
    private (List<DiaNoticeState> State, List<DiaNoticeState> Kept, List<string> Cancels, HashSet<(string, string?)> TouchedOthers) Correct(
        string train, List<DiaNoticeDrafts.ReadyItem> items, List<DiaNoticeLine> lines)
    {
        var live = _live.GetValueOrDefault(train) ?? new List<Live>();
        var touched = items.Where(i => Correctable.Contains(i.Kind)).Select(i => KeyOf(i.Kind, i.Station)).ToHashSet();
        var hit = live.Where(n => n.State.Any(s => touched.Contains(KeyOf(s.Kind, s.Station)))).ToList();
        var touchedOthers = items.Where(i => !Correctable.Contains(i.Kind)).Select(i => KeyOf(i.Kind, i.Station)).ToHashSet();
        // 取り消す通告の、まだ外していない抑止（この下書きで外す・かけ直すものは除く。それは下書きの行のほうに出る）
        var carried = new List<DiaNoticeState>();
        foreach (var k in hit.SelectMany(n => n.Kept))
            if (!touchedOthers.Contains(KeyOf(k.Kind, k.Station)) && !carried.Any(c => KeyOf(c.Kind, c.Station) == KeyOf(k.Kind, k.Station)))
                carried.Add(k);
        var kept = new List<DiaNoticeState>(carried);

        // 効いている変更（キー → 変更）。並びは前の通告の並び、新しいものはあとに
        var keys = new List<(string, string?)>();
        var cur = new Dictionary<(string, string?), DiaNoticeState>();
        foreach (var n in hit)
            foreach (var s in n.State)
            {
                var k = KeyOf(s.Kind, s.Station);
                if (!cur.ContainsKey(k)) keys.Add(k);
                cur[k] = s;
            }

        foreach (var n in hit)
            lines.Add(new DiaNoticeLine("その他", n.Stations, null, $"第{n.Number}号を取消", null, $"第{n.Number}号を取り消す。"));

        var others = new List<DiaNoticeLine>();
        foreach (var i in items)
        {
            var s = State(i);
            if (!Correctable.Contains(i.Kind))
            {
                others.AddRange(LinesOf(train, s));
                if (IsSet(s)) kept.Add(s);
                continue;
            }
            var k = KeyOf(i.Kind, i.Station);
            if (IsSet(s))
            {
                if (!cur.ContainsKey(k)) keys.Add(k);
                cur[k] = s;
            }
            else if (!cur.Remove(k))
            {
                // 通告していない変更を所定に戻した（再起動の前に入れたもの など）: 戻したことを1行で書く
                others.AddRange(LinesOf(train, s));
            }
        }

        var state = keys.Where(cur.ContainsKey).Select(k => cur[k]).ToList();
        lines.AddRange(state.SelectMany(s => LinesOf(train, s)));
        lines.AddRange(carried.SelectMany(s => LinesOf(train, s)));
        lines.AddRange(others);
        return (state, kept, hit.Select(n => n.Number).ToList(), touchedOthers);
    }

    private static (string, string?) KeyOf(string kind, string? station) => kind is "turn" or "cancel" ? (kind, null) : (kind, station);

    private static DiaNoticeState State(DiaNoticeDrafts.ReadyItem i) => new(i.Kind, i.Train, i.Station, i.Station2, i.Scheduled, i.Before, i.After, i.Text);

    // 入れた（効いている）変更か。折返しは値を持たないので、記録の文に「取消」がなければ入れたもの
    private static bool IsSet(DiaNoticeState s) => s.Kind == "turn" ? !s.Text.Contains("取消") : s.After != null;

    /// <summary>通告番号（"261205-01"）。day は運転日 "yyyy-MM-dd"。</summary>
    public static string NumberOf(string day, int seq) => $"{day[2..4]}{day[5..7]}{day[8..10]}-{seq:00}";

    /// <summary>発令の文（"2026年12月5日 21:03"）。日付は運転日、時刻はロープレ時刻。</summary>
    public static string IssuedText(string day, string gameTime) =>
        $"{int.Parse(day[..4])}年{int.Parse(day[5..7])}月{int.Parse(day[8..10])}日 {Hm(gameTime)}";

    private static string Hm(string? time) => time is { Length: >= 5 } ? time[..5] : time ?? "";

    /// <summary>駅の呼び名（「大道寺駅」。信号場はそのまま）。</summary>
    public string StationLabel(string stationId)
    {
        var name = _rail.Line.StationName(stationId);
        return NameLabel(name);
    }

    private static readonly Regex MidwayTurn = new(@"^途中折返し: \S+ は .+? で打ち切り、(\d+)番線で (\S+) に折り返す");
    private static readonly Regex SameSwap = new(@"^列番の差し替え: (\S+) は .+? で打ち切り、そこから (\S+) として運転");
    private static readonly Regex DirectTurn = new(@"^直接折返: \S+ は .+? (\d+)番線に着き、そのまま (\S+) で折り返す");
    private static readonly Regex NextSwap = new(@"^後運用の差し替え: \S+ の後運用 (\S+) → (\S+?)(?:（|$)");

    /// <summary>変更1つの行（書式の「文面の型」）。ふつうは1行、運休の途中から差し替えは2行（運休・折返）。train は列番（出発順序・走行順は null）。</summary>
    public IEnumerable<DiaNoticeLine> LinesOf(string? train, DiaNoticeState s) =>
        s.Kind == "cancel" ? CancelLines(train, s) : [LineOf(train, s)];

    // 運休・差し替えの値（TempTrains.CancelText の文）
    private static readonly Regex CancelAll = new(@"^全区間運休(?:（(\S+) の車両を (\S+) に回したため）)?$");
    private static readonly Regex CancelAfter = new(@"^(.+?)から先を運休(?:（車両を (\S+) に回す）)?$");
    private static readonly Regex CancelUntil = new(@"^(.+?)まで運休$");
    private static readonly Regex SwapAll = new(@"^(\S+) の車両で運転（差し替え）$");
    private static readonly Regex SwapPart = new(@"^(.+?)まで運休・(.+?)から (\S+) の車両で運転（差し替え）$");
    // 運行番号でつながって運休になった後の列車（記録の文の終わりに付く）
    private static readonly Regex CancelBy = new(@"（(\S+) の運休で、運行番号でつながる後の列車）");

    /// <summary>
    /// 運休・差し替え（記録の種類 cancel、駅は1つ、値は「全区間運休」「浜園から先を運休」などの文）の行。
    /// 運転課の臨時列車のグループの運休・差し替えは通告にしない（SilentSources）。運転課のほかに運休を入れる口ができたときのために残す。
    /// 運休は「運休」の欄、差し替えは「折返」の欄。運休の途中から差し替えは、運休と差し替えの2行。
    /// </summary>
    private IEnumerable<DiaNoticeLine> CancelLines(string? train, DiaNoticeState s)
    {
        var who = train != null ? $"{train}列車 " : "";
        var at = s.Station is { } sid ? new[] { sid } : Array.Empty<string>();
        DiaNoticeLine L(string field, string body, string? note = null) => new(field, at, null, body, note, who + body);

        var value = s.After ?? s.Before ?? "";
        var swap = value.EndsWith("（差し替え）");
        if (s.After == null)
        {
            yield return L(swap ? "折返" : "運休", swap ? "差し替えを取りやめ" : "運休を取りやめ", "（所定どおり運転）");
            yield break;
        }

        if (SwapPart.Match(value) is { Success: true } sp)
        {
            yield return L("運休", $"{NameLabel(sp.Groups[1].Value)}まで 運休");
            yield return L("折返", $"{NameLabel(sp.Groups[2].Value)}から {sp.Groups[3].Value}列車の車両で運転（差し替え）");
        }
        else if (SwapAll.Match(value) is { Success: true } sa)
            yield return L("折返", $"{sa.Groups[1].Value}列車の車両で運転（差し替え）");
        else if (CancelAfter.Match(value) is { Success: true } ca)
            yield return L("運休", $"{NameLabel(ca.Groups[1].Value)}から先 運休", ca.Groups[2].Success ? $"（車両は{ca.Groups[2].Value}列車に回す）" : null);
        else if (CancelUntil.Match(value) is { Success: true } cu)
            yield return L("運休", $"{NameLabel(cu.Groups[1].Value)}まで 運休");
        else if (CancelAll.Match(value) is { Success: true } al)
        {
            var note = al.Groups[1].Success ? $"（{al.Groups[1].Value}列車の車両を{al.Groups[2].Value}列車に回したため）"
                : CancelBy.Match(s.Text) is { Success: true } by ? $"（{by.Groups[1].Value}列車の運休で、運行番号でつながる後の列車）" : null;
            yield return L("運休", "運休", note);
        }
        else
            yield return L(swap ? "折返" : "運休", value);
    }

    /// <summary>駅名（文の中の名前）に「駅」を付ける（信号場・「駅」で終わるものはそのまま）。</summary>
    private static string NameLabel(string name) =>
        name.EndsWith("信号場") || name.EndsWith("信") || name.EndsWith("駅") ? name : name + "駅";

    private DiaNoticeLine LineOf(string? train, DiaNoticeState s)
    {
        var st = s.Station is { } id ? StationLabel(id) : null;
        var at = s.Station is { } sid ? new[] { sid } : Array.Empty<string>();
        var who = train != null ? $"{train}列車 " : "";
        DiaNoticeLine L(string field, string body, string? note = null, IReadOnlyList<string>? stations = null, string? head = null) =>
            new(field, stations ?? at, head ?? st, body, note, who + body);

        switch (s.Kind)
        {
            case "track":
                if (s.After == "通過") // 本線通過（CentralControl.ThroughTrack。手動進路構成の［通過］）
                    return L("着発線", "本線通過に変更", s.Scheduled != null ? $"（所定{s.Scheduled}番線）" : null);
                if (s.After != null)
                    return L("着発線", $"{s.After}番線に変更", s.Scheduled != null && s.Scheduled != s.After ? $"（所定{s.Scheduled}番線）" : null);
                return L("着発線", s.Scheduled != null ? $"所定の{s.Scheduled}番線に戻す" : "番線の変更を取りやめ");

            case "openAt":
                if (s.After != null)
                    return L("発車時刻", $"{Hm(s.After)}発に変更", s.Scheduled != null ? $"（所定{Hm(s.Scheduled)}発）" : null);
                return L("発車時刻", s.Scheduled != null ? $"所定の{Hm(s.Scheduled)}発に戻す" : "発車時刻の変更を取りやめ");

            case "stop":
                switch (s.After)
                {
                    case "停車": return L("停車", "臨時停車（乗降扱い）", s.Scheduled == "運転停車" ? "（所定運転停車）" : null);
                    case "運転停車": return L("停車", "臨時停車（運転停車）", s.Scheduled == "停車" ? "（所定停車）" : null);
                    case "通過": return L("通過", "臨時通過");
                    case "打ち切り": return L("打切", "打ち切り");
                }
                var back = s.Scheduled is { } sc ? $"（所定{sc}）" : null;
                return s.Before switch
                {
                    "打ち切り" => L("打切", "打ち切りを取りやめ"),
                    "通過" => L("通過", "臨時通過を取りやめ", back),
                    _ => L("停車", "臨時停車を取りやめ", back)
                };

            case "hold":
                return L("抑止", s.After != null ? s.After : "抑止解除");

            case "turn":
                if (s.Text.Contains("取消")) return L("折返", "折返しの変更を取りやめ", "（所定の運用に戻す）");
                if (MidwayTurn.Match(s.Text) is { Success: true } mw) return L("折返", $"折返し、{mw.Groups[2].Value}列車として運転", $"（{mw.Groups[1].Value}番線）");
                if (SameSwap.Match(s.Text) is { Success: true } ss) return L("折返", $"打ち切り、{ss.Groups[2].Value}列車として運転", $"（{ss.Groups[1].Value}列車のその先は運休）");
                if (DirectTurn.Match(s.Text) is { Success: true } dt) return L("折返", $"{dt.Groups[1].Value}番線で直接折返し、{dt.Groups[2].Value}列車として運転");
                if (NextSwap.Match(s.Text) is { Success: true } sw)
                    return L("折返", $"終着後、{sw.Groups[2].Value}列車として運転", sw.Groups[1].Value != "なし" ? $"（所定{sw.Groups[1].Value}列車）" : null);
                return L("折返", s.Text);

            case "order":
            {
                // 出発順序: Train に向き（上り・下り）、値は「895C → 1265」
                var body = s.After != null ? $"{s.Train} {s.After} の順" : $"{s.Train} ダイヤどおりの順に戻す";
                return new DiaNoticeLine("出発順序", at, st, body, null, body);
            }

            case "section":
            {
                var both = new[] { s.Station, s.Station2 }.OfType<string>().Distinct().ToList();
                var range = s.Station != null && s.Station2 != null ? $"{StationLabel(s.Station)}〜{StationLabel(s.Station2)}間 走行順" : "走行順";
                var body = s.After != null ? $"{range} {s.After} の順" : $"{range} ダイヤどおりの順に戻す";
                return new DiaNoticeLine("出発順序", both, null, body, null, body);
            }

            default:
                return L("その他", s.Text);
        }
    }

    // ---- 画面・API に返す形 ----

    /// <summary>運転通告書の欄（刷ってある順）。</summary>
    public static readonly string[] LetterFields = ["着発線", "発車時刻", "停車", "通過", "抑止", "運休", "打切", "折返", "出発順序", "その他"];

    /// <summary>
    /// 通告を API に返す形。ticket は運転通告券（列車あて。出発順序の通告は null）、letters は運転通告書（駅ごと。その駅の行だけを欄に分けて）。
    /// cancelled は「取消」の印（取り消した通告の番号）。
    /// </summary>
    public static object View(DiaNotice n) => new
    {
        number = n.Number, title = n.Title, day = n.Day, seq = n.Seq, at = n.Utc, gameTime = n.GameTime, issued = n.Issued,
        issuer = n.IssuerLabel, issuedBy = n.IssuedBy, kind = n.Kind, train = n.Train, label = n.Label, draftId = n.DraftId, ops = n.Ops,
        cancels = n.Cancels, cancelledBy = n.CancelledBy, cancelled = n.CancelledBy != null,
        lines = n.Lines.Select(l => new { field = l.Field, stations = l.Stations, ticket = l.Ticket, letter = l.Letter, head = l.Head, body = l.Body, note = l.Note }),
        ticket = n.Kind == "train" ? new
        {
            to = $"第{n.Train}列車 運転士",
            lines = n.Lines.Select(l => new { text = l.Ticket, head = l.Head, body = l.Body, note = l.Note })
        } : null,
        letters = n.Stations.Select((st, i) =>
        {
            var name = n.StationNames.GetValueOrDefault(st) ?? st;
            var mine = n.Lines.Where(l => l.Stations.Contains(st)).ToList();
            return new
            {
                station = st, stationName = name, to = $"{name} 殿",
                fax = $"{n.Utc.ToLocalTime():MM/dd} {Hm(n.GameTime)} {n.IssuerLabel} → {name} P.1/1",
                fields = LetterFields.Select(f => new { field = f, lines = mine.Where(l => l.Field == f).Select(l => l.Letter).ToList() }),
                lines = mine.Select(l => new { field = l.Field, text = l.Letter })
            };
        })
    };

    /// <summary>
    /// 待たせている下書きを API に返す形（司令用管理画面の「通告の発行待ち」）。lines は運転通告券の行の見本（head・body・note に分けたもの）。
    /// 番号・取消（訂正）は発行したときに決まるので、ここには出さない。to は券の宛先（出発順序・走行順は駅あての書だけなので、駅の名前）。
    /// </summary>
    public object WaitingView() => Waiting().Select(d =>
    {
        var isOrder = Included(d).All(i => i.Kind is "order" or "section");
        var lines = Included(d).SelectMany(i => LinesOf(isOrder ? null : i.Train, State(i))).ToList();
        var stations = lines.SelectMany(l => l.Stations).Distinct().ToList();
        var train = isOrder ? null : Included(d).FirstOrDefault(i => i.Train != null)?.Train;
        return new
        {
            id = d.Id, key = d.Key, label = isOrder ? d.Label : $"{train}列車", kind = isOrder ? "order" : "train", train,
            firstAt = d.FirstUtc, readyAt = d.ReadyUtc, ops = d.Ops,
            to = isOrder ? null : $"第{train}列車 運転士",
            stations = stations.Select(s => new { station = s, stationName = StationLabel(s) }),
            lines = lines.Select(l => new { field = l.Field, text = isOrder ? l.Letter : l.Ticket, head = l.Head, body = l.Body, note = l.Note, letter = l.Letter })
        };
    }).ToList();

    // ---- 古いものを消す（起動時と6時間ごと） ----

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        void Prune()
        {
            var (ops, notices) = _log.Prune(DateTime.UtcNow);
            if (ops + notices > 0)
                _logger?.LogInformation("運転整理の記録 {Ops}件・通告 {Notices}件を消しました（{Months}か月より古い運転日）", ops, notices, DiaChangeLog.KeepMonths);
        }

        // 待っている下書き: 司令員が退勤したら（自動退勤を含む）発行する
        async Task ReleaseLoop()
        {
            using var t = new PeriodicTimer(ReleaseInterval);
            try
            {
                while (await t.WaitForNextTickAsync(stoppingToken))
                {
                    try { ReleaseWaiting(); }
                    catch (Exception ex) { _logger?.LogWarning(ex, "待っていた通告の下書きの発行で失敗しました"); }
                }
            }
            catch (OperationCanceledException) { }
        }
        var release = ReleaseLoop();

        Prune();
        using var timer = new PeriodicTimer(TimeSpan.FromHours(6));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) Prune();
        }
        catch (OperationCanceledException) { }
        await release;
    }
}
