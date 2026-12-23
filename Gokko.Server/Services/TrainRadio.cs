using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 列車無線。運転士・車掌が司令を呼び出し（F6）、司令員が応答すると、その2人だけがマイクを開ける。
/// ・共通通話は参加者全員に聞こえ、個別通話は当事者の2人に聞こえる。列車の声は、個別通話でも司令員みんなに聞こえる
/// ・司令員の声は、ほかの司令員には流さない（司令員どうしは Discord で話している。列車無線は列車との交信用）
/// ・司令員は何人いてもよい。呼出は司令員みんなに届き、誰かが応答したら、ほかの司令員の一覧から消える
/// ・通話は「司令員1人と運転士・車掌1人」の組ごと。個別通話の組はいくつ同時にあってもよい
/// ・共通の帯域は1つ。共通通話と一斉通告は、どれか1つだけが使える（<see cref="PublicBusy"/>）。話し中のときは、司令員は個別で応答するか、終わるのを待つ。
///   自動の司令は呼出の古い順に1つずつ応答する（自動運転列車の報告も、人の運転士・車掌の呼出も、同じ並び。<see cref="StartAutoCall"/>）
/// ・一斉通告は、司令員1人が全員に話す（同時に1件まで）。運転士・車掌は応答して話せる（何人でも。声は全員に聞こえる）
/// ・司令員から列車を指定して個別に呼び出せる。相手が応答したら個別通話になる（30秒で取り消し）
/// ・音声は今の SignalR の接続で送る（40ms ずつの Opus）。サーバーは展開せずに中継する。共通通話・一斉通告は <see cref="RadioRecorder"/> が録る（個別通話は録らない）
/// ・運転士・車掌は、スマホを受話器として結べる（<see cref="RadioPhones"/>。スマホの声は PC の人が話したものとして中継する）
/// （共同制作者の「列車無線」のパーツを、今のサーバーに移したもの）
/// </summary>
public sealed class TrainRadio(PlayerRegistry players, CrewRelay relay, CrewRoster crew, RadioPhones phones, TimeProvider clock)
{
    private static readonly TimeSpan RequestLife = TimeSpan.FromMinutes(2);

    private sealed record Member(string Id, string Key, string Label, bool IsDispatcher)
    {
        public string Name { get; init; } = "";

        /// <summary>列番（運転士・車掌・添乗）。司令員は空。</summary>
        public string Train { get; init; } = "";

        /// <summary>聞くだけ（乗客でない添乗）。呼び出す・応答する・司令員から呼ばれることはない。</summary>
        public bool ListenOnly { get; init; }
    }

    private sealed record Request(long Id, DateTimeOffset At);

    /// <summary>司令員から列車を指定した個別呼出（応答を待っている間）。</summary>
    private sealed record Offer(long Id, string Dispatcher, string Target, DateTimeOffset At);

    private static readonly TimeSpan OfferLife = TimeSpan.FromSeconds(30);

    /// <summary>送ってよい音声のパケットの数（話す人ごと）。決まった速さより多く送られた分は捨てる。</summary>
    private sealed class Budget(DateTimeOffset now)
    {
        public DateTimeOffset CreditAt = now;
        public double Credit = BudgetBurst;
    }

    private const double BudgetBurst = 4;

    private sealed class Call
    {
        public long Id;
        public required string Dispatcher;
        public string? Caller; // null なら一斉通告
        public bool Private;
        public long AnsweredId; // 呼出に応答して共通通話で始まった通話の番号（応答のチャイム用。個別で始めた通話は 0）
        public bool DispatchNotice;
        public bool BroadcastSession; // 個別に切り替えた間も一斉通告の枠を確保する

        /// <summary>一斉通告に応答して話している運転士・車掌（何人でも）。</summary>
        public readonly HashSet<string> Responders = new();

        public readonly Dictionary<string, Budget> Budgets = new();
        public bool Has(string id) => Dispatcher == id || Caller == id || Responders.Contains(id);

        /// <summary>この通話に出た文字（文字の列車無線。新しいもの <see cref="TrainRadioState.MaxTexts"/> 行まで）。</summary>
        public readonly List<RadioTextLine> Texts = new();
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, string> _dispatchers = new(); // 接続ID → 社員番号
    private readonly Dictionary<string, Request> _pending = new(); // 呼び出した人の接続ID → 呼出
    private readonly Dictionary<long, Call> _calls = new();
    private readonly Dictionary<long, Offer> _offers = new();
    private readonly Dictionary<string, string> _voiceTrains = new(); // 声で話す自動運転列車の参加者ID → 列番（RadioVoice が使う）
    private readonly Dictionary<string, List<RadioPhraseButton>> _reportButtons = new(); // 参加者ID → 報告ボタン（聞き取りの返事の側が出す・消す）
    private readonly Dictionary<string, RadioTextPrefs> _textPrefs = new(); // 参加者ID → 文字の列車無線の設定（聞き専・声）
    private long _textSeq;
    private readonly HashSet<string> _textFallback = new(); // 業務用携帯電話（ボタンと文字）に切り替えた人
    private long _revision = 1;
    private long _serial;

    private static TrainRadioResult Result(bool ok, string message) => new() { Ok = ok, Message = message };

    // ---- 司令員 ----

    /// <summary>司令員として参加した（役職は呼ぶ側で確かめる）。</summary>
    public void AddDispatcher(string connectionId, string crewId)
    {
        lock (_gate)
        {
            _dispatchers[connectionId] = crewId;
            _revision++;
        }
    }

    public bool IsDispatcher(string connectionId)
    {
        lock (_gate) return _dispatchers.ContainsKey(connectionId);
    }

