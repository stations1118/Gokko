namespace Gokko.Server.Services;

/// <summary>
/// 通告の下書き。運転整理の記録（DiaChangeLog）に入った変更を、列車ごとにまとめ、最後の変更から <see cref="Quiet"/>（20秒）
/// 操作がなければ「出せる下書き」にする（あとで司令員の画面のボックスに出し、「送信」「取消」を選ぶ。ボックス・送信・配信はのちの段階）。
/// ・まとめるのは同じ列車の変更だけ。別の列車は、それぞれの変更から数えた別々の期限で、別々の下書きになる
///   （出発順序・走行順は駅・向き／区間ごと、催物用臨停設定は設定ごと）
/// ・期限が来たら、下書きを始めたときの指示と最後の指示を比べ、同じに戻ったもの（2→4→2・抑止をかけて外した など）は消す。
///   何も残らなければ下書きは出さない（試し操作を通告にしない）
/// ・期限は1秒ごとの見回りで見る（待っている下書きの期限を比べるだけ）
/// ・ロープレ時刻の設定でまとめて取り消したときは、下書きも全部捨てる（指示が全部消えるため）
/// 出所（司令員・駅扱い・自動）は明細ごとに持つだけで、絞らない（司令員がいるときに出すかは、のちの段階で決める）。
/// メモリだけで持つ（再起動すると、指示と一緒に消える）。記録（DiaChangeLog）には何も書き足さない。
/// </summary>
public sealed class DiaNoticeDrafts : BackgroundService
{
    /// <summary>最後の変更から、下書きを出すまでの時間（実際の時刻）。</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(20);

    /// <summary>出せる下書きを持っておく上限（送信・取消の口ができるまで、古いものから捨てる）。</summary>
    public const int ReadyLimit = 200;

    /// <summary>ロープレ時刻の設定でまとめて取り消したときの出所の名前（CentralControl.ResetManual）。</summary>
    public const string ResetSourceName = "ロープレ時刻の設定で取消";

    private readonly object _lock = new();
    private readonly Dictionary<string, Draft> _pending = new(StringComparer.Ordinal);
    private readonly List<Ready> _ready = new();
    private long _seq;

    /// <summary>まとめる前の下書き（1つのまとまり。キーは列番など）。</summary>
    private sealed class Draft(string key, string label)
    {
        public readonly string Key = key;
        public readonly string Label = label;
        public DateTime Due;
        public DateTime FirstUtc;
        public readonly List<long> Ops = new();
        // 明細のキー → 始めの値・最後の値・最後の明細
        public readonly Dictionary<(string Kind, string? Train, string? Station, string? Station2), Entry> Entries = new();
    }

    private sealed class Entry
    {
        public string? Start;
        public string? End;
        public string FirstAction = "";
        public required DiaChangeItem Last;
        public readonly HashSet<string> Sources = new(StringComparer.Ordinal);
    }

    /// <summary>出せる下書きの明細（始めの指示 → 最後の指示）。</summary>
    public sealed record ReadyItem(string Kind, string? Train, string? Station, string? Station2, string? Scheduled, string? Before, string? After,
        IReadOnlyList<string> Sources, string Text);

    /// <summary>出せる下書き。Id は下書きの番号（通告番号ではない。通告番号は送信したときに付ける）。Ops は元になった記録の番号。</summary>
    public sealed record Ready(long Id, string Key, string Label, DateTime FirstUtc, DateTime ReadyUtc, IReadOnlyList<long> Ops, IReadOnlyList<ReadyItem> Items);

    /// <summary>下書きを出した（期限が来て、残るものがあった）。DiaNotices が受けて通告にする（D6 で、司令員がいるときは発行するか選ぶ段を挟む）。</summary>
    public event Action<Ready>? Readied;

    /// <summary>DiaChangeLog.Saved を受ける（記録の1件 opId に入った明細）。</summary>
    public void Add(long opId, IReadOnlyList<DiaChangeItem> items) => Add(opId, items, DateTime.UtcNow);

    public void Add(long opId, IReadOnlyList<DiaChangeItem> items, DateTime now)
    {
        lock (_lock)
        {
            foreach (var it in items)
            {
                if (it.Source.Name == ResetSourceName)
                {
                    _pending.Clear();
                    _ready.Clear();
                    continue;
                }

                var (key, label) = GroupOf(it);
                if (!_pending.TryGetValue(key, out var d))
                {
                    d = new Draft(key, label) { FirstUtc = now };
                    _pending[key] = d;
                }
                d.Due = now + Quiet;
                if (!d.Ops.Contains(opId)) d.Ops.Add(opId);

                var ek = (it.Kind, it.Train, it.Station, it.Station2);
                // 催物用臨停設定は、設定ごとに別の明細（足して消したら消える）
                if (it.Kind == "eventStop") ek = (it.Kind, it.After ?? it.Before, it.Station, null);
                if (!d.Entries.TryGetValue(ek, out var e))
                {
                    e = new Entry { Start = it.Before, FirstAction = it.Action, Last = it };
                    d.Entries[ek] = e;
                }
                e.End = it.After;
                e.Last = it;
                e.Sources.Add(it.Source.Label);
            }
        }
    }

