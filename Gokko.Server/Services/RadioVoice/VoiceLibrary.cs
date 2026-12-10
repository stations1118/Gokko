using System.Buffers.Binary;
using System.Text.Json;
using Concentus;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>声の話者1人（voices.json の1件）。</summary>
/// <param name="Folder">部品のフォルダー名（声の置き場所の下）。</param>
/// <param name="Role">「運転士」か「司令」。</param>
/// <param name="Credit">クレジット（「VOICEVOX:名前」）。画面に出す。</param>
public sealed record VoiceInfo(string Folder, string Name, string Role, string Credit);

/// <summary>
/// 列車無線の声の部品（VOICEVOX で前もって作った短い音声）を読む。
/// ・部品は git に入れない。手元の道具（tools/VoiceParts）で作り、反映のときに本番の置き場所（既定は Data/Voice）へ別に置く
/// ・置き場所の形: voices.json（話者の一覧）と、話者ごとのフォルダーの「キー.opus」（Ogg Opus・16kHz・モノラル）
/// ・置き場所が無い・voices.json が読めないときは、声なしで動く（<see cref="Available"/> が false）
/// ・部品は使うときに PCM に戻す。1GB のサーバーなので全部は持たず、最近使った分だけ覚えておく
/// </summary>
public sealed class VoiceLibrary
{
    private const int CacheClips = 256;

    private readonly string _dir;
    private readonly ILogger<VoiceLibrary>? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Path, short[] Pcm)>> _cache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Path, short[] Pcm)> _recent = new();

    public VoiceLibrary(string dir, ILogger<VoiceLibrary>? logger = null)
    {
        _dir = dir;
        _logger = logger;
        Voices = Load();
        Drivers = Voices.Where(v => v.Role == "運転士").ToList();
        Dispatcher = Voices.FirstOrDefault(v => v.Role == "司令");
        if (Voices.Count > 0)
            _logger?.LogInformation("列車無線の声: {Count} 人（運転士 {Drivers}・司令 {Dispatcher}）を {Dir} から読みます",
                Voices.Count, Drivers.Count, Dispatcher?.Name ?? "なし", dir);
        else
            _logger?.LogInformation("列車無線の声の部品がありません（{Dir}）。声なしで動きます", dir);
    }

    public string Directory => _dir;

    public IReadOnlyList<VoiceInfo> Voices { get; }

    /// <summary>画面に出すクレジット（声ごとの「VOICEVOX:名前」を「、」でつなぐ）。部品がなければ空。</summary>
    public string CreditText => string.Join("、", Voices.Select(v => v.Credit).Where(c => c.Length > 0).Distinct());
    public IReadOnlyList<VoiceInfo> Drivers { get; }
    public VoiceInfo? Dispatcher { get; }

    /// <summary>声を使えるか（運転士が1人以上と司令がそろっている）。</summary>
    public bool Available => Drivers.Count > 0 && Dispatcher != null;

    private List<VoiceInfo> Load()
    {
        var path = Path.Combine(_dir, "voices.json");
        if (!File.Exists(path)) return new();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var list = new List<VoiceInfo>();
            foreach (var v in doc.RootElement.GetProperty("voices").EnumerateArray())
            {
                var folder = v.GetProperty("folder").GetString() ?? "";
                if (folder.Length == 0 || !System.IO.Directory.Exists(Path.Combine(_dir, folder))) continue;
                list.Add(new VoiceInfo(folder, v.TryGetProperty("name", out var n) ? n.GetString() ?? folder : folder,
                    v.TryGetProperty("role", out var r) ? r.GetString() ?? "" : "",
                    v.TryGetProperty("credit", out var c) ? c.GetString() ?? "" : ""));
            }
            return list;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "列車無線の声の一覧（{Path}）を読めませんでした。声なしで動きます", path);
            return new();
        }
    }

    /// <summary>
    /// 運転士の声を列番から決める（同じ列番はいつも同じ声）。
    /// 頭の「回」「試」などは除いて決める（回送になっても声が変わらないように）。
    /// </summary>
    public VoiceInfo? DriverFor(string train)
    {
        if (Drivers.Count == 0) return null;
        var body = new string(train.SkipWhile(c => !char.IsAsciiDigit(c)).ToArray());
        if (body.Length == 0) body = train;
        uint h = 2166136261;
        foreach (var ch in body)
        {
            h ^= ch;
            h *= 16777619;
        }
        return Drivers[(int)(h % (uint)Drivers.Count)];
    }

    /// <summary>その話者にその部品があるか。</summary>
    public bool Has(VoiceInfo voice, string key) => File.Exists(PathOf(voice, key));

    private string PathOf(VoiceInfo voice, string key) => Path.Combine(_dir, voice.Folder, SafeName(key) + ".opus");

    /// <summary>道具（tools/VoiceParts）と同じく、Windows で使えない文字は「_」にしたファイル名。</summary>
    private static string SafeName(string key)
    {
        var bad = new HashSet<char>(Path.GetInvalidFileNameChars()) { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };
        return new string(key.Select(c => bad.Contains(c) ? '_' : c).ToArray());
    }

    /// <summary>部品の音（16kHz・PCM16）。無ければ null。</summary>
    public short[]? Clip(VoiceInfo voice, string key)
    {
        var path = PathOf(voice, key);
        lock (_gate)
        {
            if (_cache.TryGetValue(path, out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
                return node.Value.Pcm;
            }
        }

        if (!File.Exists(path)) return null;
        short[] pcm;
        try
        {
            pcm = OggOpusReader.Read(File.ReadAllBytes(path));
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "列車無線の声の部品（{Path}）を読めませんでした", path);
            return null;
        }

        lock (_gate)
        {
            if (!_cache.ContainsKey(path))
            {
                _cache[path] = _recent.AddFirst((path, pcm));
                while (_recent.Count > CacheClips)
                {
                    var last = _recent.Last!;
                    _recent.RemoveLast();
                    _cache.Remove(last.Value.Path);
                }
            }
        }
        return pcm;
    }
}

