using System.Text;

namespace Gokko.Oudia;

/// <summary>
/// .oud2 の入れ子（「名前.」〜「.」と「項目=値」）。項目の並びは読んだ順のまま持つ。
/// </summary>
public sealed class Oud2Node(string name)
{
    public string Name { get; } = name;
    public List<(string Key, string Value)> Props { get; } = new();
    public List<Oud2Node> Children { get; } = new();

    public string? Get(string key)
    {
        foreach (var (k, v) in Props) if (k == key) return v;
        return null;
    }

    public IEnumerable<Oud2Node> All(string name) => Children.Where(c => c.Name == name);
    public Oud2Node? First(string name) => Children.FirstOrDefault(c => c.Name == name);

    public const int MaxBytes = 32 * 1024 * 1024;

    /// <summary>ファイルを読む。.oud2 として読めなければ <see cref="FormatException"/>。</summary>
    public static Oud2Node Load(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new FormatException("ファイルが大きすぎます");
        return Parse(File.ReadAllText(path, Encoding.UTF8));
    }

    public static Oud2Node Parse(string text)
    {
        var root = new Oud2Node("");
        var stack = new Stack<Oud2Node>();
        stack.Push(root);
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line == ".")
            {
                if (stack.Count == 1) throw new FormatException("OuDiaSecond のファイルとして読めません（終わりを示す「.」が多すぎます）");
                stack.Pop();
                continue;
            }
            var eq = line.IndexOf('=');
            if (eq > 0) stack.Peek().Props.Add((line[..eq], line[(eq + 1)..]));
            else if (line[^1] == '.' && line.Length > 1)
            {
                if (stack.Count > 32) throw new FormatException("OuDiaSecond のファイルとして読めません（入れ子が深すぎます）");
                var n = new Oud2Node(line[..^1]);
                stack.Peek().Children.Add(n);
                stack.Push(n);
            }
            else throw new FormatException("OuDiaSecond のファイルとして読めません");
        }
        if (stack.Count != 1) throw new FormatException("ファイルが途中で切れています");
        if (root.Get("FileType") is not { } type || !type.StartsWith("OuDiaSecond.", StringComparison.Ordinal) || root.First("Rosen") == null)
            throw new FormatException("OuDiaSecond の .oud2 ファイルではありません");
        return root;
    }
}
