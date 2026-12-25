using System.Collections.Concurrent;
using Gokko.Common;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// 文字の列車無線（ユーザーが決めた。2026-12-10。共有ノートの要件定義）。
/// ・運転士・車掌は、ボタンで文を組んで送る（文の頭「［列番］列車運転士です。」は自動で付ける）。司令員（人）が相手なら手打ちの文も送れる
/// ・送った文は通話に文字で出し（同じ通話が聞こえる人みんなに見える）、ボタンで組んだ文は選んだ運転士の声で無線にも流す（手打ちの文は文字だけ）
/// ・相手が自動の司令なら、声を流し終えてから聞き取りの結果と同じ道（<see cref="RadioHeardInbox"/>・Source=text）で渡す。自動の司令の返事は声と文字で出る
/// ・司令員（人）は手打ちの文で返事ができる（声は流さない）
/// </summary>
public sealed class RadioTextService
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1.5);
    private const int NearZones = 2; // 近い踏切: 列車のいるゾーンから前後この数まで

    private readonly TrainRadio _radio;
    private readonly RadioVoice _voice;
    private readonly RadioHeardInbox _inbox;
    private readonly PlayerRegistry _players;
    private readonly GameData _data;
    private readonly IncidentManager _log;
    private readonly AiRadioReports _reports;
    private readonly AiTrains _ai;
    private readonly RadioPublisher _publisher;
    private readonly ILogger<RadioTextService> _logger;
    private readonly ConcurrentDictionary<string, DateTime> _last = new();

    /// <summary>文字での返事を頼む文。これだけを自動の司令に送ると、名乗りと同じく内容を聞かれる。</summary>
    public const string TextReplyPlease = "テキスト応答願います、どうぞ";

    /// <summary>ボタン1つの中身: 文に入る字・言い回し（自動の司令が読む）・声の部品。</summary>
    private sealed record Item(string Id, string Group, string Text, string? Phrase, string[] Keys, bool Reply = false);

    public RadioTextService(TrainRadio radio, RadioVoice voice, RadioHeardInbox inbox, PlayerRegistry players, GameData data, IncidentManager log,
        AiRadioReports reports, RadioPublisher publisher, AiTrains ai, ILogger<RadioTextService> logger)
    {
        (_radio, _voice, _inbox, _players, _data, _log, _reports, _publisher, _ai, _logger) = (radio, voice, inbox, players, data, log, reports, publisher, ai, logger);
        VoiceText.StationName = id => data.Line.StationIds.Contains(id) ? data.Line.StationName(id) : null;
        radio.TextVoices = voice.Library.Drivers.Select(v => v.Name).ToList();
        radio.TextButtonsFor = id => Items(id).Select(i => new RadioTextButton { Id = i.Id, Label = i.Text, Group = i.Group }).ToList();
        radio.TextHeadFor = id => _radio.TrainOf(id) is { Length: > 0 } t ? $"{t}列車{Role(id)}です。" : "";
        radio.DispatcherTextFor = id => VoiceTrainOf(id) is { } train
            ? (DispatcherItems(train).Select(i => new RadioTextButton { Id = i.Id, Label = i.Text, Group = i.Group }).ToList(), $"{train}列車運転士、")
            : null;
    }

    private string Role(string id) => _radio.IsConductor(id) ? "車掌" : "運転士";

    /// <summary>その人のボタン（近い踏切・復唱を待っている指示に合わせる）。</summary>
    private List<Item> Items(string id)
    {
        var list = new List<Item>();
        foreach (var c in NearCrossings(id))
            list.Add(new("tokuhatsu:" + c, "報告", $"{c}で特発動作のため非常停車しました。", RadioPhrases.ReportStop, [c, "D_TOKUHATSU"]));
        list.Add(new("protecting", "報告", "防護無線を発報しています。", RadioPhrases.ReportProtect, ["D_PROTECTING"]));
        list.Add(new("trouble", "報告", "運転に支障があります。", RadioPhrases.ReportTrouble, ["D_TROUBLE"]));
        list.Add(new("no-trouble", "報告", "運転に支障はありません。", RadioPhrases.ReportClear, ["D_NO_TROUBLE"]));
        list.Add(new("restored", "報告", "復帰扱いしました。", RadioPhrases.ReportRestored, ["D_RESTORED"]));
        list.Add(new("resume", "報告", "運転を再開します。", null, ["D_RESUME"]));
        list.Add(new("kouryou", "報告", "綱領4項を履行します。", RadioPhrases.ReportKouryou, ["D_KOURYOU4"]));

        // 防護無線の発報事由（踏切は上の「〇〇踏切で特発動作…」。それ以外はここ。ユーザーが決めた。2026-12-10）
        list.Add(new("reason-door", "発報事由（踏切以外）", "ホームの無い側のドアを開けました。", RadioPhrases.ReportOther, ["D_REASON_DOOR"]));
        list.Add(new("reason-position", "発報事由（踏切以外）", "停止位置を誤り、ホームの無い場所でドアを開けました。", RadioPhrases.ReportOther, ["D_REASON_POSITION"]));
        list.Add(new("reason-animal", "発報事由（踏切以外）", "線路内に動物がいて、運転に支障があります。", RadioPhrases.ReportOther, ["D_REASON_ANIMAL"]));
        list.Add(new("reason-other", "発報事由（踏切以外）", "踏切以外の事由です。", RadioPhrases.ReportOther, ["D_REASON_OTHER"]));
        list.Add(new("safe", "発報事由（踏切以外）", "安全を確認できました。", RadioPhrases.ReportSafe, ["D_SAFE"]));
        list.Add(new("reset-done", "発報事由（踏切以外）", "復位完了しました。", RadioPhrases.ReportResetDone, ["D_RESET_DONE"]));

        // 返事: 復唱を待っている指示があれば、その復唱を先に出す
        switch (_reports.PendingOrder(id))
        {
            case (RadioOrderKind.Resume, _):
                list.Add(new("rb-resume", "返事", "運転再開、了解しました。", null, ["D_ACK_RESUME"], true));
                break;
            case (RadioOrderKind.Hold, { } st):
                list.Add(new("rb-hold", "返事", $"{_data.Line.StationName(st)}で停車して待機、了解しました。", null, [st, "D_ACK_HOLD"], true));
                break;
        }
        list.Add(new("ack", "返事", "了解しました。", RadioPhrases.Ack, ["D_ACK"], true));
        list.Add(new("wait", "返事", "その場で待機、了解しました。", null, ["D_ACK_WAIT"], true));
        list.Add(new("again", "返事", "よく聞き取れませんでした、もう一度どうぞ", RadioPhrases.Again, ["D_AGAIN"], true));
        // 声ではなく文字で返事がほしいとき（ユーザーが決めた。2026-12-26）。呼びかけなので、文の頭は「運転士です。」のまま
        list.Add(new("text-reply", "返事", TextReplyPlease, null, ["D_TEXT_REPLY"]));
        return list;
    }

    /// <summary>司令員が話している自動運転列車の列番（声の相手が自動運転列車でなければ null）。</summary>
    private string? VoiceTrainOf(string id) =>
        _radio.CallIdOf(id) is { } callId && _radio.VoicePartnerOf(id, callId) is { } partner && partner != TrainRadio.AutoDispatcherId && _radio.TrainOf(partner) is { Length: > 0 } train ? train : null;

    /// <summary>
    /// 司令員 → 自動運転列車のボタン（ユーザーが決めた。2026-12-11）。押した文は司令の声でも流し、聞き取りの結果と同じ道で列車に渡す（列車は復唱する）。
    /// 声の部品がない文（待機・発報）は文字だけ。
    /// </summary>
    private List<Item> DispatcherItems(string train)
    {
        var list = new List<Item>();
        var protecting = _ai.IsProtecting(train);
        if (protecting) list.Add(new("d-protect-off-resume", "指示", "防護無線を解除し、運転を再開してください。", RadioPhrases.ProtectOff, ["S_PROTECT_OFF_RESUME"]));
        list.Add(new("d-resume", "指示", "運転を再開してください。", RadioPhrases.Resume, ["S_RESUME"]));
        list.Add(new("d-wait", "指示", "その場で待機してください。", RadioPhrases.Wait, []));
        if (_ai.WhereForVoice(train)?.NextStop is { } next)
            list.Add(new("d-hold:" + next, "指示", $"{_data.Line.StationName(next)}駅で抑止してください。", RadioPhrases.Hold, [next, "S_HOLD"]));
        if (protecting) list.Add(new("d-protect-off", "指示", "防護無線を復位してください。", RadioPhrases.ProtectOff, ["S_PROTECT_RESET"]));
        else list.Add(new("d-protect-on", "指示", "防護無線を発報してください。", RadioPhrases.ProtectOn, []));
        list.Add(new("d-confirm", "返事", "内容その通り。", RadioPhrases.Confirm, ["S_CORRECT"], true));
        list.Add(new("d-again", "返事", "感明不明瞭でした。もう一度どうぞ。", RadioPhrases.Again, ["S_AGAIN"], true));
        list.Add(new("d-end", "返事", "以上こちらは館浜司令、おわり。", RadioPhrases.End, ["S_END"], true));
        return list;
    }

    /// <summary>列車のいる所に近い踏切（近い順・6 つまで）。車掌は同じ列番の列車の位置。</summary>
    private List<string> NearCrossings(string id)
    {
        var train = _radio.TrainOf(id);
        var at = _players.Get(id) is { Zones.Count: > 0 } p ? p
            : _players.Snapshot().FirstOrDefault(x => x.TrainNumber == train && train.Length > 0 && x.Zones.Count > 0);
        if (at == null) return new();
        return _data.CrossingZones
            .Select(c => (Name: c.Key, Dist: c.Value.Count == 0 ? int.MaxValue : c.Value.Min(z => at.Zones.Min(a => Math.Abs(a - z)))))
            .Where(c => c.Dist <= NearZones)
            .OrderBy(c => c.Dist).ThenBy(c => c.Name, StringComparer.CurrentCulture)
            .Take(6).Select(c => c.Name).ToList();
    }

    /// <summary>送る（運転士・車掌はボタンと手打ち、司令員は手打ちだけ）。</summary>
    public TrainRadioResult Send(string id, RadioTextSend? send)
    {
        if (send == null) return Fail("中身がありません");
        if (_radio.CallIdOf(id) is not { } callId || callId != send.CallId) return Fail("通話中ではありません");
        var now = DateTime.UtcNow;
        if (_last.TryGetValue(id, out var last) && now - last < MinInterval) return Fail("送る間が短すぎます");

        var free = new string((send.Free ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (free.Length > RadioTextSend.MaxFree) free = free[..RadioTextSend.MaxFree];
        var voiceTrain = _radio.IsDispatcherMember(id) ? VoiceTrainOf(id) : null;
        if (free.Length > 0 && !_radio.TalksWithHuman(id) && voiceTrain == null) return Fail("手打ちの文は司令員（人）と話しているときだけ送れます");

        if (voiceTrain != null) return SendToVoiceTrain(id, callId, voiceTrain, send, free, now);
        if (_radio.IsDispatcherMember(id))
        {
            if (free.Length == 0) return Fail("文がありません");
            _last[id] = now;
            _radio.PostText(id, free);
            _log.Note($"列車無線（文字）: 司令員 →「{free}」");
            _ = _publisher.PublishAsync();
            return new TrainRadioResult { Ok = true };
        }

        var all = Items(id).ToDictionary(i => i.Id);
        var items = (send.Items ?? new()).Take(RadioTextSend.MaxItems).Select(x => all.GetValueOrDefault(x ?? "")).OfType<Item>().ToList();
        if (items.Count == 0 && free.Length == 0) return Fail("文がありません");
        _last[id] = now;

        var train = _radio.TrainOf(id);
        var replyOnly = items.Count > 0 && items.All(i => i.Reply);
        var head = train.Length == 0 ? "" : replyOnly ? $"{train}列車{Role(id)}、" : $"{train}列車{Role(id)}です。";
        var body = string.Concat(items.Select(i => i.Text)) + free;
        var text = head + body;
        _radio.PostText(id, text);
        _log.Note($"列車無線（文字）: {(train.Length > 0 ? train + "列車" : id)}「{text}」");
        _ = _publisher.PublishAsync();

        // ボタンで組んだ文は声にもする。相手が自動の司令なら、声のあとに渡す
        // 言い回しは、事由（踏切以外）→ 踏切の特発 → 先に押したもの の順に選ぶ（「防護無線を発報しています。ホームの無い側の…」は踏切以外の事由として受ける）
        var phrases = items.Select(i => i.Phrase).OfType<string>().ToList();
        var phrase = phrases.FirstOrDefault(p => p == RadioPhrases.ReportResetDone) ?? phrases.FirstOrDefault(p => p == RadioPhrases.ReportSafe)
                     ?? phrases.FirstOrDefault(p => p == RadioPhrases.ReportOther) ?? phrases.FirstOrDefault(p => p == RadioPhrases.ReportStop)
                     ?? phrases.FirstOrDefault(p => p != RadioPhrases.Ack && p != RadioPhrases.Again) ?? phrases.FirstOrDefault();
        var toAuto = _radio.VoicePartnerOf(id, callId) != null;
        _ = Task.Run(async () =>
        {
            try
            {
                if (items.Count > 0) await SpeakAsync(id, train, items, replyOnly);
                if (toAuto && items.Count > 0)
                    _inbox.Accept(id, new RadioHeard { CallId = callId, Text = body, Phrase = phrase, Source = RadioHeard.SourceText });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "文字の列車無線の声を流せませんでした");
            }
        });
        return new TrainRadioResult { Ok = true };
    }

    /// <summary>司令員 → 自動運転列車の文（ボタン・手打ち）。通話に文字で出し、ボタンの文は司令の声で流してから、列車に渡す。</summary>
    private TrainRadioResult SendToVoiceTrain(string id, long callId, string train, RadioTextSend send, string free, DateTime now)
    {
        var all = DispatcherItems(train).ToDictionary(i => i.Id);
        var items = (send.Items ?? new()).Take(RadioTextSend.MaxItems).Select(x => all.GetValueOrDefault(x ?? "")).OfType<Item>().ToList();
        if (items.Count == 0 && free.Length == 0) return Fail("文がありません");
        _last[id] = now;
        var body = string.Concat(items.Select(i => i.Text)) + free;
        var text = $"{train}列車運転士、" + body;
        _radio.PostText(id, text);
        _log.Note($"列車無線（文字）: 司令員 → {train}列車「{text}」");
        _ = _publisher.PublishAsync();
        var phrase = items.Select(i => i.Phrase).OfType<string>().FirstOrDefault();
        _ = Task.Run(async () =>
        {
            try
            {
                if (items.Count > 0 && _voice.DispatcherVoice is { } v)
                {
                    var lib = _voice.Library;
                    var s = new VoiceSentence();
                    if (VoiceSentence.TrainNumberKeys(train) != null && lib.Has(v, "S_UNTEN_ACK")) s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("S_UNTEN_ACK");
                    var spoken = 0;
                    foreach (var item in items.Where(i => i.Keys.Length > 0 && i.Keys.All(k => lib.Has(v, k))))
                    {
                        foreach (var key in item.Keys) s.Add(key, key == item.Keys[^1] ? VoiceSentence.Gap.Phrase : 0.02);
                        spoken++;
                    }
                    if (spoken > 0 && items.Any(i => !i.Reply) && lib.Has(v, "S_OVER")) s.Add("S_OVER");
                    if (spoken > 0 && s.Ok) await _voice.SpeakAsync(id, v, s);
                }
                _inbox.Accept(id, new RadioHeard { CallId = callId, Text = body, Phrase = phrase, Source = RadioHeard.SourceText });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "司令員の文字の列車無線を流せませんでした");
            }
        });
        return new TrainRadioResult { Ok = true };
    }

    private async Task SpeakAsync(string id, string train, List<Item> items, bool replyOnly)
    {
        var lib = _voice.Library;
        var prefs = _radio.TextPrefsOf(id);
        var voice = lib.Drivers.FirstOrDefault(v => v.Name == prefs.Voice) ?? (train.Length > 0 ? lib.DriverFor(train) : lib.Drivers.FirstOrDefault());
        if (voice == null || !items.Any(i => i.Keys.Any(k => lib.Has(voice, k)))) return; // 文の部品がなければ、名乗りだけを流さない
        var s = new VoiceSentence();
        if (VoiceSentence.TrainNumberKeys(train) != null)
        {
            var role = _radio.IsConductor(id) ? (replyOnly ? "D_SHASHO_ACK" : "D_SHASHO") : (replyOnly ? "D_UNTEN_ACK" : "D_UNTEN");
            if (lib.Has(voice, role)) s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add(role);
        }
        foreach (var item in items)
            foreach (var key in item.Keys)
                if (lib.Has(voice, key)) s.Add(key, key == item.Keys[^1] ? VoiceSentence.Gap.Phrase : 0.02);
        if (s.Pieces.Count == 0 || !s.Ok) return;
        await _voice.SpeakAsync(id, voice, s);
    }

    private static TrainRadioResult Fail(string message) => new() { Ok = false, Message = message };
}
