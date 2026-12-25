using System.Globalization;
using System.Text.Json;

namespace Gokko.Server.Services;

/// <summary>
/// 都道府県の代表地点の、今日（日本時間）の1時間ごとの気温。Open-Meteo（https://open-meteo.com/ 、データは CC BY 4.0）から47地点をまとめて取る。
/// 気温を出す画面には Open-Meteo へのリンクを付ける（利用条件）。無料の枠は非営利で1日1万回まで。
/// 使うとき（都道府県を選んでいる・気候設定の欄を開いている）だけ、1時間に1回取る。取れなければ前の値のまま（1日まで）。
/// </summary>
public sealed class PrefectureTemps(ILogger<PrefectureTemps> log, HttpMessageHandler? handler = null, TimeProvider? time = null)
{
    /// <summary>都道府県と、代表地点（都道府県庁のある市。東京は東京）の名前・緯度・経度。</summary>
    public sealed record Place(string Name, string City, double Lat, double Lon);

    public static readonly IReadOnlyList<Place> Places =
    [
        new("北海道", "札幌", 43.06, 141.33), new("青森県", "青森", 40.82, 140.77), new("岩手県", "盛岡", 39.7, 141.16),
        new("宮城県", "仙台", 38.26, 140.9), new("秋田県", "秋田", 39.72, 140.1), new("山形県", "山形", 38.26, 140.34),
        new("福島県", "福島", 37.76, 140.47), new("茨城県", "水戸", 36.38, 140.47), new("栃木県", "宇都宮", 36.55, 139.87),
        new("群馬県", "前橋", 36.41, 139.06), new("埼玉県", "さいたま", 35.88, 139.59), new("千葉県", "千葉", 35.6, 140.1),
        new("東京都", "東京", 35.69, 139.75), new("神奈川県", "横浜", 35.44, 139.65), new("新潟県", "新潟", 37.89, 139.02),
        new("富山県", "富山", 36.71, 137.2), new("石川県", "金沢", 36.59, 136.63), new("福井県", "福井", 36.05, 136.22),
        new("山梨県", "甲府", 35.67, 138.55), new("長野県", "長野", 36.66, 138.19), new("岐阜県", "岐阜", 35.4, 136.76),
        new("静岡県", "静岡", 34.98, 138.4), new("愛知県", "名古屋", 35.17, 136.97), new("三重県", "津", 34.73, 136.52),
        new("滋賀県", "大津", 34.99, 135.91), new("京都府", "京都", 35.01, 135.73), new("大阪府", "大阪", 34.68, 135.52),
        new("兵庫県", "神戸", 34.7, 135.21), new("奈良県", "奈良", 34.67, 135.84), new("和歌山県", "和歌山", 34.23, 135.16),
        new("鳥取県", "鳥取", 35.49, 134.24), new("島根県", "松江", 35.46, 133.06), new("岡山県", "岡山", 34.69, 133.93),
        new("広島県", "広島", 34.4, 132.46), new("山口県", "山口", 34.16, 131.46), new("徳島県", "徳島", 34.07, 134.57),
        new("香川県", "高松", 34.32, 134.05), new("愛媛県", "松山", 33.84, 132.78), new("高知県", "高知", 33.57, 133.55),
        new("福岡県", "福岡", 33.58, 130.38), new("佐賀県", "佐賀", 33.27, 130.31), new("長崎県", "長崎", 32.73, 129.87),
        new("熊本県", "熊本", 32.81, 130.71), new("大分県", "大分", 33.23, 131.62), new("宮崎県", "宮崎", 31.94, 131.41),
        new("鹿児島県", "鹿児島", 31.55, 130.55), new("沖縄県", "那覇", 26.21, 127.69),
    ];

    /// <summary>取り直す間隔と、失敗したあとに次に試すまでの間隔。</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1), Retry = TimeSpan.FromMinutes(1);
    /// <summary>取り直せないときに、前の値を使い続ける長さ。</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromHours(24);

    private readonly HttpClient _http = new(handler ?? new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 1 << 20 };
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>都道府県ごとの、取れた時刻と1時間ごとの気温。取り直すたびに辞書ごと替える。</summary>
    private volatile IReadOnlyDictionary<string, (DateTimeOffset Got, double[] Hours)> _temps = new Dictionary<string, (DateTimeOffset, double[])>();
    // 次の3つは _gate の中で読み書きする
    private DateTimeOffset _tried = DateTimeOffset.MinValue, _got = DateTimeOffset.MinValue;
    private DateTime _day; // 前に取れた日（日本時間）

    /// <summary>古くなっていれば取り直す。失敗しても例外は出さない。</summary>
    public async Task RefreshAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var now = _time.GetUtcNow();
            var today = now.ToOffset(TimeSpan.FromHours(9)).Date;
            if (now - _tried < Retry || _day == today && now - _got < Interval) return;
            _tried = now;
            try
            {
                var next = new Dictionary<string, (DateTimeOffset, double[])>(_temps); // 値の欠けた地点は、前の値を残す
                foreach (var (name, hours) in Parse(await _http.GetStringAsync(Url()))) next[name] = (now, hours);
                _temps = next;
                (_day, _got) = (today, now);
            }
            catch (Exception ex) { log.LogWarning("都道府県の気温を取得できませんでした: {Message}", ex.Message); }
        }
        finally { _gate.Release(); }
    }

    /// <summary>その時刻の気温。1時間ごとの値の間は直線でつなぐ（23時台は、その日の0時の値へ）。取れていない・古すぎるなら null。</summary>
    public double? At(string prefecture, TimeSpan timeOfDay)
    {
        if (!_temps.TryGetValue(prefecture, out var v) || _time.GetUtcNow() - v.Got > Keep) return null;
        var h = v.Hours;
        var t = (timeOfDay.TotalHours % 24 + 24) % 24;
        var i = (int)t % 24;
        return h[i] + (h[(i + 1) % 24] - h[i]) * (t - Math.Floor(t));
    }

    private static string Url()
    {
        string List(Func<Place, double> of) => string.Join(",", Places.Select(p => of(p).ToString(CultureInfo.InvariantCulture)));
        return $"https://api.open-meteo.com/v1/forecast?latitude={List(p => p.Lat)}&longitude={List(p => p.Lon)}&hourly=temperature_2m&timezone=Asia%2FTokyo&forecast_days=1";
    }

    /// <summary>答えを読む。地点の数が合わなければ例外。24時間分そろっていない・おかしい値のある地点は入れない。</summary>
    public static IReadOnlyDictionary<string, double[]> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() != Places.Count) throw new FormatException("地点の数が合いません");
        var result = new Dictionary<string, double[]>();
        foreach (var (place, e) in Places.Zip(doc.RootElement.EnumerateArray()))
        {
            var values = e.GetProperty("hourly").GetProperty("temperature_2m").EnumerateArray()
                .Where(v => v.ValueKind == JsonValueKind.Number).Select(v => v.GetDouble()).Where(v => v is > -60 and < 60).ToArray();
            if (values.Length == 24) result[place.Name] = values;
        }
        return result.Count > 0 ? result : throw new FormatException("気温が入っていません");
    }
}
