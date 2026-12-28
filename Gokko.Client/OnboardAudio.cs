using System.Threading.Channels;
using Gokko.Common;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Gokko.Client;

/// <summary>
/// 列車ごとの放送装置の音（列車無線・内線電話とは別に動き、音は重なって聞こえる）。
/// ・マイク: 自分が放送を流しているか、インターホンを入にしているあいだだけ開く。声を出すと自動で送る（ノイズゲート。列車無線と同じ設定）。
///   放送を流しているあいだは、声は放送として送る（インターホンには送らない）
/// ・受話: 車内放送は車内のスピーカー、車外放送はホームに響く拡声器、インターホンは電話のような音にして流す。
///   音量は放送とインターホンで別（列車無線の受話音量とも別）
/// ・ホームと列車の間の音（駅係員の放送と、駅係員が聞く運転士・車掌の放送。<see cref="OnboardPacket.Ranged"/>）:
///   範囲に出入りするときは約1秒かけて音量を上げ下げする。列車の側は、自分のゲームのドアが閉まっている間は駅係員の放送をこもらせる（車内から外の音を聞く）。
///   駅係員の側は、車内放送を小さめ（<see cref="StaffInsideGain"/>）にし、その列車の扉が閉まっていればこもらせる（サーバーが印を付ける）。
///   担当ホームでない列車の放送はさらに小さく（<see cref="FarGain"/>）
/// ・駅係員の放送は、ホームの拡声器の音（<see cref="SpeakerProfile.StationPa"/>。広いホームの響き）
/// </summary>
public sealed class OnboardAudio : VoiceAudioBase, ISoundSettingsAudio
{
    private readonly Dictionary<(string Sender, OnboardChannel Channel), OnboardVoice> _voices = new();
    private volatile OnboardState? _state;
    private volatile OnboardChannel _sendChannel;
    private volatile float _micLevel;

    /// <summary>駅係員が聞く車内放送の音量（車外放送に比べて小さく）。</summary>
    public const float StaffInsideGain = 0.33f;

    /// <summary>駅係員が聞く、担当ホームでない列車の放送の音量。</summary>
    public const float FarGain = 0.35f;

    /// <summary>自分のゲームのドアが全部閉まっているか（列車の側で、駅係員の放送をこもらせる。駅係員の画面は入れない）。</summary>
    public bool DoorsClosed
    {
        get => _doorsClosed;
        set => _doorsClosed = value;
    }

    private volatile bool _doorsClosed;

    /// <summary>トランシーバーの送信ボタンを押している（放送より優先して、声をトランシーバーへ送る）。</summary>
    public bool TransceiverTalk
    {
        get => _transceiverTalk;
        set => _transceiverTalk = value;
    }

    private volatile bool _transceiverTalk;

    /// <summary>引き継ぎの会話のマイクを止めておくか（列車無線・内線電話で話している間。その声が引き継ぎの相手に流れないように）。</summary>
    public bool HandoverHold { get; set; }

    /// <summary>送っている先（放送・インターホン。マイクを開いていなければ None）。</summary>
    public OnboardChannel SendChannel => _sendChannel;

    /// <summary>マイクの大きさ（0〜1。送る音量をかけたあと）。</summary>
    public float MicLevel => _micLevel;

    /// <summary>乗っている列車の形式（ゲームの CarModel）。放送の音（帯域・割れ・音圧）を形式ごとに変える。</summary>
    public string CarModel
    {
        get => _carModel;
        set => _carModel = value ?? "";
    }

    private volatile string _carModel = "";

    /// <summary>今の形式に合わせた放送の音。</summary>
    public SpeakerProfile Profile => SpeakerProfile.Of(_carModel);

    /// <summary>
    /// 聞く人が乗っている車両の乗車率（ゲームの occupancyRate。分からなければ負）。混んでいるほど、車内放送の響きを短く・こもらせる（人が音を吸う）。
    /// ゲームの値が 0〜1 か 0〜100（%）か分からないので、2 を超えたら % と見なす。1（定員）で吸い込みがいちばん強い。
    /// </summary>
    public float Occupancy
    {
        get => _occupancy;
        set => _occupancy = value;
    }

    private volatile float _occupancy = -1;

    /// <summary>乗車率から決めた、車内の音の吸い込み（0 空いている 〜 1 満員）。</summary>
    public float Absorb
    {
        get
        {
            var o = _occupancy;
            if (o < 0 || float.IsNaN(o)) return 0.3f; // 分からなければ、ほどほど
            if (o > 2) o /= 100f;
            return Math.Clamp(o, 0, 1);
        }
    }

