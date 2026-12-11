using System.Security.Cryptography;
using Gokko.Common;

namespace Gokko.Server.Services.RadioVoice;

/// <summary>
/// PC のクライアントに配る聞き取りのモデル（Kanaria）。git に入れず、反映のときに Data/Kanaria へ別に置く（声の部品の Data/Voice と同じ）。
/// サーバーはモデルを読まない（聞き取りはクライアントがする）。ファイルを渡すだけ。置いていなければ目録が空になり、クライアントは Vosk のまま。
/// </summary>
public sealed class RadioAsrFiles(string directory, ILogger<RadioAsrFiles> logger)
{
    private readonly object _gate = new();
    private RadioAsrManifest? _manifest;
    private DateTime _builtAt;

    /// <summary>目録。SHA-256 は初めて聞かれたときに計算して覚える（ファイルを置き替えたら 1 分以内に作り直す）。</summary>
    public RadioAsrManifest Manifest()
    {
        lock (_gate)
        {
            if (_manifest != null && DateTime.UtcNow - _builtAt < TimeSpan.FromMinutes(1)) return _manifest;
            var files = new List<RadioAsrFile>();
            foreach (var name in RadioAsrManifest.Names)
            {
                var path = Path.Combine(directory, name);
                if (!File.Exists(path)) continue;
                var info = new FileInfo(path);
                var old = _manifest?.Files.FirstOrDefault(f => f.Name == name && f.Size == info.Length);
                files.Add(old ?? new RadioAsrFile { Name = name, Size = info.Length, Sha256 = Hash(path) });
            }
            // モデルの本体（encoder・decoder・joiner・tokens）がそろっていなければ配らない
            var complete = new[] { "encoder.q8.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt" }.All(n => files.Any(f => f.Name == n));
            var version = complete ? Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("|", files.Select(f => f.Name + f.Sha256)))))[..12].ToLowerInvariant() : "";
            if (complete && _manifest?.Version != version) logger.LogInformation("列車無線: 聞き取りのモデル（Kanaria）を配ります（版 {Version}・{Size:0}MB）", version, files.Sum(f => f.Size) / 1048576.0);
            _manifest = new RadioAsrManifest { Version = version, Files = complete ? files : new() };
            _builtAt = DateTime.UtcNow;
            return _manifest;
        }
    }

    /// <summary>配るファイルの場所（目録にないものは null）。</summary>
    public string? PathOf(string name) =>
        Manifest().Files.Any(f => f.Name == name) ? Path.Combine(directory, name) : null;

    private static string Hash(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant();
    }
}
