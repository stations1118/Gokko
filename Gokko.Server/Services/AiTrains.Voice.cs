using System.Collections.Concurrent;

namespace Gokko.Server.Services;

/// <summary>列車無線の声のきっかけの種類（<see cref="AiTrains.CrossingVoiceEvent"/>）。</summary>
public enum CrossingVoiceKind
{
    /// <summary>踏切の特発を見て止まり始めた（止まったら司令へ報告する）。</summary>
    Seen,

    /// <summary>特発の復帰を確かめ終えた（支障なしを報告し、司令の「運転を再開してください」を待つ）。</summary>
    Cleared
}

/// <summary>
/// 自動運転列車と列車無線の声（<see cref="RadioVoice.AiRadioReports"/>）のつなぎ。
/// ・特発を見た・復帰を確かめたら、きっかけ（<see cref="CrossingVoiceEvent"/>）を積む。声の側が取り出して、司令を呼び出して報告する
/// ・声があるとき（<see cref="VoiceGate"/>）は、復帰を確かめても、司令の「運転を再開してください」（<see cref="GrantResume"/>）まで動き出さない
///   （ユーザーが決めた。2026-12-07）。声がないときは今までどおり、確かめたら動き出す
/// ・司令員の返事（待機・運転再開・抑止・防護無線の解除・発報）で、列車を動かす・止める
/// </summary>
public sealed partial class AiTrains
{
    /// <summary>声のきっかけ。Protect は、その列車が防護無線を出した（出している）か。</summary>
    public sealed record CrossingVoiceEvent(CrossingVoiceKind Kind, string Train, string Crossing, string Reason, bool Overrun, bool Protect);

    /// <summary>列車無線で言う位置のもと。Zone は先頭のゾーン（偶数は駅・奇数は駅間）、Down は下り（ゾーンが増える向き）。</summary>
    public sealed record VoiceWhere(int Zone, bool Down, bool Stopped, string? NextStop, string? Crossing);

    private readonly ConcurrentQueue<CrossingVoiceEvent> _voiceEvents = new();
    private readonly HashSet<string> _resumeGrants = new(); // 運転再開の許可が出た列番（_lock の中で触る）

    /// <summary>声で報告し、運転再開の許可を待つか（声の部品があるときだけ、声の側が起動時に入れる）。</summary>
    public bool VoiceGate { get; set; }

    public bool TryTakeVoiceEvent(out CrossingVoiceEvent e) => _voiceEvents.TryDequeue(out e!);

    /// <summary>運転再開を許す（司令の「運転を再開してください」）。復帰を確かめ終えていれば、次の周期で動き出す。</summary>
    public void GrantResume(string train)
    {
        lock (_lock) _resumeGrants.Add(train);
    }

    /// <summary>その列車が、復帰を確かめ終えて運転再開の許可を待っているか。</summary>
    public bool WaitingResume(string train)
    {
        lock (_lock) return _trains.Values.Any(t => t.Number == train && t.CrossingHold != null && t.CrossingReadySent);
    }

    /// <summary>
    /// その列車が踏切の特発で止まっていて、特発はもう復帰している（復帰を確かめている最中か、確かめ終えて許可を待っている）。
    /// 確かめている最中に出た運転再開の許可も、取っておいて確かめ終えたら動き出す（本番 2026-12-10: 復帰の 1 秒後の「運転再開」が捨てられ、列車が動かなかった）。
    /// </summary>
    public bool CrossingCleared(string train)
    {
        lock (_lock) return _trains.Values.Any(t => t.Number == train && t.CrossingHold is { } c && !_activeCrossings.ContainsKey(c));
    }

    /// <summary>その列車が、まだ動作している踏切の特発で止まっている（運転再開はまだできない）。</summary>
    public bool CrossingActive(string train)
    {
        lock (_lock) return _trains.Values.Any(t => t.Number == train && t.CrossingHold is { } c && _activeCrossings.ContainsKey(c));
    }

    private const double VoiceHoldDecel = 1.25; // m/s²（司令員の「その場で待機」で走っていたときの非常停車。約 4.5km/h/s）

