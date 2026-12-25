using Gokko.Common;

using System.Collections.Concurrent;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 聞き取った文字（<see cref="RadioHeardInbox"/>）への返事。手順書の「聞き取りの文字のやりとりの形」のとおり。
///
/// 司令員（人）→ 自動運転列車
/// ・待機・運転再開・抑止・防護無線の解除・防護無線の発報: 列車が復唱する（「［列番］列車運転士、その場で待機、了解しました。どうぞ」）。
///   司令員の「その通り」か、司令用管理画面のボタンで動く（復唱だけでは動かない）
/// ・駅を示さない「抑止」は、その場で待機と同じ（<see cref="RadioDispatcherReading.OrdersIn"/>）
/// ・抑止の駅は、聞き取った駅（PC の駅名だけに絞った聞き取り・文の駅名か聞き違いの言い方。RadioStations）があればその駅、なければ次に止まる駅
/// ・もう一度: 列車が直前の文を言い直す。了解: 何も言わない。おわり: 通話を閉じる
///
/// 運転士・車掌（人）→ 自動の司令（司令員がいないとき。呼出に自動の司令が 2 秒で応答する）
/// ・名乗りだけ（「こちらは館浜4番線停車中1284C運転士です、どうぞ」。報告の言い回しがない）:「［列番］運転士、内容どうぞ」と催促する。車掌なら「［列番］車掌、内容どうぞ」（ユーザーが決めた。2026-12-09）。
///   名乗りの駅名・列番は読まない（聞き違えやすい）。名乗りと報告を一度に言えば、報告として受ける
/// ・停止しました・防護無線を発報しました:「［位置］［列番］列車運転士、了解しました。踏切の支障がなくなったら知らせてください。どうぞ」
/// ・防護無線を発報しました（踏切と言っていない）:「…了解しました。防護無線の発報事由をどうぞ」と事由を聞く。
///   踏切なら停止しましたと同じ。踏切以外（ドア・停止位置・動物など）なら「…了解しました。安全を確認してください。どうぞ」、
///   そのあと「安全を確認できました」→「防護無線を復位してください」→「復位完了しました」→「運転を再開してください」→「了解しました」で閉じる
///   （復帰扱いはない。ユーザーが決めた。2026-12-10）
/// ・支障なし:「…了解しました。支障がなければ復帰扱いをし、報告してください。どうぞ」（特発を復帰する時を指示する。ユーザーが決めた。2026-12-10）。
///   声の部品 S_RESTORE がなければ、これまでどおり「運転を再開してください」
/// ・復帰扱いしました:「…了解しました。運転を再開してください。どうぞ」
/// ・「支障がなくなったら知らせてください」への返事に、その場で「支障なし」と言ってもよい（復唱の代わりとして受け、支障なしの返事をする）。
///   「復帰扱いをし、報告してください」への返事の「復帰扱いしました」も同じ（ユーザーが決めた。2026-12-10）
/// ・指示（運転再開・抑止・支障がなくなったら知らせる）のあとは、運転士の復唱を待って確かめる（ユーザーが決めた。2026-12-09。RadioReadback）。
///   合っている:「内容その通り。以上こちらは館浜司令、おわり」。違う（別の種類・別の駅がはっきり取れた）:「いいえ、〇〇駅で抑止です。どうぞ」と言い直す。
///   読めない:「復唱どうぞ」。言い直しと聞き直しは合わせて 2 回まで、3 回目は業務用携帯電話と報告ボタンに切り替える。
///   復唱が合うまでは指示を了解されたことにしない（記録に「復唱違い→言い直し」なども残す）
/// ・もう一度: 直前の文を言い直す
/// ・位置と列番は、聞き取った文字ではなくサーバーが知っている値（その人の列番・在線位置）で言う
/// ・車掌への返事は「運転士、」を「車掌、」にする
///
/// どちらも、読めなければ「もう一度どうぞ」と 2 回まで聞き返し、3 回目は「業務用携帯電話で連絡します」と言って報告ボタンを出す。
/// 読めたら数えなおす。報告ボタン（Source=button）は、聞き取りを通さずにそのまま扱う。
/// </summary>
public sealed partial class AiRadioReports
{
    private const int MaxAgain = 2; // 聞き返すのは 2 回まで

    private readonly ConcurrentDictionary<string, (bool Dispatcher, VoiceSentence Sentence)> _lastSaid = new(); // 参加者 ID → 直前に言った文（自動の司令か）
    private readonly ConcurrentDictionary<string, int> _misses = new();                                         // 聞き返した回数（列車への指示は仮の列車の ID、自動の司令へは人の ID）
    private readonly ConcurrentDictionary<string, List<(RadioReply Reply, string? Station)>> _awaitingConfirm = new(); // 復唱して確かめを待っている指示（列番 → 指示。行う順）
    private readonly ConcurrentDictionary<string, DateTime> _greetedAt = new();                                 // 列車が名乗った（「…列車運転士ですどうぞ」）とき
    private readonly ConcurrentDictionary<string, byte> _answering = new();                                     // 自動の司令が応答しようとしている人
    private readonly ConcurrentDictionary<string, HumanOrder> _orders = new();                                  // 復唱を待っている、人への指示（人の ID → 指示）
    private readonly ConcurrentDictionary<string, HumanOrder> _unacked = new();
    private readonly ConcurrentDictionary<string, byte> _nonCrossing = new();                                    // 踏切以外の事由で安全の確認を指示した人（あとの支障なしに運転再開を返す）                                 // 復唱を確かめられずに業務用携帯電話に切り替えた指示