    /// <summary>その接続が司令員なら社員番号、でなければ null。</summary>
    public string? DispatcherCrew(string connectionId)
    {
        lock (_gate) return _dispatchers.GetValueOrDefault(connectionId);
    }

    /// <summary>参加している司令員（接続ID → 社員番号）。</summary>
    public Dictionary<string, string> Dispatchers()
    {
        lock (_gate) return new Dictionary<string, string>(_dispatchers);
    }

    public static string DispatcherLabel(string crewId) => crewId.Length > 0 ? $"司令員 ID:{crewId}" : "司令員";

    // ---- 声で話す自動運転列車（仮の参加者） ----

    /// <summary>声で話す自動運転列車の参加者 ID の頭。接続 ID とは重ならない（SignalR の接続 ID に「:」は入らない）。</summary>
    public const string VoicePrefix = "voice:";

    public static bool IsVoice(string id) => id.StartsWith(VoicePrefix, StringComparison.Ordinal);

    /// <summary>自動の司令（司令員がいないとき、自動運転列車の呼出に応答する）の参加者 ID。</summary>
    public const string AutoDispatcherId = VoicePrefix + "司令";

    public const string AutoDispatcherLabel = "館浜司令（自動）";

    /// <summary>声（VOICEVOX）のクレジット。声の部品があるとき、声の側が起動時に入れる。列車無線の状態に載せて画面に出す。</summary>
    public string VoiceCredit { get; set; } = "";

    /// <summary>
    /// 自動の司令が人の運転士・車掌の呼出にも応答するか（声の部品があり、司令員がいないとき。声の側が1秒ごとに入れる）。
    /// true のあいだは司令員がいなくても呼び出せ、列車無線の状態の司令員の人数にも自動の司令を1人として数える（端末の呼出キーを使えるように）。
    /// </summary>
    public bool AutoAnswer
    {
        get { lock (_gate) return _autoAnswer; }
        set { lock (_gate) { if (_autoAnswer != value) { _autoAnswer = value; _revision++; } } }
    }

    private bool _autoAnswer;

    /// <summary>司令を呼び出している人（仮の列車を除く。古い順）。自動の司令が応答する相手。</summary>
    public List<string> PendingHumans()
    {
        lock (_gate)
        {
            Snapshot();
            return _pending.OrderBy(x => x.Value.Id).Select(x => x.Key).Where(id => !IsVoice(id)).ToList();
        }
    }

    /// <summary>その参加者が車掌か。</summary>
    public bool IsConductor(string memberId) => relay.IsConductor(memberId);

    /// <summary>その参加者の列番（運転士・車掌・仮の列車）。分からなければ空。</summary>
    public string TrainOf(string id)
    {
        lock (_gate) return _voiceTrains.TryGetValue(id, out var t) ? t : Snapshot().TryGetValue(id, out var m) ? m.Train : "";
    }

    /// <summary>司令として話す人か（司令員と自動の司令）。</summary>
    private bool IsDispatcherId(string id) => _dispatchers.ContainsKey(id) || id == AutoDispatcherId;

    /// <summary>
    /// 自動の司令が、仮の列車（自動運転列車）の呼出に応答する（共通通話を始める）。司令員がいないときに声の側が使う。
    /// 通話の番号を返す。その列車がもう通話中・抜けていれば null。
    /// 共通の帯域が話し中なら null（終わるまで待つ）。先に呼び出している人・列車がいれば、その番が済むまで null
    /// （同時に複数の列車が司令と話さない。本番 2026-12-17、特発で止まっていた 3 本が同時に報告した）。
    /// </summary>
    public long? StartAutoCall(string voiceId)
    {
        lock (_gate)
        {
            Snapshot(); // 期限の切れた呼出・抜けた人を片づけてから並びを見る
            if (!(_voiceTrains.ContainsKey(voiceId) || _pending.ContainsKey(voiceId)) || CallOf(voiceId) != null) return null; // 仮の列車か、呼び出している人
            if (PublicCall() != null) return null; // 共通の帯域が話し中
            var mine = _pending.TryGetValue(voiceId, out var own) ? own.Id : long.MaxValue;
            if (_pending.Any(p => p.Key != voiceId && p.Value.Id < mine)) return null; // 先に呼び出している人がいる
            var answered = _pending.Remove(voiceId, out var request) ? request.Id : 0;
            if (answered > 0) _revision++;
            foreach (var offer in _offers.Values.Where(o => o.Target == voiceId).ToList()) _offers.Remove(offer.Id);
            var call = new Call { Dispatcher = AutoDispatcherId, Caller = voiceId, AnsweredId = answered };
            Renumber(call);
            return call.Id;
        }
    }

    /// <summary>その参加者の通話を終える（自動の司令の終話・仮の列車を抜くとき）。</summary>
    public void EndCallOf(string id)
    {
        lock (_gate)
        {
            if (CallOf(id) is { } call) EndCall(call);
        }
    }

    /// <summary>その参加者の通話の相手が自動の司令か。</summary>
    public bool IsAutoCall(string id)
    {
        lock (_gate) return CallOf(id) is { Dispatcher: AutoDispatcherId };
    }

    // ---- 聞き取り（RadioHeard） ----

    /// <summary>
    /// その参加者がその通話の当事者で、相手が声（自動運転列車・自動の司令）なら、相手の参加者 ID。そうでなければ null。
    /// 司令員が自動運転列車と話しているときは列車、運転士が自動の司令と話しているときは自動の司令。
    /// </summary>
    public string? VoicePartnerOf(string id, long callId)
    {
        lock (_gate)
        {
            if (_calls.TryGetValue(callId, out var call)) return VoicePartner(call, id);
            return _endedVoice.TryGetValue((callId, id), out var ended) && clock.GetUtcNow() - ended.At <= EndedVoiceGrace ? ended.Partner : null;
        }
    }

