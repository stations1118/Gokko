using Gokko.Common;

using System.Collections.Concurrent;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 聞き取った文字（<see cref="RadioHeardInbox"/>）への返事。手順書の「聞き取りの文字のやりとりの形」のとおり。
///
/// 司令員（人）→ 自動運転列車
/// ・待機・運転再開・抑止・防護無線の解除・防護無線の発報: 列車が復唱する（「［列番］列車運転士、その場で待機、了解しました。どうぞ」）。
///   司令員の「その通り」か、司令用管理画面のボタンで動く（復唱だけでは動かない）
/// ・抑止の駅は、聞き取った駅（PC の駅名だけに絞った聞き取り・文の駅名か聞き違いの言い方。RadioStations）があればその駅、なければ次に止まる駅
/// ・もう一度: 列車が直前の文を言い直す。了解: 何も言わない。おわり: 通話を閉じる
///
/// 運転士・車掌（人）→ 自動の司令（司令員がいないとき。呼出に自動の司令が 2 秒で応答する）
/// ・名乗りだけ（「こちらは館浜4番線停車中1284C運転士です、どうぞ」。報告の言い回しがない）:「［列番］運転士、内容どうぞ」と催促する。車掌なら「［列番］車掌、内容どうぞ」（ユーザーが決めた。2026-12-09）。
///   名乗りの駅名・列番は読まない（聞き違えやすい）。名乗りと報告を一度に言えば、報告として受ける
/// ・停止しました・防護無線を発報しました:「［位置］［列番］列車運転士、了解しました。踏切の支障がなくなったら知らせてください。どうぞ」
/// ・支障なし:「…了解しました。運転を再開してください。どうぞ」
/// ・了解:「以上こちらは館浜司令、おわり」で通話を閉じる。もう一度: 直前の文を言い直す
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
    private readonly ConcurrentDictionary<string, (RadioReply Reply, string? Station)> _awaitingConfirm = new(); // 復唱して「その通り」を待っている指示（列番 → 指示）
    private readonly ConcurrentDictionary<string, byte> _answering = new();                                     // 自動の司令が応答しようとしている人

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
        if (h.Phrase == null)
        {
            await MissAsync(voiceId, h.MemberId, RadioPhraseTo.Train,
                again: () => DriverSaysAsync(train, new VoiceSentence().Add("D_AGAIN")),
                giveUp: () => DriverSaysAsync(train, new VoiceSentence().TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("D_UNTEN_ACK").Add("D_PHONE").Add("D_OVER")));
            return;
        }
        _misses.TryRemove(voiceId, out _);

        if (ReplyOf(h.Phrase.Id) is { } reply)
        {
            var station = reply == RadioReply.Hold ? StationIn(h.Heard) : null;
            if (button)
            {
                // 報告ボタンは画面のボタンと同じ: すぐ動かし、通話中なら復唱する
                await ReplyAsync(train, reply, station);
                inbox.HideButtons(h.MemberId);
                return;
            }
            if (AckFor(train, reply, station) is not { } ack) return;
            _awaitingConfirm[train] = (reply, station);
            await Task.Delay(TimeSpan.FromSeconds(0.5), _stopping);
            await DriverSaysAsync(train, ack); // 復唱。「その通り」か画面のボタンで動く
            return;
        }

        switch (h.Phrase.Id)
        {
            case RadioPhrases.Confirm:
                if (_awaitingConfirm.TryRemove(train, out var order))
                {
                    var (ok, message) = await ReplyAsync(train, order.Reply, order.Station, speak: false);
                    if (!ok) logger.LogInformation("列車無線: {Train} の指示を動かせませんでした（{Message}）", train, message);
                }
                break;
            case RadioPhrases.Again:
                await SayAgainAsync(voiceId);
                break;
            case RadioPhrases.End:
                _awaitingConfirm.TryRemove(train, out _);
                EndCall(voiceId);
                break;
        }
    }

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
        // 1. PC のクライアントが駅名だけに絞った聞き取りで拾った駅 2. 文に駅名か聞き違いの言い方（RadioStations） 3. 文に路線データの駅名
        var name = heard.Station ?? new[] { heard.Text }.Concat(heard.Alternatives).Select(RadioStations.FromText).FirstOrDefault(n => n != null);
        if (name != null && data.Line.StationIds.FirstOrDefault(id => data.Line.StationName(id) == name) is { } byTable && Has(byTable)) return byTable;
        var texts = new[] { heard.Text }.Concat(heard.Alternatives).Select(RadioPhrases.Normalize).Where(t => t.Length > 0).ToList();
        return data.Line.StationIds
            .Select(id => (Id: id, Name: RadioPhrases.Normalize(data.Line.StationName(id))))
            .Where(s => s.Name.Length > 0 && Has(s.Id) && texts.Any(t => t.Contains(s.Name, StringComparison.Ordinal)))
            .OrderByDescending(s => s.Name.Length).Select(s => s.Id).FirstOrDefault();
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
            inbox.HideButtons(id);
            return;
        }
        if (!radio.IsAutoCall(id)) return;

        if (h.Phrase == null && RadioNaming.Is(h.Heard))
        {
            // 名乗りだけ: 内容を催促する。列番はサーバーが知っている値
            _misses.TryRemove(id, out _);
            await Task.Delay(Between, _stopping);
            var s = new VoiceSentence();
            if (VoiceSentence.TrainNumberKeys(train) != null) s.TrainNumber(train).Add(CrewAck(id));
            await DispatcherSaysToAsync(id, s.Add("S_NAIYOU"));
            return;
        }

        if (h.Phrase == null)
        {
            await MissAsync(id, id, RadioPhraseTo.Dispatcher,
                again: () => DispatcherSaysToAsync(id, new VoiceSentence().Add("S_AGAIN")),
                giveUp: async () =>
                {
                    var s = new VoiceSentence();
                    if (VoiceSentence.TrainNumberKeys(train) != null) s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add(CrewAck(id));
                    await DispatcherSaysToAsync(id, s.Add("S_PHONE").Add("S_END"));
                    EndCall(id);
                    return true;
                });
            return;
        }
        _misses.TryRemove(id, out _);

        switch (h.Phrase.Id)
        {
            case RadioPhrases.ReportStop or RadioPhrases.ReportProtect:
                await Task.Delay(Between, _stopping);
                await DispatcherSaysToAsync(id, AddressOf(id, train).Add("S_ACK").Add("S_WAIT_CLEAR").Add("S_OVER"));
                log.Note($"列車無線: {Who(id)} から「{h.Phrase.Label}」の報告（自動の司令が受けました）");
                break;
            case RadioPhrases.ReportClear:
                await Task.Delay(Between, _stopping);
                await DispatcherSaysToAsync(id, AddressOf(id, train).Add("S_ACK").Add("S_RESUME").Add("S_OVER"));
                log.Note($"列車無線: {Who(id)} から支障なしの報告。自動の司令が運転再開を伝えました");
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
        inbox.ShowButtons(memberId, to == RadioPhraseTo.Train ? key : TrainRadio.AutoDispatcherId, to);
        await publisher.PublishAsync();
        log.Note($"列車無線: {Who(memberId)} の声を聞き取れなかったので、業務用携帯電話（報告ボタン）に切り替えました");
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
