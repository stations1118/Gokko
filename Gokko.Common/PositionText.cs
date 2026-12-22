namespace Gokko.Common;

/// <summary>現在地の文字（"藤江〜大道寺"、またがるときは "藤江〜大道寺・大道寺"）。サーバーは、いつも下りの順に並べて送る。</summary>
public static class PositionText
{
    /// <summary>駅を、列車の走る順に並べる。上り（down が false）なら逆にし、下り・向きが分からないときはそのまま。</summary>
    public static string InTravelOrder(string position, bool? down) =>
        down != false ? position : string.Join("・", position.Split('・').Reverse().Select(zone => string.Join("〜", zone.Split('〜').Reverse())));
}
