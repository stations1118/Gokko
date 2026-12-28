namespace Gokko.Server.Services;

/// <summary>
/// 駅係員のトランシーバー。チャンネル（駅番号の 1〜76）が同じ人に声が届く。
/// 使えるのは、PC のクライアントの駅係員と、ブラウザで電源を入れた乗務員（<see cref="JoinWeb"/>。信号扱いやスマホ）。
/// 同じ社員番号の接続どうしには届けない。ブラウザで入れている間は、同じ社員番号の PC には鳴らさない（二重に聞こえないように）。
/// 1つのチャンネルで同時に送信できるのは1人（押している間だけ）。声が <see cref="Stale"/> 届かなければ、ほかの人が送れる。
/// </summary>
public sealed class StationTransceiver(StationStaffs staffs, TimeProvider? time = null)
{
    public const int MaxChannel = 76;

    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _channels = new();
    private readonly Dictionary<int, (string Id, DateTimeOffset At)> _talkers = new();
    private readonly HashSet<string> _keyed = new(); // 送信ボタンを押して、受け付けられた人（離すまで）
    private readonly Dictionary<string, string> _web = new(); // ブラウザの接続 → 社員番号

    /// <summary>ブラウザの接続が、電源を入れた。</summary>
    public void JoinWeb(string id, string crewId)
    {
        lock (_gate) _web[id] = crewId;
    }

    public bool IsWeb(string id)
    {
        lock (_gate) return _web.ContainsKey(id);
    }

    /// <summary>その社員番号のどれかの接続が送信中。</summary>
    public bool IsCrewTalking(string crewId)
    {
        if (crewId.Length == 0) return false;
        lock (_gate) return _talkers.Keys.Select(Talker).Any(id => id != null && CrewOf(id) == crewId);
    }

    private string CrewOf(string id) => _web.TryGetValue(id, out var crew) ? crew : staffs.CrewOf(id);

    public Gokko.Common.TrainRadioResult SetChannel(string id, int channel)
    {
        if (!IsWeb(id) && !staffs.IsStaff(id)) return new() { Message = "駅係員として参加していません" };
        if (channel is < 1 or > MaxChannel) return new() { Message = "そのチャンネルはありません" };
        lock (_gate)
        {
            if (_channels.GetValueOrDefault(id) != channel) Release(id);
            _channels[id] = channel;
        }

        return new() { Ok = true };
    }

    /// <summary>送信ボタンを押した・離した。押したとき、ほかの人が送信中なら断る。</summary>
    public Gokko.Common.TrainRadioResult Key(string id, bool down)
    {
        lock (_gate)
        {
            if (!down)
            {
                Release(id);
                return new() { Ok = true };
            }

            if (!_channels.TryGetValue(id, out var channel)) return new() { Message = "チャンネルを選んでください" };
            if (Talker(channel) is { } other && other != id) return new() { Message = "使用中です" };
            _talkers[channel] = (id, _time.GetUtcNow());
            _keyed.Add(id);
            return new() { Ok = true };
        }
    }

    /// <summary>この人の声を中継してよいか（送信ボタンを押して、チャンネルを取っている）。よければ、持ち続ける。</summary>
    public bool Voice(string id)
    {
        lock (_gate)
        {
            // 声が一時途切れても、押したままで、ほかの人が取っていなければ続ける
            if (!_keyed.Contains(id) || !_channels.TryGetValue(id, out var channel) || Talker(channel) is { } other && other != id) return false;
            _talkers[channel] = (id, _time.GetUtcNow());
            return true;
        }
    }

    public bool IsTalking(string id)
    {
        lock (_gate) return _channels.TryGetValue(id, out var channel) && Talker(channel) == id;
    }

    /// <summary>この人の声を聞く接続（同じチャンネルの、ほかの社員番号の人）。</summary>
    public List<string> Listeners(string id)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(id, out var channel)) return new List<string>();
            var mine = CrewOf(id);
            var onWeb = _web.Values.ToHashSet();
            return _channels.Where(kv => kv.Value == channel && kv.Key != id).Select(kv => kv.Key)
                .Where(to => CrewOf(to) is var crew && (crew.Length == 0 || crew != mine && (_web.ContainsKey(to) || !onWeb.Contains(crew))))
                .ToList();
        }
    }

    /// <summary>その人から見た状態（チャンネル（0 は未選択）・ほかの人が送信中・自分が送信中）。</summary>
    public (int Channel, bool Busy, bool Sending) StateOf(string id)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(id, out var channel)) return (0, false, false);
            var talker = Talker(channel);
            return (channel, talker != null && talker != id, talker == id);
        }
    }

    public void Remove(string id)
    {
        lock (_gate)
        {
            Release(id);
            _channels.Remove(id);
            _web.Remove(id);
        }
    }

    private string? Talker(int channel) => _talkers.TryGetValue(channel, out var t) && _time.GetUtcNow() - t.At < Stale ? t.Id : null;

    private void Release(string id)
    {
        _keyed.Remove(id);
        foreach (var channel in _talkers.Where(kv => kv.Value.Id == id).Select(kv => kv.Key).ToList()) _talkers.Remove(channel);
    }
}
