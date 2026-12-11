namespace Gokko.Server.Services;

/// <summary>
/// スマホの列車無線（受話器）。スマホの画面でログインした社員番号と同じ番号で、PC のクライアントから
/// 運転士・車掌として参加している接続を探して結ぶ。
/// ・同じ社員番号で PC が2つ参加しているときは、新しく参加した方に結ぶ
/// ・同じ社員番号でスマホを2つ開いたときは、新しく開いた方を使う（前のスマホには「つなぎ替えました」と出す）
/// ・司令員は対象外
/// ・文字だけのスマホ（マイク・音を使わない）は、受話器とは別に数える。何台でも開け、受話器と入れ替わらず、PC のマイクと音もそのまま
///   （<see cref="Links"/>・<see cref="HasPhone"/> には入れない。<see cref="PcOf"/> では結ぶ）
/// 結びつきは覚えず、PC の参加が変わるたびに探し直す（PC が抜ければ、そのまま「参加していません」になる）。
/// </summary>
public sealed class RadioPhones(PlayerRegistry players, CrewRelay relay)
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _phones = new(); // スマホの接続ID → 社員番号
    private readonly Dictionary<string, string> _current = new(); // 社員番号 → いま使うスマホの接続ID
    private readonly HashSet<string> _textOnly = new(); // 文字だけのスマホの接続ID

    /// <summary>スマホがひとつもないか（音声の中継で、探す手間を省く）。</summary>
    public bool IsEmpty
    {
        get { lock (_gate) return _phones.Count == 0; }
    }

    /// <summary>スマホを加える。同じ社員番号の前のスマホ（受話器）があれば、その接続ID を返す。文字だけのスマホは入れ替えない。</summary>
    public string? Add(string phoneId, string crewId, bool textOnly = false)
    {
        lock (_gate)
        {
            _phones[phoneId] = crewId;
            if (textOnly)
            {
                _textOnly.Add(phoneId);
                return null;
            }

            _textOnly.Remove(phoneId);
            var old = _current.GetValueOrDefault(crewId);
            _current[crewId] = phoneId;
            return old != null && old != phoneId ? old : null;
        }
    }

    public void Remove(string phoneId)
    {
        lock (_gate)
        {
            _textOnly.Remove(phoneId);
            if (!_phones.Remove(phoneId, out var crewId)) return;
            if (_current.GetValueOrDefault(crewId) == phoneId) _current.Remove(crewId);
        }
    }

    public bool IsPhone(string phoneId)
    {
        lock (_gate) return _phones.ContainsKey(phoneId);
    }

    /// <summary>文字だけのスマホか。</summary>
    public bool IsTextOnly(string phoneId)
    {
        lock (_gate) return _textOnly.Contains(phoneId);
    }

    /// <summary>参加しているスマホ（接続ID → 社員番号）。</summary>
    public Dictionary<string, string> Phones()
    {
        lock (_gate) return new Dictionary<string, string>(_phones);
    }

    /// <summary>同じ社員番号のスマホに置き換えられたか。</summary>
    public bool IsReplaced(string phoneId)
    {
        lock (_gate) return !_textOnly.Contains(phoneId) && _phones.TryGetValue(phoneId, out var crewId) && _current.GetValueOrDefault(crewId) != phoneId;
    }

    /// <summary>社員番号ごとの、PC の参加（運転士・車掌）のうち新しいもの。</summary>
    private Dictionary<string, string> Pcs()
    {
        var best = new Dictionary<string, (string Id, DateTime At)>();
        void Consider(string crewId, string id, DateTime at)
        {
            if (crewId.Length == 0) return;
            if (!best.TryGetValue(crewId, out var b) || at > b.At) best[crewId] = (id, at);
        }

        foreach (var p in players.Snapshot())
            if (!PlayerRegistry.IsVirtual(p.ConnectionId)) Consider(p.CrewId, p.ConnectionId, p.JoinedUtc);
        foreach (var c in relay.Conductors()) Consider(c.CrewId, c.ConnectionId, c.JoinedUtc);
        return best.ToDictionary(kv => kv.Key, kv => kv.Value.Id);
    }

    /// <summary>いま結んでいる組（PC の接続ID → スマホの接続ID）。スマホがなければ空。</summary>
    public Dictionary<string, string> Links()
    {
        Dictionary<string, string> current;
        lock (_gate)
        {
            if (_current.Count == 0) return new();
            current = new Dictionary<string, string>(_current);
        }

        var pcs = Pcs();
        var links = new Dictionary<string, string>();
        foreach (var (crewId, phone) in current)
            if (pcs.TryGetValue(crewId, out var pc)) links[pc] = phone;
        return links;
    }

    /// <summary>このスマホに結んでいる PC の接続ID。なければ null。</summary>
    public string? PcOf(string phoneId)
    {
        string crewId;
        lock (_gate)
        {
            if (!_phones.TryGetValue(phoneId, out var id) || (!_textOnly.Contains(phoneId) && _current.GetValueOrDefault(id) != phoneId)) return null;
            crewId = id;
        }

        return Pcs().GetValueOrDefault(crewId);
    }

    /// <summary>スマホごとの、結んでいる PC の接続ID（受話器・文字だけの両方。置き換えられた受話器と、PC が参加していないスマホは入れない）。</summary>
    public Dictionary<string, string> PcOfPhones()
    {
        List<(string Phone, string CrewId)> usable;
        lock (_gate)
        {
            if (_phones.Count == 0) return new();
            usable = _phones.Where(kv => _textOnly.Contains(kv.Key) || _current.GetValueOrDefault(kv.Value) == kv.Key)
                .Select(kv => (kv.Key, kv.Value)).ToList();
        }

        var pcs = Pcs();
        var result = new Dictionary<string, string>();
        foreach (var (phone, crewId) in usable)
            if (pcs.TryGetValue(crewId, out var pc)) result[phone] = pc;
        return result;
    }

    /// <summary>この PC にスマホを結んでいるか（そのあいだ、PC のマイクからの音声は捨てる）。</summary>
    public bool HasPhone(string pcId) => !IsEmpty && Links().ContainsKey(pcId);
}
