using Gokko.Common;
using System.Collections.Concurrent;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>受け取った聞き取りの結果1つ。Phrase は端末が選んだ言い回し、なければ Text・Alternatives から読んだもの（読めなければ null）。</summary>
public sealed record HeardItem(string MemberId, long CallId, string Partner, RadioPhraseTo To, RadioHeard Heard, RadioPhrase? Phrase, DateTime Utc);

/// <summary>
/// 列車無線の聞き取りの結果（<see cref="RadioHeard"/>）の受け口。PC のクライアント（Vosk）・スマホのブラウザ（Web Speech API）・報告ボタンから届く。
/// ・相手が声（自動運転列車・自動の司令）の通話の当事者からだけ受け取る。それ以外は捨てる
/// ・文字の長さ・候補の数を切りつめ、1 人 1 秒に 1 回まで
/// ・言い回しを読んで（端末が選んだ ID があればそれ）、<see cref="TryTake"/> で取り出せるように積む。返事（復唱・聞き返し）は声の側が行う
/// </summary>
public sealed class RadioHeardInbox(TrainRadio radio, ILogger<RadioHeardInbox> logger)
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);
    private readonly ConcurrentQueue<HeardItem> _queue = new();
    private readonly ConcurrentDictionary<string, DateTime> _last = new();
    private readonly ConcurrentDictionary<string, string> _buttons = new(); // 報告ボタンを出している人 → 相手（声の参加者 ID）

    /// <summary>報告ボタンを出す（相手を覚えておく）。消すのは <see cref="HideButtons"/>。</summary>
    public void ShowButtons(string memberId, string partner, RadioPhraseTo to)
    {
        _buttons[memberId] = partner;
        radio.SetReportButtons(memberId, RadioPhrases.For(to).Where(p => p.Id is not (RadioPhrases.Again or RadioPhrases.Confirm or RadioPhrases.End))
            .Select(p => new RadioPhraseButton { Id = p.Id, Label = p.Label }).ToList());
    }

    public void HideButtons(string memberId)
    {
        if (_buttons.TryRemove(memberId, out _)) radio.SetReportButtons(memberId, []);
    }

    /// <summary>受け取る。memberId は送った人の参加者 ID（スマホは結んでいる PC の接続 ID）。</summary>
    public TrainRadioResult Accept(string memberId, RadioHeard? heard)
    {
        if (heard == null) return Fail("中身がありません");
        // 報告ボタンは、通話が終わったあと（「業務用携帯電話で連絡します」のあと）でも、ボタンを出した相手へ送れる
        var partner = radio.VoicePartnerOf(memberId, heard.CallId)
            ?? (heard.Source == RadioHeard.SourceButton && _buttons.TryGetValue(memberId, out var shown) ? shown : null);
        if (partner == null) return Fail("聞き取りを送れる通話ではありません");
        var now = DateTime.UtcNow;
        if (_last.TryGetValue(memberId, out var last) && now - last < MinInterval) return Fail("送る間が短すぎます");
        _last[memberId] = now;

        var clean = new RadioHeard
        {
            CallId = heard.CallId,
            Text = Cut(heard.Text),
            Alternatives = (heard.Alternatives ?? new()).Select(Cut).Where(a => a.Length > 0).Take(RadioHeard.MaxAlternatives).ToList(),
            Phrase = heard.Phrase is { Length: > 0 and <= 40 } p ? p : null,
            Station = RadioStations.All.FirstOrDefault(s => s.Name == heard.Station)?.Name, // 表にある駅名だけ受け取る
            Confidence = double.IsFinite(heard.Confidence) ? Math.Clamp(heard.Confidence, -1, 1) : -1,
            Source = heard.Source is RadioHeard.SourceVosk or RadioHeard.SourceWebSpeech or RadioHeard.SourceButton ? heard.Source : ""
        };
        var to = partner == TrainRadio.AutoDispatcherId ? RadioPhraseTo.Dispatcher : RadioPhraseTo.Train;
        var phrase = clean.Phrase is { } id ? RadioPhrases.For(to).FirstOrDefault(x => x.Id == id) : null;
        phrase ??= new[] { clean.Text }.Concat(clean.Alternatives).Select(t => RadioPhrases.Match(t, to)).FirstOrDefault(x => x != null);

        _queue.Enqueue(new HeardItem(memberId, clean.CallId, partner, to, clean, phrase, now));
        logger.LogInformation("列車無線の聞き取り: {Member} → {Partner}「{Text}」（{Source}）→ {Phrase}{Station}", memberId, partner, clean.Text, clean.Source, phrase?.Label ?? (to == RadioPhraseTo.Dispatcher && RadioNaming.Is(clean) ? "名乗り" : "読めず"),
            clean.Station is { } st ? "（駅: " + st + "）" : "");
        return new TrainRadioResult { Ok = true };
    }

    /// <summary>積んだ聞き取りの結果を取り出す（古い順）。</summary>
    public bool TryTake(out HeardItem item) => _queue.TryDequeue(out item!);

    private static string Cut(string? s)
    {
        var t = (s ?? "").Trim();
        return t.Length > RadioHeard.MaxText ? t[..RadioHeard.MaxText] : t;
    }

    private static TrainRadioResult Fail(string message) => new() { Message = message };
}
