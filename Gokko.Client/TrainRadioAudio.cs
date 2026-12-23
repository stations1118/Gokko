using System.Threading.Channels;
using Gokko.Common;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Gokko.Client;

/// <summary>
/// 列車無線の音。自分が通話の当事者の間だけマイクを開いて送り、聞こえる通話の音声を、話している人ごとに流す。
/// ・マイク: エコー除去（選んだとき）→ 感度 → ノイズゲート（小さい音は送らない）
/// ・受話: 人ごとの音量 × 受話音量。無線風の音（選んだとき）。防護無線の受報中は小さくする
/// （共同制作者の「列車無線」のパーツをもとに、音の設定を足したもの）
/// </summary>
public sealed class TrainRadioAudio : VoiceAudioBase, ISoundSettingsAudio
{
    /// <summary>マイクの感度（ブースト）の上限（10倍 = +20dB）。</summary>
    public const float MaxMicGain = 10f;

    private float _agc = 1f;

    private readonly Dictionary<string, RadioVoice> _voices = new(); // 話した人の接続ID → 声
    private readonly RingTone _ring = new();
    private readonly ChimeTone _chime = new();
    private long _chimeCallId;
    private readonly ChimeTone _answerChime = new();
    private string _answerKey = "";

    private volatile bool _micWanted;
    private volatile bool _held;
    private volatile bool _micTest;

    private volatile TrainRadioState? _state;
    private volatile float _duck = 1f;
    private volatile float _micLevel;
    private volatile string _micKind = "";

    /// <summary>保留: 通話はつないだまま、自分の声だけ送らない（受話はそのまま）。通話が終われば解除する。</summary>
    public bool Hold
    {
        get => _held;
        set => _held = value && _state is { MyCall: not null, PhoneLinked: false };
    }

    /// <summary>聞き取り（自動の相手と話すとき）。無線機の画面が入れる。null なら聞き取らない。</summary>
    public RadioListener? Listener { get; set; }

    /// <summary>マイクの大きさ（感度をかけたあと。0〜1）。</summary>
    public float MicLevel => _micLevel;

    /// <summary>受話の大きさ（0〜1）。</summary>
    public float ReceiveLevel { get; private set; }

    /// <summary>マイクを開いているか。</summary>
    public bool MicrophoneOpen => _mic != null;

    /// <summary>マイクの種類（「エコー除去あり」など）。</summary>
    public string MicKind => _micKind;

    /// <summary>音の設定の画面: 通話していなくてもマイクを開いて、大きさを見る（送らない）。</summary>
    public bool MicTest
    {
        get => _micTest;
        set => _micTest = value;
    }

    public TrainRadioAudio(ServerLink server, RadioSettings settings) : base(server, settings)
    {
        _server.RadioAudioReceived += Receive;
    }

    protected override string OutputDeviceId => _settings.RadioOutputDeviceId ?? "";

