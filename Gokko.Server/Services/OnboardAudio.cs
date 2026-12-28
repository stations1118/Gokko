using Gokko.Common;
using Gokko.Server.Hubs;
using Microsoft.AspNetCore.SignalR;

namespace Gokko.Server.Services;

/// <summary>
/// 列車ごとの放送装置（車内放送・車外放送・インターホン）。届くのは同じ列番の運転士・車掌・添乗の中だけ（ほかの列車・司令には届かない）。
/// ・車内放送・車外放送: 運転士か車掌が、どちらか片方を流す（列車ごとに同時に1人・1種類だけ。先に流した人が止めるまで、ほかの人は流せない）。
///   聞こえるのは、流している人以外の全員（添乗は乗客でも）
/// ・インターホン（連絡）: 運転士と車掌の打ち合わせ。入にしている運転士・車掌どうしと、乗客でない添乗に聞こえる。話せるのは入にしている運転士・車掌だけ
/// ・1人が選べるのは、車内・車外・連絡のどれか1つだけ（ゲームの放送操作盤の切替と同じ）。放送を始めたら自分の連絡は切れ、連絡を入れたら自分の放送は止まる
/// ・車掌は、中継（/crew）で運転士に乗務を許可された人だけを数える（列番を入れただけの人には聞かせない）
/// ・音声は列車無線と同じ形（40ms ずつの Opus）。サーバーは中身を見ずに中継し、記録しない
/// ・駅係員（<see cref="StationStaffs"/>）: 運転士・車掌の車内放送・車外放送は、その列車が担当ホームの範囲にいる駅係員にも届ける
///   （同じ駅のほかのホームの範囲なら「小さめ」の印、車内放送で扉が閉まっていれば「こもらせる」の印を付ける）。
///   駅係員の放送（<see cref="OnboardChannel.Station"/>）は、放送範囲のホームの範囲にいる列車の運転士・添乗（先頭が範囲の中）と車掌（最後尾が範囲の中）、
///   そのホームに立つ駅係員に届ける。範囲を出た人にも <see cref="Linger"/> の間は「範囲の外」の印を付けて送り続け、
///   聞く側が音量をゆっくり下げられるようにする
/// ・引き継ぎの会話（<see cref="OnboardChannel.Handover"/>）: 駅で交代する運転士どうし・車掌どうし（<see cref="HandoverTalk"/>）と、乗客でない添乗の中だけに届ける（添乗も話せる）。
///   宛先に駅係員は入れない。ダイヤ運転中だけ（フリー運転は同じ列番の人が何人もいる）
/// </summary>
public sealed class OnboardAudio(PlayerRegistry players, CrewRelay relay, CrewRoster crew, StationStaffs staffs, CentralControl central, IHubContext<GameHub> hub, ILogger<OnboardAudio> logger, StationTransceiver? transceiver = null, IHubContext<TransceiverHub>? web = null)
{
    /// <summary>範囲を出た人に、範囲の外の印を付けて送り続ける時間（聞く側は約1秒で音量を下げる）。</summary>
    private static readonly TimeSpan Linger = TimeSpan.FromMilliseconds(1500);

    private sealed record Person(string Id, CrewRole Role, string Train, string CrewId, bool Passenger);

    /// <summary>送ってよい音声のパケットの数（話す人ごと）。決まった速さより多く送られた分は捨てる。</summary>
    private sealed class Budget
    {
        public DateTime CreditAt = DateTime.UtcNow;
        public double Credit = BudgetBurst;
    }

    private const double BudgetBurst = 4;

    private readonly object _gate = new();
    private readonly HashSet<string> _intercom = new(); // インターホンを入にしている運転士・車掌（接続ID）
    private readonly Dictionary<string, (string Sender, OnboardChannel Channel)> _broadcasts = new(); // 列番 → 流している人と種類
    private readonly Dictionary<string, Budget> _budgets = new();
    private readonly Dictionary<string, string> _phoneMics = new(); // 社員番号 → スマホのマイクを入にしている接続（乗務タブレット）
    private readonly Dictionary<(string Sender, string To), DateTime> _heard = new(); // ホームと列車の間の音: 最後に範囲の中で届けた時刻

    // 宛先を決めるための、列番ごとの顔ぶれ（音声のたびに作り直さない。0.3秒ごとと、変わったときに作り直す）
    private Dictionary<string, Person> _people = new();
    private DateTime _peopleAt = DateTime.MinValue;

