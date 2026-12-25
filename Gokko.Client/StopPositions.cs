using System.Globalization;
using System.Net;

namespace Gokko.Client;

/// <summary>
/// 外部入出力2 で届いた、自列車の位置。Kilometer は線路の上の位置（m。上りで増え、下りで減る。myTrainData の KilometerPost）、
/// Traveled は同じデータに入っていた走った距離（m）、ReceivedMs は届いた時刻（Environment.TickCount64）。
/// </summary>
public sealed record GamePosition(double Kilometer, double Traveled, long ReceivedMs);

/// <summary>
/// 停止位置の表（サーバーにだけ置く。ログインした乗務員だけが GET /api/line/ から読める）。
/// 列は dir（up・down）・station・track（番線のない駅は空）・offset（6両停目から手前への距離の区分。StopTarget の Markers と同じ）・pos（線路の上の位置 m）。
/// </summary>
public sealed class StopPositionTable
{
    public const string FileName = "st6p2.csv";

    private readonly Dictionary<(string Dir, string Station, string Track), Dictionary<int, double>> _rows = new();

    public int Count => _rows.Values.Sum(r => r.Count);

    /// <summary>CSV を読む。読めない行は飛ばし、1行も読めなければ null。</summary>
    public static StopPositionTable? Parse(string csv)
    {
        var table = new StopPositionTable();
        foreach (var line in csv.TrimStart('\uFEFF').Split('\n'))
        {
            var c = line.Trim().Split(',');
            if (c.Length < 5 || c[0].Trim() is not ("up" or "down") || c[1].Trim().Length == 0) continue;
            if (!int.TryParse(c[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var offset)) continue;
            if (!double.TryParse(c[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var pos) || !double.IsFinite(pos)) continue;
            var key = (c[0].Trim(), c[1].Trim(), c[2].Trim());
            if (!table._rows.TryGetValue(key, out var row)) table._rows[key] = row = new();
            row[offset] = pos;
        }
        return table._rows.Count > 0 ? table : null;
    }

    /// <summary>停止位置（m）。番線の行がなければ番線のない行を見る。その offset の行がなければ null（ほかの行から計算しない）。</summary>
    public double? Find(string dir, string station, string track, double offset)
    {
        if (!(track.Length > 0 && _rows.TryGetValue((dir, station, track), out var row)) && !_rows.TryGetValue((dir, station, ""), out row)) return null;
        var n = (int)Math.Round(offset);
        return Math.Abs(offset - n) < 0.01 && row.TryGetValue(n, out var pos) ? pos : null;
    }

    /// <summary>表を読む。Missing は、サーバーに表がない（404）。</summary>
    public static async Task<(StopPositionTable? Table, bool Missing)> LoadAsync(HttpClient http, string server, string token)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, server.TrimEnd('/') + "/api/line/" + FileName);
            req.Headers.Add("X-Crew-Token", token);
            using var res = await http.SendAsync(req);
            return res.IsSuccessStatusCode ? (Parse(await res.Content.ReadAsStringAsync()), false) : (null, res.StatusCode == HttpStatusCode.NotFound);
        }
        catch (Exception)
        {
            return (null, false); // つながらない・時間切れ・合い札に使えない文字など。あとで取り直す
        }
    }
}

/// <summary>
/// 自列車の位置と停止位置の表から出す、停目までの残り（m。手前がプラス）。自動車掌が使う。
/// どの駅・番線の停目かは <see cref="StopDistance"/> の結果で決める。出せないときは null を返し、呼ぶ側は信号機から出した残りを使う。
/// ・位置はデータが届いた時点のものなので、そのあと走った距離の分を進める（ゲームが列車を停目へ動かしたときも、走った距離が同じだけ動く）
/// ・信号機から出した残りと大きく食い違えば使わない（位置の基準が違う線、駅・番線の取り違え）
/// ・止まっている間に一度この残りを使ったら、走り出すまで使い続ける（位置が途切れても信号機の方式へ戻さず、ドアの判定が往復しないようにする）
/// </summary>
public sealed class StopPositionMeter
{
    /// <summary>信号機から出した残り（確定）・ゲームの距離から出した残り（おおまか）との食い違いを許す幅（m）。</summary>
    public const double ConfirmedWithin = 5, RoughWithin = 30;

    /// <summary>位置のデータがこれより古ければ使わない（ms）。</summary>
    public const int MaxAgeMs = 3000;

    /// <summary>走った距離がこれだけ（m）進んでも位置が変わらなければ、更新が止まったとみなす。</summary>
    private const double FrozenMeters = 5;

    /// <summary>これより速ければ走り出したとみなす（km/h。<see cref="AutoConductor"/> が次の駅へ移る速度と同じ）。</summary>
    private const double MovingSpeed = 1;

    public StopPositionTable? Table { get; set; }

    private GamePosition? _changed; // 位置が最後に変わったときのデータ
    private (string Key, string Track, int Cars, double At)? _held; // 止まってから使っている停目（At は停目の位置を走った距離で）

    public void Reset()
    {
        _changed = null;
        _held = null;
    }

    /// <summary>今の残り。offset はその両数で止まる停目（<see cref="StopDistance.MarkerOffset"/>）、traveled は今の走った距離。毎周期呼ぶ。</summary>
    public double? Update(StopDistanceResult stop, double? offset, int cars, double traveled, double speed, GamePosition? position, long now)
    {
        var frozen = Frozen(position);
        if (speed > MovingSpeed || _held is { } h && (h.Key != stop.Key || h.Track != stop.Track || h.Cars != cars)) _held = null;
        if (stop.Kind == StopDistanceKind.None) return null;

        double? remaining = null;
        if (!frozen && position is { Kilometer: >= 0 } p && now - p.ReceivedMs <= MaxAgeMs && offset is { } o
            && Table?.Find(stop.Dir, stop.Station, stop.Track, o) is { } target)
            remaining = (stop.Dir == "up" ? target - p.Kilometer : p.Kilometer - target) - (traveled - p.Traveled);

        if (_held is { } held)
        {
            // 位置が途切れた・急に飛んだときは、走った距離で数え続ける
            var counted = held.At - traveled;
            if (remaining is not { } r || Math.Abs(r - counted) > ConfirmedWithin) return counted;
            _held = held with { At = traveled + r };
            return r;
        }
        if (remaining is not { } value || Math.Abs(value - stop.Remaining) > (stop.Kind == StopDistanceKind.Confirmed ? ConfirmedWithin : RoughWithin)) return null;
        if (speed <= MovingSpeed) _held = (stop.Key, stop.Track, cars, traveled + value);
        return value;
    }

    private bool Frozen(GamePosition? p)
    {
        if (p == null) return false;
        if (_changed == null || p.Kilometer != _changed.Kilometer || p.Traveled < _changed.Traveled - FrozenMeters)
        {
            _changed = p;
            return false;
        }
        return Math.Abs(p.Traveled - _changed.Traveled) > FrozenMeters;
    }
}
