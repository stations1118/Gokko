using System.Collections.Concurrent;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>司令員の返事（声の聞き取りが入るまで、司令用管理画面のボタンで返す）。</summary>
public enum RadioReply
{
    /// <summary>その場で待機。</summary>
    Wait,

    /// <summary>運転再開（特発の復帰を確かめて許可を待っている列車は動き出す）。</summary>
    Resume,

    /// <summary>抑止（次に止まる駅で停車して待機）。</summary>
    Hold,

    /// <summary>防護無線の解除。</summary>
    ProtectOff,

    /// <summary>防護無線の発報。</summary>
    ProtectOn
}

/// <summary>
/// 自動運転列車が、踏切の特発を列車無線の声で司令に報告する（やりとりの型は、ユーザーと決めた例文どおり）。
///
/// ・走っている自動運転列車は、みな「無線に参加する仮の列車」（<see cref="TrainRadio.AddVoiceTrain"/>）として入れる。司令員の一覧から呼び出せる
/// ・特発を見て止まったら、司令を呼び出し（今の列車無線と同じ呼出）、応答されたら報告する。
///   「［位置］［列番］列車運転士です。［踏切］の手前で停止しました。［理由］。（防護無線を発報しました。）どうぞ」
///   位置は踏切のある駅間（例「高見沢 水越間 停車中、」）
/// ・特発の復帰を確かめたら、もう一度呼び出して「［踏切］、支障なしを確認しました。どうぞ」。司令の「運転を再開してください」まで動き出さない
/// ・呼出は 2 分で消える（今の列車無線と同じ）。消えたら呼び直す。件が片づいたら（列車がいなくなった・もう待っていない）やめる
/// ・司令員がいない（無線に参加していなくて、出勤もしていない）ときは、自動の司令が 2 秒で応答し、返事・終話まで声で言う。
///   「了解しました。踏切の支障がなくなったら知らせてください。どうぞ」→ 列車「了解しました。どうぞ」→「以上こちらは館浜司令、おわり」
///   復帰のあとは「（防護無線を解除し、）運転を再開してください。どうぞ」→ 列車「（防護無線の解除、）運転を再開します。どうぞ」→ 終話 → 動き出す
/// ・共通の帯域は1つ（<see cref="TrainRadio.PublicBusy"/>）。自動の司令は、自動運転列車の報告と人の呼出を、呼び出した順に1つずつ受ける。
///   話し中のあいだ、あとの列車は呼び出したまま待つ（同時に話さない。本番 2026-12-17）
/// ・司令員（人）が応答したときは、報告のあとは司令員が話し、返事は司令用管理画面のボタン（<see cref="ReplyAsync"/>）。列車は復唱する
/// ・司令員から自動運転列車を呼び出したら（すぐ共通通話になる）、「［位置］［列番］列車運転士ですどうぞ」と応える
/// ・声の部品がなければ、何もしない（列車は今までどおり、復帰を確かめたら動き出す）
/// </summary>
public sealed partial class AiRadioReports(
    RadioVoice voice, TrainRadio radio, AiTrains ai, RadioPublisher publisher, CrewRoster crew, GameData data, CentralControl central,
    IncidentManager log, RadioHeardInbox inbox, PlayerRegistry players, RadioKana kana, ILogger<AiRadioReports> logger) : BackgroundService
{
    private static readonly TimeSpan Between = TimeSpan.FromSeconds(0.7);     // 話す人が代わるときの間
    private static readonly TimeSpan AutoAnswer = TimeSpan.FromSeconds(2);    // 自動の司令が応答するまで
    private static readonly TimeSpan HumanAnswer = TimeSpan.FromSeconds(4);   // 司令員が応答してから話し出すまで（司令員の「こちら館浜司令です」を待つ）
    private static readonly TimeSpan RecallWait = TimeSpan.FromSeconds(30);   // 司令員が許可を出さずに終話したとき、呼び直すまで

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _flows = new();   // 列番ごとのやりとり（重ねない）
    private readonly ConcurrentDictionary<string, byte> _busy = new();             // やりとりの最中の列番（仮の参加者から抜かない）
    private readonly ConcurrentDictionary<long, byte> _ownCalls = new();           // 自分で呼び出して始まった通話（司令員からの呼び出しと見分ける）
    private readonly HashSet<long> _greeted = new();                               // 司令員からの呼び出しに応えた通話
    private CancellationToken _stopping;

    private static string IdOf(string train) => TrainRadio.VoicePrefix + train;

    /// <summary>司令員がいない（無線に参加していなくて、出勤もしていない）。自動の司令が応答する。</summary>
    private bool AutoMode => !radio.HasDispatcher && AutoInstructionRule.MayOverridePerson(crew);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        if (!voice.Available) return; // 声の部品がなければ、列車は今までどおり（運転再開の許可を待たない）
        ai.VoiceGate = true;
        radio.VoiceCredit = voice.Library.CreditText; // 列車無線の画面にクレジットを出す
        _ = publisher.PublishAsync();
        var lastSync = DateTime.MinValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                if (DateTime.UtcNow - lastSync > TimeSpan.FromSeconds(1))
                {
                    lastSync = DateTime.UtcNow;
                    SyncMembers();
                    AnswerDispatcherCalls();
                    ExecuteOnHangUp();
                    UpdateAutoAnswer();
                }
                AnswerHumans();

                // 聞き取りの結果（人が話したひとこと）に応える。列車への指示は列車ごと、自動の司令への報告は人ごとに1つずつ
                while (inbox.TryTake(out var h))
                    _ = Task.Run(() => RunFlowAsync(HeardKey(h), () => OnHeardAsync(h)), stoppingToken);

                while (ai.TryTakeVoiceEvent(out var e))
                    _ = Task.Run(() => RunFlowAsync(e.Train, () => e.Kind == CrossingVoiceKind.Seen ? ReportStopAsync(e) : ReportClearAsync(e)), stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "列車無線の声（自動運転列車の報告）で失敗しました");
            }
        }
    }

    /// <summary>走っている自動運転列車を、仮の参加者として入れる・抜く（やりとりの最中の列車は抜かない）。</summary>
    private void SyncMembers()
    {
        var running = ai.RunningNumbers().ToHashSet();
        var changed = false;
        foreach (var train in running)
            if (VoiceSentence.TrainNumberKeys(train) != null) // 声にできない列番は入れない
            {
                if (!_known.Contains(train))
                {
                    radio.AddVoiceTrain(train);
                    _known.Add(train);
                    changed = true;
                }
            }

        foreach (var train in _known.Where(t => !running.Contains(t) && !_busy.ContainsKey(t)).ToList())
        {
            radio.RemoveVoiceTrain(IdOf(train));
            _known.Remove(train);
            changed = true;
        }
        if (changed) _ = publisher.PublishAsync();
    }

    private readonly HashSet<string> _known = new(); // 仮の参加者として入れた列番（ExecuteAsync の流れの中だけで触る）

    /// <summary>司令員から呼び出された（自分で呼び出していない通話に入った）自動運転列車は、「［位置］［列番］列車運転士ですどうぞ」と応える。</summary>
    private void AnswerDispatcherCalls()
    {
        foreach (var train in _known)
        {
            if (_busy.ContainsKey(train)) continue; // 報告のやりとりの最中（その呼出に応答された通話かもしれない）。終わってから見る
            if (radio.CallIdOf(IdOf(train)) is not { } callId || _ownCalls.ContainsKey(callId)) continue;
            lock (_greeted)
                if (!_greeted.Add(callId)) continue;
            _ = Task.Run(() => RunFlowAsync(train, async () =>
            {
                if (radio.CallIdOf(IdOf(train)) != callId || _ownCalls.ContainsKey(callId)) return;
                await Task.Delay(HumanAnswer, _stopping); // 司令員の呼びかけ（「…列車運転士、応答願いますどうぞ」）を待つ
                await GreetAsync(train);
            }), _stopping);
        }
    }

    /// <summary>名乗る「［位置］［列番］列車運転士ですどうぞ」。位置を言えなければ位置を省く（黙らない）。</summary>
    private async Task GreetAsync(string train)
    {
        // 司令員が話している最中なら、言い終わるのを待つ（送話が開きっぱなしの人もいるので、長くても 6 秒）
        var dispatcher = radio.DispatcherOf(IdOf(train));
        for (var waited = 0; dispatcher != null && inbox.IsTalking(dispatcher) && waited < 6_000; waited += 200) await Task.Delay(200, _stopping);
        var s = new VoiceSentence();
        if (!AddTrainPosition(s, train)) s = new VoiceSentence();
        _greetedAt[train] = DateTime.UtcNow;
        await DriverSaysAsync(train, s.TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("D_UNTEN_OVER"));
    }

    /// <summary>
    /// 「内容どうぞ」への答え: 止まったわけ・いまの様子を言う（ユーザーが決めた。2026-12-11）。
    /// 踏切の特発で止まっている → 止まった報告（踏切・理由・防護無線）。復帰を確かめた → 支障なし。ほかの列車の防護無線で止まった → 受報。
    /// 「その場で待機」で止まっている → 待機中。防護無線を出している → 発報中。何もなければ「運転に支障はありません」。
    /// </summary>
    private async Task SituationAsync(string train)
    {
        if (_busy.ContainsKey(train)) return; // 自分から報告している最中（呼び出して報告する流れが答える）
        var s = new VoiceSentence();
        var crossing = ai.WhereForVoice(train)?.Crossing;
        if (crossing != null ? !AddCrossingPosition(s, train, crossing) : !AddTrainPosition(s, train)) s = new VoiceSentence();
        s.DriverName(train).GapBefore(VoiceSentence.Gap.Phrase);
        var protecting = ai.IsProtecting(train);
        if (crossing != null && ai.CrossingActive(train))
        {
            AddIfHas(s, crossing, 0.02);
            s.Add("D_STOP");
            if (ai.CrossingReason(train) is { } reason) AddIfHas(s, data.ReasonSpecOf(reason)?.Name ?? reason);
            if (protecting) s.Add("D_PROTECTING");
        }
        else if (crossing != null)
        {
            AddIfHas(s, crossing, 0.02);
            s.Add("D_CLEAR");
            if (protecting) s.Add("D_PROTECTING");
        }
        else if (ai.ReceivingProtection(train)) s.Add(HasDriver("D_PROTECT_RECEIVED") ? "D_PROTECT_RECEIVED" : "D_TROUBLE");
        else if (ai.VoiceHeld(train)) s.Add(HasDriver("D_WAITING") ? "D_WAITING" : "D_NO_TROUBLE");
        else if (protecting) s.Add("D_PROTECTING");
        else s.Add("D_NO_TROUBLE");
        s.Add("D_OVER");
        log.Note($"列車無線: 司令員の「内容どうぞ」に {train} が答えます（{VoiceText.Render(s)}）");
        await DriverSaysAsync(train, s);
    }

    private bool HasDriver(string key) => voice.Library.Drivers.Count > 0 && voice.Library.Has(voice.Library.Drivers[0], key);

    /// <summary>列番ごとに、やりとりを1つずつ行う。</summary>
    private async Task RunFlowAsync(string train, Func<Task> flow)
    {
        var gate = _flows.GetOrAdd(train, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(_stopping);
        _busy[train] = 0;
        try
        {
            await flow();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "列車無線の声: {Train} のやりとりで失敗しました", train);
        }
        finally
        {
            _busy.TryRemove(train, out _);
            gate.Release();
        }
    }

    // ---- 報告 ----

    /// <summary>特発を見て止まった: 止まるのを待って、司令へ報告する。</summary>
    private async Task ReportStopAsync(AiTrains.CrossingVoiceEvent e)
    {
        var id = IdOf(e.Train);
        if (VoiceSentence.TrainNumberKeys(e.Train) == null) return; // 声にできない列番（臨回 など）は報告しない
        // 止まるまで待つ（「停車中」と言うため。1分で諦める）
        for (var i = 0; i < 240; i++)
        {
            if (ai.WhereForVoice(e.Train) is not { } w || w.Crossing != e.Crossing) return; // いなくなった・もう止まっていない
            if (w.Stopped) break;
            await Task.Delay(250, _stopping);
        }

        var report = new VoiceSentence();
        if (!AddCrossingPosition(report, e.Train, e.Crossing)) return;
        report.DriverName(e.Train).GapBefore(VoiceSentence.Gap.Phrase);
        AddIfHas(report, e.Crossing, 0.02);
        report.Add(e.Overrun ? "D_EMERGENCY" : "D_STOP");
        AddIfHas(report, data.ReasonSpecOf(e.Reason)?.Name ?? e.Reason);
        if (e.Protect) report.Add("D_PROTECT");
        report.Add("D_OVER");

        if (await ConnectAsync(e.Train, () => ai.WhereForVoice(e.Train) is { Crossing: { } c } && c == e.Crossing && !ai.WaitingResume(e.Train)) is not { } call) return;
        await AnswerAsync(call.Auto, e.Train);
        if (!await DriverSaysAsync(e.Train, report)) return;
        if (!call.Auto) return; // 司令員（人）が続ける。返事は画面のボタン

        await Task.Delay(Between, _stopping);
        var ack = new VoiceSentence();
        AddCrossingPosition(ack, e.Train, e.Crossing);
        ack.TrainNumber(e.Train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("S_UNTEN_ACK").Add("S_ACK").Add("S_WAIT_CLEAR").Add("S_OVER");
        if (!await DispatcherSaysAsync(e.Train, ack)) return;
        await Task.Delay(Between, _stopping);
        if (!await DriverSaysAsync(e.Train, new VoiceSentence().TrainNumber(e.Train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("D_UNTEN_ACK").Add("D_ACK").Add("D_OVER"))) return;
        await Task.Delay(Between, _stopping);
        await DispatcherSaysAsync(e.Train, new VoiceSentence().Add("S_END"));
        EndCall(id);
    }

    /// <summary>特発の復帰を確かめた: 支障なしを報告し、運転再開の許可をもらう（もらうまで呼び直す）。</summary>
    private async Task ReportClearAsync(AiTrains.CrossingVoiceEvent e)
    {
        var id = IdOf(e.Train);
        if (VoiceSentence.TrainNumberKeys(e.Train) == null)
        {
            ai.GrantResume(e.Train); // 声にできない列番は、今までどおり許可を待たずに動き出す
            return;
        }
        while (!_stopping.IsCancellationRequested && ai.WaitingResume(e.Train))
        {
            var report = new VoiceSentence();
            if (!AddCrossingPosition(report, e.Train, e.Crossing))
            {
                ai.GrantResume(e.Train); // 位置を言えない（いなくなった など）: 声なしで動かす
                return;
            }
            report.DriverName(e.Train).GapBefore(VoiceSentence.Gap.Phrase);
            AddIfHas(report, e.Crossing, 0.02);
            report.Add("D_CLEAR").Add("D_OVER");

            if (await ConnectAsync(e.Train, () => ai.WaitingResume(e.Train)) is not { } call) return;
            await AnswerAsync(call.Auto, e.Train);
            if (!await DriverSaysAsync(e.Train, report))
            {
                if (radio.CallIdOf(id) == null) continue; // 話している間に終話された: 呼び直す
                ai.GrantResume(e.Train); // 声を作れない（部品がない など）: 待たせ続けないよう、声なしで動かす
                log.Note($"列車無線: {e.Train} の報告の声を作れなかったので、許可を待たずに運転を再開させました");
                return;
            }

            if (call.Auto)
            {
                var protecting = ai.IsProtecting(e.Train);
                await Task.Delay(Between, _stopping);
                var ok = new VoiceSentence();
                AddCrossingPosition(ok, e.Train, e.Crossing);
                ok.TrainNumber(e.Train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("S_UNTEN_ACK").Add("S_ACK")
                    .Add(protecting ? "S_PROTECT_OFF_RESUME" : "S_RESUME").Add("S_OVER");
                await DispatcherSaysAsync(e.Train, ok);
                await Task.Delay(Between, _stopping);
                await DriverSaysAsync(e.Train, new VoiceSentence().TrainNumber(e.Train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("D_UNTEN_ACK")
                    .Add(protecting ? "D_PROTECT_CLEARED" : "D_RESUME").Add("D_OVER"));
                await Task.Delay(Between, _stopping);
                await DispatcherSaysAsync(e.Train, new VoiceSentence().Add("S_END"));
                EndCall(id);
                if (protecting) ai.StopProtectionByRadio(e.Train);
                ai.GrantResume(e.Train);
                log.Note($"列車無線: {e.Train} に自動の司令が運転再開を許可しました");
                return;
            }

            // 司令員（人）: 画面のボタンの「運転再開」で動き出す。許可を出さずに終話したら、少し待って呼び直す
            while (ai.WaitingResume(e.Train) && radio.CallIdOf(id) != null) await Task.Delay(500, _stopping);
            if (!ai.WaitingResume(e.Train)) return;
            for (var i = 0; i < RecallWait.TotalSeconds * 2 && ai.WaitingResume(e.Train) && !AutoMode; i++) await Task.Delay(500, _stopping);
        }
    }

    /// <summary>
    /// 司令につなぐ。司令員がいれば呼び出し（2 分で消えたら呼び直す）、いなければ自動の司令が応答する。
    /// still が false になったら（件が片づいた）呼出を取り消して null。
    /// </summary>
    private async Task<(long CallId, bool Auto)?> ConnectAsync(string train, Func<bool> still)
    {
        var id = IdOf(train);
        radio.AddVoiceTrain(train); // 声にできる列番なら SyncMembers が入れているが、念のため
        while (!_stopping.IsCancellationRequested)
        {
            if (!still())
            {
                if (radio.IsRequesting(id))
                {
                    radio.CancelRequest(id);
                    await publisher.PublishAsync();
                }
                return null;
            }

            if (radio.CallIdOf(id) is { } existing)
            {
                _ownCalls[existing] = 0;
                return (existing, radio.IsAutoCall(id));
            }

            if (AutoMode)
            {
                // 共通の帯域は1つ。呼び出して順番に並び、前の通話が終わって自分の番になったら、自動の司令が応答する（StartAutoCall）
                if (!radio.IsRequesting(id) && radio.RequestCall(id).Ok) await publisher.PublishAsync();
                await Task.Delay(AutoAnswer, _stopping);
                if (radio.StartAutoCall(id) is { } auto)
                {
                    _ownCalls[auto] = 0;
                    await publisher.PublishAsync();
                    return (auto, true);
                }
            }
            else if (!radio.IsRequesting(id))
            {
                // 呼び出す（2 分で消えたら、ここでまた呼び出す）。司令員が無線にいない（出勤だけしている）ときは、入るまで待つ
                if (radio.RequestCall(id).Ok) await publisher.PublishAsync();
            }

            await Task.Delay(500, _stopping);
            if (radio.CallIdOf(id) is { } answered)
            {
                _ownCalls[answered] = 0;
                return (answered, radio.IsAutoCall(id));
            }
        }
        return null;
    }

    /// <summary>応答: 自動の司令は「こちら館浜司令です、お呼びの列車、位置、列番、内容をどうぞ」。司令員なら、司令員が言い終わるのを待つ。</summary>
    private async Task AnswerAsync(bool auto, string train)
    {
        if (!auto)
        {
            await Task.Delay(HumanAnswer, _stopping);
            return;
        }
        await Task.Delay(TimeSpan.FromSeconds(0.5), _stopping);
        await DispatcherSaysAsync(train, new VoiceSentence().Add("S_ANSWER"));
        await Task.Delay(Between, _stopping);
    }

    private void EndCall(string id)
    {
        radio.EndCallOf(id);
        _ = publisher.PublishAsync();
    }

    private async Task<bool> DriverSaysAsync(string train, VoiceSentence s)
    {
        _lastSaid[IdOf(train)] = (false, s); // 「もう一度」で言い直す
        if (voice.DriverVoice(train) is not { } v) return false;
        if (radio.PostText(IdOf(train), VoiceText.Render(s))) _ = publisher.PublishAsync(); // 文字でも出す（文字の列車無線）
        return await voice.SpeakAsync(IdOf(train), v, s, _stopping);
    }

    /// <summary>自動の司令が話す（その列車との通話で）。</summary>
    private Task<bool> DispatcherSaysAsync(string train, VoiceSentence s) => DispatcherSaysToAsync(IdOf(train), s);

    /// <summary>自動の司令が話す（その参加者との通話で。相手は仮の列車か、人の運転士・車掌）。</summary>
    private async Task<bool> DispatcherSaysToAsync(string memberId, VoiceSentence s)
    {
        if (voice.DispatcherVoice is not { } v || !radio.IsAutoCall(memberId)) return false;
        // 相手がしゃべっている最中なら、言い終わるまで待つ（被せない。試運転 2026-12-10）。長くても 10 秒
        for (var waited = 0; inbox.IsTalking(memberId) && waited < 10_000; waited += 200) await Task.Delay(200, _stopping);
        _lastSaid[memberId] = (true, s); // 「もう一度」で言い直す
        if (radio.PostText(TrainRadio.AutoDispatcherId, VoiceText.Render(s), memberId)) _ = publisher.PublishAsync(); // 文字でも出す（文字の列車無線）
        return await voice.SpeakAsync(TrainRadio.AutoDispatcherId, v, s, _stopping, memberId);
    }

    // ---- 位置 ----

    /// <summary>踏切のある駅間を位置にする（「高見沢 水越間 停車中、」）。踏切の駅間が分からなければ列車のいる所。</summary>
    private bool AddCrossingPosition(VoiceSentence s, string train, string crossing)
    {
        if (ai.WhereForVoice(train) is not { } w) return false;
        var zone = data.CrossingZones.TryGetValue(crossing, out var zones) && zones.FirstOrDefault(z => z % 2 == 1) is var odd && odd > 0 ? odd : w.Zone;
        return AddZone(s, zone, w.Down, true);
    }

    /// <summary>列車のいる所を位置にする。</summary>
    private bool AddTrainPosition(VoiceSentence s, string train) =>
        ai.WhereForVoice(train) is { } w && AddZone(s, w.Zone, w.Down, w.Stopped);

    /// <summary>ゾーン（偶数は駅、奇数は駅間）を位置の部品にする。駅間は、来た駅 → 向かう駅の順。</summary>
    private bool AddZone(VoiceSentence s, int zone, bool down, bool stopped)
    {
        var chain = data.Line.StationIds;
        if (zone < 0) return false;
        if (zone % 2 == 0)
        {
            if (data.Line.StationAtZone(zone) is not { } st || !Has(st)) return false;
            s.Position(st, null, stopped);
            return true;
        }
        var (a, b) = ((zone - 1) / 2, (zone + 1) / 2);
        if (b >= chain.Count) return false;
        var (first, second) = down ? (chain[a], chain[b]) : (chain[b], chain[a]);
        if (!Has(first) || !Has(second + "_KAN")) return false;
        s.Position(first, second, stopped);
        return true;
    }

    private bool Has(string key) => voice.DispatcherVoice is { } v && voice.Library.Has(v, key);

    /// <summary>部品があれば足す（踏切名・理由。台本にないものは言わずに続ける）。</summary>
    private void AddIfHas(VoiceSentence s, string key, double gap = VoiceSentence.Gap.Phrase)
    {
        if (voice.Library.Drivers.Count > 0 && voice.Library.Has(voice.Library.Drivers[0], key)) s.Add(key, gap);
    }

    // ---- 司令員の返事（司令用管理画面のボタン） ----

    /// <summary>司令員が返事のボタンを押した（声の指示を「その通り」で確かめたときも）。動かす・止めるを行い、speak なら通話中の列車が復唱する。</summary>
    /// <param name="station">抑止する駅（声の指示で駅名を聞き取れたとき）。省くと次に止まる駅。</param>
    public async Task<(bool Ok, string Message)> ReplyAsync(string train, RadioReply reply, string? station = null, bool speak = true)
    {
        await Task.CompletedTask;
        if (speak) _awaitingConfirm.TryRemove(train, out _); // 画面のボタンで指示した: 声の指示の確かめ待ちは要らない
        if (!ai.RunningNumbers().Contains(train)) return (false, $"{train} は自動運転で走っていません");
        if (reply == RadioReply.Hold && (station ?? ai.WhereForVoice(train)?.NextStop) is null) return (false, $"{train} の次に止まる駅が分かりません");
        string message;
        switch (reply)
        {
            case RadioReply.Wait:
                // 走っていれば非常停車し、止まっていればその場で、運転再開の指示まで止まる（ユーザーが決めた。2026-12-11）
                if (!ai.HoldByVoice(train)) return (false, $"{train} は自動運転で走っていません");
                message = "その場で待機";
                break;
            case RadioReply.Resume:
                if (ai.CrossingActive(train)) return (false, $"{train} の止まっている踏切の特発がまだ動作しています。復帰してから運転再開を指示してください");
                ai.ReleaseVoiceHold(train); // 「その場で待機」で止めていれば解く
                if (ai.WaitingResume(train) || ai.CrossingCleared(train)) ai.GrantResume(train); // 復帰を確かめている最中でも取っておく
                else ReleaseHolds(train); // 踏切で止まっていない: 抑止で止めていれば解く
                message = "運転再開";
                break;
            case RadioReply.Hold:
                var at = station ?? ai.WhereForVoice(train)!.NextStop!;
                central.SetHold(train, at, true, InstructionSource.Dispatcher);
                message = $"{data.Line.StationName(at)}で抑止";
                break;
            case RadioReply.ProtectOff:
                if (!ai.StopProtectionByRadio(train)) return (false, $"{train} は防護無線を出していません");
                message = "防護無線の解除";
                break;
            case RadioReply.ProtectOn:
                if (!ai.StartProtectionByRadio(train)) return (false, $"{train} の防護無線を発報できませんでした");
                message = "防護無線の発報";
                break;
            default:
                return (false, "返事の種類が違います");
        }

        log.Note($"列車無線: 司令員が {train} に「{message}」を指示しました");
        if (speak && radio.CallIdOf(IdOf(train)) != null && AckFor(train, reply, station) is { } ack)
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _stopping);
                await DriverSaysAsync(train, ack);
            }, _stopping);
        return (true, $"{train}列車に「{message}」を指示しました");
    }

    /// <summary>運転再開: 次に止まる駅・いま止まっている駅の抑止を解く。</summary>
    private void ReleaseHolds(string train)
    {
        if (ai.WhereForVoice(train) is not { } w) return;
        foreach (var st in new[] { w.NextStop, w.Zone % 2 == 0 ? data.Line.StationAtZone(w.Zone) : null }.OfType<string>().Distinct())
            if (central.IsHeld(train, st))
            {
                central.SetHold(train, st, false, InstructionSource.Dispatcher);
                log.Note($"列車無線: 司令員の運転再開で {train} の{data.Line.StationName(st)}の抑止を解きました");
            }
    }

    /// <summary>指示の復唱「［列番］列車運転士、（［駅］で停車して待機／その場で待機 など）、了解しました。どうぞ」。作れなければ null。</summary>
    private VoiceSentence? AckFor(string train, RadioReply reply, string? station) => AckFor(train, [(reply, station)]);

    /// <summary>指示（1 つか 2 つ。「防護無線の解除、了解しました。運転再開、了解しました」）の復唱。</summary>
    private VoiceSentence? AckFor(string train, List<(RadioReply Reply, string? Station)> orders)
    {
        var ack = new VoiceSentence().TrainNumber(train).Add("RESSHA", VoiceSentence.Gap.AfterRessha).Add("D_UNTEN_ACK");
        foreach (var (reply, station) in orders)
            switch (reply)
            {
                case RadioReply.Wait: ack.Add("D_ACK_WAIT"); break;
                case RadioReply.Resume: ack.Add("D_ACK_RESUME"); break;
                case RadioReply.Hold:
                    if ((station ?? ai.WhereForVoice(train)?.NextStop) is { } at && Has(at)) ack.Add(at, 0.02);
                    ack.Add("D_ACK_HOLD");
                    break;
                case RadioReply.ProtectOff: ack.Add("D_ACK_PROTECT_OFF"); break;
                case RadioReply.ProtectOn: ack.Add("D_ACK_PROTECT_ON"); break;
                default: return null;
            }
        return ack.Add("D_OVER");
    }

    /// <summary>司令用管理画面に出す、司令員の返事を待っている自動運転列車（司令員と通話中・運転再開の許可待ち）。</summary>
    public List<object> PendingView()
    {
        var list = new List<object>();
        foreach (var train in ai.RunningNumbers())
        {
            var inCall = radio.CallIdOf(IdOf(train)) != null && !radio.IsAutoCall(IdOf(train));
            var waiting = ai.WaitingResume(train);
            if (!inCall && !waiting) continue;
            list.Add(new { train, inCall, waitingResume = waiting, protecting = ai.IsProtecting(train), nextStop = ai.WhereForVoice(train)?.NextStop is { } s ? data.Line.StationName(s) : null });
        }
        return list;
    }
}