    /// <summary>
    /// 司令員の「その場で待機」（ユーザーが決めた。2026-12-11）。走っていれば非常停車し、駅に停車中・防護無線の受報などで止まっていればその場で、
    /// 運転再開の指示（<see cref="ReleaseVoiceHold"/>）まで止まる。列車がいなければ false。
    /// </summary>
    public bool HoldByVoice(string train)
    {
        lock (_lock)
        {
            var t = _trains.Values.FirstOrDefault(x => x.Number == train);
            if (t == null) return false;
            if (!t.VoiceHold) _log.Note($"にぎやかし: {train} は司令員の指示で{(t.Speed > 0 ? "非常停車し、" : "")}その場で待機します（運転再開の指示まで）");
            t.VoiceHold = true;
            return true;
        }
    }

    /// <summary>「その場で待機」を解く（司令員の「運転再開」）。待機していなかったら false。</summary>
    public bool ReleaseVoiceHold(string train)
    {
        lock (_lock)
        {
            var t = _trains.Values.FirstOrDefault(x => x.Number == train && x.VoiceHold);
            if (t == null) return false;
            t.VoiceHold = false;
            _log.Note($"にぎやかし: {train} は司令員の運転再開の指示で、その場での待機をやめます");
            return true;
        }
    }

    /// <summary>司令員の「その場で待機」で止まっている（止まろうとしている）。</summary>
    public bool VoiceHeld(string train)
    {
        lock (_lock) return _trains.Values.Any(t => t.Number == train && t.VoiceHold);
    }

    /// <summary>ほかの列車の防護無線を受けて止まっている（止まろうとしている）。</summary>
    public bool ReceivingProtection(string train)
    {
        lock (_lock) return _trains.Values.Any(t => t.Number == train && (t.ReceivedRanges.Count > 0 || t.BrakingForProtection));
    }

    /// <summary>止まっている踏切の特発の理由（Reasons.json の文）。踏切で止まっていない・特発が終わっていれば null。</summary>
    public string? CrossingReason(string train)
    {
        lock (_lock)
            return _trains.Values.FirstOrDefault(t => t.Number == train && t.CrossingHold != null) is { CrossingHold: { } c } && _activeCrossings.TryGetValue(c, out var i) ? i.Reason : null;
    }

    /// <summary>走っている自動運転列車の列番。</summary>
    public List<string> RunningNumbers()
    {
        lock (_lock) return _trains.Values.Select(t => t.Number).ToList();
    }

    /// <summary>列車無線で言う位置のもと。列車がいない・位置が分からなければ null。</summary>
    public VoiceWhere? WhereForVoice(string train)
    {
        lock (_lock)
        {
            var t = _trains.Values.FirstOrDefault(x => x.Number == train);
            if (t == null || t.Info.Zones.Count == 0) return null;
            var down = t.Dir == Dir.Down;
            var front = down ? t.Info.Zones.Max() : t.Info.Zones.Min();
            string? next = null;
            var from = t.Dwelling ? t.DwellIndex + 1 : t.PlanIndex;
            for (var i = Math.Max(0, from); i < t.Plan.Count; i++)
                if (t.Plan[i].Stops)
                {
                    next = t.Plan[i].StationId;
                    break;
                }
            return new VoiceWhere(front, down, t.Speed <= 0, next, t.CrossingHold);
        }
    }

    /// <summary>司令員の「防護無線の発報」: その列車の先頭を中心に発報する。</summary>
    public bool StartProtectionByRadio(string train)
    {
        if (WhereForVoice(train) is not { } w) return false;
        return _protectionRadio.StartAuto(train, w.Zone, w.Crossing ?? "");
    }

    /// <summary>司令員の「防護無線の解除」: その列車の発報を止める。</summary>
    public bool StopProtectionByRadio(string train) => _protectionRadio.StopAuto(train, "司令員（列車無線）");

    /// <summary>その列車が防護無線を出しているか。</summary>
    public bool IsProtecting(string train) => _protectionRadio.AutoTransmissions().Any(a => a.Train == train);
}
