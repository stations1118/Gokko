using System.Media;
using Gokko.Common;

namespace Gokko.Client;

/// <summary>防護無線の発報中は持続音、受報中は断続音をループする。</summary>
public sealed class ProtectionRadioAudio : IDisposable
{
    private readonly Stream _receiveStream;
    private readonly Stream _sendStream;
    private readonly Stream _quietStream; // 「確認」したあとの受報の警報
    private readonly Stream _stationStream, _stationQuietStream; // 駅の非常停止ボタンの受報
    private readonly SoundPlayer _player;
    private Stream? _playing;

    public ProtectionRadioAudio()
    {
        _receiveStream = OpenSound("bougo_radio_alarm.wav");
        _sendStream = OpenSound("bougo_radio_sender.wav");
        _quietStream = Quiet(_receiveStream);
        _stationStream = OpenSound("station_emergency.wav");
        _stationQuietStream = Quiet(_stationStream);
        _player = new SoundPlayer(_receiveStream);
        _player.Load();
    }

    private static Stream OpenSound(string file) =>
        typeof(ProtectionRadioAudio).Assembly.GetManifestResourceStream("Gokko.Client.Audio." + file)
        ?? throw new InvalidOperationException($"防護無線の音声が見つかりません（{file}）");

    private static Stream Quiet(Stream sound)
    {
        using var original = new MemoryStream();
        sound.CopyTo(original);
        sound.Position = 0;
        return new MemoryStream(ProtectionAcknowledge.ScaleWav(original.ToArray(), ProtectionAcknowledge.QuietGain));
    }

    public void Update(bool receiving, bool sending = false, bool quiet = false, bool station = false)
    {
        var next = sending ? _sendStream : !receiving ? null
            : station ? quiet ? _stationQuietStream : _stationStream : quiet ? _quietStream : _receiveStream;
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
        _stationStream.Dispose();
        _stationQuietStream.Dispose();
    }
}
