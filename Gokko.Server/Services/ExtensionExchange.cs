using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 内線電話の交換機（列車無線とは別の回線。同時に通話してよい）。
/// ・回線: 司令（"D"。司令員みんなで1つ）・番号帳の電話機（"N:番号"。その番号を開いた人みんなで1つ）・乗務員（"C:社員番号"。運転士・車掌の携帯。1人ずつ）
///   信号制御盤・電子連動装置の電話は、その駅の信号扱所の番号になる。ほかの電話機は、電話機のページ（phone.html）で選んで開く
/// ・番号: 番号帳で決める（<see cref="ExtensionBook"/>）。乗務員は社員番号（8けた）。列番は変わるので番号にしない
///   電話帳のワンタッチは番号帳の電話機だけ。乗務員は「乗務員」の一覧（列番と社員番号）から選ぶか、社員番号を押してかける
/// ・かけると、相手の回線の電話機がみな鳴り、誰か1人が出たら通話になる（45秒で取り消し）
/// ・保留: 保留にした人の声は送らず、相手の声も届かない（相手には保留音）。保留のあいだ、ほかの電話をかけたり受けたりできる
///   別の通話に出る・かける・保留から戻ると、いまの通話は自動で保留になる（同時に話せるのは1件だけ）
/// ・転送: 相手を別の番号へ回し、自分は抜ける（相手には呼出音）
/// ・一斉呼出: 司令員から全駅の信号扱所を呼ぶ。出た駅から順に入り、出ている人みんなで話せる。司令員が切ると終わる
/// ・同じ場所（番号帳の「場所」。沿線電話機と乗務員は除く）の電話機は、鳴っている番号を開いた人がいなくても呼べる。
///   鳴り続けるのはその番号の電話機だけで、ほかの電話機には表示だけして、代理応答（Pickup）で取れる
/// ・内線: 同じ場所の電話機を一斉に呼び出す（1つの場所に1件）。だれも参加しないあいだは、通話していない電話機へかけた人の声だけを流し、
///   参加した人がいれば、参加した人どうしの通話になる。保留・転送はできず、別の通話に出る・かけると抜ける
/// ・運転士は停車中（0km/h）だけ使える。走り出したら、話している通話は自動で保留になる。車掌はいつでも
/// ・音声は列車無線と同じ形式（Opus 40ms）。サーバーは中継するだけで、記録しない
/// ・列車無線とはまったく別のもの（互いに邪魔しない。無線で話しながら電話も使える）
/// ・駅の携帯電話は1台を1人が持つ。同じ社員番号なら別の接続で引き取れる（通話は続く）。返却するまで持ったままで、
///   接続が切れたときは60秒だけ本人のために空けておく。持ち歩くので「同じ場所」には入らない
/// ・スマホを受話器にした人（handset）は、PC の接続がしたものとして扱う（音声はスマホへ届ける）
/// </summary>
public sealed class ExtensionExchange(
    PlayerRegistry players, CrewRelay relay, TrainRadio radio, RelayPanels panels, ExtensionBook book, TimeProvider clock)
{
    private static readonly TimeSpan RingLife = TimeSpan.FromSeconds(45);
    private const double StoppedKmh = 0.5;
    private const double BudgetBurst = 4;

    /// <summary>内線を始めてから、呼び出し音が鳴り終わるまでの間（この間の声は流さない）。</summary>
    private static readonly TimeSpan IntercomLead = TimeSpan.FromSeconds(1.2);

    /// <summary>接続が切れた駅の携帯電話を、持っていた人のために空けておく時間。</summary>
    private static readonly TimeSpan MobileHold = TimeSpan.FromSeconds(60);

    public const string KindDispatcher = "dispatcher", KindStation = "station", KindDriver = "driver", KindConductor = "conductor";

    /// <summary>電話機1台（PC の接続、または信号制御盤・電話機のページのブラウザ）。</summary>
    /// <remarks>
    /// Place は番号帳の「場所」、Name は電話機の名前（番号帳の電話機と司令だけ）。
    /// Site は「同じ場所」を見分ける値（null なら、代理応答・内線を使えない）。
    /// </remarks>
    private sealed record Terminal(string Id, string Line, string Label, string Kind, bool CanUse, string Reason, string CrewId, DateTime JoinedUtc,
        string Place = "", string? Site = null, string Name = "", PhoneEntry? Mobile = null, bool Replaced = false);

    private sealed class Budget(DateTimeOffset now)
    {
        public DateTimeOffset CreditAt = now;
        public double Credit = BudgetBurst;
    }

    private sealed class Leg
    {
        public required string Line;
        public required string Label;
        public string? Terminal; // null なら鳴っている（まだ誰も出ていない）
        public bool Held;
        public bool Owner; // 一斉呼出をかけた司令員
        public DateTimeOffset Since;
        public string TransferredBy = "";
    }

    private sealed class Call
    {
        public long Id;
        public bool Page;
        public bool Intercom;
        public string Site = ""; // 内線: 呼び出した場所
        public string Caller = ""; // 内線: 呼び出した電話機の名前（抜けたあとも出す）
        public bool Answered; // 内線: 参加した人がいる
        public DateTimeOffset Started; // 内線: 呼び出した時刻
        public readonly List<Leg> Legs = new();
        public readonly Dictionary<string, Budget> Budgets = new();
    }

    /// <summary>ブラウザの卓上電話機。盤の電話は駅で覚え（Station）、選んで開いた電話は番号帳の行で覚える（Entry。番号帳を差し替えたら、同じ電話機の新しい行に替える）。</summary>
    private sealed class Desk(string? station, PhoneEntry? entry, string label, string crewId, bool inClient = false)
    {
        /// <summary>PC のクライアント（/hub の接続）で開いた携帯電話。</summary>
        public readonly bool InClient = inClient;

        /// <summary>この携帯電話を、同じ社員番号の別の接続が引き取った。</summary>
        public bool Replaced;

        public readonly string? Station = station;
        public PhoneEntry? Entry = entry;
        public string Label = label;
        public readonly string CrewId = crewId;
        public readonly DateTime At = DateTime.UtcNow;
    }

    /// <summary>駅の携帯電話を持っている人。</summary>
    private sealed class Holder
    {
        public required string CrewId;
        public string? ConnectionId; // 接続が切れている間は null
        public DateTimeOffset LostAt;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Holder> _mobiles = new(); // 携帯電話の名前（「館浜駅 携帯1」） → 持っている人
    private PhoneBook _book = book.Current; // 1回の操作の間は同じ番号帳を使う（Terminals で取り直す）
    private readonly Dictionary<string, Desk> _desks = new(); // 盤・電話機のページの接続ID → 電話機
    private readonly Dictionary<string, string> _handsets = new(); // スマホの接続ID → 社員番号
    private readonly Dictionary<string, string> _currentHandset = new(); // 社員番号 → いま使うスマホ
    private readonly Dictionary<long, Call> _calls = new();
    private long _serial;
    private long _revision = 1;

    private static ExtensionResult Result(bool ok, string message) => new() { Ok = ok, Message = message };

    // ---- 電話機 ----

    /// <summary>信号制御盤の電話機として参加する。役職は呼ぶ側で確かめる。</summary>
    public string? AddStation(string connectionId, string stationId, string crewId)
    {
        var station = panels.StationList().FirstOrDefault(s => string.Equals(s.Id, stationId, StringComparison.OrdinalIgnoreCase));
        if (station.Id == null) return $"駅 {stationId} の盤はありません";
        lock (_gate)
        {
            var label = station.Name.EndsWith("信号場") ? station.Name : station.Name + "駅";
            _desks[connectionId] = new Desk(station.Id, null, label, crewId);
            _revision++;
        }

        return null;
    }

    /// <summary>
    /// 番号帳から選んだ電話機として参加する（電話機のページ）。司令の電話は選べない。
    /// inClient: PC のクライアント（駅係員）が開くとき。携帯電話だけ開ける。
    /// resumeFrom: つなぎ直したときの、前の接続ID（人が選んで開いたときは空）。その間に同じ人が別の画面で開いていたら、取り返さない。
    /// </summary>
    public string? AddPhone(string connectionId, PhoneEntry want, string crewId, bool inClient = false, string resumeFrom = "")
    {
        lock (_gate)
        {
            if (book.Current.Find(want) is not { } entry) return "この電話機は番号帳にありません。選び直してください";
            if (book.Current.IsDispatcher(entry)) return "司令の電話は開けません";
            if (inClient && entry.Mobile == 0) return "駅係員の画面で開けるのは、携帯電話だけです";
            var holder = entry.Mobile > 0 ? HolderOf(entry.Label) : null;
            if (holder != null && holder.CrewId != crewId) return $"{entry.Label} は使用中です";
            if (resumeFrom.Length > 0 && holder?.ConnectionId is { } now && now != resumeFrom && now != connectionId) return "別の画面で、この携帯電話を開きました";

            // 1つの接続が持てる携帯電話は1台。別の電話機を開いたら、前の携帯電話は返却し、その接続の通話は切る
            var before = _desks.GetValueOrDefault(connectionId);
            if (before is { Replaced: false } && (before.Entry?.Mobile > 0 || entry.Mobile > 0) && before.Label != entry.Label)
            {
                ReleaseMobile(connectionId, before);
                foreach (var call in _calls.Values.ToList())
                {
                    foreach (var leg in call.Legs.Where(l => l.Terminal == connectionId).ToList()) RemoveLeg(call, leg);
                    EndIfDone(call);
                }
            }

            _desks[connectionId] = new Desk(null, entry, entry.Label, crewId, inClient);
            if (entry.Mobile > 0)
            {
                if (holder?.ConnectionId is { } old && old != connectionId) TakeOver(old, connectionId);
                _mobiles[entry.Label] = new Holder { CrewId = crewId, ConnectionId = connectionId };
            }

            _revision++;
            Clean(Terminals());
            return null;
        }
    }

    /// <summary>携帯電話を持っている人。切れて時間がたったものは返却する。</summary>
    private Holder? HolderOf(string label)
    {
        if (!_mobiles.TryGetValue(label, out var holder)) return null;
        if (!Expired(holder)) return holder;
        _mobiles.Remove(label);
        return null;
    }

    private bool Expired(Holder holder) => holder.ConnectionId == null && clock.GetUtcNow() - holder.LostAt > MobileHold;

    /// <summary>同じ人の別の接続が引き取る。前の接続の通話は新しい接続に移し、前の接続の電話機は使えなくする。</summary>
    private void TakeOver(string from, string to)
    {
        if (_desks.GetValueOrDefault(from) is { } desk) desk.Replaced = true;
        foreach (var call in _calls.Values)
        {
            foreach (var leg in call.Legs.Where(l => l.Terminal == from)) leg.Terminal = to;
            if (call.Budgets.Remove(from, out var budget)) call.Budgets[to] = budget;
        }
    }

    /// <summary>この接続が持っている携帯電話を返却する（引き取られた電話機なら、何もしない）。</summary>
    private void ReleaseMobile(string connectionId, Desk desk)
    {
        if (desk.Entry is { Mobile: > 0 } && _mobiles.GetValueOrDefault(desk.Label)?.ConnectionId == connectionId) _mobiles.Remove(desk.Label);
    }

    /// <summary>開いている電話機を自分から閉じる。携帯電話はすぐ返却し、通話は切れる。</summary>
    public void ReturnPhone(string connectionId)
    {
        lock (_gate)
        {
            if (!_desks.Remove(connectionId, out var desk)) return;
            ReleaseMobile(connectionId, desk);
            _revision++;
            Clean(Terminals());
        }
    }

    /// <summary>接続が切れた電話機を外す。携帯電話は、持っていた人のためにしばらく空けておく。</summary>
    private bool DropDesk(string connectionId)
    {
        if (!_desks.Remove(connectionId, out var desk)) return false;
        if (desk.Entry is { Mobile: > 0 } && _mobiles.GetValueOrDefault(desk.Label) is { } holder && holder.ConnectionId == connectionId)
        {
            holder.ConnectionId = null;
            holder.LostAt = clock.GetUtcNow();
        }

        _revision++;
        return true;
    }

    /// <summary>PC のクライアントの接続が切れた。携帯電話を開いていた接続なら true。</summary>
    public bool RemoveClient(string connectionId)
    {
        lock (_gate)
        {
            if (!DropDesk(connectionId)) return false;
            Clean(Terminals());
            return true;
        }
    }

    /// <summary>携帯電話の名前ごとの、ほかの人が持っているか・自分が持っているか（誰も持っていないものは入らない）。状態は変えない。</summary>
    public Dictionary<string, (bool InUse, bool Mine)> MobileStates(string crewId)
    {
        lock (_gate)
            return _mobiles.Where(m => !Expired(m.Value)).ToDictionary(m => m.Key, m => (m.Value.CrewId != crewId, m.Value.CrewId == crewId));
    }

    /// <summary>スマホの受話器として参加する。同じ社員番号の前のスマホがあれば、その接続ID を返す。</summary>
    public string? AddHandset(string connectionId, string crewId)
    {
        lock (_gate)
        {
            _handsets[connectionId] = crewId;
            var old = _currentHandset.GetValueOrDefault(crewId);
            _currentHandset[crewId] = connectionId;
            _revision++;
            return old != null && old != connectionId ? old : null;
        }
    }

    public bool IsBrowser(string connectionId)
    {
        // PC のクライアントで開いた携帯電話は /hub の接続なので、入れない
        lock (_gate) return _desks.TryGetValue(connectionId, out var desk) && !desk.InClient || _handsets.ContainsKey(connectionId);
    }

    public bool IsHandset(string connectionId)
    {
        lock (_gate) return _handsets.ContainsKey(connectionId);
    }

    public bool IsReplacedHandset(string connectionId)
    {
        lock (_gate) return _handsets.TryGetValue(connectionId, out var crewId) && _currentHandset.GetValueOrDefault(crewId) != connectionId;
    }

    /// <summary>ブラウザの接続が切れた。</summary>
    public void RemoveBrowser(string connectionId)
    {
        lock (_gate)
        {
            DropDesk(connectionId);
            if (_handsets.Remove(connectionId, out var crewId))
            {
                if (_currentHandset.GetValueOrDefault(crewId) == connectionId) _currentHandset.Remove(crewId);
                _revision++;
            }

            Clean(Terminals());
        }
    }

    /// <summary>いまの電話機（接続ID → 電話機）。</summary>
    private Dictionary<string, Terminal> Terminals()
    {
        UseCurrentBook();
        var list = new Dictionary<string, Terminal>();
        var office = _book.DispatcherEntry;
        foreach (var (id, crewId) in radio.Dispatchers())
            list[id] = new Terminal(id, "D", office.Phone, KindDispatcher, true, "", crewId, DateTime.MinValue,
                office.Place, _book.Site(office.Place), office.Phone);

        foreach (var p in players.Snapshot())
        {
            if (PlayerRegistry.IsVirtual(p.ConnectionId)) continue;
            var stopped = Math.Abs(p.ReportedSpeed) < StoppedKmh;
            list[p.ConnectionId] = CrewTerminal(p.ConnectionId, p.CrewId, p.TrainNumber, KindDriver, stopped ? "" : "走行中は使えません（停車中だけ）", p.JoinedUtc);
        }

        foreach (var c in relay.Conductors())
            list[c.ConnectionId] = CrewTerminal(c.ConnectionId, c.CrewId, c.TrainNumber, KindConductor, "", c.JoinedUtc);

        foreach (var (id, d) in _desks)
        {
            var entry = d.Station != null ? _book.Panel(d.Station) : _book.Find(d.Entry!);
            if (entry != null)
            {
                if (d.Station == null) d.Entry = entry;
                d.Label = entry.Label;
            }

            list[id] = d.Replaced
                ? new Terminal(id, "", d.Label, KindStation, false, "別の画面で、この携帯電話を開きました", d.CrewId, d.At, Replaced: true)
                : entry == null
                ? new Terminal(id, "", d.Label, KindStation, false, "この電話機は番号帳にありません", d.CrewId, d.At)
                : _book.IsDispatcher(entry)
                    ? new Terminal(id, "", d.Label, KindStation, false, "司令の電話は開けません", d.CrewId, d.At)
                    : new Terminal(id, "N:" + entry.Number, d.Label, KindStation, true, "", d.CrewId, d.At,
                        entry.Mobile > 0 ? "" : entry.Place, _book.Site(entry), entry.Phone, entry.Mobile > 0 ? entry : null);
        }

        return list;
    }

    /// <summary>
    /// 番号帳が差し替わっていたら、新しいものに替える。話している通話はそのまま続ける。
    /// 鳴っている番号が別の電話機のものになった・なくなったときは、違う電話機を鳴らさないように、その呼出をやめる。
    /// </summary>
    private void UseCurrentBook()
    {
        var old = _book;
        var now = book.Current;
        if (ReferenceEquals(old, now)) return;
        _book = now;
        _revision++;
        foreach (var call in _calls.Values.ToList())
        {
            foreach (var leg in call.Legs.Where(l => l.Terminal == null && l.Line.StartsWith("N:")).ToList())
            {
                if (old.ByNumber(leg.Line[2..]) is { } entry && now.Find(entry) is { } same && !now.IsDispatcher(same)) leg.Line = "N:" + same.Number;
                else RemoveLeg(call, leg);
            }

            EndIfDone(call);
        }
    }

    /// <summary>
    /// 運転士・車掌の携帯（回線は "C:社員番号"。1人に1回線）。名前は「1040A 運転士」（列番がなければ「運転士」）。
    /// 社員番号がない接続（ログインしていない）は使えない。busyReason が空でなければ、いまは使えない（運転士の走行中）。
    /// </summary>
    private static Terminal CrewTerminal(string id, string crewId, string train, string kind, string busyReason, DateTime joinedUtc)
    {
        crewId = crewId.Trim();
        train = train.Trim();
        var role = kind == KindDriver ? "運転士" : "車掌";
        var label = train.Length > 0 ? $"{train} {role}" : role;
        return crewId.Length == 0
            ? new Terminal(id, "", label, kind, false, "社員番号でログインすると使えます", crewId, joinedUtc)
            : new Terminal(id, "C:" + crewId, label, kind, busyReason.Length == 0, busyReason, crewId, joinedUtc);
    }

    private string LineLabel(string line, Dictionary<string, Terminal> terms) => line switch
    {
        "D" => _book.DispatcherEntry.Phone,
        _ when line.StartsWith("N:") => _book.ByNumber(line[2..])?.Label ?? $"番号 {line[2..]}",
        _ when line.StartsWith("C:") => terms.Values.Where(t => t.Line == line).OrderByDescending(t => t.JoinedUtc).FirstOrDefault()?.Label ?? $"社員番号 {line[2..]}",
        _ => line
    };

    private string LineNumber(string line) => line switch
    {
        "D" => _book.Dispatcher,
        _ when line.StartsWith("N:") || line.StartsWith("C:") => line[2..],
        _ => ""
    };

    /// <summary>番号から回線を探す（番号帳が先。なければ社員番号）。</summary>
    private string? Resolve(string? number, Dictionary<string, Terminal> terms)
    {
        number = (number ?? "").Trim();
        if (number.Length == 0) return null;
        if (_book.Dialed(number) is { } entry) return _book.IsDispatcher(entry) ? "D" : "N:" + entry.Number;
        var crew = "C:" + number;
        return terms.Values.Any(t => t.Line == crew) ? crew : null;
    }

    /// <summary>スマホの受話器（PC の接続ID → スマホの接続ID）。同じ社員番号の、いちばん新しい PC の参加に結ぶ。</summary>
    private Dictionary<string, string> HandsetLinks(Dictionary<string, Terminal> terms)
    {
        var links = new Dictionary<string, string>();
        if (_currentHandset.Count == 0) return links;
        var pcs = terms.Values.Where(t => t.Kind != KindStation && t.CrewId.Length > 0)
            .GroupBy(t => t.CrewId).ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.JoinedUtc).First().Id);
        foreach (var (crewId, phone) in _currentHandset)
            if (pcs.TryGetValue(crewId, out var pc)) links[pc] = phone;
        return links;
    }

    /// <summary>スマホの受話器が結んでいる PC の接続ID（なければ null）。</summary>
    public string? PcOfHandset(string handsetId)
    {
        lock (_gate)
        {
            var links = HandsetLinks(Terminals());
            return links.FirstOrDefault(kv => kv.Value == handsetId).Key;
        }
    }

    /// <summary>この PC にスマホを結んでいるか（そのあいだ、PC のマイクの音は捨てる）。</summary>
    public bool HasHandset(string pcId)
    {
        lock (_gate) return _currentHandset.Count > 0 && HandsetLinks(Terminals()).ContainsKey(pcId);
    }

    /// <summary>音声の送り先を、スマホを結んでいる人はスマホへ置き換えるための組（PC → スマホ）。</summary>
    public Dictionary<string, string> Links()
    {
        lock (_gate) return HandsetLinks(Terminals());
    }

    // ---- 片づけ ----

    private void Clean(Dictionary<string, Terminal> terms)
    {
        var now = clock.GetUtcNow();
        foreach (var call in _calls.Values.ToList())
        {
            if (call.Intercom && !call.Answered && now - call.Started > RingLife)
            {
                _calls.Remove(call.Id);
                _revision++;
                continue;
            }

            foreach (var leg in call.Legs.ToList())
            {
                if (leg.Terminal != null)
                {
                    if (!terms.TryGetValue(leg.Terminal, out var t))
                    {
                        RemoveLeg(call, leg);
                        continue;
                    }

                    if (t.Line.Length > 0) leg.Line = t.Line; // 番号帳の差し替えで番号が変わった

                    // 運転士が走り出したら、話している通話は保留にする（番号帳からなくなった電話機は、切るまで話せる）
                    if (!t.CanUse && !leg.Held && t.Kind != KindStation)
                    {
                        leg.Held = true;
                        _revision++;
                    }
                }
                else
                {
                    var joined = call.Legs.Select(l => l.Terminal).ToArray();
                    // 一斉呼出は、呼んだ番号を開いた人がいるあいだだけ
                    var answerable = call.Page ? Present(terms, leg.Line, joined) : Reachable(terms, leg.Line, joined);
                    if (now - leg.Since > RingLife || !answerable) RemoveLeg(call, leg);
                }
            }

            EndIfDone(call);
        }
    }

    private void RemoveLeg(Call call, Leg leg)
    {
        call.Legs.Remove(leg);
        if (leg.Terminal != null) call.Budgets.Remove(leg.Terminal);
        _revision++;
    }

    private void EndIfDone(Call call)
    {
        var done = call.Intercom
            ? call.Legs.Count < (call.Answered ? 2 : 1)
            : call.Page
                ? !call.Legs.Any(l => l.Owner) || call.Legs.Count < 2
                : call.Legs.Count < 2 || call.Legs.All(l => l.Terminal == null);
        if (!done) return;
        _calls.Remove(call.Id);
        _revision++;
    }

    private Dictionary<string, Terminal> Snapshot()
    {
        var terms = Terminals();
        Clean(terms);
        return terms;
    }

    /// <summary>この電話機が話している通話を、ほかはみな保留にする（同時に話せるのは1件だけ）。内線は保留にせず抜ける。</summary>
    private void HoldOthers(string terminal, Call? except)
    {
        foreach (var call in _calls.Values.ToList())
        {
            if (call == except) continue;
            foreach (var leg in call.Legs.Where(l => l.Terminal == terminal).ToList())
            {
                if (call.Intercom) RemoveLeg(call, leg);
                else if (!leg.Held)
                {
                    leg.Held = true;
                    _revision++;
                }
            }

            if (call.Intercom) EndIfDone(call);
        }
    }

    /// <summary>話している・呼び出している通話がない（保留は数えない）。</summary>
    private bool Free(string terminal) => !_calls.Values.Any(c => c.Legs.Any(l => l.Terminal == terminal && !l.Held));

    private bool Present(Dictionary<string, Terminal> terms, string line, params string?[] except) =>
        terms.Values.Any(t => t.Line == line && !except.Contains(t.Id));

    /// <summary>その回線の番号帳の行（乗務員の回線・番号帳からなくなった番号は null）。</summary>
    private PhoneEntry? EntryOf(string line) => line == "D" ? _book.DispatcherEntry
        : line.StartsWith("N:") ? _book.ByNumber(line[2..])
        : null;

    private string? SiteOf(string line) => EntryOf(line) is { } entry ? _book.Site(entry) : null;

    /// <summary>その回線の着信に出られる電話機がある（回線の電話機か、同じ場所の電話機。except の接続は数えない）。</summary>
    private bool Reachable(Dictionary<string, Terminal> terms, string line, params string?[] except) =>
        Present(terms, line, except) || SiteOf(line) is { } site && terms.Values.Any(t => t.Site == site && !except.Contains(t.Id));

    // ---- 操作 ----

    public ExtensionResult Dial(string id, string? number)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!terms.TryGetValue(id, out var me)) return Result(false, "内線を使えません（参加していません）");
            if (!me.CanUse) return Result(false, me.Reason);
            var line = Resolve(number, terms);
            if (line == null) return Result(false, $"番号 {number?.Trim()} は、いま使われていません");
            if (line == me.Line) return Result(false, "自分の番号です");
            if (!Reachable(terms, line, id)) return Result(false, $"{LineLabel(line, terms)} には、いま出られる人がいません");
            if (_calls.Values.Any(c => c.Legs.Any(l => l.Terminal == id) && c.Legs.Any(l => l.Line == line && l.Terminal == null)))
                return Result(false, $"{LineLabel(line, terms)} を呼び出し中です");

            HoldOthers(id, null);
            var now = clock.GetUtcNow();
            var call = new Call { Id = ++_serial };
            call.Legs.Add(new Leg { Line = me.Line, Label = me.Label, Terminal = id, Since = now });
            call.Legs.Add(new Leg { Line = line, Label = LineLabel(line, terms), Since = now });
            call.Budgets[id] = new Budget(now);
            _calls[call.Id] = call;
            _revision++;
            return Result(true, $"{LineLabel(line, terms)} を呼び出しています");
        }
    }

    public ExtensionResult Page(string id)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!terms.TryGetValue(id, out var me) || me.Kind != KindDispatcher) return Result(false, "一斉呼出は司令員だけができます");
            if (_calls.Values.Any(c => c.Page && c.Legs.Any(l => l.Owner && l.Terminal == id))) return Result(false, "一斉呼出中です");
            var stations = _book.Entries.Where(e => e.IsSignal && !_book.IsDispatcher(e)).Select(e => "N:" + e.Number).Where(l => Present(terms, l, id)).ToList();
            if (stations.Count == 0) return Result(false, "電話機を開いている駅がありません");

            HoldOthers(id, null);
            var now = clock.GetUtcNow();
            var call = new Call { Id = ++_serial, Page = true };
            call.Legs.Add(new Leg { Line = me.Line, Label = me.Label, Terminal = id, Owner = true, Since = now });
            foreach (var line in stations) call.Legs.Add(new Leg { Line = line, Label = LineLabel(line, terms), Since = now });
            call.Budgets[id] = new Budget(now);
            _calls[call.Id] = call;
            _revision++;
            return Result(true, $"全駅（{stations.Count}駅）を一斉に呼び出しています");
        }
    }

    public ExtensionResult Answer(string id, long callId)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!terms.TryGetValue(id, out var me)) return Result(false, "内線を使えません（参加していません）");
            if (!_calls.TryGetValue(callId, out var call)) return Result(false, "この着信は切れました");
            if (call.Legs.Any(l => l.Terminal == id)) return Result(false, "この通話には出ています");
            var leg = call.Legs.FirstOrDefault(l => l.Terminal == null && l.Line == me.Line);
            if (leg == null) return Result(false, "この着信には、ほかの人が出ました");
            if (!me.CanUse) return Result(false, me.Reason);

            HoldOthers(id, call);
            var now = clock.GetUtcNow();
            leg.Terminal = id;
            leg.Label = me.Label;
            leg.Since = now;
            call.Budgets[id] = new Budget(now);
            _revision++;
            return Result(true, "出ました");
        }
    }

    /// <summary>代理応答: 同じ場所のほかの番号への着信を、自分の電話機で取る。</summary>
    public ExtensionResult Pickup(string id, long callId)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!terms.TryGetValue(id, out var me)) return Result(false, "内線を使えません（参加していません）");
            if (!me.CanUse) return Result(false, me.Reason);
            if (!_calls.TryGetValue(callId, out var call)) return Result(false, "この着信は切れました");
            if (call.Legs.Any(l => l.Terminal == id)) return Result(false, "この通話には出ています");
            if (call.Page || call.Intercom || me.Site == null) return Result(false, "この着信は取れません");
            var leg = call.Legs.FirstOrDefault(l => l.Terminal == null);
            if (leg == null) return Result(false, "この着信には、ほかの人が出ました");
            if (leg.Line == me.Line || SiteOf(leg.Line) != me.Site) return Result(false, "この着信は取れません");

            HoldOthers(id, call);
            var now = clock.GetUtcNow();
            leg.Line = me.Line;
            leg.Label = me.Label;
            leg.Terminal = id;
            leg.Since = now;
            call.Budgets[id] = new Budget(now);
            _revision++;
            return Result(true, "出ました");
        }
    }

    /// <summary>内線: 同じ場所の電話機を一斉に呼び出す。その場所で呼び出し中・通話中なら参加する。</summary>
    public ExtensionResult Intercom(string id)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!terms.TryGetValue(id, out var me)) return Result(false, "内線を使えません（参加していません）");
            if (!me.CanUse) return Result(false, me.Reason);
            if (me.Site == null) return Result(false, "この電話機では内線の呼び出しを使えません");
            var call = _calls.Values.FirstOrDefault(c => c.Intercom && c.Site == me.Site);
            if (call != null && call.Legs.Any(l => l.Terminal == id)) return Result(true, "内線に出ています");
            if (call == null && !terms.Values.Any(t => t.Site == me.Site && t.Id != id))
                return Result(false, "同じ場所に、ほかの電話機がありません");

            HoldOthers(id, call);
            var now = clock.GetUtcNow();
            var join = call != null;
            if (call == null)
            {
                call = new Call { Id = ++_serial, Intercom = true, Site = me.Site, Caller = me.Name, Started = now };
                _calls[call.Id] = call;
            }
            else call.Answered = true;

            call.Legs.Add(new Leg { Line = me.Line, Label = me.Name, Terminal = id, Since = now });
            call.Budgets[id] = new Budget(now);
            _revision++;
            return Result(true, join ? "内線に参加しました" : "内線で呼び出しています");
        }
    }

    public ExtensionResult Hangup(string id, long callId)
    {
        lock (_gate)
        {
            Snapshot();
            if (!_calls.TryGetValue(callId, out var call)) return Result(true, "切れています");
            var leg = call.Legs.FirstOrDefault(l => l.Terminal == id);
            if (leg == null) return Result(false, "この通話には出ていません");
            RemoveLeg(call, leg);
            EndIfDone(call);
            return Result(true, "切りました");
        }
    }

    public ExtensionResult Hold(string id, long callId, bool on)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!_calls.TryGetValue(callId, out var call) || call.Legs.FirstOrDefault(l => l.Terminal == id) is not { } leg)
                return Result(false, "この通話には出ていません");
            if (call.Intercom && on) return Result(false, "内線は保留にできません");
            if (leg.Held == on) return Result(true, on ? "保留中です" : "通話中です");
            if (!on)
            {
                if (terms.TryGetValue(id, out var me) && !me.CanUse && me.Kind != KindStation) return Result(false, me.Reason);
                HoldOthers(id, call);
            }

            leg.Held = on;
            _revision++;
            return Result(true, on ? "保留にしました" : "保留から戻りました");
        }
    }

    public ExtensionResult Transfer(string id, long callId, string? number)
    {
        lock (_gate)
        {
            var terms = Snapshot();
            if (!_calls.TryGetValue(callId, out var call) || call.Legs.FirstOrDefault(l => l.Terminal == id) is not { } mine)
                return Result(false, "この通話には出ていません");
            if (call.Page) return Result(false, "一斉呼出は転送できません");
            if (call.Intercom) return Result(false, "内線は転送できません");
            var other = call.Legs.FirstOrDefault(l => l != mine);
            if (other?.Terminal == null) return Result(false, "相手が出てから転送してください");
            var line = Resolve(number, terms);
            if (line == null) return Result(false, $"番号 {number?.Trim()} は、いま使われていません");
            if (line == other.Line) return Result(false, "相手と同じ番号には転送できません");
            // 同じ場所の電話機は、自分と相手を除いて数える
            if (!Present(terms, line, other.Terminal) && !Reachable(terms, line, id, other.Terminal)) return Result(false, $"{LineLabel(line, terms)} には、いま出られる人がいません");

            var now = clock.GetUtcNow();
            RemoveLeg(call, mine);
            call.Legs.Add(new Leg { Line = line, Label = LineLabel(line, terms), Since = now, TransferredBy = mine.Label });
            other.Held = false; // 転送のあいだ保留にしていても、相手には呼出音を聞かせる
            _revision++;
            return Result(true, $"{other.Label} を {LineLabel(line, terms)} へ転送しました");
        }
    }

    // ---- 音声 ----

    /// <summary>音声の宛先（接続ID）。送ってよくない音声なら空。</summary>
    public IReadOnlyList<string> Route(string id, TrainRadioPacket packet)
    {
        if (packet.Opus is not { Length: > 0 and <= TrainRadioFormat.MaxPacketBytes }) return [];
        lock (_gate)
        {
            if (!_calls.TryGetValue(packet.SessionId, out var call)) return [];
            var mine = call.Legs.FirstOrDefault(l => l.Terminal == id);
            if (mine == null || mine.Held || !call.Budgets.TryGetValue(id, out var budget)) return [];
            var now = clock.GetUtcNow();
            budget.Credit = Math.Min(BudgetBurst, budget.Credit + Math.Max(0, (now - budget.CreditAt).TotalSeconds) * TrainRadioFormat.PacketsPerSecond);
            budget.CreditAt = now;
            if (budget.Credit < 1) return [];
            budget.Credit -= 1;
            packet.SenderId = id; // なりすましを許さない
            if (call.Intercom && !call.Answered)
            {
                // だれも参加していない内線は、同じ場所の通話していない電話機へ流す（呼び出し音のあいだの声は捨てる）
                if (now - call.Started < IntercomLead) return [];
                return Terminals().Values.Where(t => t.Site == call.Site && t.Id != id && Free(t.Id)).Select(t => t.Id).ToList();
            }

            return call.Legs.Where(l => l.Terminal != null && l.Terminal != id && !l.Held).Select(l => l.Terminal!).Distinct().ToList();
        }
    }

    // ---- 配信 ----

    /// <summary>電話機ごとの状態（接続ID → 状態）。PC の接続と、盤・電話機のページのブラウザ。</summary>
    public Dictionary<string, ExtensionState> Views()
    {
        lock (_gate)
        {
            var terms = Snapshot();
            var links = HandsetLinks(terms);
            var now = clock.GetUtcNow();

            // 電話帳: 番号帳で電話帳が ○ の電話機（番号帳の並び）。誰もいなくても初めから並べる。
            // 乗務員は載せない（下の一覧から選ぶか、社員番号を押す）
            // 出られる人がいるかは見る人ごとに違う（同じ場所の電話機は本人を除く）ので、電話機のある回線と、場所ごとの台数を先に数える
            var onLine = terms.Values.Select(t => t.Line).ToHashSet();
            var onSite = terms.Values.Where(t => t.Site != null).GroupBy(t => t.Site!).ToDictionary(g => g.Key, g => g.Count());
            var listed = _book.Entries.Where(e => e.Listed)
                .Select(e => (Entry: e, Line: _book.IsDispatcher(e) ? "D" : "N:" + e.Number, Site: _book.Site(e)))
                .ToList();

            // 駅の携帯電話は、持ち出されて接続中のものだけを番号帳の行の後ろに並べる
            var mobiles = _book.Mobiles.Where(m => onLine.Contains("N:" + m.Number)).ToList();

            // 乗務員の一覧: いま参加している運転士・車掌（列番の順。列番のない人は後ろ）。番号は社員番号
            var crew = terms.Values.Where(t => t.Line.StartsWith("C:"))
                .GroupBy(t => t.Line).Select(g => g.OrderByDescending(t => t.JoinedUtc).First())
                .OrderBy(t => t.Label.Contains(' ') ? 0 : 1).ThenBy(t => t.Label, StringComparer.Ordinal)
                .Select(t => new ExtensionEntry { Number = t.Line[2..], Label = t.Label, Kind = t.Kind, Present = true })
                .ToList();

            var views = new Dictionary<string, ExtensionState>();
            foreach (var me in terms.Values)
            {
                var calls = new List<ExtensionCall>();
                foreach (var call in _calls.Values.OrderBy(c => c.Id))
                {
                    var mine = call.Legs.FirstOrDefault(l => l.Terminal == me.Id);
                    if (call.Intercom)
                    {
                        if (mine != null) calls.Add(IntercomCall(call, mine, now));
                        continue;
                    }

                    var ringing = mine == null && me.Line.Length > 0 ? call.Legs.FirstOrDefault(l => l.Terminal == null && l.Line == me.Line) : null;
                    if (mine == null && ringing == null) continue;
                    var others = call.Legs.Where(l => l != mine && l != ringing).ToList();
                    var answered = others.Where(l => l.Terminal != null).ToList();

                    string status = ringing != null ? "incoming"
                        : mine!.Held ? "held"
                        : answered.Count == 0 ? "outgoing"
                        : "talking";

                    string peer, peerNumber;
                    if (call.Page && mine is { Owner: true })
                    {
                        var joined = call.Legs.Count(l => !l.Owner && l.Terminal != null);
                        var total = call.Legs.Count(l => !l.Owner);
                        peer = $"全駅 一斉（{joined}/{total}駅）";
                        peerNumber = "";
                    }
                    else if (call.Page)
                    {
                        var owner = call.Legs.FirstOrDefault(l => l.Owner);
                        peer = (owner?.Label ?? "司令") + "（一斉）";
                        peerNumber = owner != null ? LineNumber(owner.Line) : "";
                    }
                    else
                    {
                        var other = answered.FirstOrDefault() ?? others.FirstOrDefault();
                        peer = other?.Label ?? "";
                        peerNumber = other != null ? LineNumber(other.Line) : "";
                    }

                    var peerHeld = call.Page
                        ? (mine is { Owner: true } ? answered.Count > 0 && answered.All(l => l.Held) : others.Any(l => l.Owner && l.Held))
                        : answered.Any(l => l.Held);

                    calls.Add(new ExtensionCall
                    {
                        Id = call.Id,
                        Status = status,
                        IsPage = call.Page,
                        Peer = peer,
                        PeerNumber = peerNumber,
                        PeerHeld = peerHeld,
                        TransferredBy = (ringing ?? mine)!.TransferredBy,
                        Parties = call.Legs.Where(l => l.Terminal != null).Select(l => new ExtensionParty { Id = l.Terminal!, Label = l.Label, Held = l.Held }).ToList(),
                        Seconds = (int)Math.Max(0, (now - (ringing ?? mine)!.Since).TotalSeconds)
                    });
                }

                // 同じ場所のほかの番号への着信（自分がかけた通話は除く）
                var nearby = new List<ExtensionNearby>();
                if (me.Site != null)
                    foreach (var call in _calls.Values.Where(c => !c.Page && !c.Intercom && !c.Legs.Any(l => l.Terminal == me.Id)).OrderBy(c => c.Id))
                    {
                        if (call.Legs.FirstOrDefault(l => l.Terminal == null) is not { } ring || ring.Line == me.Line || SiteOf(ring.Line) != me.Site) continue;
                        var from = call.Legs.FirstOrDefault(l => l != ring);
                        nearby.Add(new ExtensionNearby
                        {
                            CallId = call.Id,
                            Number = LineNumber(ring.Line),
                            Label = EntryOf(ring.Line)!.Phone,
                            Peer = from?.Label ?? "",
                            PeerNumber = from != null ? LineNumber(from.Line) : "",
                            Seconds = (int)Math.Max(0, (now - ring.Since).TotalSeconds)
                        });
                    }

                // 同じ場所で始まっている内線（自分が参加していないもの）
                ExtensionIntercom? intercom = null;
                if (me.Site != null && _calls.Values.FirstOrDefault(c => c.Intercom && c.Site == me.Site && !c.Legs.Any(l => l.Terminal == me.Id)) is { } open)
                {
                    var hear = !open.Answered && Free(me.Id);
                    intercom = new ExtensionIntercom
                    {
                        CallId = open.Id,
                        Caller = open.Caller,
                        Speakers = hear ? open.Legs.Select(l => l.Terminal!).ToList() : new(),
                        Hear = hear,
                        Answered = open.Answered,
                        Count = open.Legs.Count
                    };
                }

                var number = me.Line.Length > 0 ? LineNumber(me.Line) : "";
                views[me.Id] = new ExtensionState
                {
                    Revision = _revision,
                    SelfId = me.Id,
                    Label = me.Label,
                    Number = number,
                    Kind = me.Replaced ? "replaced" : me.Kind,
                    CanUse = me.CanUse,
                    Reason = me.Reason,
                    HandsetLinked = links.ContainsKey(me.Id),
                    Calls = calls,
                    Directory = listed.Where(d => !(me.Line.Length > 0 && number == d.Entry.Number)).Select(d => new ExtensionEntry
                    {
                        Number = d.Entry.Number,
                        Label = d.Entry.Label,
                        Kind = d.Line == "D" ? KindDispatcher : KindStation,
                        Present = onLine.Contains(d.Line)
                            || d.Site != null && onSite.GetValueOrDefault(d.Site) > (me.Site == d.Site ? 1 : 0)
                    }).Concat(mobiles.Where(m => m.Number != number).Select(m => new ExtensionEntry
                    {
                        Number = m.Number, Label = m.Label, Kind = KindStation, Present = true, Place = m.Place
                    })).ToList(),
                    Crew = crew.Where(d => me.Line != "C:" + d.Number).ToList(),
                    Place = me.Place,
                    CanIntercom = me.Site != null,
                    Nearby = nearby,
                    Intercom = intercom,
                    Shortcuts = me.Line == "D" || me.Line.StartsWith("N:") ? _book.Shortcuts(number) : new()
                };
            }

            return views;
        }
    }

    /// <summary>参加している内線の表示。</summary>
    private static ExtensionCall IntercomCall(Call call, Leg mine, DateTimeOffset now)
    {
        var others = call.Legs.Where(l => l != mine).Select(l => l.Label).ToList();
        return new ExtensionCall
        {
            Id = call.Id,
            Status = "talking",
            IsIntercom = true,
            Peer = others.Count > 0 ? string.Join("、", others) : "呼び出し中",
            Parties = call.Legs.Select(l => new ExtensionParty { Id = l.Terminal!, Label = l.Label }).ToList(),
            Seconds = (int)Math.Max(0, (now - mine.Since).TotalSeconds)
        };
    }

    /// <summary>スマホの受話器（スマホの接続ID → 結んでいる PC の接続ID か null）。</summary>
    public Dictionary<string, string?> Handsets()
    {
        lock (_gate)
        {
            if (_handsets.Count == 0) return new();
            var links = HandsetLinks(Terminals());
            var byPhone = links.ToDictionary(kv => kv.Value, kv => kv.Key);
            return _handsets.Keys.ToDictionary(h => h, h => byPhone.GetValueOrDefault(h));
        }
    }
}
