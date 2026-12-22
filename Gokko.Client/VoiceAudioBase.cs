using System.Threading.Channels;
using Gokko.Common;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Gokko.Client;

/// <summary>
/// マイクで話して相手の声を流す音の土台（列車無線 <see cref="TrainRadioAudio"/>・放送装置 <see cref="OnboardAudio"/>・内線電話 <see cref="ExtensionAudio"/>）。
/// どれも別々に動き、音は重なって聞こえる。ここで持つのは、どれも同じ所:
/// ・受話の出力（混ぜる所と既定のスピーカー。開けなければ5秒おきに開き直す）
/// ・マイクを開く・閉じる（開けなければ3秒おきに開き直す）。40ms ごとの音の扱いはそれぞれ（<see cref="OnFrame"/>）
/// ・圧縮した声を、1つずつサーバーへ送る輪（1秒で届かなければあきらめる）
/// </summary>
public abstract class VoiceAudioBase : IDisposable
{
    protected const int Rate = TrainRadioFormat.SampleRate;

    /// <summary>ノイズゲートが開いたあと、声が小さくなっても送り続ける時間。</summary>
    protected static readonly TimeSpan GateHold = TimeSpan.FromMilliseconds(400);

    protected readonly ServerLink _server;
    protected readonly RadioSettings _settings;
    protected readonly object _gate = new();
    protected MixingSampleProvider? _mixer;
    private IWavePlayer? _output;
    private string _outputId = "";
    private protected IRadioMicrophone? _mic;
    private Channel<byte[]>? _frames;
    private CancellationTokenSource? _sendCancel;
    protected long _micRetryTick;
    private long _outputRetryTick;
    protected long _gateOpenUntil;
    protected volatile bool _online, _disposed, _transmitting;
    protected volatile string _error = "";

    protected VoiceAudioBase(ServerLink server, RadioSettings settings)
    {
        _server = server;
        _settings = settings;
    }

    /// <summary>直近のエラー（なければ空）。</summary>
    public string Error => _error;

    /// <summary>いま声を送っているか（ノイズゲートが開いている）。</summary>
    public bool Transmitting => _transmitting;

    /// <summary>マイクを開いているか。</summary>
    public bool MicOpen => _mic != null;

    // ---- 受話の出力 ----

    /// <summary>この音の出力デバイスの ID（空なら Windows の既定のスピーカー）。変わったら、出力を開き直す。</summary>
    protected virtual string OutputDeviceId => "";

    /// <summary>再生が止まった出力（デバイスを抜いたときなど）。いまの出力と同じなら開き直す。</summary>
    private volatile object? _stoppedOutput;

    /// <summary>出力がなければ開く（開けなければ5秒たつまで開き直さない）。inputs は、いつも混ぜておく音（呼出音など）。</summary>
    protected void EnsureOutput(string errorPrefix, params ISampleProvider[] inputs)
    {
        var wanted = OutputDeviceId ?? "";
        if (_output != null && wanted != _outputId)
        {
            // 出力デバイスを変えた: 出力だけ捨てて開き直す（混ぜる所と、混ざっている声はそのまま）
            try { _output.Stop(); } catch { }
            try { _output.Dispose(); } catch { }
            _output = null;
            _outputRetryTick = 0;
        }

        if (_output != null && ReferenceEquals(_stoppedOutput, _output))
        {
            // 再生が止まった（デバイスを抜いたなど）: 1秒おいて開き直す。選んだデバイスがなければ既定のスピーカーになる
            try { _output.Dispose(); } catch { }
            _output = null;
            _outputRetryTick = Environment.TickCount64 + 1000;
        }

        if (_output != null || Environment.TickCount64 < _outputRetryTick) return;
        _stoppedOutput = null;
        var created = _mixer == null;
        try
        {
            if (created)
            {
                _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)) { ReadFully = true };
                foreach (var input in inputs) _mixer.AddMixerInput(input);
            }

