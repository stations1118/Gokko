using System.Security.Cryptography;
using System.Text;

namespace Gokko.Common;

/// <summary>
/// 所定ダイヤ（Timetable.json）のバージョン（内容のハッシュ）。OuDiaSecond に書き出したファイルと、サーバーの所定ダイヤが同じものかどうかの判定に使う。
/// 改行・空白・BOM の違いはハッシュに影響しない（git の改行の設定で変わるため）。
/// </summary>
public static class TimetableHash
{
    public static string Of(string json)
    {
        var sb = new StringBuilder(json.Length);
        foreach (var c in json)
            if (!char.IsWhiteSpace(c) && c != '\uFEFF') sb.Append(c);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..12].ToLowerInvariant();
    }
}