    /// <summary>いま聞こえている音（放送・インターホン）の話し手。</summary>
    public IReadOnlyList<(string Sender, OnboardChannel Channel)> Speaking
    {
        get
        {
            lock (_gate)
                return _voices.Where(kv => kv.Key.Sender != MonitorId && Environment.TickCount64 - kv.Value.LastPacketTick < 500).Select(kv => kv.Key).ToList();
        }
    }

    public OnboardAudio(ServerLink server, RadioSettings settings) : base(server, settings)
    {
        _server.OnboardAudioReceived += Receive;
    }

    protected override string OutputDeviceId => _settings.OnboardOutputDeviceId ?? "";

    /// <summary>画面から 100ms ごとに呼ぶ。状態に合わせてマイクと声をそろえる。</summary>
    public void Synchronize(OnboardState? state, bool online)
    {
        if (_disposed) return;
        _state = online ? state : null;
        _online = online;
        _micLevel *= .7f;
        EnsureOutput("放送装置の音を出せません: ");

        var broadcastGain = Math.Clamp(_settings.BroadcastVolume, 0, 2);
        var intercomGain = Math.Clamp(_settings.IntercomVolume, 0, 2);
        var hearsIntercom = _state?.HearsIntercom == true;
        var absorb = Absorb;
        lock (_gate)
            foreach (var (key, voice) in _voices.ToList())
            {
                var stale = Environment.TickCount64 - voice.LastPacketTick > 4000; // 残響が消えるまで待ってから外す
                if (stale || _state == null || (key.Channel == OnboardChannel.Intercom && !hearsIntercom))
                {
                    _mixer?.RemoveMixerInput(voice);
                    _voices.Remove(key);
                    continue;
                }

                voice.Gain = VoiceGain(key, voice.Ranged, broadcastGain, intercomGain) * (voice.Far ? FarGain : 1f);
                voice.Absorb = absorb;
                voice.Muffled = voice.Ranged && (_doorsClosed || voice.PacketMuffled);
            }

        // マイク: 自分が放送を流しているか、インターホンを入にしているとき（話せるのは運転士・車掌だけ。引き継ぎの会話は添乗も話せる）
        var s = _state;
        var before = _sendChannel;
        _sendChannel = s != null && _transceiverTalk ? OnboardChannel.Transceiver // 送信ボタンを押している間は、ほかの送信をしない
            : s == null || !s.CanTalk && !s.CanHandover || s.PhoneMic ? OnboardChannel.None // スマホのマイクで話している間は、PC のマイクは閉じる
            : s.BroadcasterId == s.SelfId && s.Broadcast != OnboardChannel.None ? s.Broadcast
            : s.Intercom ? OnboardChannel.Intercom
            : s.CanHandover && !_settings.HandoverMute && !HandoverHold ? OnboardChannel.Handover // 引き継ぎの会話は、範囲にいる間は自動で入（放送・連絡を扱っていれば、そちらを優先）
            : OnboardChannel.None;
        // 放送とトランシーバーを切り替えるときは、ためた声を捨てて開き直す（相手を取り違えて流れないように）
        if ((before == OnboardChannel.Transceiver) != (_sendChannel == OnboardChannel.Transceiver) && _mic != null) StopMicrophone();
        var open = online && _sendChannel != OnboardChannel.None || _micTest;
        if (open && _mic == null && Environment.TickCount64 >= _micRetryTick) StartMicrophone("（Windows の設定で、マイクの使用を許可してください）");
        if (!open && _mic != null) StopMicrophone();
        if (!open) _transmitting = false;
        SynchronizeSecondInput(online && (_sendChannel is OnboardChannel.Inside or OnboardChannel.Outside or OnboardChannel.Intercom));
    }

    // ---- 2つめの入力（車内・車外放送とインターホン（連絡）に混ぜる。列車無線と駅の放送には混ぜない） ----

    private const int SecondRingSamples = Rate * 4 / 10; // たくわえる上限（0.4秒）
    private readonly object _secondGate = new();
    private readonly float[] _secondRing = new float[SecondRingSamples];
    private int _secondCount;
    private PlainMicrophone? _second;
    private string _secondId = "";
    private long _secondRetryTick;
    private volatile bool _secondActive;
    private bool _secondPrimed; // 2つめの輪に、余裕の分（1.5フレーム）がたまってから取り出し始めたか（_secondGate の中で読み書き）