    // 引き継ぎの会話の組み合わせ（_people と一緒に作り直す）と、その中の車掌（乗務を許可される前の人は _people に入らない）
    private List<HandoverPair> _handovers = new();
    private Dictionary<string, Person> _handoverConductors = new();

    private static TrainRadioResult Result(bool ok, string message) => new() { Ok = ok, Message = message };

    /// <summary>放送装置を使える人（運転士・許可された車掌・添乗）。列番のない人は入れない。</summary>
    private Dictionary<string, Person> People(bool fresh = false)
    {
        var now = DateTime.UtcNow;
        if (!fresh && now - _peopleAt < TimeSpan.FromMilliseconds(300)) return _people;
        var list = new Dictionary<string, Person>();
        var snapshot = players.Snapshot();
        var conductors = relay.Conductors();
        var riders = relay.Riders();
        foreach (var p in snapshot)
        {
            if (PlayerRegistry.IsVirtual(p.ConnectionId) || p.TrainNumber.Length == 0) continue;
            list[p.ConnectionId] = new Person(p.ConnectionId, CrewRole.Driver, p.TrainNumber, p.CrewId, false);
        }

        foreach (var c in conductors)
            if (c.TrainNumber.Length > 0 && relay.IsApprovedConductor(c.CrewId, c.TrainNumber))
                list[c.ConnectionId] = new Person(c.ConnectionId, CrewRole.Conductor, c.TrainNumber, c.CrewId, false);
        foreach (var r in riders)
            if (r.TrainNumber.Length > 0)
                list[r.ConnectionId] = new Person(r.ConnectionId, CrewRole.Rider, r.TrainNumber, r.CrewId, r.Passenger);

        _handovers = central.DiaMode ? HandoverTalk.Find(snapshot, conductors, riders, relay.IsApprovedConductor, relay.IsDeclinedConductor, players.SameRun).Where(h => h.InRange).ToList()
            : new List<HandoverPair>();
        _handoverConductors = conductors.Where(c => _handovers.Any(h => h.Old == c.ConnectionId || h.New == c.ConnectionId))
            .ToDictionary(c => c.ConnectionId, c => new Person(c.ConnectionId, CrewRole.Conductor, c.TrainNumber, c.CrewId, false));

        _people = list;
        _peopleAt = now;

        // いなくなった人・列番を変えた人の放送とインターホンを片づける
        foreach (var (train, b) in _broadcasts.ToList())
            if (!list.TryGetValue(b.Sender, out var who) || who.Train != train || who.Role == CrewRole.Rider)
                _broadcasts.Remove(train);
        _intercom.RemoveWhere(id => !list.TryGetValue(id, out var who) || who.Role == CrewRole.Rider);
        foreach (var id in _budgets.Keys.Where(id => !list.ContainsKey(id) && !_handoverConductors.ContainsKey(id)).ToList()) _budgets.Remove(id);
        return list;
    }

    private static string Name(Person p) => p.Role == CrewRole.Driver ? "運転士" : "車掌";

    /// <summary>車内放送・車外放送を流す・止める（None で止める）。</summary>
    public TrainRadioResult SetBroadcast(string id, OnboardChannel channel)
    {
        TrainRadioResult result;
        lock (_gate)
        {
            var people = People(fresh: true);
            if (!people.TryGetValue(id, out var me) || me.Role == CrewRole.Rider)
                return Result(false, me?.Role == CrewRole.Rider ? "添乗は放送を流せません" : "列番を確定して乗務に入ってから操作してください（車掌は運転士の許可が要ります）");
            var current = _broadcasts.GetValueOrDefault(me.Train);
            if (channel is not (OnboardChannel.Inside or OnboardChannel.Outside))
            {
                if (current.Sender == id) _broadcasts.Remove(me.Train);
                result = Result(true, "放送を終えました");
            }
            else if (current.Sender != null && current.Sender != id && people.TryGetValue(current.Sender, out var other))
            {
                return Result(false, $"{Name(other)}が{(current.Channel == OnboardChannel.Outside ? "車外" : "車内")}放送を流しています");
            }
            else
            {
                _broadcasts[me.Train] = (id, channel);
                _intercom.Remove(id); // 車内・車外・連絡はどれか1つ
                result = Result(true, channel == OnboardChannel.Outside ? "車外放送を流しています" : "車内放送を流しています");
            }

            logger.LogInformation("放送 {Train} {Who} {Channel}", me.Train, Name(me), channel);
        }

        _ = PublishAsync();
        return result;
    }