    /// <summary>自動の司令が人に出した指示（station は抑止の駅の ID）。Misses は言い直し・聞き直しの回数。</summary>
    private sealed record HumanOrder(RadioOrderKind Kind, string? Station, string Label, int Misses = 0);

    private static string HeardKey(HeardItem h) => h.To == RadioPhraseTo.Train ? "heard:" + h.Partner : "human:" + h.MemberId;

    /// <summary>司令員がいないあいだは、自動の司令が人の呼出にも応答する（呼出キーを使えるようにする）。</summary>
    private void UpdateAutoAnswer()
    {
        var on = AutoMode;
        if (radio.AutoAnswer == on) return;
        radio.AutoAnswer = on;
        _ = publisher.PublishAsync();
    }

    /// <summary>人の運転士・車掌の呼出に、自動の司令が 2 秒で応答する（司令員がいないときだけ）。</summary>
    private void AnswerHumans()
    {
        if (!radio.AutoAnswer) return;
        foreach (var id in radio.PendingHumans())
        {
            if (!_answering.TryAdd(id, 0)) continue;
            _ = Task.Run(() => RunFlowAsync("human:" + id, async () =>
            {
                try
                {
                    await Task.Delay(AutoAnswer, _stopping);
                    if (!AutoMode || radio.StartAutoCall(id) is not { } callId) return;
                    _ownCalls[callId] = 0;
                    _misses.TryRemove(id, out _);
                    if (_orders.TryRemove(id, out var stale)) log.Note($"列車無線: {Who(id)} への指示「{stale.Label}」は、復唱がないまま通話が終わっていました（未了解）");
                    inbox.HideButtons(id);
                    await publisher.PublishAsync();
                    log.Note($"列車無線: 自動の司令が {Who(id)} の呼出に応答しました");
                    await Task.Delay(TimeSpan.FromSeconds(0.5), _stopping);
                    await DispatcherSaysToAsync(id, new VoiceSentence().Add("S_ANSWER"));
                }
                finally
                {
                    _answering.TryRemove(id, out _);
                }
            }), _stopping);
        }
    }

    private async Task OnHeardAsync(HeardItem h)
    {
        log.Note($"列車無線の聞き取り: {Who(h.MemberId)}「{(h.Heard.Text.Length > 0 ? h.Heard.Text : h.Phrase?.Label ?? "")}」"
                 + (h.Heard.Source == RadioHeard.SourceButton ? "（報告ボタン）"
                     : h.Phrase != null ? $"（{h.Phrase.Label}）"
                     : h.To == RadioPhraseTo.Dispatcher && RadioNaming.Is(h.Heard) ? "（名乗り）" : "（読めず）"));
        if (h.To == RadioPhraseTo.Train) await ToTrainAsync(h);
        else await ToDispatcherAsync(h);
    }

    // ---- 司令員（人）→ 自動運転列車 ----