    /// <summary>車内・車外放送かインターホン（連絡）で送っているあいだだけ、2つめの入力を開く（デバイスを変えたら開き直す）。</summary>
    private void SynchronizeSecondInput(bool wanted)
    {
        var id = _settings.OnboardSecondInputDeviceId ?? "";
        if (_second != null && (!wanted || id.Length == 0 || id != _secondId)) StopSecondInput();
        if (!wanted || id.Length == 0 || _second != null || Environment.TickCount64 < _secondRetryTick) return;
        try
        {
            var second = new PlainMicrophone(id);
            lock (_secondGate) _secondCount = 0;
            second.Frame += OnSecondFrame;
            second.Failed += message =>
            {
                _error = "2つめの入力が止まりました: " + message;
                _secondRetryTick = Environment.TickCount64 + 3000;
                StopSecondInput();
            };
            _second = second;
            _secondId = id;
            _secondActive = true;
            if (_error.StartsWith("2つめの入力")) _error = "";
        }
        catch (Exception ex)
        {
            _error = "2つめの入力を開けません: " + ex.Message;
            _secondRetryTick = Environment.TickCount64 + 3000;
        }
    }

    private void StopSecondInput()
    {
        var second = _second;
        _second = null;
        _secondActive = false;
        lock (_secondGate)
        {
            _secondCount = 0;
            _secondPrimed = false;
        }

        if (second == null) return;
        try { second.Dispose(); } catch { }
    }

    /// <summary>2つめの入力の40ms分を輪にためる（上限を超えたら古いほうを捨てる）。録音のスレッドから呼ばれる。</summary>
    private void OnSecondFrame(byte[] pcm)
    {
        var n = pcm.Length / 2;
        lock (_secondGate)
        {
            if (n > SecondRingSamples) return;
            var drop = _secondCount + n - SecondRingSamples;
            if (drop > 0)
            {
                Array.Copy(_secondRing, drop, _secondRing, 0, _secondCount - drop);
                _secondCount -= drop;
            }

            for (var i = 0; i < n; i++) _secondRing[_secondCount + i] = BitConverter.ToInt16(pcm, i * 2) / 32768f;
            _secondCount += n;
        }
    }

    /// <summary>
    /// 2つめの入力から n サンプル取り出して、音量（OnboardSecondInputGain）をかけて mix に足す。いちばん大きい値を返す。
    /// 2つのデバイスの時計はずれるので、余裕（1.5フレーム）がたまってから取り出し、たまりすぎたら（n の 3 倍超）n の 1.5 倍まで古いほうを捨て、足りなくなったら余裕がたまるまで無音にする（遅れが積み上がらない）。
    /// </summary>
    private float TakeSecond(float[] mix, int n)
    {
        if (!_secondActive) return 0;
        var gain = Math.Clamp(_settings.OnboardSecondInputGain, 0f, 2f);
        var peak = 0f;
        lock (_secondGate)
        {
            // 2つのデバイスの 40ms の区切りは、そろっていない。1.5フレームの余裕がたまるまでは取り出さず、
            // 1フレーム分に足りなくなったら（途切れ）、また余裕がたまるまで待つ（ぶつぶつ切れないように）
            if (!_secondPrimed && _secondCount < n * 3 / 2) return 0;
            if (_secondCount < n)
            {
                _secondPrimed = false;
                return 0;
            }

            _secondPrimed = true;
            if (_secondCount > n * 3)
            {
                var drop = _secondCount - n * 3 / 2;
                Array.Copy(_secondRing, drop, _secondRing, 0, _secondCount - drop);
                _secondCount -= drop;
            }

            var take = Math.Min(n, _secondCount);
            for (var i = 0; i < take; i++)
            {
                var v = _secondRing[i] * gain;
                mix[i] += v;
                peak = Math.Max(peak, Math.Abs(v));
            }

            Array.Copy(_secondRing, take, _secondRing, 0, _secondCount - take);
            _secondCount -= take;
        }

        return peak;
    }

    /// <summary>種類ごとの音量 × 人ごとの音量（駅係員が聞く車内放送は小さめ）。</summary>
    private float VoiceGain((string Sender, OnboardChannel Channel) key, bool ranged, float broadcastGain, float intercomGain) =>
        (key.Channel == OnboardChannel.Transceiver ? Math.Clamp(_settings.TransceiverVolume, 0, 2)
            : key.Channel is OnboardChannel.Intercom or OnboardChannel.Handover ? intercomGain : broadcastGain) * SenderVolume(key.Sender)
        * (ranged && key.Channel == OnboardChannel.Inside ? StaffInsideGain : 1f);