    private static readonly TimeSpan EndedVoiceGrace = TimeSpan.FromSeconds(10);
    private readonly Dictionary<(long CallId, string Member), (string Partner, DateTimeOffset At)> _endedVoice = new(); // 終わった声の通話（_gate の中で触る）

    /// <summary>その参加者の通話の司令員（人・自動）の ID。通話していなければ null。</summary>
    public string? DispatcherOf(string id)
    {
        lock (_gate) return CallOf(id)?.Dispatcher;
    }

    private static string? VoicePartner(Call call, string id)
    {
        if (!call.Has(id) || IsVoice(id)) return null;
        if (call.Dispatcher == AutoDispatcherId) return AutoDispatcherId;
        return call.Dispatcher == id && call.Caller is { } caller && IsVoice(caller) ? caller : null;
    }

    // ---- 文字の列車無線 ----

    /// <summary>文字の列車無線: 文を組むボタンを、その人に合わせて作る（踏切・抑止の駅など。RadioTextService が入れる）。</summary>
    public Func<string, List<RadioTextButton>>? TextButtonsFor { get; set; }

    /// <summary>文字の列車無線: 文の頭（「1284C列車運転士です。」。RadioTextService が入れる）。</summary>
    public Func<string, string>? TextHeadFor { get; set; }

    /// <summary>文字の列車無線: 自動運転列車と話している司令員のボタンと文の頭（話していなければ null。RadioTextService が入れる）。</summary>
    public Func<string, (List<RadioTextButton> Buttons, string Head)?>? DispatcherTextFor { get; set; }

    /// <summary>文字の列車無線: 選べる声（運転士の声の名前）。</summary>
    public List<string> TextVoices { get; set; } = new();

    public void SetTextPrefs(string id, RadioTextPrefs prefs)
    {
        lock (_gate)
        {
            _textPrefs[id] = new RadioTextPrefs { ListenOnly = prefs.ListenOnly, Voice = prefs.Voice is { Length: <= 40 } v ? v : "" };
            _revision++;
        }
    }

    /// <summary>司令員（人・自動）か。</summary>
    public bool IsDispatcherMember(string id)
    {
        lock (_gate) return IsDispatcherId(id);
    }

    /// <summary>
    /// 自動の司令との通話で、声を聞き取れずに「業務用携帯電話で連絡します」となった（通話は閉じず、ボタンと文字で続ける。ユーザーが決めた。2026-12-10）。
    /// 聞き取りを止め、端末は文を組む画面を出す。通話が終われば消える。
    /// </summary>
    public void SetTextFallback(string id, bool on)
    {
        lock (_gate)
        {
            if (on ? _textFallback.Add(id) : _textFallback.Remove(id)) _revision++;
        }
    }

    public RadioTextPrefs TextPrefsOf(string id)
    {
        lock (_gate) return _textPrefs.GetValueOrDefault(id) ?? new RadioTextPrefs();
    }

    /// <summary>その人の通話の相手が司令員（人）か（手打ちの文を送れるのはこのときだけ）。司令員自身なら、相手が人の運転士・車掌か。</summary>
    public bool TalksWithHuman(string id)
    {
        lock (_gate)
        {
            if (CallOf(id) is not { } call) return false;
            if (call.Dispatcher == id) return call.Caller is { } c && !IsVoice(c);
            return !IsVoice(call.Dispatcher);
        }
    }

    /// <summary>通話に文字の1行を出す（その通話が聞こえる人みんなに見える）。通話がなければ false。</summary>
    public bool PostText(string fromId, string text, string? callOf = null)
    {
        lock (_gate)
        {
            if (CallOf(callOf ?? fromId) is not { } call || (callOf == null && !call.Has(fromId))) return false;
            var members = Snapshot();
            var from = fromId == AutoDispatcherId ? AutoDispatcherLabel : members.TryGetValue(fromId, out var m) ? m.Label : fromId;
            call.Texts.Add(new RadioTextLine { Id = ++_textSeq, Utc = clock.GetUtcNow().UtcDateTime, From = from, Text = text, FromDispatcher = IsDispatcherId(fromId) });
            if (call.Texts.Count > TrainRadioState.MaxTexts) call.Texts.RemoveRange(0, call.Texts.Count - TrainRadioState.MaxTexts);
            _revision++;
            return true;
        }
    }

    /// <summary>報告ボタンを出す（空の並びで消す）。列車無線の状態に載せて配る。</summary>
    public void SetReportButtons(string id, IReadOnlyList<RadioPhraseButton> buttons)
    {
        lock (_gate)
        {
            var had = _reportButtons.ContainsKey(id);
            if (buttons.Count == 0) _reportButtons.Remove(id);
            else _reportButtons[id] = buttons.ToList();
            if (had || buttons.Count > 0) _revision++;
        }
    }

    /// <summary>司令員（人）が無線に参加しているか。</summary>
    public bool HasDispatcher
    {
        get { lock (_gate) return _dispatchers.Count > 0; }
    }

    /// <summary>
    /// 自動運転列車を「無線に参加する仮の列車」として入れる（運転士として。呼出・通話・交信の記録は人の運転士と同じ）。
    /// 参加者 ID を返す。同じ列番がもう入っていれば、その ID。
    /// </summary>
    public string AddVoiceTrain(string train)
    {
        var id = VoicePrefix + train;
        lock (_gate)
        {
            if (_voiceTrains.TryAdd(id, train)) _revision++;
        }
        return id;
    }

    /// <summary>仮の列車を抜く（呼出・通話も片づける）。</summary>
    public void RemoveVoiceTrain(string id)
    {
        lock (_gate)
        {
            if (!_voiceTrains.Remove(id)) return;
            _revision++;
        }
        Remove(id);
    }