    /// <summary>無線機の画面から 50ms ごとに呼ぶ。状態に合わせてマイク・呼出音・声をそろえる。</summary>
    public void Synchronize(TrainRadioState? state, bool online, bool protectionAlarm)
    {
        if (_disposed) return;
        _state = online ? state : null;
        _online = online;
        _duck = protectionAlarm ? .18f : 1f;
        _micLevel *= .8f;

        EnsureOutput("受話の音を出せません: ", _ring, _chime, _answerChime);
        var volume = Math.Clamp(_settings.Volume, 0, 1);

        // 声: 聞こえる通話の話し手だけ残す。人ごとの音量・無線風をかけ直す
        var speakers = new Dictionary<string, TrainRadioSpeaker>();
        var mine = new HashSet<string>(); // 自分の通話（自分が話している通話・一斉通告）の話し手
        foreach (var call in _state?.Audible ?? new())
        {
            var own = call.Id == _state?.MyCall?.Id; // 自分が話者として入っている通話（一斉通告に応答中も）
            foreach (var s in Speakers(call))
            {
                speakers[s.Id] = s;
                if (own) mine.Add(s.Id);
            }
        }

        _mine = mine;

        float level = 0;
        lock (_gate)
        {
            foreach (var (id, voice) in _voices.ToList())
            {
                if (!speakers.TryGetValue(id, out var who) && Environment.TickCount64 - voice.LastPacketTick > 1000)
                {
                    _mixer?.RemoveMixerInput(voice);
                    _voices.Remove(id);
                    continue;
                }

                voice.Gain = VoiceGain(id, who?.Key ?? "");
                voice.Effect = _settings.RadioEffect;
                voice.Strength = _settings.EffectStrength;
                level = Math.Max(level, voice.TakePeak());
            }
        }

        ReceiveLevel = Math.Max(level, ReceiveLevel * .8f);

        // 名前を覚える（人ごとの音量の画面に出す）
        foreach (var s in speakers.Values)
            if (s.Key.Length > 0 && s.Id != _state?.SelfId)
            {
                _settings.SpeakerNames[s.Key] = s.Name.Length > 0 ? s.Name : s.Label;
                _settings.SpeakerLabels[s.Key] = s.Label;
            }

        // 一斉通告の開始チャイム: 新しい一斉通告が聞こえ始めたら、全員で1回鳴らす（流す司令員にも、途中から参加した人にも）
        if (_state?.Audible.FirstOrDefault(c => c.IsBroadcast) is { } broadcast && broadcast.Id != _chimeCallId)
        {
            _chimeCallId = broadcast.Id;
            _chime.Start(broadcast.DispatchNotice);
        }

        _chime.Gain = volume * _duck; // 防護受報中は小さく（防護の警報を優先）

        // 呼出に応答して通話が始まった（どちらからの呼出でも）: 当事者の乗務員と司令員で1回鳴らす（スマホが受話器なら、スマホで鳴る）
        if (_state is { MyCall: { AnsweredId: > 0 } answered } s0
            && (answered.Caller?.Id == s0.SelfId || answered.Dispatcher.Id == s0.SelfId)
            && $"{s0.SelfId}/{answered.AnsweredId}" is var key && key != _answerKey)
        {
            _answerKey = key;
            if (!s0.PhoneLinked) _answerChime.Start(false);
        }

        _answerChime.Gain = volume * _duck;
        var myBroadcast = _state?.MyCall is { IsBroadcast: true };

        // 呼出音: 司令員に、応答待ちの呼出があるとき（通話中は小さく。一斉通告中は鳴らさない）
        // 運転士・車掌には、司令員からの個別呼出の着信音
        var ringing = online && ((_state is { IsDispatcher: true, Requests.Count: > 0 } && !myBroadcast) || _state?.Incoming != null);
        _ring.Gain = ringing && !_answerChime.Playing ? (_state!.MyCall != null ? .18f : .65f) * volume * _duck : 0f;

        // マイク: 自分が通話の当事者のとき（一斉通告なら司令員だけ。チャイムを待たずにすぐ開く）。音の設定のテスト中も開く
        _micWanted = online && _state?.MyCall != null && !_state.PhoneLinked; // スマホを受話器にしているあいだは開かない
        var open = _micWanted || _micTest;
        if (open && _mic == null && Environment.TickCount64 >= _micRetryTick) StartMicrophone("（Windows の設定で、マイクの使用を許可してください）");
        if (!open && _mic != null) StopMicrophone();
        // 通話が終わったら（スマホへの切り替えも）保留を解除する。状態が一時的に届かないだけでは解除しない（切断は Suspend で解除）
        if (_state != null && (_state.MyCall == null || _state.PhoneLinked)) _held = false;
        if (!_micWanted || _held) _transmitting = false;
    }

    private static IEnumerable<TrainRadioSpeaker> Speakers(TrainRadioCall call)
    {
        yield return call.Dispatcher;
        if (call.Caller != null) yield return call.Caller;
        foreach (var r in call.Responders) yield return r; // 一斉通告に応答した人
    }

    private volatile HashSet<string> _mine = new();

    /// <summary>声の大きさ: 話者として入っている通話なら受話音量、聞いているだけなら ListenVolume。× 人ごとの音量。防護受報中は小さく。</summary>
    private float VoiceGain(string senderId, string key) =>
        Math.Clamp(_mine.Contains(senderId) ? _settings.Volume : _settings.ListenVolume, 0, 1) * _duck * SpeakerVolume(key);

    /// <summary>人ごとの音量（社員番号ごと。なければ 1）。</summary>
    public float SpeakerVolume(string key) =>
        key.Length > 0 && _settings.SpeakerVolumes.TryGetValue(key, out var v) ? Math.Clamp(v, 0, 2) : 1f;

    /// <summary>エコー除去の入・切を変えたとき: マイクを開き直す。</summary>
    public void ReopenMicrophone()
    {
        StopMicrophone();
        _micRetryTick = 0;
    }

    // ---- マイク ----

    private protected override void OnMicrophoneOpened(IRadioMicrophone mic, string note)
    {
        _micKind = mic.Kind;
        base.OnMicrophoneOpened(mic, note);
    }

