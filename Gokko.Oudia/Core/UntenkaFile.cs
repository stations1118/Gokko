using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gokko.Oudia;

/// <summary>運転課の画面で読み込む JSON。列車の項目は、サーバーの TempTrains.TrainSpec・StopSpec と同じ。</summary>
public sealed class UntenkaFile
{
    public const string FormatName = "gokko-untenka";

    public string Format { get; set; } = FormatName;
    public int Version { get; set; } = 1;
    /// <summary>元にした所定ダイヤのバージョン。</summary>
    public string Base { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Overnight { get; set; }
    public List<Train> Trains { get; set; } = new();

    public sealed class Train
    {
        public string Number { get; set; } = "";
        public string Unyo { get; set; } = "";
        public string Type { get; set; } = "";
        public string Label { get; set; } = "";
        public string Dest { get; set; } = "";
        public int Cars { get; set; }
        public bool Base { get; set; }
        public string From { get; set; } = "";
        public string TurnHow { get; set; } = "";
        public string TurnNext { get; set; } = "";
        public string? TurnTime { get; set; }
        public string TurnVia { get; set; } = "";
        public string Cancel { get; set; } = "";
        public string CancelAt { get; set; } = "";
        public string SwapFrom { get; set; } = "";
        public List<Stop> Stops { get; set; } = new();
    }

    public sealed class Stop
    {
        [JsonPropertyName("st")] public string St { get; set; } = "";
        [JsonPropertyName("stop")] public string Kind { get; set; } = "通";
        public string? Arr { get; set; }
        public string? Dep { get; set; }
        public int? Track { get; set; }
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}
