using System.Media;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>防護無線の発報中は持続音、受報中は断続音をループする。</summary>
public sealed class ProtectionRadioAudio : IDisposable
{
    private readonly Stream _receiveStream;
    private readonly Stream _sendStream;
    private readonly Stream _quietStream; // 「確認」したあとの受報の警報
    private readonly SoundPlayer _player;
    private Stream? _playing;

    public ProtectionRadioAudio()
    {
        _receiveStream = OpenSound("bougo_radio_alarm.wav");
        _sendStream = OpenSound("bougo_radio_sender.wav");
        using var original = new MemoryStream();
        _receiveStream.CopyTo(original);
        _receiveStream.Position = 0;
        _quietStream = new MemoryStream(ProtectionAcknowledge.ScaleWav(original.ToArray(), ProtectionAcknowledge.QuietGain));
        _player = new SoundPlayer(_receiveStream);
        _player.Load();
    }

    private static Stream OpenSound(string file) =>
        typeof(ProtectionRadioAudio).Assembly.GetManifestResourceStream("Gokko.Client.Audio." + file)
        ?? throw new InvalidOperationException($"防護無線の音声が見つかりません（{file}）");

    public void Update(bool receiving, bool sending = false, bool quiet = false)
    {
        var next = sending ? _sendStream : receiving ? quiet ? _quietStream : _receiveStream : null;
        if (_playing == next) return;
        if (_playing != null) _player.Stop();
        _playing = null;
        if (next == null) return;
        if (_player.Stream != next)
        {
            next.Position = 0;
            _player.Stream = next;
            _player.Load();
        }
        _player.PlayLooping();
        _playing = next;
    }

    public void Dispose()
    {
        _player.Stop();
        _player.Dispose();
        _receiveStream.Dispose();
        _sendStream.Dispose();
        _quietStream.Dispose();
    }
}
