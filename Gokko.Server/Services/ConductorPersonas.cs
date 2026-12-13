namespace Gokko.Server.Services;

/// <summary>
/// 自動ツーマンの車掌の性格（Basic・Slow・Fast）を、行路ごとに固定して割り当てる。
/// 行路表にない列車は運行番号ごと、それもなければ列番ごとに固定する。
/// ロープレ時刻を設定し直すたびに（GameClock.Generation が変わったら）、全部決め直す。
/// </summary>
public sealed class ConductorPersonas
{
    private static readonly string[] Names = ["Basic", "Slow", "Fast"];

    private readonly GameClock _clock;
    private readonly DutyRosters _duties;
    private readonly RailData _rail;
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _byKey = new(); // 結び付け先（"行路:…" など）→ 性格
    private int _generation = -1;

    public ConductorPersonas(GameClock clock, DutyRosters duties, RailData rail)
    {
        _clock = clock;
        _duties = duties;
        _rail = rail;
    }

    /// <summary>その列番の列車の自動車掌の性格（"Basic"・"Slow"・"Fast"）。列番がなければ null。</summary>
    public string? Of(string? train)
    {
        var number = RailData.NormalizeTrain(train);
        if (number.Length == 0) return null;
        var key = KeyOf(number);
        lock (_lock)
        {
            var generation = _clock.Generation;
            if (generation != _generation)
            {
                _generation = generation;
                _byKey.Clear();
            }
            if (!_byKey.TryGetValue(key, out var persona))
                _byKey[key] = persona = Names[Random.Shared.Next(Names.Length)];
            return persona;
        }
    }

    /// <summary>結び付け先: 行路 → 運行番号 → 列番の順に、見つかったもの。</summary>
    private string KeyOf(string number)
    {
        if (_duties.Current.DutyOfTrain(number) is { } duty) return "行路:" + duty.Id;
        if (_rail.DiaOf(number) is { } dia && _rail.Turns.UnyoOf(dia) is { Length: > 0 } unyo) return "運行:" + unyo;
        return "列番:" + number;
    }
}
