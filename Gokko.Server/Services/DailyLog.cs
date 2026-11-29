using System.Globalization;
using System.Text;

namespace Gokko.Server.Services;

/// <summary>
/// 日ごとの記録ファイル（logs/{名前}-yyyyMMdd.log）へ書き足す。進路・在線・自動運転の状態・負荷の記録で同じことを別々に書いていたのをまとめたもの。
/// ・日付（サーバーの時刻）が変わったら、新しい日のファイルに書く。そのとき古い記録を消す（<see cref="Cleanup"/>）
/// ・1日のファイルが上限を超えたら、そのことを1行書いて、その日はもう書かない
/// ・書けなくても例外は出さない（記録が書けないことで、進路の判断や配信を止めない）
/// </summary>
public sealed class DailyLog(string name, long maxBytesPerDay, string? header = null)
{
    /// <summary>記録ファイルを残す日数。これより古いものは、日付が変わったときに消す。</summary>
    public const int KeepDays = 30;

    /// <summary>
    /// logs 全体の大きさの上限。超えたら、日付の古い記録から消す（今日の分は消さない）。
    /// 1日の上限を全部足すと 200MB/日になるので、何かが暴れても 30日で 6GB までたまらないように。
    /// </summary>
    public const long MaxTotalBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>記録のフォルダ（exe と同じ場所の logs）。</summary>
    public static string Dir => Path.Combine(AppContext.BaseDirectory, "logs");

    private static readonly object CleanupGate = new();

    private readonly object _gate = new();
    private string _day = "";
    private string _path = "";
    private long _bytes;
    private bool _full;

    /// <summary>上限（MB）。上限を超えたときの1行に書く。</summary>
    public long MaxMb => maxBytesPerDay / 1024 / 1024;

    /// <summary>
    /// text を書き足す（行の終わりの改行まで入れて渡す）。at はその記録の時刻（日付をまたいだかを見る）。
    /// 上限を超えていたら、text の代わりに fullNotice() を1回だけ書く。
    /// </summary>
    public void Append(DateTime at, string text, Func<string> fullNotice)
    {
        lock (_gate)
        {
            try
            {
                var day = at.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (day != _day)
                {
                    var dir = Dir;
                    Directory.CreateDirectory(dir);
                    _path = Path.Combine(dir, $"{name}-{day}.log");
                    _day = day;
                    _bytes = File.Exists(_path) ? new FileInfo(_path).Length : 0;
                    _full = false;
                    Cleanup(dir, at.ToLocalTime().Date);
                    if (_bytes == 0 && header != null) Write(header);
                }

                if (_full) return;
                if (_bytes > maxBytesPerDay)
                {
                    _full = true;
                    text = fullNotice();
                }

                Write(text);
            }
            catch
            {
                // 書けなくても、呼んだ側の処理は続ける
            }
        }
    }

    private void Write(string text)
    {
        File.AppendAllText(_path, text);
        _bytes += Encoding.UTF8.GetByteCount(text);
    }

    /// <summary>
    /// 古い記録を消す（消せなくても続ける）。logs の「名前-yyyyMMdd.log」のすべて（今は書いていない名前の記録も）が対象。
    /// ・<see cref="KeepDays"/> 日より古いものを消す
    /// ・残りが <see cref="MaxTotalBytes"/> を超えていたら、日付の古いものから消す。今日の分は消さない
    /// 日付が変わったとき（記録の種類ごとに）と、サーバーを起動したときに呼ぶ。
    /// </summary>
    public static void Cleanup(string dir, DateTime today)
    {
        lock (CleanupGate)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                var files = new List<(string Path, DateTime Day, long Bytes)>();
                foreach (var file in Directory.GetFiles(dir, "*-????????.log"))
                {
                    var stem = Path.GetFileNameWithoutExtension(file);
                    if (stem.Length < 10 || stem[^9] != '-') continue;
                    if (!DateTime.TryParseExact(stem[^8..], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) continue;
                    if ((today - d).TotalDays > KeepDays) { TryDelete(file); continue; }
                    try { files.Add((file, d, new FileInfo(file).Length)); }
                    catch { /* 大きさが分からないものは数えない */ }
                }

                var total = files.Sum(f => f.Bytes);
                foreach (var f in files.Where(f => f.Day < today).OrderBy(f => f.Day).ThenBy(f => f.Path, StringComparer.Ordinal))
                {
                    if (total <= MaxTotalBytes) break;
                    if (TryDelete(f.Path)) total -= f.Bytes;
                }
            }
            catch
            {
                // 消せなくても記録は続ける
            }
        }
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; }
        catch { return false; }
    }
}
