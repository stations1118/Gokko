using NAudio.Wave;

namespace Gokko.Client;

/// <summary>駅係員の非常停止ボタンとトランシーバーの絵と操作音（サーバーの wwwroot/station と同じファイルを埋め込む）。</summary>
internal static class StationAssets
{
    public static Stream Open(string file) =>
        typeof(StationAssets).Assembly.GetManifestResourceStream("Gokko.Client.Station." + file)
        ?? throw new InvalidOperationException($"駅係員の素材が見つかりません（{file}）");

    public static Bitmap Image(string name)
    {
        using var stream = Open(name + ".png");
        using var loaded = new Bitmap(stream);
        return new Bitmap(loaded); // ストリームを閉じても使えるように写す
    }

    /// <summary>1回だけ鳴らす。警報音（SoundPlayer）を止めないように、別の出口で鳴らす。</summary>
    public static void Play(string name)
    {
        WaveFileReader? reader = null;
        WaveOutEvent? output = null;
        try
        {
            reader = new WaveFileReader(Open(name + ".wav"));
            output = new WaveOutEvent();
            output.Init(reader);
            var (o, r) = (output, reader);
            o.PlaybackStopped += (_, _) => { o.Dispose(); r.Dispose(); };
            output.Play();
        }
        catch (Exception ex)
        {
            output?.Dispose();
            reader?.Dispose();
            Program.LogError("非常停止ボタンの操作音", ex);
        }
    }
}