/// <summary>Ogg Opus（.opus）を読んで 16kHz・PCM16 にする（前の先読み分と、最後の詰め物を除く）。</summary>
public static class OggOpusReader
{
    private const int Rate = 16000;

    public static short[] Read(byte[] data)
    {
        var packets = new List<byte[]>();
        var cur = new MemoryStream();
        long lastGranule = 0;
        var pos = 0;
        while (pos + 27 <= data.Length)
        {
            if (data[pos] != 'O' || data[pos + 1] != 'g' || data[pos + 2] != 'g' || data[pos + 3] != 'S') throw new InvalidDataException("Ogg のページがくずれています");
            var g = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(pos + 6));
            if (g >= 0) lastGranule = g;
            int segments = data[pos + 26];
            var body = pos + 27 + segments;
            for (var i = 0; i < segments; i++)
            {
                int len = data[pos + 27 + i];
                if (body + len > data.Length) throw new InvalidDataException("Ogg のページが途中で切れています");
                cur.Write(data, body, len);
                body += len;
                if (len < 255)
                {
                    packets.Add(cur.ToArray());
                    cur.SetLength(0);
                }
            }
            pos = body;
        }

        if (packets.Count < 2 || packets[0].Length < 19) throw new InvalidDataException("Opus のヘッダーがありません");
        // granule と先読みは 48kHz で数える決まり。16kHz なので 3 で割る
        var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(packets[0].AsSpan(10)) / 3;
        var decoder = OpusCodecFactory.CreateDecoder(Rate, 1);
        var pcm = new List<short>();
        var frame = new short[Rate * 120 / 1000]; // 1パケットは最長 120ms
        for (var i = 2; i < packets.Count; i++)
        {
            var n = decoder.Decode(packets[i], frame, frame.Length, false);
            for (var j = 0; j < n; j++) pcm.Add(frame[j]);
        }

        var length = (int)(lastGranule / 3) - preSkip;
        length = Math.Clamp(length, 0, Math.Max(0, pcm.Count - preSkip));
        return pcm.GetRange(Math.Min(preSkip, pcm.Count), length).ToArray();
    }
}