    /// <summary>インターホンの入・切（運転士・車掌）。</summary>
    public TrainRadioResult SetIntercom(string id, bool on)
    {
        lock (_gate)
        {
            var people = People(fresh: true);
            if (!people.TryGetValue(id, out var me) || me.Role == CrewRole.Rider)
                return Result(false, me?.Role == CrewRole.Rider ? "添乗はインターホンを使えません" : "列番を確定して乗務に入ってから操作してください（車掌は運転士の許可が要ります）");
            if (on)
            {
                _intercom.Add(id);
                if (_broadcasts.GetValueOrDefault(me.Train).Sender == id) _broadcasts.Remove(me.Train); // 車内・車外・連絡はどれか1つ
            }
            else _intercom.Remove(id);
        }

        _ = PublishAsync();
        return Result(true, on ? "連絡（インターホン）を入にしました（声を出すと、自動で送ります）" : "連絡（インターホン）を切りました");
    }

    /// <summary>社員番号の人が、運転士・車掌として乗っている接続か、駅係員として立っている接続（乗務タブレットから扱うため）。なければ null。</summary>
    public string? TalkerOf(string crewId)
    {
        lock (_gate)
            return People(fresh: true).Values.FirstOrDefault(p => p.CrewId == crewId && p.Role != CrewRole.Rider)?.Id ?? staffs.ConnectionOfCrew(crewId);
    }

    /// <summary>その人から見た状態（乗っていなければ null）。</summary>
    public OnboardState? ViewOf(string id) => Views().GetValueOrDefault(id);

    /// <summary>
    /// ボタンを押した（"Inside"・"Outside"・"Intercom"）。押すたびに入・切。車内・車外・連絡はどれか1つ（入れたら、ほかは切れる）。
    /// </summary>
    public TrainRadioResult Press(string id, string action)
    {
        if (staffs.IsStaff(id))
        {
            // 駅係員: 「放送」（押すたびに入・切）、放送範囲のスイッチ（"Target0"〜"Target3"）、担当ホーム（"Platform:ホームの ID"）
            if (action.StartsWith("Target", StringComparison.Ordinal) && int.TryParse(action.AsSpan(6), out var target))
                return staffs.SetTarget(id, target);
            if (action.StartsWith("Platform:", StringComparison.Ordinal))
            {
                var pr = staffs.SetPlatform(id, action["Platform:".Length..]);
                _ = PublishAsync();
                return pr;
            }
            if (action != "Station") return Result(false, "そのボタンはありません");
            var r = staffs.SetBroadcast(id, !staffs.IsBroadcasting(id));
            _ = PublishAsync();
            return r;
        }

        if (ViewOf(id) is not { } st) return Result(false, "列番を確定して乗務に入ってから操作してください");
        return action switch
        {
            "Inside" => SetBroadcast(id, st.BroadcasterId == id && st.Broadcast == OnboardChannel.Inside ? OnboardChannel.None : OnboardChannel.Inside),
            "Outside" => SetBroadcast(id, st.BroadcasterId == id && st.Broadcast == OnboardChannel.Outside ? OnboardChannel.None : OnboardChannel.Outside),
            "Intercom" => SetIntercom(id, !st.Intercom),
            _ => Result(false, "そのボタンはありません")
        };
    }

    /// <summary>接続が切れた。</summary>
    public void Remove(string id)
    {
        lock (_gate)
        {
            _intercom.Remove(id);
            _budgets.Remove(id);
            foreach (var (train, b) in _broadcasts.ToList())
                if (b.Sender == id) _broadcasts.Remove(train);
            _peopleAt = DateTime.MinValue;
        }
    }

    // ---- 乗務タブレット（スマホ）のマイク ----

    /// <summary>スマホのマイクの入・切（社員番号ごとに1台。新しく入れたスマホに替わる）。</summary>
    public void SetPhoneMic(string crewId, string phoneId, bool on)
    {
        lock (_gate)
        {
            if (on) _phoneMics[crewId] = phoneId;
            else if (_phoneMics.GetValueOrDefault(crewId) == phoneId) _phoneMics.Remove(crewId);
        }
    }

    public bool IsPhoneMic(string crewId, string phoneId)
    {
        lock (_gate) return _phoneMics.GetValueOrDefault(crewId) == phoneId;
    }