    /// <summary>明細のまとまり（キーと、画面に出す名前）。列車ごとの指示は列番、順序は駅・向き、走行順は区間、催物用臨停設定は駅。</summary>
    private static (string Key, string Label) GroupOf(DiaChangeItem it) => it.Kind switch
    {
        "order" => ($"order {it.Station} {it.Train}", Head(it.Text)),
        "section" => ($"section {it.Station} {it.Station2}", Head(it.Text)),
        "eventStop" => ($"eventStop {it.After ?? it.Before}", "催物用臨停設定"),
        _ => ($"train {it.Train}", it.Train ?? "")
    };

    // 記録の1行の文の頭（「大道寺 下り出発順序」など。「: 」より前）
    private static string Head(string text)
    {
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 ? text[..colon] : text;
    }

    /// <summary>期限の来た下書きを出す（1秒ごとの見回り）。出した下書きを返す。</summary>
    public List<Ready> Sweep(DateTime now)
    {
        var done = new List<Ready>();
        lock (_lock)
        {
            foreach (var d in _pending.Values.Where(d => d.Due <= now).ToList())
            {
                _pending.Remove(d.Key);
                var items = new List<ReadyItem>();
                foreach (var e in d.Entries.Values)
                {
                    var it = e.Last;
                    if (it.Kind is "turn" or "eventStop")
                    {
                        // 値を持たない変更: 入れてから取り消した（足してから消した）なら消える
                        if (e.FirstAction == "set" && it.Action == "clear") continue;
                    }
                    else if (e.Start == e.End) continue;
                    items.Add(new ReadyItem(it.Kind, it.Train, it.Station, it.Station2, it.Scheduled, e.Start, e.End, e.Sources.ToList(),
                        it.Kind is "turn" or "eventStop" or "cancel" ? it.Text : NetText(it, e.Start, e.End))); // 運休は記録の文に訳（つながる元の列車）が入る
                }
                if (items.Count == 0) continue;
                var r = new Ready(++_seq, d.Key, d.Label, d.FirstUtc, now, d.Ops.ToList(), items);
                _ready.Add(r);
                done.Add(r);
            }
            if (_ready.Count > ReadyLimit) _ready.RemoveRange(0, _ready.Count - ReadyLimit);
        }

        foreach (var r in done) Readied?.Invoke(r);
        return done;
    }

    // 始めの指示 → 最後の指示の文（記録の1行の文の、前と後だけを差し替えたもの）。列番・駅は最後の明細の文の頭を使う
    private static string NetText(DiaChangeItem last, string? start, string? end)
    {
        var head = Head(last.Text);
        var back = last.Scheduled == null ? "所定に戻す" : $"所定（{last.Scheduled}）に戻す";
        var from = last.Scheduled == null ? "所定" : $"所定 {last.Scheduled}";
        static string Stop(string v) => v switch { "停車" => "臨時停車", "通過" => "臨時通過", _ => v };
        return last.Kind switch
        {
            "hold" => $"{head}: {start ?? "なし"} → {end ?? "解除"}",
            "stop" => $"{head}: {(start != null ? Stop(start) : from)} → {(end != null ? Stop(end) : back)}",
            "order" or "section" => $"{head}: {start ?? "ダイヤどおり"} → {end ?? "ダイヤどおりに戻す"}",
            _ => $"{head}: {start ?? from} → {end ?? back}"
        };
    }

    /// <summary>まとめている下書き（期限までの秒つき）と、出せる下書き。確かめ用の窓口に返す。</summary>
    public object View(DateTime now)
    {
        lock (_lock)
        {
            return new
            {
                quietSeconds = (int)Quiet.TotalSeconds,
                pending = _pending.Values.OrderBy(d => d.Due).Select(d => new
                {
                    key = d.Key, label = d.Label, first = d.FirstUtc, secondsLeft = Math.Max(0, (int)Math.Ceiling((d.Due - now).TotalSeconds)), ops = d.Ops.ToList(),
                    items = d.Entries.Values.Select(e => new { kind = e.Last.Kind, train = e.Last.Train, station = e.Last.Station, before = e.Start, after = e.End, text = e.Last.Text })
                }).ToList(),
                ready = _ready.Select(r => new
                {
                    id = r.Id, key = r.Key, label = r.Label, first = r.FirstUtc, readyAt = r.ReadyUtc, ops = r.Ops,
                    items = r.Items.Select(i => new
                    {
                        kind = i.Kind, train = i.Train, station = i.Station, station2 = i.Station2, scheduled = i.Scheduled,
                        before = i.Before, after = i.After, sources = i.Sources, text = i.Text
                    })
                }).ToList()
            };
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                bool any;
                lock (_lock) any = _pending.Count > 0;
                if (any) Sweep(DateTime.UtcNow);
            }
        }
        catch (OperationCanceledException) { }
    }
}
