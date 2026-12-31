using System.Drawing;
using System.Text.Json;

namespace Gokko.Client;

/// <summary>ショートカットのキー（固定電話）の並び。列の左端・段の上端と、名前の欄・キー・ランプの大きさ（画像の画素）。</summary>
internal sealed record PhoneLineKeys(float[] X, float[] Y, float Width, float LabelHeight, float BarTop, float BarHeight, float LedWidth)
{
    public int Count => X.Length * Y.Length;

    /// <summary>i 番目（左上から右へ）のキーの全体（名前の欄とキー）。</summary>
    public RectangleF Key(int i) => new(X[i % X.Length], Y[i / X.Length], Width, BarTop + BarHeight);

    public RectangleF Name(int i) => new(X[i % X.Length], Y[i / X.Length], Width, LabelHeight);

    public RectangleF Led(int i) => new(X[i % X.Length], Y[i / X.Length] + BarTop, LedWidth, BarHeight);
}

/// <summary>電話機1種類（固定電話・携帯電話）の画像の座標表。座標は画像の画素。</summary>
internal sealed class PhoneFace
{
    public SizeF Size { get; init; }

    /// <summary>画像のうち画面に出す範囲。</summary>
    public RectangleF View { get; init; }

    public string Open { get; init; } = "";
    public string Close { get; init; } = "";
    public RectangleF Lcd { get; init; }
    public RectangleF Lamp { get; init; }

    /// <summary>受話器（固定電話）。</summary>
    public RectangleF Handset { get; init; }

    /// <summary>閉じた本体と、背面の小さい液晶（携帯電話）。</summary>
    public RectangleF Body { get; init; }
    public RectangleF Sub { get; init; }

    public RectangleF[] Soft { get; init; } = [];
    public PhoneLineKeys? Lines { get; init; }
    public Dictionary<string, RectangleF> Keys { get; init; } = new();
    public HashSet<string> Round { get; init; } = new();

    /// <summary>無地のキーの上に描く文字と、その色（携帯電話。色がなければ白）。</summary>
    public Dictionary<string, string[]> Labels { get; init; } = new();
    public Dictionary<string, Color> Colors { get; init; } = new();
}

/// <summary>
/// 電話機の画像の座標表（サーバーの wwwroot/extension/phonekeys.json。ブラウザの電話機と同じ表）を読む。
/// 座標はコードに書かず、すべてこの表から取る。
/// </summary>
internal static class PhoneFaces
{
    public const string Resource = "Gokko.Client.Phone.phonekeys.json";

    public static (PhoneFace Desk, PhoneFace Keitai) Load(Stream json)
    {
        using var doc = JsonDocument.Parse(json);
        return (Read(doc.RootElement.GetProperty("desk")), Read(doc.RootElement.GetProperty("keitai")));
    }

    private static float[] Numbers(JsonElement e) => e.EnumerateArray().Select(x => x.GetSingle()).ToArray();

    private static RectangleF Rect(JsonElement e)
    {
        var n = Numbers(e);
        return new RectangleF(n[0], n[1], n[2], n[3]);
    }

    private static PhoneFace Read(JsonElement e)
    {
        RectangleF Optional(string name) => e.TryGetProperty(name, out var v) ? Rect(v) : RectangleF.Empty;
        var size = Numbers(e.GetProperty("size"));
        PhoneLineKeys? lines = null;
        if (e.TryGetProperty("lines", out var l))
        {
            var bar = Numbers(l.GetProperty("bar"));
            lines = new PhoneLineKeys(Numbers(l.GetProperty("x")), Numbers(l.GetProperty("y")), l.GetProperty("w").GetSingle(),
                l.GetProperty("label").GetSingle(), bar[0], bar[1], l.GetProperty("led").GetSingle());
        }

        return new PhoneFace
        {
            Size = new SizeF(size[0], size[1]),
            View = Rect(e.GetProperty("view")),
            Open = e.GetProperty("open").GetString() ?? "",
            Close = e.GetProperty("close").GetString() ?? "",
            Lcd = Rect(e.GetProperty("lcd")),
            Lamp = Rect(e.GetProperty("lamp")),
            Handset = Optional("handset"),
            Body = Optional("body"),
            Sub = Optional("sub"),
            Soft = e.TryGetProperty("soft", out var soft) ? soft.EnumerateArray().Select(Rect).ToArray() : [],
            Lines = lines,
            Keys = e.GetProperty("keys").EnumerateObject().ToDictionary(p => p.Name, p => Rect(p.Value)),
            Round = e.TryGetProperty("round", out var round) ? round.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet() : new(),
            Labels = e.TryGetProperty("labels", out var labels)
                ? labels.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(x => x.GetString() ?? "").ToArray())
                : new(),
            Colors = e.TryGetProperty("colors", out var colors)
                ? colors.EnumerateObject().ToDictionary(p => p.Name, p => ColorTranslator.FromHtml(p.Value.GetString() ?? ""))
                : new()
        };
    }
}