    /// <summary>その参加者が今入っている通話の番号（なければ null）。</summary>
    public long? CallIdOf(string id)
    {
        lock (_gate)
        {
            Snapshot();
            return CallOf(id)?.Id;
        }
    }

    /// <summary>その参加者が司令を呼び出し中か（期限の切れた呼出は消してから見る）。</summary>
    public bool IsRequesting(string id)
    {
        lock (_gate)
        {
            Snapshot();
            return _pending.ContainsKey(id);
        }
    }

    // ---- 参加者 ----

    /// <summary>無線を聞ける人（運転士・車掌・司令員）。継続乗務で残している在線は入れない。</summary>
    private List<Member> Members()
    {
        var list = new List<Member>();
        foreach (var p in players.Snapshot())
        {
            if (PlayerRegistry.IsVirtual(p.ConnectionId)) continue;
            list.Add(new Member(p.ConnectionId, p.CrewId, TrainLabel(p.TrainNumber, "運転士"), false) { Train = p.TrainNumber });
        }

        foreach (var c in relay.Conductors())
            list.Add(new Member(c.ConnectionId, c.CrewId, TrainLabel(c.TrainNumber, "車掌"), false) { Train = c.TrainNumber });
        // 乗客でない添乗は、聞くだけ（乗客として乗っている添乗には、列車無線は届かない）
        foreach (var r in relay.Riders())
            if (!r.Passenger)
                list.Add(new Member(r.ConnectionId, r.CrewId, TrainLabel(r.TrainNumber, "添乗"), false) { ListenOnly = true, Train = r.TrainNumber });
        foreach (var (id, crewId) in _dispatchers)
            list.Add(new Member(id, crewId, DispatcherLabel(crewId), true));
        foreach (var (id, train) in _voiceTrains)
            list.Add(new Member(id, "", TrainLabel(train, "自動運転"), false) { Train = train });
        if (_calls.Values.Any(c => c.Dispatcher == AutoDispatcherId))
            list.Add(new Member(AutoDispatcherId, "", AutoDispatcherLabel, true));
        return list.Select(m => m with { Name = m.Key.Length > 0 ? crew.InfoOf(m.Key)?.Name ?? "" : "" }).ToList();
    }

    /// <summary>
    /// 無線を聞ける人の接続ID と、司令員か（Members と同じ顔ぶれ）。音声1パケットごとに宛先を決めるのに使うので、
    /// 名前・列番は作らない（Members は参加者の複製と、1人ずつの名前の引き当てをする）。
    /// </summary>
    private IEnumerable<(string Id, bool IsDispatcher)> MemberIds()
    {
        foreach (var id in players.ConnectionIds())
            if (!PlayerRegistry.IsVirtual(id)) yield return (id, false);
        foreach (var id in relay.RadioListenerIds())
            yield return (id, false);
        foreach (var id in _dispatchers.Keys)
            yield return (id, true);
        foreach (var id in _voiceTrains.Keys)
            yield return (id, false);
    }

    /// <summary>参加者の名前（「1040列車（運転士）」など）。いなければ空。</summary>
    public string LabelOf(string id)
    {
        lock (_gate) return Members().FirstOrDefault(m => m.Id == id)?.Label ?? "";
    }

    private static string TrainLabel(string train, string role) => (train.Length > 0 ? $"{train}列車" : "列番未設定") + $"（{role}）";

    /// <summary>抜けた人の呼出・通話を片づける。期限の切れた呼出を消す。</summary>
    private void Clean(Dictionary<string, Member> members)
    {
        var now = clock.GetUtcNow();
        foreach (var (id, request) in _pending.ToArray())
            if (!members.ContainsKey(id) || (now - request.At > RequestLife && !(IsVoice(id) && _autoAnswer))) // 自動の司令の順番を待つ自動運転列車は、並びを保つ
            {
                _pending.Remove(id);
                _revision++;
            }

        foreach (var call in _calls.Values.ToArray())
            if (!members.ContainsKey(call.Dispatcher) || (call.Caller != null && !members.ContainsKey(call.Caller)))
                EndCall(call);
            else
                foreach (var r in call.Responders.Where(r => !members.ContainsKey(r)).ToList())
                    RemoveResponder(call, r);

        // 個別呼出: 抜けた・30秒たった・相手がほかの通話に入ったら取り消す
        foreach (var offer in _offers.Values.ToArray())
            if (!members.ContainsKey(offer.Dispatcher) || !members.ContainsKey(offer.Target) || now - offer.At > OfferLife || CallOf(offer.Target) != null)
            {
                _offers.Remove(offer.Id);
                _revision++;
            }
    }

    private Dictionary<string, Member> Snapshot()
    {
        var members = Members().GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
        Clean(members);
        return members;
    }

    private Call? CallOf(string id) => _calls.Values.FirstOrDefault(c => c.Has(id));

    /// <summary>共通の帯域を使っている通話（共通通話・一斉通告。個別通話は別）。except は数えない（その通話を共通に戻すとき）。</summary>
    private Call? PublicCall(Call? except = null) => _calls.Values.FirstOrDefault(c => c != except && !c.Private);

    /// <summary>共通の帯域が話し中のときの、断る理由。</summary>
    private string BusyMessage(Call busy, string then)
    {
        var who = busy.Caller == null ? "一斉通告" : $"{Members().FirstOrDefault(m => m.Id == busy.Caller)?.Label ?? "ほかの列車"}との共通通話";
        return $"共通の帯域は話し中です（{who}）。{then}";
    }

    /// <summary>共通の帯域（共通通話・一斉通告）が話し中か。</summary>
    public bool PublicBusy
    {
        get { lock (_gate) return PublicCall() != null; }
    }
    private Offer? OfferFrom(string dispatcher) => _offers.Values.FirstOrDefault(o => o.Dispatcher == dispatcher);
    private Offer? OfferTo(string target) => _offers.Values.FirstOrDefault(o => o.Target == target);