    /// <summary>スマホが切れた。マイクを入にしていたら true。</summary>
    public bool RemovePhone(string phoneId)
    {
        lock (_gate)
        {
            var key = _phoneMics.FirstOrDefault(kv => kv.Value == phoneId).Key;
            return key != null && _phoneMics.Remove(key);
        }
    }

    /// <summary>
    /// 音声の宛先（接続ID）。Crew は同じ列車の人（ふつうの音）、Near はホームと列車の間で範囲の中にいる人、Far は同じ駅のほかのホームの駅係員（小さめ）、
    /// Leaving は範囲を出たばかりの人。Muffled は駅係員が聞く車内放送で、その列車の扉が閉まっている。
    /// 送ってよくない音声なら全部空。fromPhone はスマホのマイクから（PC の接続の声として送る）。
    /// </summary>
    public OnboardRouting Route(string id, OnboardPacket packet, bool fromPhone = false)
    {
        if (packet.Opus is not { Length: > 0 and <= TrainRadioFormat.MaxPacketBytes }) return OnboardRouting.None;
        lock (_gate)
        {
            var people = People();
            List<string> crewList, near, far = new();
            var muffled = false;
            if (packet.Channel == OnboardChannel.Transceiver)
            {
                // トランシーバー: 送信ボタンを押してチャンネルを取っている駅係員の声を、同じチャンネルの駅係員へ
                if (transceiver?.Voice(id) != true || !Spend(id)) return OnboardRouting.None;
                packet.SenderId = id;
                return new OnboardRouting(transceiver.Listeners(id), [], [], []);
            }
            else if (packet.Channel == OnboardChannel.Station)
            {
                // 放送とトランシーバーは同時に送らない（同じ社員番号がブラウザのトランシーバーで送っている間も）
                if (transceiver?.IsTalking(id) == true || transceiver?.IsCrewTalking(staffs.CrewOf(id)) == true) return OnboardRouting.None;
                // 駅係員の放送: 放送範囲のホームの範囲にいる列車の運転士・添乗（先頭が範囲の中）と車掌（最後尾が範囲の中）、そのホームの駅係員
                if (!staffs.IsBroadcasting(id)) return OnboardRouting.None;
                if (!fromPhone && _phoneMics.ContainsKey(staffs.CrewOf(id))) return OnboardRouting.None; // スマホのマイクで話している間は、PC のマイクの声は捨てる
                if (!Spend(id)) return OnboardRouting.None;
                var (trains, staffList) = staffs.BroadcastTargets(id);
                near = new List<string>();
                foreach (var p in people.Values)
                    if (trains.FirstOrDefault(t => t.Train == p.Train) is { } t && (p.Role == CrewRole.Conductor ? t.TailIn : t.HeadIn))
                        near.Add(p.Id);
                near.AddRange(staffList);
                crewList = new List<string>();
            }
            else if (packet.Channel == OnboardChannel.Handover)
            {
                // 引き継ぎの会話: 組になっている2人と、その列車の添乗が話せる。スマホのマイクからは送らない（ミュートの設定が PC にあるため）。
                // 運転士の組と車掌の組が両方あれば、添乗の声は両方に届く（運転士と車掌の間には届かない）
                if (fromPhone) return OnboardRouting.None;
                var to = _handovers.Where(h => h.Old == id || h.New == id || h.Riders.Contains(id)).SelectMany(h => (string[])[h.Old, h.New, .. h.Riders]).Distinct().Where(x => x != id).ToList();
                if (to.Count == 0) return OnboardRouting.None;
                if ((people.GetValueOrDefault(id) ?? _handoverConductors.GetValueOrDefault(id)) is not { } talker) return OnboardRouting.None;
                if (talker.Role != CrewRole.Rider && _phoneMics.ContainsKey(talker.CrewId)) return OnboardRouting.None; // 添乗は、スマホのマイクでは話せない
                if (!Spend(id)) return OnboardRouting.None;
                packet.SenderId = id;
                return new OnboardRouting(to, [], [], []);
            }
            else
            {
                if (!people.TryGetValue(id, out var me) || me.Role == CrewRole.Rider) return OnboardRouting.None;
                if (!fromPhone && _phoneMics.ContainsKey(me.CrewId)) return OnboardRouting.None; // スマホのマイクで話している間は、PC のマイクの声は捨てる
                var mates = people.Values.Where(p => p.Train == me.Train && p.Id != id);
                switch (packet.Channel)
                {
                    case OnboardChannel.Inside or OnboardChannel.Outside:
                        var b = _broadcasts.GetValueOrDefault(me.Train);
                        if (b.Sender != id || b.Channel != packet.Channel) return OnboardRouting.None;
                        break;
                    case OnboardChannel.Intercom:
                        if (!_intercom.Contains(id)) return OnboardRouting.None;
                        // 受ける側は［連絡］を入にしていなくても聞こえる（運転士・車掌と、乗客でない添乗）
                        mates = mates.Where(p => p.Role != CrewRole.Rider || !p.Passenger);
                        break;
                    default:
                        return OnboardRouting.None;
                }

                if (!Spend(id)) return OnboardRouting.None;
                crewList = mates.Select(p => p.Id).ToList();
                // 車内放送・車外放送は、その列車がホームの範囲にいる駅係員にも聞こえる（担当ホームでなければ小さめ）。
                // 車内放送は、扉が閉まっていればこもって聞こえる
                near = new List<string>();
                if (packet.Channel is OnboardChannel.Inside or OnboardChannel.Outside)
                {
                    (near, far) = staffs.StaffHearing(me.Train);
                    muffled = packet.Channel == OnboardChannel.Inside && (near.Count > 0 || far.Count > 0) && !staffs.DoorsOpen(me.Train);
                }
            }

            packet.SenderId = id; // なりすましを許さない
            return new OnboardRouting(crewList, near, far, Leaving(id, [.. near, .. far]), muffled);
        }
    }

