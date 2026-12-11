using Gokko.Common;
using System.Collections.Concurrent;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>受け取った聞き取りの結果1つ。Phrase は端末が選んだ言い回し、なければ Text・Alternatives から読んだもの（読めなければ null）。</summary>
public sealed record HeardItem(string MemberId, long CallId, string Partner, RadioPhraseTo To, RadioHeard Heard, RadioPhrase? Phrase, DateTime Utc);

/// <summary>
/// 列車無線の聞き取りの結果（<see cref="RadioHeard"/>）の受け口。PC のクライアント（Kanaria・Vosk）・スマホのブラウザ（Web Speech API）・報告ボタンから届く。
/// ・相手が声（自動運転列車・自動の司令）の通話の当事者からだけ受け取る。それ以外は捨てる
/// ・文字の長さ・候補の数を切りつめ、1 人 0.25 秒に 1 回まで
/// ・端末は息つぎ（0.4 秒）ごとに送ってくるので、「どうぞ」が来るまでつなげて一つの文にする（ユーザーが決めた。2026-12-09）。
///   「どうぞ」が聞き取れないこともあるので、<see cref="JoinWait"/>（4 秒）黙ったら、そこまでで区切る。報告ボタンはすぐ。
///   黙ったかは、最後のひとことだけでなく声の音（<see cref="NoteVoice"/>。端末はしゃべっている間だけ音を送る）でも見る。
///   ひとことは言い終わってから届くので、長く話していると届いたときからの時間では途中で切れていた（試運転 2026-12-10）。
///   名乗りだけで「どうぞ」がないときは、続けて内容を言うつもりのことが多いので <see cref="NamingWait"/>（7 秒）待つ
/// ・「えー」「あの」だけのひとことは捨てる（聞き返さない）
/// ・つなげた文から言い回しを読んで（読めなければ端末が選んだ ID）、<see cref="TryTake"/> で取り出せるように積む。返事（復唱・聞き返し）は声の側が行う
/// </summary>
public sealed class RadioHeardInbox(TrainRadio radio, ILogger<RadioHeardInbox> logger)
{
    private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(0.25);
    /// <summary>「どうぞ」が聞き取れなかったとき、最後のひとことからこれだけ黙ったら区切る。</summary>
    /// 話の途中の息つぎ・言いよどみで切らないよう、余裕を持たせる（2 秒では途中で切れた。ユーザーの試し 2026-12-10）。
    public static readonly TimeSpan JoinWait = TimeSpan.FromSeconds(4);
    /// <summary>名乗りだけで「どうぞ」がないとき、区切るまで待つ時間。</summary>
    public static readonly TimeSpan NamingWait = TimeSpan.FromSeconds(7);
    /// <summary>声の音がこれだけ途切れていなければ、しゃべっている最中とみる。</summary>
    public static readonly TimeSpan TalkingGap = TimeSpan.FromSeconds(0.8);
    private static readonly HashSet<string> Fillers = ["え", "えー", "えーと", "えっと", "ええ", "えええ", "あ", "あー", "あの", "あのー", "その", "うー", "うん", "んー", "ん", "まあ", "はい"];
    private const int MaxPieces = 12; // つなげるのはここまで（それを超えたら区切る）

    private sealed record Pending(string Partner, RadioPhraseTo To, List<RadioHeard> Pieces, DateTime Last);
    private readonly Dictionary<string, Pending> _pending = new(); // 人 → 「どうぞ」を待っている文
    private readonly object _pendingLock = new();
    private readonly ConcurrentQueue<HeardItem> _queue = new();
    private readonly ConcurrentDictionary<string, DateTime> _last = new();
    private readonly ConcurrentDictionary<string, string> _buttons = new(); // 報告ボタンを出している人 → 相手（声の参加者 ID）
    private readonly ConcurrentDictionary<string, DateTime> _voiceAt = new(); // 人 → 最後に声の音が届いたとき

    /// <summary>列車無線の声の音が届いた（端末はしゃべっている間だけ送る）。memberId は PC の接続 ID。</summary>
    public void NoteVoice(string memberId)
    {
        var now = DateTime.UtcNow;
        if (!_voiceAt.TryGetValue(memberId, out var last) || now - last >= TalkingGap) _runStart[memberId] = now; // 途切れてから、また話し始めた
        _voiceAt[memberId] = now;
    }

