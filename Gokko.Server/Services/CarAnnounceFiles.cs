using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Gokko.Common;

namespace Gokko.Server.Services;

/// <summary>
/// 車内放送（試作）: 自動ツーマンのときに、出口の向き・足元の注意・駅名（終点はお忘れ物・お礼・終点）を流すための部品。
///
/// ・Data/Announce/ にだけ置き、git には上げない（開く側の表と同じ扱い）
/// ・Data/Announce/Timing.csv: いつ流すかの表（駅,上下,放送,種別,流れる場所,基準の駅,基準からの距離m,自動放送の長さ,基準の信号機）。
///   クライアントは「発車後（次は）」の行だけ使う
/// ・Data/Announce/*.wav: 声の部品（exit_left・ashimoto・sta_komano など。名前は英小文字・数字・_ だけ）
/// ・クライアントは乗務の初めに1回だけ表を読み、部品は使うときに読む
/// </summary>
public sealed partial class CarAnnounceFiles
{
    public const string FolderName = "Announce";
    public const string TimingFileName = "Timing.csv";

    private readonly string _dir;
    private readonly ILogger<CarAnnounceFiles>? _log;
    private List<CarAnnounceTiming>? _timing;

    public CarAnnounceFiles(string dataDir, ILogger<CarAnnounceFiles>? log = null)
    {
        _dir = Path.Combine(dataDir, FolderName);
        _log = log;
    }

    /// <summary>「発車後（次は）」の行。表がなければ空。読み直しは再起動で。</summary>
    public IReadOnlyList<CarAnnounceTiming> Timing => _timing ??= LoadTiming();

    /// <summary>声の部品のファイル。名前がおかしい・ないときは null。</summary>
    public string? VoicePath(string name)
    {
        if (!VoiceName().IsMatch(name)) return null;
        var path = Path.Combine(_dir, name + ".wav");
        return File.Exists(path) ? path : null;
    }

    private List<CarAnnounceTiming> LoadTiming()
    {
        var path = Path.Combine(_dir, TimingFileName);
        var rows = new List<CarAnnounceTiming>();
        if (!File.Exists(path)) return rows;
        foreach (var line in File.ReadAllLines(path, Encoding.UTF8).Skip(1))
        {
            var c = line.Split(',');
            if (c.Length < 8 || !c[2].StartsWith("発車後")) continue;
            if (!double.TryParse(c[6], NumberStyles.Float, CultureInfo.InvariantCulture, out var dist)) continue;
            if (!double.TryParse(c[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var len)) continue;
            rows.Add(new CarAnnounceTiming { Station = c[0], Up = c[1] == "上り", Type = c[3], Base = c[5], Distance = dist, Length = len });
        }
        _log?.LogInformation("車内放送の表 {Count} 行", rows.Count);
        return rows;
    }

    [GeneratedRegex("^[a-z0-9_]{1,40}$")]
    private static partial Regex VoiceName();
}