    /// <summary>送りすぎ（1秒に 25 パケットを超える分）は捨てる。送ってよければ true。</summary>
    private bool Spend(string id)
    {
        if (!_budgets.TryGetValue(id, out var budget)) _budgets[id] = budget = new Budget();
        var now = DateTime.UtcNow;
        budget.Credit = Math.Min(BudgetBurst, budget.Credit + Math.Max(0, (now - budget.CreditAt).TotalSeconds) * TrainRadioFormat.PacketsPerSecond);
        budget.CreditAt = now;
        if (budget.Credit < 1) return false;
        budget.Credit -= 1;
        return true;
    }

    /// <summary>範囲の中の人を覚え、範囲を出てから <see cref="Linger"/> の間の人を返す（自分のロックの中で呼ぶ）。</summary>
    private List<string> Leaving(string sender, List<string> near)
    {
        var now = DateTime.UtcNow;
        foreach (var to in near) _heard[(sender, to)] = now;
        var leaving = new List<string>();
        foreach (var (key, at) in _heard.ToList())
        {
            if (now - at > Linger) _heard.Remove(key);
            else if (key.Sender == sender && at != now) leaving.Add(key.To);
        }

        return leaving;
    }

    /// <summary>参加者ごとの放送装置の状態（接続ID → 状態）。列番のない人には作らない。</summary>
    public Dictionary<string, OnboardState> Views()
    {
        lock (_gate)
        {
            var people = People(fresh: true);
            var names = new Dictionary<string, string>();
            string NameOf(string crewId)
            {
                if (crewId.Length == 0) return "";
                if (!names.TryGetValue(crewId, out var n)) names[crewId] = n = crew.InfoOf(crewId)?.Name ?? "";
                return n;
            }

            var result = new Dictionary<string, OnboardState>();
            foreach (var group in people.Values.GroupBy(p => p.Train))
            {
                var members = group
                    .Select(p => new OnboardMember { Id = p.Id, Role = p.Role, Key = p.CrewId, Name = NameOf(p.CrewId), Intercom = _intercom.Contains(p.Id), Passenger = p.Passenger })
                    .OrderBy(m => m.Role == CrewRole.Rider ? 2 : (int)m.Role).ThenBy(m => m.Name, StringComparer.CurrentCulture).ToList();
                var b = _broadcasts.GetValueOrDefault(group.Key);
                foreach (var p in group)
                    result[p.Id] = new OnboardState
                    {
                        TrainNumber = group.Key, SelfId = p.Id, Role = p.Role, Passenger = p.Passenger, Intercom = _intercom.Contains(p.Id),
                        PhoneMic = p.Role != CrewRole.Rider && _phoneMics.ContainsKey(p.CrewId),
                        Broadcast = b.Sender != null ? b.Channel : OnboardChannel.None, BroadcasterId = b.Sender ?? "", Members = members
                    };
            }

            // 引き継ぎの会話: 声が届く相手を入れる。乗務を許可される前の車掌には、会話だけができる状態を作る
            foreach (var h in _handovers)
            {
                OnboardMember? MemberOf(string id) => (people.GetValueOrDefault(id) ?? _handoverConductors.GetValueOrDefault(id)) is { } p
                    ? new OnboardMember { Id = p.Id, Role = p.Role == CrewRole.Rider ? p.Role : h.Role, Key = p.CrewId, Name = NameOf(p.CrewId) } : null;
                if (MemberOf(h.Old) is not { } from || MemberOf(h.New) is not { } to) continue;
                if (!result.ContainsKey(h.New) && _handoverConductors.TryGetValue(h.New, out var waiting))
                    result[h.New] = new OnboardState { TrainNumber = waiting.Train, SelfId = h.New, Role = CrewRole.Conductor, HandoverOnly = true, PhoneMic = _phoneMics.ContainsKey(waiting.CrewId) };
                List<OnboardMember> all = [from, to, .. h.Riders.Select(MemberOf).OfType<OnboardMember>()];
                foreach (var me in all)
                    if (result.TryGetValue(me.Id, out var view))
                        view.HandoverMembers.AddRange(all.Where(m => m.Id != me.Id && view.HandoverMembers.All(x => x.Id != m.Id))); // 添乗は、運転士の組と車掌の組の両方に入る
            }

            // 駅係員: 自分の放送を流しているかと、スマホのマイク（列車の顔ぶれはない）
            foreach (var id in staffs.StaffIds())
            {
                var on = staffs.IsBroadcasting(id);
                result[id] = new OnboardState
                {
                    SelfId = id, Role = CrewRole.StationStaff, Broadcast = on ? OnboardChannel.Station : OnboardChannel.None, BroadcasterId = on ? id : "",
                    PhoneMic = _phoneMics.ContainsKey(staffs.CrewOf(id))
                };
            }

            return result;
        }
    }