    /// <summary>人ごとの音量（社員番号ごと。なければ 1）。音の設定の画面が使う。</summary>
    public float SpeakerVolume(string key) =>
        key.Length > 0 && _settings.SpeakerVolumes.TryGetValue(key, out var v) ? Math.Clamp(v, 0, 2) : 1f;

    /// <summary>マイクを開いているか。</summary>
    public bool MicrophoneOpen => _mic != null;

    /// <summary>マイクの種類（「エコー除去あり」など）。</summary>
    public string MicKind => _micKind;

    /// <summary>音の設定の画面: 放送していなくてもマイクを開いて、大きさを見る（送らない）。</summary>
    public bool MicTest
    {
        get => _micTest;
        set => _micTest = value;
    }

    private volatile bool _micTest;
    private volatile string _micKind = "";

    /// <summary>エコー除去の入・切を変えたとき: マイクを開き直す。</summary>
    public void ReopenMicrophone()
    {
        StopMicrophone();
        _micRetryTick = 0;
    }

    private protected override void OnMicrophoneOpened(IRadioMicrophone mic, string note)
    {
        _micKind = mic.Kind;
        base.OnMicrophoneOpened(mic, note);
    }

    private float SenderVolume(string sender)
    {
        var key = _state?.Members.Concat(_state.HandoverMembers).FirstOrDefault(m => m.Id == sender)?.Key ?? "";
        return key.Length > 0 && _settings.SpeakerVolumes.TryGetValue(key, out var v) ? Math.Clamp(v, 0, 2) : 1f;
    }

    // ---- マイク ----

    protected override void OnMicrophoneClosed() => _micLevel = 0;

    /// <summary>
    /// マイクの 40ms 分: 感度をかけ、ノイズゲートを通ったものだけ送る（声を出すと自動で送る。GateHold だけ余韻を残す）。
    /// 送る音量（放送装置だけの設定）は、ゲートを見たあとにかける（音量を下げても、声を拾わなくならないように）。割れないように頭を丸める。
    /// </summary>
    private protected override void OnFrame(byte[] pcm, RadioEncoder encoder, Channel<byte[]> frames)
    {
        var gain = Math.Clamp(_settings.MicGain, 0.25f, TrainRadioAudio.MaxMicGain);
        var send = Math.Clamp(_settings.OnboardSendGain, 0f, 2f);
        var n = pcm.Length / 2;
        var x = new float[n];
        var peak = ReadSamples(pcm, gain, x);

        // 自動で音量をそろえる（列車無線の［音の設定］と同じ設定。上げるのはゆっくり、下げるのは速く）
        if (_settings.AutoGain && peak >= _settings.Gate) _agc = StepAgc(_agc, peak);
        else if (!_settings.AutoGain) _agc = 1f;

        // 1つめの音（感度・自動音量をかけたもの）に、2つめの入力（録音の放送。音量だけかける）を足す。どちらかがゲートを超えれば開く
        for (var i = 0; i < n; i++) x[i] *= _agc;
        var secondPeak = _sendChannel is OnboardChannel.Inside or OnboardChannel.Outside or OnboardChannel.Intercom ? TakeSecond(x, n) : 0f;
        peak = Math.Max(peak, secondPeak);

        var samples = new short[n];
        var sentPeak = 0f;
        for (var i = 0; i < n; i++)
        {
            var y = SoftLimit(x[i] * send);
            sentPeak = Math.Max(sentPeak, Math.Abs(y));
            samples[i] = (short)Math.Clamp(y * 32767f, short.MinValue, short.MaxValue);
        }

        _micLevel = Math.Max(_micLevel, Math.Min(sentPeak, 1f));
        var now = Environment.TickCount64;
        if (peak >= _settings.Gate) _gateOpenUntil = now + (long)GateHold.TotalMilliseconds;
        // トランシーバーは、ボタンを押している間ずっと送る（ノイズゲートを使わない）
        _transmitting = _sendChannel == OnboardChannel.Transceiver || now < _gateOpenUntil && _sendChannel != OnboardChannel.None;
        if (!_transmitting) return;
        var packet = encoder.Encode(samples);
        if (packet == null) return;
        frames.Writer.TryWrite(packet);
        // モニター: 送ったものと同じ（圧縮した）音を、聞く人と同じスピーカー越しの音にして自分でも流す
        // 駅係員の放送は、駅係員のモニターの設定（はじめは入）で
        if (_sendChannel != OnboardChannel.Transceiver && (_sendChannel == OnboardChannel.Station ? _settings.StationMonitor : _settings.OnboardMonitor))
            AddVoice((MonitorId, _sendChannel), packet);
    }

