using System.Globalization;

namespace Gokko.Server.Services;

/// <summary>
/// ダイヤの時刻の読み書き。ダイヤは 0時を過ぎた時刻を「24:15:00」のように書き、運転日は 4時で切り替わる（4時前は前の日の続き）。
/// 進路の本体（RouteEngine）・自動運転列車（AiTrains）・接続（ConnectionTable）はここを使う。
/// （ほかにも同じ読み方をしている所がある: DiaNotes.cs・DutyDiagram.cs・EventStops.cs・TempStopRetime.cs）
/// </summary>
internal static class DiaTime
{
    /// <summary>1日の秒数。</summary>
    public const double Day = 86400;

    /// <summary>運転日の切り替わり（4時）。これより前の時刻は、前の日の 24時以降として数える。</summary>
    public const double DayStart = 4 * 3600;

    /// <summary>"HH:mm:ss"・"HH:mm"（24時以降も可）→ 秒。秒の欄が読めなければ 0 秒。時・分が読めなければ null。</summary>
    public static double? Sec(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var p = text.Split(':');
        if (p.Length < 2 || !int.TryParse(p[0], out var hh) || !int.TryParse(p[1], out var mm)) return null;
        var ss = p.Length > 2 && int.TryParse(p[2], out var x) ? x : 0;
        return hh * 3600 + mm * 60 + ss;
    }

    /// <summary>運転日の秒（4時前は翌日。24時以降として数える）。</summary>
    public static double DaySec(double sec) => sec < DayStart ? sec + Day : sec;

    /// <summary>ダイヤの時刻の文字 → 運転日の秒（4時前は翌日）。読めなければ null。</summary>
    public static double? DaySec(string? text) => Sec(text) is { } v ? DaySec(v) : null;

    /// <summary>秒 → "HH:mm:ss"（24時以降は 0時からの時刻で書く）。</summary>
    public static string Format(double sec)
    {
        var t = (int)Math.Round(sec);
        return $"{t / 3600 % 24:00}:{t / 60 % 60:00}:{t % 60:00}";
    }

    /// <summary>時刻の差（秒）を ±12時間に収める（0時・4時をまたぐ時刻も、すぐ先・すぐ前の時刻として数える）。</summary>
    public static double Wrap(double d)
    {
        while (d > Day / 2) d -= Day;
        while (d < -Day / 2) d += Day;
        return d;
    }

    /// <summary>時刻の差を ±12時間に収める（0時をまたぐ: 23:46 から見た 00:30 発は 44分後。終夜運転の列車など）。</summary>
    public static TimeSpan Wrap(TimeSpan d)
    {
        while (d > TimeSpan.FromHours(12)) d -= TimeSpan.FromDays(1);
        while (d < TimeSpan.FromHours(-12)) d += TimeSpan.FromDays(1);
        return d;
    }

    /// <summary>a が b と同じか後の時刻か（日をまたぐ所は、12時間以内の差で見る）。</summary>
    public static bool IsLater(TimeSpan a, TimeSpan b)
    {
        var d = (a - b).TotalHours;
        if (d > 12) d -= 24;
        if (d < -12) d += 24;
        return d >= 0;
    }

    /// <summary>
    /// ダイヤの時刻の文字（"HH:mm:ss"・"HH:mm"）を、0時〜24時の時刻にする（厳しい読み方: 分・秒は2けた、時は47まで）。
    /// 0時を過ぎた時刻は、ダイヤでは "24:01:30" のように書くので、24時台以上は24時間を引く（ロープレ時刻 <see cref="GameClock.Now"/> と同じ範囲。
    /// 前後の比べは <see cref="Wrap(TimeSpan)"/>・<see cref="IsLater"/> で見る）。
    /// 前は TimeSpan の hh で読んでいて、24時台が読めず、0時を過ぎた時刻がすべて「時刻なし」になっていた（発車時刻を待たない・始発が24時台の列車を出さない）
    /// </summary>
    public static TimeSpan? TimeOfDay(string? hms)
    {
        if (hms == null) return null;
        var p = hms.Split(':');
        if (p.Length is < 2 or > 3) return null;
        var ns = NumberStyles.None;
        var inv = CultureInfo.InvariantCulture;
        if (!int.TryParse(p[0], ns, inv, out var h) || !int.TryParse(p[1], ns, inv, out var m) || p[1].Length != 2) return null;
        var s = 0;
        if (p.Length == 3 && (!int.TryParse(p[2], ns, inv, out s) || p[2].Length != 2)) return null;
        if (p[0].Length is < 1 or > 2 || h > 47 || m > 59 || s > 59) return null;
        return new TimeSpan(h % 24, m, s);
    }
}