    private void EndCall(Call call)
    {
        // 声の相手との通話は、終わってからしばらく聞き取りを受ける（息つぎの前に通話を切ると、最後のひとことが通話のあとに届く。本番 2026-12-10）
        var now = clock.GetUtcNow();
        foreach (var old in _endedVoice.Where(x => now - x.Value.At > EndedVoiceGrace).Select(x => x.Key).ToList()) _endedVoice.Remove(old);
        foreach (var member in new[] { call.Dispatcher, call.Caller }.OfType<string>())
            if (VoicePartner(call, member) is { } partner) _endedVoice[(call.Id, member)] = (partner, now);
        if (call.Caller != null) _textFallback.Remove(call.Caller);
        _calls.Remove(call.Id);
        _revision++;
    }

    private void RemoveResponder(Call call, string id)
    {
        call.Responders.Remove(id);
        call.Budgets.Remove(id);
        _revision++;
    }

    /// <summary>通話に新しい番号を振る（共通・個別を切り替えたとき、前の宛先の音声が混ざらないように）。</summary>
    private void Renumber(Call call)
    {
        _calls.Remove(call.Id);
        call.Id = ++_serial;
        call.Budgets.Clear();
        var now = clock.GetUtcNow();
        call.Budgets[call.Dispatcher] = new Budget(now);
        if (call.Caller != null) call.Budgets[call.Caller] = new Budget(now);
        foreach (var r in call.Responders) call.Budgets[r] = new Budget(now);
        _calls[call.Id] = call;
        _revision++;
    }

    // ---- 操作 ----

    public TrainRadioResult RequestCall(string id)
    {
        lock (_gate)
        {
            var members = Snapshot();
            if (!members.TryGetValue(id, out var me)) return Result(false, "サーバーに参加してから操作してください");
            if (me.IsDispatcher) return Result(false, "司令員は呼び出せません");
            if (me.ListenOnly) return Result(false, "添乗は列車無線を聞くだけです");
            if (_dispatchers.Count == 0 && !_autoAnswer) return Result(false, "司令員が参加していません");
            if (CallOf(id) != null) return Result(false, "通話中です");
            if (!_pending.ContainsKey(id))
            {
                _pending[id] = new Request(++_serial, clock.GetUtcNow());
                _revision++;
            }

            return Result(true, "司令を呼び出しています");
        }
    }

    public TrainRadioResult CancelRequest(string id)
    {
        lock (_gate)
        {
            if (_pending.Remove(id)) _revision++;
            // 応答と取消が行き違ったときも、取り消した人のマイクは開かない
            if (CallOf(id) is { Caller: not null } call && call.Caller == id) EndCall(call);
            return Result(true, "呼出を取り消しました");
        }
    }

    public TrainRadioResult Answer(string id, long requestId, bool privateCall)
    {
        lock (_gate)
        {
            Snapshot();
            if (!_dispatchers.ContainsKey(id)) return Result(false, "応答できるのは司令員だけです");
            if (CallOf(id) != null) return Result(false, "今の通話を終えてから応答してください");
            if (OfferFrom(id) != null) return Result(false, "個別呼出を取り消してから応答してください");
            var caller = _pending.FirstOrDefault(p => p.Value.Id == requestId).Key;
            if (caller == null) return Result(false, "この呼出は、ほかの司令員が応答したか、取り消されました");
            if (!privateCall && PublicCall() is { } busy) return Result(false, BusyMessage(busy, "個別で応答するか、終わってから応答してください"));
            _pending.Remove(caller);
            var call = new Call { Dispatcher = id, Caller = caller, Private = privateCall, AnsweredId = privateCall ? 0 : requestId };
            Renumber(call);
            return Result(true, privateCall ? "個別通話を始めました" : "共通通話を始めました");
        }
    }

    public TrainRadioResult StartBroadcast(string id, bool dispatchNotice = false)
    {
        lock (_gate)
        {
            Snapshot();
            if (!_dispatchers.ContainsKey(id)) return Result(false, "一斉通告は司令員だけが流せます");
            if (CallOf(id) != null) return Result(false, "今の通話を終えてから一斉通告してください");
            if (OfferFrom(id) != null) return Result(false, "個別呼出を取り消してから一斉通告してください");
            if (_calls.Values.FirstOrDefault(c => c.BroadcastSession) is { } other)
                return Result(false, $"{DispatcherLabel(_dispatchers.GetValueOrDefault(other.Dispatcher, ""))} が一斉通告中です");
            if (PublicCall() is { } busy) return Result(false, BusyMessage(busy, "終わってから一斉通告してください"));
            // 全員で開始チャイムを鳴らす。司令員のマイクはすぐ開く（チャイムと声は重なって流れる）
            Renumber(new Call { Dispatcher = id, BroadcastSession = true, DispatchNotice = dispatchNotice });
            return Result(true, "一斉通告を始めました（全員に聞こえます）");
        }
    }

    /// <summary>
    /// 運転士・車掌: 一斉通告に応答して話す（何人でも。声は全員に聞こえる）。
    /// 取消（<see cref="End"/>）で自分の送話だけ止め、通告はそのまま聞こえる。もう一度応答してもよい。
    /// </summary>
    public TrainRadioResult RespondBroadcast(string id, long callId)
    {
        lock (_gate)
        {
            var members = Snapshot();
            if (!members.TryGetValue(id, out var me)) return Result(false, "サーバーに参加してから操作してください");
            if (me.IsDispatcher || me.ListenOnly) return Result(false, "一斉通告に応答できるのは運転士・車掌です");
            if (!_calls.TryGetValue(callId, out var call) || call.Caller != null) return Result(false, "この一斉通告は終わっています");
            if (CallOf(id) is { } mine && mine != call) return Result(false, "通話中です");
            if (call.Responders.Add(id))
            {
                call.Budgets[id] = new Budget(clock.GetUtcNow());
                _revision++;
            }

            if (_pending.Remove(id)) _revision++; // 自分の呼出待ちは、この応答で済ませる
            return Result(true, "一斉通告に応答しています（全員に聞こえます。取消で送話を終えます）");
        }
    }