    private float _agc = 1f;

    /// <summary>モニター（自分の声）の話し手の印。</summary>
    private const string MonitorId = "(self)";

    protected override Task? SendFrameAsync(byte[] opus, CancellationToken ct)
    {
        var channel = _sendChannel;
        if (channel == OnboardChannel.None || !_online || !_server.HasFreshState) return null;
        return _server.SendOnboardAudioAsync(new OnboardPacket { Channel = channel, Opus = opus }, ct);
    }

    // ---- 受話 ----

    private void Receive(OnboardPacket packet)
    {
        if (_disposed || !_online) return;
        var state = _state;
        if (state == null || packet.Opus is not { Length: > 0 and <= TrainRadioFormat.MaxPacketBytes } || packet.SenderId == state.SelfId) return;
        if (packet.Channel == OnboardChannel.Transceiver)
        {
            if (state.Role == CrewRole.StationStaff) AddVoice((packet.SenderId, packet.Channel), packet.Opus);
            return;
        }

        if (packet.Channel is not (OnboardChannel.Inside or OnboardChannel.Outside or OnboardChannel.Intercom or OnboardChannel.Station or OnboardChannel.Handover)) return;
        if (packet.Channel == OnboardChannel.Handover)
        {
            if (!packet.Ranged && state.HandoverMembers.Any(m => m.Id == packet.SenderId)) AddVoice((packet.SenderId, packet.Channel), packet.Opus);
            return;
        }
        if (packet.Channel == OnboardChannel.Intercom && (!state.HearsIntercom || packet.Ranged)) return; // 乗客には聞かせない（サーバーも送らない）
        // ホームと列車の間の音は、同じ列車の人でない（駅係員・ホームの範囲にいる列車）。それ以外は同じ列車の人からだけ
        if (packet.Ranged ? packet.Channel == OnboardChannel.Intercom : packet.Channel == OnboardChannel.Station || state.Members.All(m => m.Id != packet.SenderId)) return;

        AddVoice((packet.SenderId, packet.Channel), packet.Opus, packet.Ranged, packet.Audible, packet.Far, packet.Muffled);
    }

    private void AddVoice((string Sender, OnboardChannel Channel) key, byte[] opus, bool ranged = false, bool audible = true, bool far = false, bool muffled = false)
    {
        if (key.Channel == OnboardChannel.None) return;
        lock (_gate)
        {
            if (_mixer == null) return;
            if (!_voices.TryGetValue(key, out var voice))
            {
                // 駅係員の放送は、聞く人の列車の形式ではなく、ホームの拡声器の音
                voice = new OnboardVoice(key.Channel, key.Channel == OnboardChannel.Station ? SpeakerProfile.StationPa : SpeakerProfile.Of(_carModel), ranged,
                    _settings.RadioEffect ? _settings.EffectStrength : null)
                {
                    Gain = VoiceGain(key, ranged, Math.Clamp(_settings.BroadcastVolume, 0, 2), Math.Clamp(_settings.IntercomVolume, 0, 2)) * (far ? FarGain : 1f),
                    Absorb = Absorb,
                    Far = far,
                    PacketMuffled = muffled,
                    Muffled = ranged && (_doorsClosed || muffled)
                };
                _voices[key] = voice;
                _mixer.AddMixerInput(voice);
            }

            if (voice.Ranged)
            {
                voice.Target = audible ? 1f : 0f;
                // 範囲の外の印のパケットには、小さめ・こもりの印がないので、前の値のまま
                if (audible)
                {
                    voice.Far = far;
                    voice.PacketMuffled = muffled;
                }
            }
            voice.AddOpus(opus);
        }
    }

    /// <summary>切断したとき: マイクと受話を止める。</summary>
    public void Suspend()
    {
        Synchronize(null, false);
        RemoveVoices(_voices);
    }

    protected override void Unsubscribe()
    {
        _server.OnboardAudioReceived -= Receive;
        StopSecondInput();
    }
}

