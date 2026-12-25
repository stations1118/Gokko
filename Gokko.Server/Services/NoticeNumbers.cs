using System.Globalization;
using System.Text.Json;

namespace Gokko.Server.Services;

/// <summary>車両部の通知の号（発行日ごとの通し番号）。Data/NoticeNumbers.json に「発行日 → 出した枚数」を持つ。git には上げない。反映で消さない。</summary>
public sealed class NoticeNumbers(string dataDir)
{
    private readonly string _path = Path.Combine(dataDir, "NoticeNumbers.json");
    private readonly object _lock = new();

    /// <summary>その発行日の次の号。take なら、その号を使ったことにする。日付の書き方が違えば null。</summary>
    public int? Next(string? date, bool take)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
        lock (_lock)
        {
            var counts = File.Exists(_path) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(_path))! : new();
            var no = counts.GetValueOrDefault(date!) + 1;
            if (take)
            {
                counts[date!] = no;
                File.WriteAllText(_path + ".tmp", JsonSerializer.Serialize(counts));
                File.Move(_path + ".tmp", _path, true);
            }
            return no;
        }
    }
}
