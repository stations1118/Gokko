using System.Collections.Concurrent;

namespace Gokko.Server.Services;

/// <summary>
/// スマホの車掌盤（/conductor-phone）の接続と社員番号の対応だけを覚える。1人1台（同じ社員番号で2台目が入ったら、前のスマホを外す）。
/// 計算・保存はしない（操作と状態は ConductorPhoneHub・CrewHub がそのまま渡す）。
/// </summary>
public sealed class ConductorPhones
{
    private readonly ConcurrentDictionary<string, string> _crewOfPhone = new();
    private readonly object _lock = new();

    /// <summary>スマホを加える。同じ社員番号の前のスマホがあれば外して、その接続を返す。</summary>
    public string? Add(string connectionId, string crewId)
    {
        lock (_lock)
        {
            var old = _crewOfPhone.FirstOrDefault(kv => kv.Value == crewId && kv.Key != connectionId).Key;
            if (old != null) _crewOfPhone.TryRemove(old, out _);
            _crewOfPhone[connectionId] = crewId;
            return old;
        }
    }

    /// <summary>スマホを外す。外したスマホの社員番号を返す（覚えていなければ null）。</summary>
    public string? Remove(string connectionId)
    {
        lock (_lock) return _crewOfPhone.TryRemove(connectionId, out var crewId) ? crewId : null;
    }

    public string? CrewOf(string connectionId) => _crewOfPhone.TryGetValue(connectionId, out var crewId) ? crewId : null;

    /// <summary>その社員番号のスマホ（なければ null）。</summary>
    public string? PhoneOf(string crewId) => crewId.Length == 0 ? null : _crewOfPhone.FirstOrDefault(kv => kv.Value == crewId).Key;
}