    /// <summary>
    /// 送話が開きっぱなし（声の音が <see cref="OpenMicAfter"/> より長く途切れずに届いている。ノイズゲートが閉じない人）。
    /// このときは声の音でしゃべっているかを見ない（いつまでも区切れず・返事ができなくなる。本番 2026-12-10）。
    /// </summary>
    public bool IsOpenMic(string memberId) =>
        _voiceAt.TryGetValue(memberId, out var t) && DateTime.UtcNow - t < TalkingGap && _runStart.TryGetValue(memberId, out var s) && t - s > OpenMicAfter;

    /// <summary>その人がいましゃべっている最中か（声の音が <see cref="TalkingGap"/> 以内に届いた。送話が開きっぱなしなら見ない）。</summary>
    public bool IsTalking(string memberId) => _voiceAt.TryGetValue(memberId, out var t) && DateTime.UtcNow - t < TalkingGap && !IsOpenMic(memberId);

    /// <summary>声の音がこれより長く途切れずに続いたら、送話が開きっぱなしとみる。</summary>
    public static readonly TimeSpan OpenMicAfter = TimeSpan.FromSeconds(12);
    private readonly ConcurrentDictionary<string, DateTime> _runStart = new(); // 人 → 声の音が途切れずに続いている始まり

    /// <summary>その人の話がまだ続きそうか（つなげている途中のひとことがある、かしゃべっている最中）。返事の催促を控えるのに使う。</summary>
    public bool IsMidSpeech(string memberId)
    {
        lock (_pendingLock) if (_pending.ContainsKey(memberId)) return true;
        return IsTalking(memberId);
    }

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
            Source = heard.Source is RadioHeard.SourceVosk or RadioHeard.SourceKanaria or RadioHeard.SourceWebSpeech or RadioHeard.SourceButton or RadioHeard.SourceText ? heard.Source : ""
        };
        var to = partner == TrainRadio.AutoDispatcherId ? RadioPhraseTo.Dispatcher : RadioPhraseTo.Train;

        lock (_pendingLock)
        {
            if (clean.Source is RadioHeard.SourceButton or RadioHeard.SourceText)
            {
                _pending.Remove(memberId); // ボタンを押したら、話しかけの文は捨てる
                Enqueue(memberId, partner, to, [clean], now);
                return new TrainRadioResult { Ok = true };
            }
            if (_pending.TryGetValue(memberId, out var open) && (open.Partner != partner || open.Pieces[0].CallId != clean.CallId))
            {
                _pending.Remove(memberId);
                Enqueue(memberId, open.Partner, open.To, open.Pieces, now); // 相手・通話が替わった: 前の文はそこまで
                open = null;
            }
            if (IsFiller(clean))
            {
                // 「えー」だけ: 文にはつなげない（つなげている途中なら、待つ時間だけ延ばす）
                if (open != null) _pending[memberId] = open with { Last = now };
                logger.LogInformation("列車無線の聞き取り（ひとこと・言いよどみなので捨てる）: {Member}「{Text}」", memberId, clean.Text);
                return new TrainRadioResult { Ok = true };
            }
            var pieces = open?.Pieces ?? new List<RadioHeard>();
            pieces.Add(clean);
            logger.LogInformation("列車無線の聞き取り（ひとこと）: {Member} → {Partner}「{Text}」（{Source}）", memberId, partner, clean.Text, clean.Source);
            if (HasOver(clean) || pieces.Count >= MaxPieces)
            {
                _pending.Remove(memberId);
                Enqueue(memberId, partner, to, pieces, now);
            }
            else _pending[memberId] = new Pending(partner, to, pieces, now);
        }
        return new TrainRadioResult { Ok = true };
    }

    /// <summary>積んだ聞き取りの結果を取り出す（古い順）。「どうぞ」を待っていて <see cref="JoinWait"/> 黙った文も、ここで区切って積む。</summary>
    public bool TryTake(out HeardItem item)
    {
        var now = DateTime.UtcNow;
        lock (_pendingLock)
            foreach (var (member, p) in _pending.Where(x => Quiet(x.Key, x.Value, now)).ToList())
            {
                _pending.Remove(member);
                Enqueue(member, p.Partner, p.To, p.Pieces, now);
            }
        return _queue.TryDequeue(out item!);
    }

    /// <summary>つなげている文を区切ってよいか: 最後のひとこと・最後の声の音から、待つ時間だけ黙った。</summary>
    private bool Quiet(string member, Pending p, DateTime now)
    {
        var last = !IsOpenMic(member) && _voiceAt.TryGetValue(member, out var v) && v > p.Last ? v : p.Last;
        return now - last >= (NamingOnly(p) ? NamingWait : JoinWait);
    }

    /// <summary>名乗りだけ（報告の言い回しがない）の文か。</summary>
    private static bool NamingOnly(Pending p)
    {
        if (p.To != RadioPhraseTo.Dispatcher) return false;
        var heard = p.Pieces.Count == 1 ? p.Pieces[0] : Join(p.Pieces);
        return RadioNaming.Is(heard) && new[] { heard.Text }.Concat(heard.Alternatives).All(t => RadioPhrases.Match(t, p.To) == null);
    }

    /// <summary>言いよどみ（「えー」「あの」）だけのひとことか。</summary>
    private static bool IsFiller(RadioHeard h)
    {
        var words = (h.Text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 || words.All(w => Fillers.Contains(w.Trim('ー', '、', '。')) || Fillers.Contains(w));
    }

    /// <summary>「どうぞ」があるか（いちばん確からしい文か、ほかの候補に）。</summary>
    private static bool HasOver(RadioHeard h) =>
        new[] { h.Text }.Concat(h.Alternatives).Any(t => RadioPhrases.Normalize(t).Contains("どうぞ", StringComparison.Ordinal));

    /// <summary>ひとことをつなげた文を一つにして積む。言い回しはつなげた文から読み、読めなければ端末が選んだ ID。</summary>
    private void Enqueue(string memberId, string partner, RadioPhraseTo to, List<RadioHeard> pieces, DateTime now)
    {
        var heard = pieces.Count == 1 ? pieces[0] : Join(pieces);
        var phrase = heard.Source is RadioHeard.SourceButton or RadioHeard.SourceText && heard.Phrase is { } bid ? RadioPhrases.For(to).FirstOrDefault(x => x.Id == bid) : null;
        phrase ??= new[] { heard.Text }.Concat(heard.Alternatives).Select(t => RadioPhrases.Match(t, to)).FirstOrDefault(x => x != null);
        phrase ??= pieces.Select(x => x.Phrase).Where(id => id != null).Select(id => RadioPhrases.For(to).FirstOrDefault(x => x.Id == id)).FirstOrDefault(x => x != null);

        _queue.Enqueue(new HeardItem(memberId, heard.CallId, partner, to, heard, phrase, now));
        logger.LogInformation("列車無線の聞き取り: {Member} → {Partner}「{Text}」（{Source}・{Count} 回分）→ {Phrase}{Station}", memberId, partner, heard.Text, heard.Source, pieces.Count,
            phrase?.Label ?? (to == RadioPhraseTo.Dispatcher && RadioNaming.Is(heard) ? "名乗り" : "読めず"),
            heard.Station is { } st ? "（駅: " + st + "）" : "");
    }

    /// <summary>ひとことをつなげる。候補は、同じ順番の候補どうし（なければいちばん確からしい文）をつなげたもの。</summary>
    private static RadioHeard Join(List<RadioHeard> pieces)
    {
        var text = string.Join(" ", pieces.Select(x => x.Text).Where(t => t.Length > 0));
        var alts = Enumerable.Range(0, RadioHeard.MaxAlternatives)
            .Select(i => string.Join(" ", pieces.Select(x => i < x.Alternatives.Count ? x.Alternatives[i] : x.Text).Where(t => t.Length > 0)))
            .Where(a => a != text).Distinct().ToList();
        return new RadioHeard
        {
            CallId = pieces[0].CallId,
            Text = text,
            Alternatives = alts,
            Phrase = null,
            Station = pieces.Select(x => x.Station).FirstOrDefault(x => x != null),
            Confidence = -1,
            Source = pieces[^1].Source
        };
    }

    private static string Cut(string? s)
    {
        var t = (s ?? "").Trim();
        return t.Length > RadioHeard.MaxText ? t[..RadioHeard.MaxText] : t;
    }

    private static TrainRadioResult Fail(string message) => new() { Message = message };
}