/// <summary>
/// 形式ごとの放送の音。聞く人が乗っている列車の形式（ゲームの CarModel）で決める（同じ列車に乗っているので、みんな同じ形式）。
/// 形式の名前の数字で分ける: 3000番台以下は古いスピーカー（狭い帯域・よく割れる）、4000番台は標準、5000番台は新しめ（広い帯域・割れにくく音圧が高い）、
/// 5桁（50000形など）は新型。分からなければ標準。
/// </summary>
public sealed record SpeakerProfile(string Name, float InsideLow, float InsideHigh, float InsideDrive, float OutsideLow, float OutsideHigh, float OutsideDrive, float Level)
{
    public static readonly SpeakerProfile Old = new("古い車両", 350, 3000, 2.4f, 450, 2800, 3.0f, 1.0f);
    public static readonly SpeakerProfile Standard = new("標準", 200, 5000, 0f, 400, 3200, 2.2f, 1f);
    public static readonly SpeakerProfile Newer = new("新しめの車両", 150, 6500, 0f, 300, 4500, 1.5f, 1.1f);
    public static readonly SpeakerProfile Newest = new("新型車両", 120, 7000, 0f, 250, 5000, 1.2f, 1.15f);

    /// <summary>駅の拡声器（駅係員の放送）。車外放送より帯域を狭く、少し割れた音にし、広いホームの響き（<see cref="Reverb.Station"/>）をかける。</summary>
    public static readonly SpeakerProfile StationPa = new("駅の拡声器", 0, 0, 0f, 500, 3000, 2.6f, 1.05f);

    public static SpeakerProfile Of(string carModel)
    {
        var digits = new string((carModel ?? "").SkipWhile(c => !char.IsDigit(c)).TakeWhile(char.IsDigit).ToArray());
        if (digits.Length == 0) return Standard;
        if (digits.Length >= 5) return Newest;
        return digits[0] switch { <= '3' => Old, '4' => Standard, _ => Newer };
    }
}

/// <summary>
/// 放送装置の話し手1人・1種類分の受話の音。届いた音声をためて流し、種類ごとの音をかける。
/// ・車内放送: 車内のスピーカー（帯域・割れ・音圧は形式ごと。車内の短い響き）
/// ・車外放送: ホームに響く拡声器（帯域を絞って歪ませ、ホームの残響と、向かいの壁からの返り。形式ごとに帯域・割れを変える）
/// ・インターホン: 電話のような音（300〜3400Hz）
/// 声が途切れても、残響が消えるまで流し続ける。
/// </summary>
internal sealed class OnboardVoice : ISampleProvider
{
    private const int Rate = TrainRadioFormat.SampleRate;
    private static readonly WaveFormat Pcm = new(Rate, 16, 1);

    private readonly BufferedWaveProvider _buffer = new(Pcm)
    {
        BufferDuration = TimeSpan.FromMilliseconds(400), DiscardOnBufferOverflow = true, ReadFully = false
    };