    protected override void OnMicrophoneClosed() => _micLevel = 0;

    /// <summary>
    /// マイクの 40ms 分: 感度（ブースト）をかけ、ノイズゲートを通ったものだけ送る。
    /// 自動で音量をそろえる（AGC）が入なら、送る声を目安の大きさまで持ち上げる（大きすぎれば下げる）。最後に、割れないように頭を丸め、Opus で圧縮する。
    /// </summary>
    private protected override void OnFrame(byte[] pcm, RadioEncoder encoder, Channel<byte[]> frames)
    {
        var gain = Math.Clamp(_settings.MicGain, 0.25f, MaxMicGain);
        var n = pcm.Length / 2;
        var x = new float[n];
        var peak = ReadSamples(pcm, gain, x);

        _micLevel = Math.Max(_micLevel, Math.Min(peak, 1f));
        var now = Environment.TickCount64;
        if (peak >= _settings.Gate) _gateOpenUntil = now + (long)GateHold.TotalMilliseconds;
        var open = now < _gateOpenUntil;
        _transmitting = open && _micWanted && !_held;
        if (!_transmitting)
        {
            Listener?.End(); // ひとことが終わった: 聞き取った文を送る
            return;
        }

        // 声の山が目安（0.4）になるように。上げるのはゆっくり、下げるのは速く（急に大声を出しても割れにくい）
        _agc = _settings.AutoGain ? StepAgc(_agc, peak) : 1f;

        var samples = new short[n];
        for (var i = 0; i < n; i++)
            samples[i] = (short)Math.Clamp(SoftLimit(x[i] * _agc) * 32767f, short.MinValue, short.MaxValue);

        var packet = encoder.Encode(samples);
        if (packet != null) frames.Writer.TryWrite(packet);

        // 相手が声（自動運転列車・自動の司令）のあいだは、送る声と同じものを聞き取りにも渡す。
        // 相手の声が聞こえている間は渡さない（スピーカーの声をマイクが拾い、列車の復唱「運転再開、了解しました」を新しい指示と読まないように）
        if (_state is { ListenForVoice: true, MyCall: { } call } && now - Interlocked.Read(ref _voicePartnerHeardAt) > 300) Listener?.Feed(call.Id, samples);
        else Listener?.End();
    }

    protected override Task? SendFrameAsync(byte[] opus, CancellationToken ct)
    {
        var call = _state?.MyCall;
        if (call == null || !_online || !_server.HasFreshState) return null;
        return _server.SendRadioAudioAsync(new TrainRadioPacket { SessionId = call.Id, Opus = opus }, ct);
    }

    // ---- 受話 ----

    private long _voicePartnerHeardAt; // 自動の相手（自動運転列車・自動の司令）の声が最後に届いたとき（TickCount64）

    private void Receive(TrainRadioPacket packet)
    {
        if (_disposed || !_online) return;
        var state = _state;
        if (state == null || packet.Opus is not { Length: > 0 and <= TrainRadioFormat.MaxPacketBytes } || packet.SenderId == state.SelfId) return;
        if (packet.SessionId == state.MyCall?.Id && packet.SenderId.StartsWith("voice:", StringComparison.Ordinal)) // 声の参加者の ID（サーバーの TrainRadio.VoicePrefix）
            Interlocked.Exchange(ref _voicePartnerHeardAt, Environment.TickCount64);
        var call = state.Audible.FirstOrDefault(c => c.Id == packet.SessionId);
        var who = packet.SenderId == call?.Dispatcher.Id ? call.Dispatcher
            : packet.SenderId == call?.Caller?.Id ? call.Caller
            : call?.Responders.FirstOrDefault(r => r.Id == packet.SenderId);
        if (who == null) return;

        lock (_gate)
        {
            if (_mixer == null) return;
            if (!_voices.TryGetValue(packet.SenderId, out var voice))
            {
                voice = new RadioVoice
                {
                    Gain = VoiceGain(packet.SenderId, who.Key),
                    Effect = _settings.RadioEffect, Strength = _settings.EffectStrength
                };
                _voices[packet.SenderId] = voice;
                _mixer.AddMixerInput(voice);
            }

            voice.AddOpus(packet.Opus);
        }
    }

    /// <summary>切断したとき: マイクと受話を止める。</summary>
    public void Suspend()
    {
        _held = false;
        Synchronize(null, false, false);
        RemoveVoices(_voices);
    }

    protected override void Unsubscribe() => _server.RadioAudioReceived -= Receive;
}