    private async Task ToTrainAsync(HeardItem h)
    {
        var voiceId = h.Partner;
        var train = radio.TrainOf(voiceId);
        if (train.Length == 0) return;
        var button = h.Heard.Source == RadioHeard.SourceButton;
        var awaiting = _awaitingConfirm.TryGetValue(train, out var waiting);
        var holdAwaiting = awaiting && waiting!.Any(o => o.Reply == RadioReply.Hold);
        // 文（声の聞き取り・司令員の文字）から読む。報告ボタンは押した言い回しのまま
        var reading = button && h.Phrase != null ? RadioDispatcherReading.Read([], awaiting, h.Phrase.Id) : RadioDispatcherReading.Read(h.Heard, awaiting, holdAwaiting);
        if (reading.Kind == RadioDispatcherSays.None && h.Phrase != null && !RadioDispatcherReading.HoldJudged(h.Heard, h.Phrase.Id)) reading = RadioDispatcherReading.Read([], awaiting, h.Phrase.Id);
        if (reading.Kind != RadioDispatcherSays.None) _misses.TryRemove(voiceId, out _);

        switch (reading.Kind)
        {
            case RadioDispatcherSays.Orders:
            {
                var orders = reading.Orders.Select(ReplyOf).OfType<RadioReply>()
                    .Select(r => (Reply: r, Station: r == RadioReply.Hold ? StationIn(h.Heard) : null)).ToList();
                if (orders.Count == 0) return;
                if (!button && radio.CallIdOf(voiceId) == null)
                {
                    // 通話を切ったあとに届いた指示（息つぎの前に切った）: 復唱できないので、そのまま行う（切った＝言い終えた）
                    _awaitingConfirm[train] = orders;
                    await ExecuteAwaitingAsync(train, "聞き取る前に司令員が通話を終えた");
                    return;
                }
                if (button)
                {
                    // 報告ボタンは画面のボタンと同じ: すぐ動かし、通話中なら復唱する
                    foreach (var (reply, station) in orders) await ReplyAsync(train, reply, station);
                    inbox.HideButtons(h.MemberId);
                    return;
                }
                if (AckFor(train, orders) is not { } ack) return;
                _awaitingConfirm[train] = orders;
                log.Note($"列車無線: 司令員の指示「{string.Join("・", orders.Select(o => ReplyLabel(o.Reply, o.Station)))}」を {train} が復唱します（確かめ待ち）");
                await Task.Delay(TimeSpan.FromSeconds(0.5), _stopping);
                await DriverSaysAsync(train, ack); // 復唱。「その通り」「以上」「よろしく」・画面のボタン・終話で動く
                return;
            }
            case RadioDispatcherSays.Confirm:
                await ExecuteAwaitingAsync(train, "司令員が確かめた");
                return;
            case RadioDispatcherSays.Again:
                await SayAgainAsync(voiceId);
                return;
            case RadioDispatcherSays.End:
                await ExecuteAwaitingAsync(train, "司令員が以上と言った");
                EndCall(voiceId);
                return;
            case RadioDispatcherSays.Ack:
                return;
            case RadioDispatcherSays.AskContent:
                await SituationAsync(train);
                return;
            case RadioDispatcherSays.Call:
                // 呼びかけ（「…列車運転士、応答願います」）: 名乗ったばかりでなければ名乗り直す（聞き返さない）
                if (_greetedAt.TryGetValue(train, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(8)) return;
                await GreetAsync(train);
                return;
            default:
                await MissAsync(voiceId, h.MemberId, RadioPhraseTo.Train,
                    again: () => DriverSaysAsync(train, new VoiceSentence().Add("D_AGAIN")),
                    giveUp: () => DriverSaysAsync(train, new VoiceSentence().TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("D_UNTEN_ACK").Add("D_PHONE").Add("D_OVER")));
                return;
        }
    }

    /// <summary>復唱して確かめを待っていた指示を行う（司令員が確かめた・以上と言った・通話を終えた）。待っていなければ何もしない。</summary>
    private async Task ExecuteAwaitingAsync(string train, string why)
    {
        if (!_awaitingConfirm.TryRemove(train, out var orders)) return;
        log.Note($"列車無線: {train} の{(why.StartsWith("聞き取る前") ? "指示は" : "復唱を")}{why}ので、指示「{string.Join("・", orders.Select(o => ReplyLabel(o.Reply, o.Station)))}」を行います");
        foreach (var (reply, station) in orders)
        {
            var (ok, message) = await ReplyAsync(train, reply, station, speak: false);
            if (ok) continue;
            log.Note($"列車無線: {train} の指示を行えませんでした（{message}）");
            if (radio.PostText(IdOf(train), $"（{message}）")) _ = publisher.PublishAsync();
        }
    }

    /// <summary>通話が終わったのに確かめを待っていた指示は、復唱どおりに行う（復唱に「違う」と言わずに終話した）。</summary>
    private void ExecuteOnHangUp()
    {
        foreach (var train in _awaitingConfirm.Keys)
            if (radio.CallIdOf(IdOf(train)) == null)
                _ = Task.Run(() => RunFlowAsync("heard:" + IdOf(train), () => ExecuteAwaitingAsync(train, "訂正せずに司令員が通話を終えた")), _stopping);
    }

    private string ReplyLabel(RadioReply reply, string? station) => reply switch
    {
        RadioReply.Wait => "その場で待機",
        RadioReply.Resume => "運転再開",
        RadioReply.Hold => station != null ? $"{data.Line.StationName(station)}で抑止" : "次の停車駅で抑止",
        RadioReply.ProtectOff => "防護無線の解除",
        RadioReply.ProtectOn => "防護無線の発報",
        _ => reply.ToString()
    };

    private static RadioReply? ReplyOf(string id) => id switch
    {
        RadioPhrases.Wait => RadioReply.Wait,
        RadioPhrases.Resume => RadioReply.Resume,
        RadioPhrases.Hold => RadioReply.Hold,
        RadioPhrases.ProtectOff => RadioReply.ProtectOff,
        RadioPhrases.ProtectOn => RadioReply.ProtectOn,
        _ => null
    };

    /// <summary>聞き取った文にある駅名（いちばん長く当たるもの）。声の部品がある駅だけ。なければ null。</summary>
    private string? StationIn(RadioHeard heard)
    {
        // 1. PC のクライアントが駅名だけに絞った聞き取りで拾った駅 2. 文に駅名か聞き違いの言い方（RadioStations） 3. 文に路線データの駅名 4. 読みの近さ
        var name = heard.Station ?? new[] { heard.Text }.Concat(heard.Alternatives).Select(RadioStations.FromText).FirstOrDefault(n => n != null);
        if (name != null && data.Line.StationIds.FirstOrDefault(id => data.Line.StationName(id) == name) is { } byTable && Has(byTable)) return byTable;
        var texts = new[] { heard.Text }.Concat(heard.Alternatives).Select(RadioPhrases.Normalize).Where(t => t.Length > 0).ToList();
        var byLine = data.Line.StationIds
            .Select(id => (Id: id, Name: RadioPhrases.Normalize(data.Line.StationName(id))))
            .Where(s => s.Name.Length > 0 && Has(s.Id) && texts.Any(t => t.Contains(s.Name, StringComparison.Ordinal)))
            .OrderByDescending(s => s.Name.Length).Select(s => s.Id).FirstOrDefault();
        if (byLine != null) return byLine;

        // 4. 抑止の言葉のすぐ前を読み（かな）に直し、読みの近い駅（表の言い方にない崩れ）
        var near = texts.Select(t => RadioReadback.KanaHoldStation(RadioStations.Normalize(t), kana.ToKana)).FirstOrDefault(n => n != null);
        return near != null && data.Line.StationIds.FirstOrDefault(id => data.Line.StationName(id) == near) is { } byKana && Has(byKana) ? byKana : null;
    }

    // ---- 運転士・車掌（人）→ 自動の司令 ----

    private async Task ToDispatcherAsync(HeardItem h)
    {
        var id = h.MemberId;
        var train = radio.TrainOf(id);
        if (h.Heard.Source == RadioHeard.SourceButton && !radio.IsAutoCall(id))
        {
            // 「業務用携帯電話で連絡します」のあとの報告ボタン: 記録に残すだけ（自動の司令には動かすものがない）
            log.Note($"列車無線: {Who(id)} から報告「{h.Phrase?.Label ?? ""}」（報告ボタン）");
            if (h.Phrase?.Id == RadioPhrases.Ack && _unacked.TryRemove(id, out var phoned))
                log.Note($"列車無線: {Who(id)} が指示「{phoned.Label}」を了解しました（業務用携帯電話・報告ボタン）");
            inbox.HideButtons(id);
            return;
        }
        if (!radio.IsAutoCall(id)) return;

        if (h.Heard.Source == RadioHeard.SourceText && h.Heard.Text == RadioTextService.TextReplyPlease && _orders.ContainsKey(id))
        {
            // 復唱・発報事由を待っている間の「テキスト応答願います、どうぞ」: 答えとはみず、いまの指示を言い直す（文字でも出る）
            await SayAgainAsync(id);
            return;
        }

        if (_orders.TryGetValue(id, out var asked) && asked.Kind == RadioOrderKind.ProtectReason)
        {
            // 「防護無線の発報事由をどうぞ」への答え: 踏切ならいまの流れ、それ以外なら「安全を確認してください」（ユーザーが決めた。2026-12-10）
            if (h.Phrase?.Id == RadioPhrases.Again) { await SayAgainAsync(id); return; }
            if (h.Phrase == null && h.Heard.Text.Trim().Length == 0 && h.Heard.Alternatives.Count == 0) return;
            _orders.TryRemove(id, out _);
            await Task.Delay(Between, _stopping);
            if (MentionsCrossing(h) || h.Phrase?.Id == RadioPhrases.ReportStop)
            {
                log.Note($"列車無線: {Who(id)} の防護無線の発報事由は踏切（「{h.Heard.Text}」）");
                await OrderHumanAsync(id, train, RadioOrderKind.WaitClear, null, AddressOf(id, train).Add("S_ACK"));
            }
            else await OtherReasonAsync(id, train, h);
            return;
        }

        if (_orders.TryGetValue(id, out var order) && ReportAnswersOrder(order.Kind, h.Phrase?.Id))
        {
            // 「知らせてください」「報告してください」に、その場で支障なし・復帰扱いしましたと答えた: 復唱の代わりに受けて、報告として返事をする
            _orders.TryRemove(id, out _);
            log.Note($"列車無線: {Who(id)} が指示「{order.Label}」にその場で「{h.Phrase!.Label}」と答えました（了解として受けます）");
        }
        else if (order != null && h.Heard.Source == RadioHeard.SourceText && h.Phrase?.Id is { } rep && rep.StartsWith("report-", StringComparison.Ordinal))
        {
            // 文字で新しい報告を送った: 復唱を待っていた指示はそこまでにして、報告として受ける
            _orders.TryRemove(id, out _);
            log.Note($"列車無線: {Who(id)} が指示「{order.Label}」の復唱の代わりに「{h.Phrase.Label}」を送りました（文字）");
        }
        else if (order != null && h.Heard.Source != RadioHeard.SourceButton)
        {
            if (h.Phrase?.Id == RadioPhrases.Again) await SayAgainAsync(id);
            else await ReadbackAsync(id, train, order, h.Heard);
            return;
        }

        if (h.Phrase == null && h.Heard.Source == RadioHeard.SourceText && h.Heard.Text != RadioTextService.TextReplyPlease)
        {
            // 文字の文で、報告でも復唱でもないもの（「運転を再開します」など）: 了解して閉じる
            await Task.Delay(Between, _stopping);
            await DispatcherSaysToAsync(id, AddressOf(id, train).Add("S_ACK").Add("S_END"));
            EndCall(id);
            return;
        }

        if (h.Phrase == null && RadioNaming.Is(h.Heard))
        {
            // 名乗りだけ・文字の「テキスト応答願います、どうぞ」だけ: 内容を催促する。列番はサーバーが知っている値
            _misses.TryRemove(id, out _);
            await Task.Delay(Between, _stopping);
            if (inbox.IsMidSpeech(id)) return; // 続けて内容を話しはじめた: 催促しない
            var s = new VoiceSentence();
            if (VoiceSentence.TrainNumberKeys(train) != null) s.TrainNumber(train).Add(CrewAck(id));
            await DispatcherSaysToAsync(id, s.Add("S_NAIYOU"));
            return;
        }

        if (h.Phrase == null)
        {
            if (inbox.IsMidSpeech(id)) return; // 続けて話している: 聞き返さない（続きと合わせて読む）
            await MissAsync(id, id, RadioPhraseTo.Dispatcher,
                again: () => DispatcherSaysToAsync(id, new VoiceSentence().Add("S_AGAIN")),
                giveUp: async () =>
                {
                    var s = new VoiceSentence();
                    if (VoiceSentence.TrainNumberKeys(train) != null) s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add(CrewAck(id));
                    await DispatcherSaysToAsync(id, s.Add("S_PHONE")); // 通話は閉じず、ボタンと文字で続ける（ユーザーが決めた。2026-12-10）
                    return true;
                });
            return;
        }
        _misses.TryRemove(id, out _);

        switch (h.Phrase.Id)
        {
            case RadioPhrases.ReportProtect when !MentionsCrossing(h) && Has("S_PROTECT_REASON"):
                // 防護無線の発報だけで、踏切と言っていない: 発報事由を聞く（踏切以外のこともある。ユーザーが決めた。2026-12-10）
                log.Note($"列車無線: {Who(id)} から防護無線の発報の報告。自動の司令が発報事由を聞きます");
                await Task.Delay(Between, _stopping);
                await OrderHumanAsync(id, train, RadioOrderKind.ProtectReason, null, AddressOf(id, train).Add("S_ACK"));
                break;
            case RadioPhrases.ReportOther:
                await Task.Delay(Between, _stopping);
                await OtherReasonAsync(id, train, h);
                break;
            case RadioPhrases.ReportStop or RadioPhrases.ReportProtect:
                _nonCrossing.TryRemove(id, out _);
                log.Note($"列車無線: {Who(id)} から「{h.Phrase.Label}」の報告（自動の司令が受けました）");
                await Task.Delay(Between, _stopping);
                await OrderHumanAsync(id, train, RadioOrderKind.WaitClear, null, AddressOf(id, train).Add("S_ACK"));
                break;
            case RadioPhrases.ReportSafe:
            case RadioPhrases.ReportClear when _nonCrossing.ContainsKey(id):
                // 踏切以外の事由で安全を確かめた: 防護無線を復位させる（復帰扱いはない。ユーザーが決めた。2026-12-10）
                await Task.Delay(Between, _stopping);
                if (Has("S_PROTECT_RESET"))
                {
                    log.Note($"列車無線: {Who(id)} から安全を確認できたと報告。自動の司令が防護無線の復位を指示します");
                    await OrderHumanAsync(id, train, RadioOrderKind.ProtectReset, null, AddressOf(id, train).Add("S_ACK"));
                }
                else
                {
                    _nonCrossing.TryRemove(id, out _);
                    log.Note($"列車無線: {Who(id)} から安全を確認できたと報告。自動の司令が運転再開を伝えます");
                    await OrderHumanAsync(id, train, RadioOrderKind.ResumeAck, null, AddressOf(id, train).Add("S_ACK"));
                }
                break;
            case RadioPhrases.ReportResetDone:
                _nonCrossing.TryRemove(id, out _);
                log.Note($"列車無線: {Who(id)} から防護無線の復位完了の報告。自動の司令が運転再開を伝えます");
                await Task.Delay(Between, _stopping);
                await OrderHumanAsync(id, train, RadioOrderKind.ResumeAck, null, AddressOf(id, train).Add("S_ACK"));
                break;
            case RadioPhrases.ReportClear when Has("S_RESTORE"):
                log.Note($"列車無線: {Who(id)} から支障なしの報告。自動の司令が復帰扱いを指示します");
                await Task.Delay(Between, _stopping);
                await OrderHumanAsync(id, train, RadioOrderKind.Restore, null, AddressOf(id, train).Add("S_ACK"));
                break;
            case RadioPhrases.ReportClear or RadioPhrases.ReportRestored:
                log.Note($"列車無線: {Who(id)} から「{h.Phrase.Label}」の報告。自動の司令が運転再開を伝えます");
                await Task.Delay(Between, _stopping);
                await OrderHumanAsync(id, train, RadioOrderKind.Resume, null, AddressOf(id, train).Add("S_ACK"));
                break;
            case RadioPhrases.ReportTrouble:
                log.Note($"列車無線: {Who(id)} から「運転に支障があります」の報告。自動の司令が支障をなくして復帰扱いをするよう指示します");
                await Task.Delay(Between, _stopping);
                await OrderHumanAsync(id, train, Has("S_CLEAR_RESTORE") ? RadioOrderKind.ClearRestore : RadioOrderKind.WaitClear, null, AddressOf(id, train).Add("S_ACK"));
                break;
            case RadioPhrases.ReportKouryou:
                // 綱領4項を履行します: 急用でしばらく離れる。「復帰次第、運転を再開してください」（ユーザーが決めた。2026-12-10）
                log.Note($"列車無線: {Who(id)} から「綱領4項を履行します」（しばらく離れる）");
                await Task.Delay(Between, _stopping);
                if (Has("S_KOURYOU_RESUME"))
                    await OrderHumanAsync(id, train, RadioOrderKind.ResumeOnReturn, null, AddressOf(id, train).Add("S_ACK"));
                else
                {
                    await DispatcherSaysToAsync(id, AddressOf(id, train).Add("S_ACK").Add("S_END"));
                    EndCall(id);
                }
                break;
            case RadioPhrases.Ack:
                await Task.Delay(Between, _stopping);
                await DispatcherSaysToAsync(id, new VoiceSentence().Add("S_END"));
                EndCall(id);
                break;
            case RadioPhrases.Again:
                await SayAgainAsync(id);
                break;
        }
    }

    /// <summary>
    /// 自動の司令の呼びかけ「［位置］［列番］列車運転士、」（車掌なら「列車車掌、」）。位置と列番はサーバーが知っている値。
    /// 列番を声にできなければ、呼びかけなしで返事だけにする。
    /// 車掌は自分の在線を持たないので、同じ列番の列車（運転士・自動運転・継続乗務の在線）の位置を使う（ユーザーが決めた。2026-12-09）。
    /// </summary>
    private VoiceSentence AddressOf(string memberId, string train)
    {
        var s = new VoiceSentence();
        if (VoiceSentence.TrainNumberKeys(train) == null) return s;
        var at = radio.IsConductor(memberId)
            ? players.Snapshot().FirstOrDefault(x => x.TrainNumber == train && x.Zones.Count > 0)
            : players.Get(memberId);
        if (at is { Zones.Count: > 0 } p)
        {
            var down = p.Direction >= 0;
            AddZone(s, down ? p.Zones.Max() : p.Zones.Min(), down, p.Speed <= 0.5f);
        }
        return s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add(CrewAck(memberId));
    }

    // ---- 人への指示と復唱 ----

    /// <summary>
    /// 自動の司令が人の運転士・車掌に指示を出し（head のあとに指示の文と「どうぞ」を続けて言う）、復唱を待つ。
    /// station は抑止の駅の ID（抑止のときだけ）。言えなければ false（復唱も待たない）。
    /// </summary>
    private async Task<bool> OrderHumanAsync(string memberId, string train, RadioOrderKind kind, string? station, VoiceSentence head)
    {
        if (kind == RadioOrderKind.Hold && (station == null || !Has(station))) return false;
        var label = OrderLabel(kind, station);
        _orders[memberId] = new HumanOrder(kind, station, label);
        var said = AddOrder(head, kind, station);
        if (kind != RadioOrderKind.ProtectReason) said.Add("S_OVER"); // 「発報事由をどうぞ」は、どうぞまで入っている
        if (!await DispatcherSaysToAsync(memberId, said))
        {
            _orders.TryRemove(memberId, out _);
            return false;
        }
        log.Note($"列車無線: 自動の司令が {Who(memberId)} に「{label}」を指示しました（復唱待ち）");
        return true;
    }

    /// <summary>人の運転士・車掌に抑止を指示する（自動の司令と通話中のときだけ）。復唱を確かめる。</summary>
    public Task<bool> OrderHoldAsync(string memberId, string station) =>
        radio.IsAutoCall(memberId)
            ? OrderHumanAsync(memberId, radio.TrainOf(memberId), RadioOrderKind.Hold, station, AddressOf(memberId, radio.TrainOf(memberId)))
            : Task.FromResult(false);

    /// <summary>その指示に、報告で答えたことになるか（「知らせてください」に支障なし・復帰扱いしました、「報告してください」に復帰扱いしました）。</summary>
    private static bool ReportAnswersOrder(RadioOrderKind kind, string? phrase) => kind switch
    {
        RadioOrderKind.WaitClear => phrase is RadioPhrases.ReportClear or RadioPhrases.ReportRestored or RadioPhrases.ReportResetDone,
        RadioOrderKind.Restore => phrase is RadioPhrases.ReportRestored or RadioPhrases.ReportResetDone,
        RadioOrderKind.ClearRestore => phrase is RadioPhrases.ReportRestored or RadioPhrases.ReportClear,
        RadioOrderKind.CheckSafety => phrase is RadioPhrases.ReportSafe or RadioPhrases.ReportClear or RadioPhrases.ReportRestored or RadioPhrases.ReportResetDone,
        RadioOrderKind.ProtectReset => phrase is RadioPhrases.ReportResetDone,
        _ => false
    };

    /// <summary>踏切以外の発報事由:「了解しました。安全を確認してください。どうぞ」。あとの「支障なし」には運転再開を返す。</summary>
    private async Task OtherReasonAsync(string id, string train, HeardItem h)
    {
        log.Note($"列車無線: {Who(id)} の防護無線の発報事由は踏切以外（「{h.Heard.Text}」）。自動の司令が安全の確認を指示します");
        _nonCrossing[id] = 0;
        await OrderHumanAsync(id, train, Has("S_CHECK_SAFETY") ? RadioOrderKind.CheckSafety : RadioOrderKind.WaitClear, null, AddressOf(id, train).Add("S_ACK"));
    }

    /// <summary>踏切のことを言っているか（「〇〇踏切で特発動作…」など）。</summary>
    private static bool MentionsCrossing(HeardItem h) =>
        new[] { h.Heard.Text }.Concat(h.Heard.Alternatives).Any(t => t.Contains("踏切", StringComparison.Ordinal) || t.Contains("ふみきり", StringComparison.Ordinal));

    /// <summary>その人に出して、復唱を待っている指示（文字の列車無線の復唱ボタンに使う）。なければ null。</summary>
    public (RadioOrderKind Kind, string? Station)? PendingOrder(string memberId) =>
        _orders.TryGetValue(memberId, out var o) ? (o.Kind, o.Station) : null;

    /// <summary>指示の文（「運転を再開してください。」「浜園駅で抑止してください。」「踏切の支障がなくなったら知らせてください。」「支障がなければ復帰扱いをし、報告してください。」）。</summary>
    private static VoiceSentence AddOrder(VoiceSentence s, RadioOrderKind kind, string? station) => kind switch
    {
        RadioOrderKind.Resume => s.Add("S_RESUME"),
        RadioOrderKind.Hold => s.Add(station!, 0.02).Add("S_HOLD"),
        RadioOrderKind.Restore => s.Add("S_RESTORE"),
        RadioOrderKind.ClearRestore => s.Add("S_CLEAR_RESTORE"),
        RadioOrderKind.ResumeOnReturn => s.Add("S_KOURYOU_RESUME"),
        RadioOrderKind.ProtectReason => s.Add("S_PROTECT_REASON"),
        RadioOrderKind.CheckSafety => s.Add("S_CHECK_SAFETY"),
        RadioOrderKind.ProtectReset => s.Add("S_PROTECT_RESET"),
        RadioOrderKind.ResumeAck => s.Add("S_RESUME"),
        _ => s.Add("S_WAIT_CLEAR")
    };

    private string OrderLabel(RadioOrderKind kind, string? station) => kind switch
    {
        RadioOrderKind.Resume => "運転再開",
        RadioOrderKind.Hold => $"{data.Line.StationName(station!)}駅で抑止",
        RadioOrderKind.Restore => "支障がなければ復帰扱いをし報告する",
        RadioOrderKind.ClearRestore => "支障をなくして復帰扱いをする",
        RadioOrderKind.ResumeOnReturn => "復帰次第運転を再開する",
        RadioOrderKind.ProtectReason => "防護無線の発報事由を答える",
        RadioOrderKind.CheckSafety => "安全を確認する",
        RadioOrderKind.ProtectReset => "防護無線を復位する",
        RadioOrderKind.ResumeAck => "運転再開",
        _ => "踏切の支障がなくなったら知らせる"
    };

    /// <summary>復唱を確かめる。合えば「内容その通り」で閉じ、違えば言い直し、読めなければ「復唱どうぞ」。合わせて 2 回まで、3 回目は業務用携帯電話。</summary>
    private async Task ReadbackAsync(string id, string train, HumanOrder order, RadioHeard heard)
    {
        var stationName = order.Station is { } st ? data.Line.StationName(st) : null;
        var result = RadioReadback.Check(order.Kind, stationName, new[] { heard.Text }.Concat(heard.Alternatives), heard.Station, kana.ToKana);
        await Task.Delay(Between, _stopping);
        if (result == RadioReadbackResult.Match)
        {
            _orders.TryRemove(id, out _);
            log.Note($"列車無線: {Who(id)} の復唱「{heard.Text}」が指示「{order.Label}」と合いました（了解）");
            await DispatcherSaysToAsync(id, new VoiceSentence().Add("S_CORRECT").Add("S_END"));
            EndCall(id);
            return;
        }

        var misses = heard.Source == RadioHeard.SourceText ? order.Misses : order.Misses + 1; // 文字の復唱は業務用携帯電話に切り替えない（もう文字で話している）
        if (misses > MaxAgain)
        {
            _orders.TryRemove(id, out _);
            _unacked[id] = order;
            var s = new VoiceSentence();
            if (VoiceSentence.TrainNumberKeys(train) != null) s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add(CrewAck(id));
            await DispatcherSaysToAsync(id, s.Add("S_PHONE"));
            _orders[id] = order with { Misses = 0 }; // 通話は閉じず、ボタンと文字で復唱を待つ（ユーザーが決めた。2026-12-10）
            _unacked.TryRemove(id, out _);
            radio.SetTextFallback(id, true);
            await publisher.PublishAsync();
            log.Note($"列車無線: {Who(id)} の復唱を確かめられなかったので、業務用携帯電話（ボタンと文字）に切り替えました（指示「{order.Label}」は復唱待ち）");
            return;
        }
        _orders[id] = order with { Misses = misses };

        if (result == RadioReadbackResult.Wrong)
        {
            log.Note($"列車無線: {Who(id)} の復唱「{heard.Text}」が指示「{order.Label}」と違う → 言い直し");
            await DispatcherSaysToAsync(id, AddCorrection(new VoiceSentence().Add("S_NO"), order.Kind, order.Station).Add("S_OVER"));
        }
        else
        {
            log.Note($"列車無線: {Who(id)} の復唱「{heard.Text}」が読めない → 復唱どうぞ");
            await DispatcherSaysToAsync(id, new VoiceSentence().Add("S_READBACK"));
        }
    }

    /// <summary>言い直しの文（「いいえ、」のあと:「運転再開です。」「浜園駅で抑止です。」「踏切の支障がなくなったら知らせてください。」）。</summary>
    private static VoiceSentence AddCorrection(VoiceSentence s, RadioOrderKind kind, string? station) => kind switch
    {
        RadioOrderKind.Resume => s.Add("S_IS_RESUME"),
        RadioOrderKind.Hold => s.Add(station!, 0.02).Add("S_IS_HOLD"),
        RadioOrderKind.Restore => s.Add("S_RESTORE"),
        RadioOrderKind.ClearRestore => s.Add("S_CLEAR_RESTORE"),
        RadioOrderKind.ResumeOnReturn => s.Add("S_KOURYOU_RESUME"),
        RadioOrderKind.ProtectReason => s.Add("S_PROTECT_REASON"),
        RadioOrderKind.CheckSafety => s.Add("S_CHECK_SAFETY"),
        RadioOrderKind.ProtectReset => s.Add("S_PROTECT_RESET"),
        RadioOrderKind.ResumeAck => s.Add("S_RESUME"),
        _ => s.Add("S_WAIT_CLEAR")
    };

    /// <summary>自動の司令が人を呼ぶときの「運転士、」の部品。車掌なら「車掌、」（ユーザーが決めた。2026-12-09）。</summary>
    private string CrewAck(string memberId) => radio.IsConductor(memberId) ? "S_SHASHO_ACK" : "S_UNTEN_ACK";

    // ---- 共通 ----

    /// <summary>読めなかった: 2 回まで聞き返し、3 回目は giveUp（「業務用携帯電話で連絡します」）を言って、報告ボタンを出す。</summary>
    private async Task MissAsync(string key, string memberId, RadioPhraseTo to, Func<Task<bool>> again, Func<Task<bool>> giveUp)
    {
        var count = _misses.AddOrUpdate(key, 1, (_, n) => n + 1);
        await Task.Delay(TimeSpan.FromSeconds(0.5), _stopping);
        if (count <= MaxAgain)
        {
            await again();
            return;
        }
        _misses.TryRemove(key, out _);
        await giveUp();
        if (to == RadioPhraseTo.Train) inbox.ShowButtons(memberId, key, to);
        else radio.SetTextFallback(memberId, true); // 自動の司令へ: 通話のまま、ボタンと文字で続ける
        await publisher.PublishAsync();
        log.Note($"列車無線: {Who(memberId)} の声を聞き取れなかったので、業務用携帯電話（{(to == RadioPhraseTo.Train ? "報告ボタン" : "ボタンと文字")}）に切り替えました");
    }

    /// <summary>「もう一度」: 直前の文を言い直す（その相手との通話で）。</summary>
    private async Task SayAgainAsync(string voiceOrMemberId)
    {
        if (!_lastSaid.TryGetValue(voiceOrMemberId, out var last)) return;
        await Task.Delay(TimeSpan.FromSeconds(0.5), _stopping);
        if (last.Dispatcher) await DispatcherSaysToAsync(voiceOrMemberId, last.Sentence);
        else if (radio.TrainOf(voiceOrMemberId) is { Length: > 0 } train) await DriverSaysAsync(train, last.Sentence);
    }

    /// <summary>記録に書く名前（「1050C列車」など。列番がなければ参加者 ID）。</summary>
    private string Who(string memberId) => radio.TrainOf(memberId) is { Length: > 0 } t ? $"{t}列車" : memberId;
}

/// <summary>
/// 運転士・車掌の名乗り（「こちらは館浜4番線停車中1284C運転士です、どうぞ」）か。報告の言い回しに当たらなかった文だけに使う。
/// 名乗りの言葉のどれかが入っているか、「どうぞ」で終わっていれば名乗りとする。
/// 館浜は「肩幅」「縦幅」、列番は「千二百八十四 し」などに崩れるので、駅名・列番は見ない（実機の試し 2026-12-08）。
/// </summary>
internal static class RadioNaming
{
    private static readonly string[] Words = ["運転士", "運転手", "車掌", "こちら", "番線", "停車中", "走行中"];

    public static bool Is(RadioHeard heard) =>
        new[] { heard.Text }.Concat(heard.Alternatives).Select(RadioPhrases.Normalize)
            .Any(t => t.Length > 0 && (Words.Any(w => t.Contains(w, StringComparison.Ordinal)) || t.EndsWith("どうぞ", StringComparison.Ordinal)));
}