    private readonly RadioDecoder _decoder = new();
    private readonly OnboardChannel _channel;
    private readonly Biquad[] _filters;
    private readonly Reverb? _reverb;
    private readonly float _drive, _level;
    private readonly byte[] _bytes = new byte[Rate * 2];
    private readonly byte[] _discard = new byte[Rate * 2];
    private bool _playing;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);

    /// <summary>種類ごとの音量 × 人ごとの音量。</summary>
    public volatile float Gain = 1f;

    /// <summary>ホームと列車の間の音か（範囲の出入りで音量を上げ下げし、こもらせることがある）。</summary>
    public bool Ranged { get; }

    /// <summary>Ranged の音の目指す音量（1 範囲の中、0 範囲の外）。約1秒かけて近づける。</summary>
    public volatile float Target = 1f;

    /// <summary>こもらせるか（自分のゲームのドアが閉まっている・サーバーの印）。約0.3秒かけて切り替える。</summary>
    public volatile bool Muffled;

    /// <summary>サーバーの「こもらせる」の印（駅係員が聞く車内放送で、その列車の扉が閉まっている）。</summary>
    public volatile bool PacketMuffled;

    /// <summary>担当ホームでない列車の放送（小さめ）。</summary>
    public volatile bool Far;

    private const float FadeSeconds = 1f, MuffleSeconds = 0.3f;
    private float _fade, _muffle;

    // こもった音: 低い音だけ残す（ドア越し・車体越しに聞く外の音）
    private readonly Biquad _muffleLow1 = Biquad.LowPass(450, Rate), _muffleLow2 = Biquad.LowPass(450, Rate);

    /// <summary>車内の音の吸い込み（乗車率から。0 空いている 〜 1 満員）。車内放送の響きだけに効く。</summary>
    public float Absorb
    {
        set
        {
            if (_channel == OnboardChannel.Inside && _reverb != null) _reverb.Absorb = value;
        }
    }

    public long LastPacketTick { get; private set; } = Environment.TickCount64;

    /// <param name="radioStrength">トランシーバーの「無線風」の強さ（列車無線と同じ設定。切っていれば null）。</param>
    public OnboardVoice(OnboardChannel channel, SpeakerProfile profile, bool ranged = false, float? radioStrength = null)
    {
        _channel = channel;
        Ranged = ranged;
        _fade = ranged ? 0f : 1f; // ホームと列車の間の音は、聞こえ始めも 0 から上げる（いきなり大きな音で入らないように）
        var p = profile;
        var oh = Math.Min(p.OutsideHigh, 7500); // 16kHz の音声の上限（8kHz）より下に
        var ih = Math.Min(p.InsideHigh, 7500);
        (_filters, _reverb, _drive, _level) = channel switch
        {
            OnboardChannel.Outside or OnboardChannel.Station =>
                (new[] { Biquad.HighPass(p.OutsideLow, Rate), Biquad.HighPass(p.OutsideLow, Rate), Biquad.LowPass(oh, Rate), Biquad.LowPass(oh, Rate) },
                new Reverb(channel == OnboardChannel.Station ? Reverb.Station : Reverb.Platform), p.OutsideDrive, p.Level),
            OnboardChannel.Inside => (new[] { Biquad.HighPass(p.InsideLow, Rate), Biquad.LowPass(ih, Rate) }, new Reverb(Reverb.Car), p.InsideDrive, p.Level),
            // 引き継ぎの会話: 目の前の人の声（スピーカーや電話の音にしない）
            OnboardChannel.Handover => (new[] { Biquad.HighPass(100, Rate) }, (Reverb?)null, 0f, 1f),
            // トランシーバー: 列車無線（RadioVoice）と同じ処理。300〜3000Hz に絞り、軽く歪ませる
            OnboardChannel.Transceiver when radioStrength is { } s =>
                (new[] { Biquad.HighPass(300, Rate), Biquad.HighPass(300, Rate), Biquad.LowPass(3000, Rate), Biquad.LowPass(3000, Rate) },
                (Reverb?)null, 1 + 5 * Math.Clamp(s, 0, 1), 0.9f / 0.85f), // 出力の大きさも RadioVoice（0.9）にそろえる
            OnboardChannel.Transceiver => (Array.Empty<Biquad>(), (Reverb?)null, 0f, 1f),
            _ => (new[] { Biquad.HighPass(300, Rate), Biquad.HighPass(300, Rate), Biquad.LowPass(3400, Rate), Biquad.LowPass(3400, Rate) }, (Reverb?)null, 1.6f, 1f)
        };
    }

    public void AddOpus(byte[] opus)
    {
        var pcm = _decoder.Decode(opus);
        if (pcm == null) return;
        LastPacketTick = Environment.TickCount64;
        _buffer.AddSamples(pcm, 0, pcm.Length);
        // 回線の遅れで 200ms を超えてたまったら、古い方から捨てて 120ms まで戻す
        const int max = Rate * 2 * 200 / 1000, keep = Rate * 2 * 120 / 1000;
        var excess = _buffer.BufferedBytes - keep;
        if (_buffer.BufferedBytes > max && excess > 0) _buffer.Read(_discard, 0, Math.Min(excess & ~1, _discard.Length));
    }

    public int Read(float[] buffer, int offset, int count)
    {
        // 話し始めは 80ms ためてから流す（回線のゆらぎで、すぐ途切れないように）
        if (!_playing && _buffer.BufferedBytes > 0
            && (_buffer.BufferedDuration >= TimeSpan.FromMilliseconds(80) || Environment.TickCount64 - LastPacketTick > 120))
            _playing = true;

        var bytes = Math.Min(count * 2, _bytes.Length);
        var got = _playing ? _buffer.Read(_bytes, 0, bytes) / 2 : 0;
        if (_playing && got < count) _playing = false;
        var gain = Gain;
        var drive = _drive;
        var norm = drive > 0 ? (float)Math.Tanh(drive) : 1f;
        for (var i = 0; i < count; i++)
        {
            var x = i < got ? BitConverter.ToInt16(_bytes, i * 2) / 32768f : 0f;
            foreach (var f in _filters) x = f.Process(x);
            if (drive > 0) x = (float)Math.Tanh(x * drive) / norm * 0.85f; // スピーカーの割れ（古い形式ほど強い）
            x *= _level; // 音圧（新しい形式ほど高い。頭は最後に丸める）
            var dry = x;
            if (_reverb != null) x = _reverb.Process(x);
            if (Ranged)
            {
                // 範囲の出入り: 約1秒で音量を上げ下げする。ドアが閉まっていれば、低い音だけにして小さくする
                var target = Target;
                _fade += Math.Clamp(target - _fade, -1f / (Rate * FadeSeconds), 1f / (Rate * FadeSeconds));
                var muffleTarget = Muffled ? 1f : 0f;
                _muffle += Math.Clamp(muffleTarget - _muffle, -1f / (Rate * MuffleSeconds), 1f / (Rate * MuffleSeconds));
                // こもらせるときは響きを切る（ドア越しに響きだけが残ると耳障り）
                x = x * (1 - _muffle) + dry * _muffle;
                var low = _muffleLow2.Process(_muffleLow1.Process(x));
                x = (x * (1 - _muffle) + low * _muffle * 1.3f) * (1 - 0.35f * _muffle) * _fade;
            }
            buffer[offset + i] = Math.Clamp(x * gain, -1f, 1f);
        }

        return count; // いつも満たして返す（ミキサーから外れないように）
    }
}

