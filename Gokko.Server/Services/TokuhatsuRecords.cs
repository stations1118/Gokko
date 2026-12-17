namespace Gokko.Server.Services;

/// <summary>特発動作記録の1件（作動から復帰まで）。ReleasedUtc が null なら作動中。</summary>
public sealed record TokuhatsuRecord(string Crossing, string Reason, string Trigger, DateTime StartedUtc, string? StartedGameTime,
    string? ReleasedBy = null, DateTime? ReleasedUtc = null);

/// <summary>
/// 特発動作記録（いたずらがあったときに、あとから「だれが・どれだけ」を追うための記録）。作動と復帰のたびに、
/// 日ごとのファイル logs/tokuhatsu-yyyyMMdd.log に1行ずつ書き（保存期間は、ほかの記録と同じ。DailyLog）、画面用に直近 300 件を持つ。
/// 社員番号は、この記録（画面とファイル）だけに出す。特発の一覧や配信に使う <see cref="Incident"/> には持たせない。
/// 呼ぶのは <see cref="IncidentManager"/> のロックの中だけ。
/// </summary>
public sealed class TokuhatsuRecords
{
    private const int MaxRecords = 300;

    private readonly List<TokuhatsuRecord> _records = new(); // 古い順
    private readonly DailyLog _file = new("tokuhatsu", 10L * 1024 * 1024);

    public void Started(Incident i, string? crewId)
    {
        var r = new TokuhatsuRecord(i.Crossing, i.Reason, TriggerText(i.Source, crewId), i.StartedUtc, i.StartedGameTime);
        _records.Add(r);
        if (_records.Count > MaxRecords) _records.RemoveAt(0);
        Write(i.StartedUtc, i.StartedGameTime, $"作動 踏切={r.Crossing} 事由={r.Reason} きっかけ={r.Trigger}");
    }

    public void Released(Incident i, string by, string? crewId, DateTime at, string? gameTime)
    {
        var who = ReleasedByText(by, crewId);
        var n = _records.FindLastIndex(r => r.ReleasedUtc == null && r.Crossing == i.Crossing);
        if (n >= 0) _records[n] = _records[n] with { ReleasedBy = who, ReleasedUtc = at };
        Write(at, gameTime, $"復帰 踏切={i.Crossing} 事由={i.Reason} きっかけ={TriggerOf(i, n)} 復帰まで={Duration(at - i.StartedUtc)} 復帰={who}");
    }

    private string TriggerOf(Incident i, int n) => n >= 0 ? _records[n].Trigger : TriggerText(i.Source, null);

    /// <summary>新しい順。</summary>
    public List<TokuhatsuRecord> View() => Enumerable.Reverse(_records).ToList();

    public static string Duration(TimeSpan t)
    {
        var s = Math.Max(0, (int)t.TotalSeconds);
        return s < 60 ? $"{s}秒" : $"{s / 60}分{s % 60}秒";
    }

    /// <summary>source は作動させた画面（"ランダム"・"管理画面"・"司令用管理画面"）。crewId は、手で作動させた人の社員番号（分かるとき）。</summary>
    private static string TriggerText(string source, string? crewId) => source switch
    {
        "ランダム" => "ランダム",
        "管理画面" => "手動（管理画面・管理キー）",
        _ when !string.IsNullOrEmpty(crewId) => $"手動（{source}・社員番号 {crewId}）",
        "司令用管理画面" => "手動（司令用管理画面・合言葉。社員番号なし）",
        _ => $"手動（{source}）"
    };

    /// <summary>by は復帰させた側（画面の名前・"列番 …"・"列番未設定"・"自動復帰"）。</summary>
    private static string ReleasedByText(string by, string? crewId) => by switch
    {
        "自動復帰" => "自動復帰",
        "管理画面" => "管理（管理画面）",
        "司令用管理画面" => string.IsNullOrEmpty(crewId) ? "司令（合言葉。社員番号なし）" : $"司令（社員番号 {crewId}）",
        _ => $"列車（{by}）"
    };

    private void Write(DateTime utc, string? gameTime, string text)
    {
        var local = utc.ToLocalTime();
        text = text.Replace('\r', ' ').Replace('\n', ' '); // 1件1行（事由は自由入力）
        _file.Append(utc, $"{local:yyyy-MM-dd HH:mm:ss} [{gameTime ?? "--:--:--"}] {text}{Environment.NewLine}",
            () => $"{local:yyyy-MM-dd HH:mm:ss} この日の特発動作記録が {_file.MaxMb}MB を超えたので、ここで書くのをやめます{Environment.NewLine}");
    }
}