    /// <summary>司令員: 列車（運転士・車掌）を指定して個別に呼び出す。相手が応答したら個別通話になる（30秒で取り消し）。</summary>
    public TrainRadioResult CallTrain(string id, string? target)
    {
        lock (_gate)
        {
            var members = Snapshot();
            if (!_dispatchers.ContainsKey(id)) return Result(false, "個別呼出は司令員だけができます");
            if (CallOf(id) != null) return Result(false, "今の通話を終えてから呼び出してください");
            if (OfferFrom(id) != null) return Result(false, "いまの個別呼出を取り消してから呼び出してください");
            if (target == null || !members.TryGetValue(target, out var who) || who.IsDispatcher || who.ListenOnly) return Result(false, "その列車は参加していません");
            if (CallOf(target) != null) return Result(false, $"{who.Label} は通話中です");
            if (OfferTo(target) != null) return Result(false, $"{who.Label} は、ほかの司令員が呼び出しています");
            // 自動運転列車は、すぐ応答して共通通話になる（個別通話にはしない。声の側が「…列車運転士ですどうぞ」と応える）
            if (IsVoice(target))
            {
                if (PublicCall() is { } busy) return Result(false, BusyMessage(busy, "終わってから呼び出してください"));
                if (_pending.Remove(target)) _revision++;
                Renumber(new Call { Dispatcher = id, Caller = target, AnsweredId = ++_serial });
                return Result(true, $"{who.Label} と共通通話を始めました");
            }
            var offer = new Offer(++_serial, id, target, clock.GetUtcNow());
            _offers[offer.Id] = offer;
            _revision++;
            return Result(true, $"{who.Label} を個別に呼び出しています");
        }
    }

    /// <summary>運転士・車掌: 司令員からの個別呼出に応答する（個別通話が始まる）。</summary>
    public TrainRadioResult AcceptOffer(string id, long offerId)
    {
        lock (_gate)
        {
            Snapshot();
            if (!_offers.TryGetValue(offerId, out var offer) || offer.Target != id) return Result(false, "この呼出は終わっています");
            _offers.Remove(offerId);
            _revision++;
            if (CallOf(offer.Dispatcher) != null || CallOf(id) != null) return Result(false, "司令員が通話中になったので、つながりませんでした");
            if (_pending.Remove(id)) _revision++; // 自分の呼出待ちは、この通話で済ませる
            Renumber(new Call { Dispatcher = offer.Dispatcher, Caller = id, Private = true });
            return Result(true, "司令員と個別通話を始めました");
        }
    }

    /// <summary>個別呼出を取り消す（呼び出した司令員・呼ばれた人のどちらからでも）。</summary>
    public TrainRadioResult CancelOffer(string id, long offerId)
    {
        lock (_gate)
        {
            if (!_offers.TryGetValue(offerId, out var offer) || (offer.Dispatcher != id && offer.Target != id)) return Result(false, "この呼出は終わっています");
            _offers.Remove(offerId);
            _revision++;
            return Result(true, "個別呼出を取り消しました");
        }
    }

    public TrainRadioResult ChangeMode(string id, long callId, bool privateCall, string? responder = null)
    {
        lock (_gate)
        {
            Snapshot();
            if (!_calls.TryGetValue(callId, out var call) || call.Dispatcher != id)
                return Result(false, "通話中の司令員だけが切り替えられます");
            if (responder != null && (!call.BroadcastSession || call.Private))
                return Result(false, "共通の一斉通告中に操作してください");
            if (call.Private != privateCall)
            {
                if (!privateCall && PublicCall(call) is { } busy) return Result(false, BusyMessage(busy, "終わってから共通通話に戻してください"));
                if (call.BroadcastSession)
                {
                    if (privateCall)
                    {
                        if (responder == null || !call.Responders.Contains(responder))
                            return Result(false, "一斉通告に応答中の乗務員を選んでください");
                        call.Caller = responder;
                        call.Responders.Clear(); // 他の乗務員のマイクは閉じる。共通に戻れば再応答できる
                    }
                    else
                    {
                        call.Responders.Add(call.Caller!);
                        call.Caller = null;
                    }
                }
                call.Private = privateCall;
                Renumber(call);
            }

            return Result(true, privateCall ? "個別通話に切り替えました" : "共通通話に戻しました");
        }
    }

    public TrainRadioResult End(string id, long callId)
    {
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out var call) || !call.Has(id)) return Result(false, "通話の当事者だけが終えられます");
            if (call.Responders.Contains(id))
            {
                RemoveResponder(call, id); // 一斉通告への応答だけ止める（通告は続く）
                return Result(true, "応答を終えました（一斉通告は引き続き聞こえます）");
            }