/// <summary>簡単な残響（Schroeder: 並列のくし形フィルター4つ＋直列のオールパス2つ。車外放送では、向かいの壁からの返りも足す）。</summary>
internal sealed class Reverb
{
    public sealed record Kind(int[] CombMs, float Feedback, float Damp, float Wet, float Dry, int EchoMs, float EchoGain);

    /// <summary>ホーム: ほどほどの響き（約0.8秒）と、0.18秒後の弱い返り。</summary>
    public static readonly Kind Platform = new([53, 61, 71, 79], 0.66f, 0.40f, 0.22f, 0.95f, 180, 0.12f);

    /// <summary>駅の拡声器: ホームのあちこちのスピーカーから重なって聞こえる、少し長めの響きと、0.22秒後の弱い返り。</summary>
    public static readonly Kind Station = new([59, 67, 73, 83], 0.64f, 0.45f, 0.16f, 0.95f, 220, 0.08f);

    /// <summary>車内: 短い響き（空いているとき。混むほど <see cref="Absorb"/> で短く・こもらせる）。</summary>
    public static readonly Kind Car = new([23, 29, 31, 37], 0.56f, 0.40f, 0.17f, 1f, 0, 0f);

    /// <summary>音の吸い込み（0 そのまま 〜 1 いちばん強い）。響きの長さ・明るさ・量を下げる。</summary>
    public volatile float Absorb;

    private readonly Kind _kind;
    private readonly float[][] _combs;
    private readonly int[] _combPos;
    private readonly float[] _combLow;
    private readonly float[][] _allpass = [new float[Ms(5)], new float[Ms(1.7)]];
    private readonly int[] _apPos = new int[2];
    private readonly float[] _echo;
    private int _echoPos;

    private static int Ms(double ms) => Math.Max(1, (int)(TrainRadioFormat.SampleRate * ms / 1000));

    public Reverb(Kind kind)
    {
        _kind = kind;
        _combs = kind.CombMs.Select(ms => new float[Ms(ms)]).ToArray();
        _combPos = new int[_combs.Length];
        _combLow = new float[_combs.Length];
        _echo = new float[Ms(Math.Max(1, kind.EchoMs))];
    }

    public float Process(float x)
    {
        var absorb = Absorb;
        var feedback = _kind.Feedback * (1 - 0.45f * absorb); // 混むと響きが短くなる
        var damp = _kind.Damp + (0.85f - _kind.Damp) * absorb; // 混むと高い音から先に吸われる
        var wetGain = _kind.Wet * (1 - 0.7f * absorb);
        float wet = 0;
        for (var i = 0; i < _combs.Length; i++)
        {
            var buf = _combs[i];
            var y = buf[_combPos[i]];
            _combLow[i] = y * (1 - damp) + _combLow[i] * damp; // 高い音ほど早く消える
            buf[_combPos[i]] = x + _combLow[i] * feedback;
            if (++_combPos[i] >= buf.Length) _combPos[i] = 0;
            wet += y;
        }

        wet /= _combs.Length;
        for (var i = 0; i < _allpass.Length; i++)
        {
            var buf = _allpass[i];
            var b = buf[_apPos[i]];
            var y = -wet + b;
            buf[_apPos[i]] = wet + b * 0.5f;
            if (++_apPos[i] >= buf.Length) _apPos[i] = 0;
            wet = y;
        }

        var dry = x;
        if (_kind.EchoMs > 0)
        {
            var e = _echo[_echoPos];
            _echo[_echoPos] = x + e * 0.3f;
            if (++_echoPos >= _echo.Length) _echoPos = 0;
            dry += e * _kind.EchoGain;
        }

        return dry * _kind.Dry + wet * wetGain;
    }
}