    /// <summary>状態を、すぐその列車の人たちへ送る（配信の0.5秒を待たない）。</summary>
    public async Task PublishAsync()
    {
        try
        {
            await Task.WhenAll(Views().Select(kv => hub.Clients.Client(kv.Key).SendAsync(Protocol.ReceiveOnboardState, kv.Value)));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "放送装置の状態を送れませんでした");
        }
    }

    /// <summary>音声を届ける。ホームと列車の間の音は、範囲の中か外かの印を付けて送る。</summary>
    public async Task SendAudioAsync(OnboardRouting route, OnboardPacket packet)
    {
        if (route.Count == 0) return;
        OnboardPacket Copy(bool ranged, bool audible, bool far = false) => new()
        {
            Channel = packet.Channel, SenderId = packet.SenderId, Opus = packet.Opus, Ranged = ranged, Audible = audible, Far = far, Muffled = ranged && route.Muffled
        };
        try
        {
            var sends = new List<Task>(5);
            var crewList = route.Crew;
            // トランシーバーは、ブラウザで聞いている人がいる（接続口が別）
            if (packet.Channel == OnboardChannel.Transceiver && web != null && transceiver != null)
            {
                var browsers = crewList.Where(transceiver.IsWeb).ToList();
                if (browsers.Count > 0) sends.Add(web.Clients.Clients(browsers).SendAsync(Protocol.ReceiveOnboardAudio, Copy(false, true)));
                crewList = crewList.Except(browsers).ToList();
            }

            if (crewList.Count > 0) sends.Add(hub.Clients.Clients(crewList).SendAsync(Protocol.ReceiveOnboardAudio, Copy(false, true)));
            if (route.Near.Count > 0) sends.Add(hub.Clients.Clients(route.Near).SendAsync(Protocol.ReceiveOnboardAudio, Copy(true, true)));
            if (route.Far.Count > 0) sends.Add(hub.Clients.Clients(route.Far).SendAsync(Protocol.ReceiveOnboardAudio, Copy(true, true, far: true)));
            if (route.Leaving.Count > 0) sends.Add(hub.Clients.Clients(route.Leaving).SendAsync(Protocol.ReceiveOnboardAudio, Copy(true, false)));
            await Task.WhenAll(sends);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "放送装置の音声を送れませんでした");
        }
    }
}

/// <summary>放送装置の音声の宛先（<see cref="OnboardAudio.Route"/>）。</summary>
public sealed record OnboardRouting(IReadOnlyList<string> Crew, IReadOnlyList<string> Near, IReadOnlyList<string> Far, IReadOnlyList<string> Leaving, bool Muffled = false)
{
    public static readonly OnboardRouting None = new([], [], [], []);

    public int Count => Crew.Count + Near.Count + Far.Count + Leaving.Count;
}