            _output = OpenOutput(_mixer!, wanted, o => _stoppedOutput = o, out var note);
            _outputId = wanted;
            if (note.Length > 0) _error = errorPrefix + note;
            else if (_error.StartsWith(errorPrefix)) _error = "";
        }
        catch (Exception ex)
        {
            _error = errorPrefix + ex.Message;
            _outputRetryTick = Environment.TickCount64 + 5000;
            try { _output?.Dispose(); } catch { }
            _output = null;
            if (created) _mixer = null;
        }
    }

    /// <summary>出力を開く。deviceId が空なら既定のスピーカー。選んだデバイスが見つからない・開けないときは既定に戻し、その理由を note に入れる。</summary>
    private static IWavePlayer OpenOutput(ISampleProvider mixer, string deviceId, Action<object> stopped, out string note)
    {
        note = "";
        if (deviceId.Length > 0)
        {
            try
            {
                using var e = new MMDeviceEnumerator();
                var device = e.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).FirstOrDefault(d => d.ID == deviceId);
                if (device == null) note = "選んだ出力デバイスが見つからないので、Windows の既定のスピーカーを使います";
                else
                {
                    var format = device.AudioClient.MixFormat;
                    ISampleProvider src = mixer;
                    if (format.SampleRate != Rate) src = new WdlResamplingSampleProvider(src, format.SampleRate);
                    if (format.Channels == 2) src = new MonoToStereoSampleProvider(src);
                    else if (format.Channels > 2)
                    {
                        var multi = new MultiplexingSampleProvider([src], format.Channels);
                        multi.ConnectInputToOutput(0, 0);
                        multi.ConnectInputToOutput(0, 1);
                        src = multi;
                    }

                    var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 120);
                    output.PlaybackStopped += (_, _) => stopped(output);
                    try
                    {
                        output.Init(src.ToWaveProvider());
                        output.Play();
                        return output;
                    }
                    catch
                    {
                        output.Dispose();
                        throw;
                    }
                }
            }
            catch (Exception ex)
            {
                note = "選んだ出力デバイスを開けないので、Windows の既定のスピーカーを使います（" + ex.Message + "）";
            }
        }

        var wave = new WaveOutEvent { DeviceNumber = -1, DesiredLatency = 120, NumberOfBuffers = 3 };
        wave.PlaybackStopped += (_, _) => stopped(wave);
        try
        {
            wave.Init(mixer);
            wave.Play();
        }
        catch
        {
            wave.Dispose();
            throw;
        }

        return wave;
    }

    /// <summary>声をすべて外す（切断したとき）。</summary>
    protected void RemoveVoices<TKey, TVoice>(Dictionary<TKey, TVoice> voices) where TKey : notnull where TVoice : ISampleProvider
    {
        lock (_gate)
        {
            foreach (var v in voices.Values) _mixer?.RemoveMixerInput(v);
            voices.Clear();
        }
    }

    // ---- マイク ----

    /// <summary>マイクを開いて、送る輪を始める。開けなければ、エラーの文（openErrorNote を後ろに付ける）を出して3秒待つ。</summary>
    protected void StartMicrophone(string openErrorNote)
    {
        try
        {
            var mic = RadioMicrophone.Open(_settings.EchoCancel, _settings.InputDeviceId ?? "", out var note);
            OnMicrophoneOpened(mic, note);
            var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(4)
                { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropOldest });
            var cancel = new CancellationTokenSource();
            var encoder = RadioCodec.CreateEncoder();
            mic.Frame += pcm => OnFrame(pcm, encoder, frames);
            mic.Failed += message =>
            {
                _error = message;
                _micRetryTick = Environment.TickCount64 + 3000;
                StopMicrophone();
            };
            _frames = frames;
            _sendCancel = cancel;
            _mic = mic;
            _ = SendLoopAsync(frames, cancel.Token);
        }
        catch (Exception ex)
        {
            _error = "マイクを開けません: " + ex.Message + openErrorNote;
            _micRetryTick = Environment.TickCount64 + 3000;
        }
    }

    /// <summary>マイクを開いたとき。既定: 開いたときの注意があれば出し、なければマイクのエラーを消す。</summary>
    private protected virtual void OnMicrophoneOpened(IRadioMicrophone mic, string note)
    {
        if (note.Length > 0) _error = note;
        else if (_error.StartsWith("マイク")) _error = "";
    }

    protected void StopMicrophone()
    {
        var mic = _mic;
        _mic = null;
        _transmitting = false;
        _sendCancel?.Cancel();
        _frames?.Writer.TryComplete();
        _sendCancel = null;
        _frames = null;
        if (mic == null) return;
        try { mic.Dispose(); } catch { }
        OnMicrophoneClosed();
    }

    /// <summary>開いていたマイクを閉じたあと（マイクの大きさの表示を戻すなど）。</summary>
    protected virtual void OnMicrophoneClosed()
    {
    }

    /// <summary>マイクの 40ms 分（16bit・1ch）。送るものは圧縮して frames に入れる。</summary>
    private protected abstract void OnFrame(byte[] pcm, RadioEncoder encoder, Channel<byte[]> frames);

    /// <summary>圧縮した声を1つ送る。いま送らないなら null。</summary>
    protected abstract Task? SendFrameAsync(byte[] opus, CancellationToken ct);

    private async Task SendLoopAsync(Channel<byte[]> frames, CancellationToken ct)
    {
        try
        {
            await foreach (var opus in frames.Reader.ReadAllAsync(ct))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                var send = SendFrameAsync(opus, timeout.Token);
                if (send != null) await send;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _error = "音声を送れません: " + ex.Message;
        }
    }

    // ---- 音の計算 ----

    /// <summary>16bit の音を -1〜1 にして感度をかけ、x に入れる。いちばん大きい値を返す。</summary>
    protected static float ReadSamples(byte[] pcm, float gain, float[] x)
    {
        var peak = 0f;
        for (var i = 0; i < x.Length; i++)
        {
            x[i] = BitConverter.ToInt16(pcm, i * 2) / 32768f * gain;
            peak = Math.Max(peak, Math.Abs(x[i]));
        }

        return peak;
    }

    /// <summary>自動で音量をそろえる（声の山が 0.4 になるように）。上げるのはゆっくり、下げるのは速く（急に大声を出しても割れにくい）。</summary>
    protected static float StepAgc(float agc, float peak, float maxBoost = 8f)
    {
        var desired = Math.Clamp(0.4f / Math.Max(peak, 0.002f), 0.5f, maxBoost);
        return agc + (desired - agc) * (desired < agc ? 0.5f : 0.08f);
    }

    /// <summary>0.8 を超えたところだけ、なだらかに抑える（音割れを防ぐ）。</summary>
    protected static float SoftLimit(float v)
    {
        var a = Math.Abs(v);
        if (a <= 0.8f) return v;
        return Math.Sign(v) * (0.8f + 0.2f * (float)Math.Tanh((a - 0.8f) / 0.2f));
    }

    // ---- 終わり ----

    /// <summary>サーバーの受信のイベントから外す。</summary>
    protected abstract void Unsubscribe();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Unsubscribe();
        StopMicrophone();
        try { _output?.Stop(); } catch { }
        try { _output?.Dispose(); } catch { }
        _output = null;
    }
}
