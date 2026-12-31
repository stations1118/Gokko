using Gokko.Common;

namespace Gokko.Client;

/// <summary>速度規制の表示の文（画面の部品に依存しない）。</summary>
public static class SpeedRestrictionText
{
    /// <summary>現在地の行に足す文。範囲内の一番低いものを先に、次の1件まで。</summary>
    public static string Line(IReadOnlyList<SpeedRestrictionView>? list) =>
        list == null ? "" : string.Concat(Order(list).Take(2).Select(r =>
            r.Lifted ? $"　◆速度規制 解除 {r.Label}"
            : r.Inside ? $"　◆速度規制 {r.Kmh}km/h {r.Label}"
            : $"　◆この先 速度規制 {r.Kmh}km/h {r.Label}"));

    /// <summary>ツールチップに足す理由。</summary>
    public static string Reasons(IReadOnlyList<SpeedRestrictionView>? list) =>
        list == null ? "" : string.Concat(Order(list).Where(r => !r.Lifted).Select(r => $"\n{r.Label} {r.Kmh}km/h: {r.Reason}"));

    public static bool Inside(IReadOnlyList<SpeedRestrictionView>? list) => list?.Any(r => r.Inside && !r.Lifted) == true;

    public static string Message(SpeedRestrictionView r) =>
        r.Lifted ? $"速度規制 解除: {r.Label}" : $"速度規制: {r.Label} {r.Kmh}km/h以下（{r.Reason}）";

    // 範囲内 → この先 → 解除 の順。それぞれ速度の低い順
    private static IEnumerable<SpeedRestrictionView> Order(IReadOnlyList<SpeedRestrictionView> list) =>
        list.OrderBy(r => r.Lifted ? 2 : r.Inside ? 0 : 1).ThenBy(r => r.Kmh);
}

/// <summary>新しく届いた速度規制・解除を、1回だけ知らせるために覚えておく。</summary>
public sealed class SpeedRestrictionNotifier
{
    private readonly HashSet<(long Id, bool Lifted)> _seen = [];
    private string _train = "";

    /// <summary>まだ知らせていないものの文。なければ null。列番が変わったら（折り返しなど）知らせ直す。</summary>
    public string? Update(string train, IReadOnlyList<SpeedRestrictionView>? list)
    {
        if (train != _train) (_train, _) = (train, _seen.RemoveWhere(x => !x.Lifted));
        if (list == null) return null;
        var fresh = list.Where(r => _seen.Add((r.Id, r.Lifted))).Select(SpeedRestrictionText.Message).ToList();
        return fresh.Count == 0 ? null : string.Join("　", fresh);
    }

    public void Clear() => _seen.Clear();
}