            EndCall(call);
            return Result(true, call.Caller == null ? "一斉通告を終えました" : "通話を終えました");
        }
    }

    /// <summary>接続が切れた（呼出・通話を片づける）。</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            if (_pending.Remove(id)) _revision++;
            if (_reportButtons.Remove(id)) _revision++;
            _textPrefs.Remove(id);
            _textFallback.Remove(id);
            if (_dispatchers.Remove(id)) _revision++;
            foreach (var offer in _offers.Values.Where(o => o.Dispatcher == id || o.Target == id).ToList())
            {
                _offers.Remove(offer.Id);
                _revision++;
            }
            foreach (var call in _calls.Values.Where(c => c.Has(id)).ToList())
                if (call.Responders.Contains(id)) RemoveResponder(call, id);
                else EndCall(call);
        }
    }

    /// <summary>音声の宛先（接続ID）。送ってよくない音声なら空。</summary>
    public IReadOnlyList<string> Route(string id, TrainRadioPacket packet) => Route(id, packet, out _);

    /// <summary>音声の宛先（接続ID）。toMonitors は、モニター（受信だけ）にも聞かせてよい音声か（共通通話・一斉通告）。</summary>
    public IReadOnlyList<string> Route(string id, TrainRadioPacket packet, out bool toMonitors)
    {
        toMonitors = false;
        if (packet.Opus is not { Length: > 0 and <= TrainRadioFormat.MaxPacketBytes }) return [];
        lock (_gate)
        {
            if (!_calls.TryGetValue(packet.SessionId, out var call) || !call.Has(id) || !call.Budgets.TryGetValue(id, out var budget)) return [];
            var now = clock.GetUtcNow();
            budget.Credit = Math.Min(BudgetBurst,
                budget.Credit + Math.Max(0, (now - budget.CreditAt).TotalSeconds) * TrainRadioFormat.PacketsPerSecond);
            budget.CreditAt = now;
            if (budget.Credit < 1) return []; // 送りすぎ
            budget.Credit -= 1;
            packet.SenderId = id; // なりすましを許さない
            toMonitors = !call.Private;

            // 司令員の声は、ほかの司令員には送らない（司令員どうしは別の通話（Discord）で話している。列車無線は列車との交信用）
            // 運転士・車掌の声は、個別通話でも司令員みんなに届く（司令員は列車の声をすべて聞ける）
            // 声で話す自動運転列車（仮の参加者）には送らない（つなぐ先がない）
            if (IsDispatcherId(id))
                return call.Private
                    ? IsVoice(call.Caller!) ? [] : [call.Caller!]
                    : MemberIds().Where(m => !m.IsDispatcher && !IsVoice(m.Id)).Select(m => m.Id).Distinct().ToList();
            if (call.Private)
                return _dispatchers.Keys.Where(m => m != id).Distinct().ToList();
            return MemberIds().Select(m => m.Id).Where(m => m != id && !IsVoice(m)).Distinct().ToList();
        }
    }

    // ---- 交信の記録（RadioRecorder）へ ----

    /// <summary>
    /// 記録に残す、話した人と通話の中身。Kind は「共通」「一斉通告」「通告応答」（一斉通告に応答した運転士・車掌の声）。
    /// 個別通話・終わった通話・当事者でない人なら null（個別通話は録らない）。
    /// </summary>
    public RadioSpeechInfo? SpeechInfo(long callId, string speakerId)
    {
        lock (_gate)
        {
            if (!_calls.TryGetValue(callId, out var call) || call.Private || !call.Has(speakerId)) return null;
            var members = Members().GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());
            var speaker = members.GetValueOrDefault(speakerId);
            var dispatcher = members.GetValueOrDefault(call.Dispatcher);
            var caller = call.Caller != null ? members.GetValueOrDefault(call.Caller) : null;
            var isDispatcher = speakerId == call.Dispatcher;
            var kind = call.Caller != null ? "共通" : isDispatcher ? "一斉通告" : "通告応答";
            return new RadioSpeechInfo(kind, isDispatcher, speaker?.Label ?? "", speaker?.Name ?? "", speaker?.Train ?? "",
                dispatcher?.Label ?? DispatcherLabel(_dispatchers.GetValueOrDefault(call.Dispatcher, "")), dispatcher?.Name ?? "",
                call.Caller != null ? caller?.Train ?? "" : "", IsVoice(speakerId));
        }
    }

    /// <summary>その通話が、まだ続いている共通通話・一斉通告か（個別に切り替えたら false）。</summary>
    public bool IsPublicCall(long callId)
    {
        lock (_gate) return _calls.TryGetValue(callId, out var call) && !call.Private;
    }

    // ---- 配信 ----

    /// <summary>モニター（受信だけ）に見せる状態: 共通通話・一斉通告だけ（個別通話は出さない）。</summary>
    public (int Dispatchers, int Members, List<TrainRadioCall> Calls) PublicView()
    {
        lock (_gate)
        {
            var members = Snapshot();
            TrainRadioSpeaker Speaker(string id) => members.TryGetValue(id, out var m)
                ? new TrainRadioSpeaker { Id = id, Label = m.Label }
                : new TrainRadioSpeaker { Id = id };
            var calls = _calls.Values.Where(c => !c.Private).OrderBy(c => c.Id).Select(c => new TrainRadioCall
            {
                Id = c.Id, DispatchNotice = c.DispatchNotice, Dispatcher = Speaker(c.Dispatcher), Caller = c.Caller == null ? null : Speaker(c.Caller),
                Responders = c.Responders.Select(Speaker).OrderBy(s => s.Label, StringComparer.CurrentCulture).ToList()
            }).ToList();
            return (_dispatchers.Count, members.Values.Count(m => !m.IsDispatcher && !m.ListenOnly && !IsVoice(m.Id)), calls);
        }
    }

    /// <summary>
    /// 参加者ごとの列車無線の状態（接続ID → 状態）。作るのが重い（文を組むボタンに、近い踏切を探す）ので、作ったものを短いあいだ使い回す
    /// （0.5秒ごとの配信・スマホへの1秒ごとの配信で同じものを使う）。操作のあとの配信は <paramref name="fresh"/> で作り直す。
    /// 返したものは配る側で書き換えないこと（同じものをほかの配信でも使う）。
    /// </summary>
    public Dictionary<string, TrainRadioState> Views(bool fresh = false)
    {
        var now = Environment.TickCount64;
        if (!fresh && _viewsCache is { } c && now - c.Tick < ViewsMaxAgeMs) return c.Views;
        var views = BuildViews();
        _viewsCache = new ViewsCache(views, now);
        return views;
    }

    private const long ViewsMaxAgeMs = 450; // 0.5秒ごとの配信は毎回作り、そのあいだのスマホ・モニターへの配信は使い回す
    private sealed record ViewsCache(Dictionary<string, TrainRadioState> Views, long Tick);
    private volatile ViewsCache? _viewsCache;

    private Dictionary<string, TrainRadioState> BuildViews()
    {
        var views = ViewsLocked();
        // 文を組むボタン・文の頭は、ほかの道具（列車の位置・指示）から作るので、鍵の外で入れる
        foreach (var (id, v) in views)
        {
            v.TextFree = v.MyCall != null && TalksWithHuman(id);
            if (v.IsDispatcher)
            {
                // 司令員: 自動運転列車と話しているあいだは、指示のボタンと手打ち（列車が読んで復唱する。2026-12-11）
                if (v.MyCall != null && DispatcherTextFor?.Invoke(id) is { } d)
                {
                    v.TextButtons = d.Buttons;
                    v.TextHead = d.Head;
                    v.TextFree = true;
                }
                continue;
            }
            // 運転士・車掌は、通話の前から文を組めるように、いつも載せる
            v.TextButtons = TextButtonsFor?.Invoke(id) ?? new();
            v.TextHead = TextHeadFor?.Invoke(id) ?? "";
        }
        return views;
    }

    private Dictionary<string, TrainRadioState> ViewsLocked()
    {
        var links = phones.Links();
        lock (_gate)
        {
            var members = Snapshot();
            TrainRadioSpeaker Speaker(string id) => members.TryGetValue(id, out var m)
                ? new TrainRadioSpeaker { Id = id, Key = m.Key, Label = m.Label, Name = m.Name }
                : new TrainRadioSpeaker { Id = id };
            var calls = _calls.Values.OrderBy(c => c.Id).Select(c => (Call: c, View: new TrainRadioCall
            {
                Id = c.Id, AnsweredId = c.AnsweredId, DispatchNotice = c.DispatchNotice, IsPrivate = c.Private, BroadcastSession = c.BroadcastSession, Dispatcher = Speaker(c.Dispatcher), Caller = c.Caller == null ? null : Speaker(c.Caller),
                Responders = c.Responders.Select(Speaker).OrderBy(s => s.Label, StringComparer.CurrentCulture).ToList(),
                Texts = c.Texts.ToList()
            })).ToList();
            TrainRadioOffer OfferView(long offerId, string who) => new() { Id = offerId, Label = members.TryGetValue(who, out var m) ? m.Label : "" };
            var targets = members.Values.Where(m => !m.IsDispatcher && !m.ListenOnly)
                .Select(m => new TrainRadioTarget { Id = m.Id, Label = m.Name.Length > 0 ? $"{m.Label}　{m.Name}" : m.Label })
                .OrderBy(t => t.Label, StringComparer.CurrentCulture).ToList();
            var requests = _pending.OrderBy(x => x.Value.Id)
                .Select(x => new TrainRadioRequest { Id = x.Value.Id, Label = members.TryGetValue(x.Key, out var m) ? m.Label : "" }).ToList();

            return members.Values.Where(m => !IsVoice(m.Id)).ToDictionary(m => m.Id, m => new TrainRadioState
            {
                Revision = _revision,
                SelfId = m.Id,
                IsDispatcher = m.IsDispatcher,
                DispatcherCount = _dispatchers.Count + (_dispatchers.Count == 0 && _autoAnswer ? 1 : 0),
                VoiceCredit = VoiceCredit,
                MyCall = calls.FirstOrDefault(c => c.Call.Has(m.Id)).View,
                Audible = calls.Where(c => !c.Call.Private || m.IsDispatcher || c.Call.Has(m.Id)).Select(c => c.View).ToList(),
                OwnRequestPending = _pending.ContainsKey(m.Id),
                Incoming = OfferTo(m.Id) is { } inc ? OfferView(inc.Id, inc.Dispatcher) : null,
                Outgoing = OfferFrom(m.Id) is { } outg ? OfferView(outg.Id, outg.Target) : null,
                Targets = m.IsDispatcher ? targets : new(),
                ListenForVoice = calls.FirstOrDefault(c => c.Call.Has(m.Id)).Call is { } mine && VoicePartner(mine, m.Id) != null
                    && !(_textPrefs.GetValueOrDefault(m.Id)?.ListenOnly ?? false) && !_textFallback.Contains(m.Id), // 聞き専・業務用携帯電話は聞き取らない（ボタンと文字で話す）
                TextFallback = _textFallback.Contains(m.Id),
                ReportButtons = _reportButtons.GetValueOrDefault(m.Id) ?? new(),
                PhoneLinked = links.ContainsKey(m.Id),
                TextVoices = m.IsDispatcher ? new() : TextVoices,
                TextListenOnly = _textPrefs.GetValueOrDefault(m.Id)?.ListenOnly ?? false,
                Requests = m.IsDispatcher ? requests : new()
            });
        }
    }
}

/// <summary>交信の記録に残す、話した人と通話の中身（<see cref="TrainRadio.SpeechInfo"/>）。</summary>
public sealed record RadioSpeechInfo(string Kind, bool SpeakerIsDispatcher, string SpeakerLabel, string SpeakerName, string SpeakerTrain,
    string DispatcherLabel, string DispatcherName, string CallerTrain, bool SpeakerIsAuto);
