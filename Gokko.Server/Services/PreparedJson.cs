using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gokko.Server.Services;

/// <summary>
/// 先に JSON にしておいた値。応答の一部として何度も出すもの（大きくて、めったに変わらないもの）を、応答のたびに JSON にし直さないために使う。
/// JSON にすると、元の値をそのまま JSON にしたときと同じ中身になる。
/// </summary>
[JsonConverter(typeof(Converter))]
public sealed class PreparedJson(object value)
{
    // API の応答（ConfigureHttpJsonOptions の既定）と同じ書き方
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly byte[] _json = JsonSerializer.SerializeToUtf8Bytes(value, Options);

    private sealed class Converter : JsonConverter<PreparedJson>
    {
        public override PreparedJson Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, PreparedJson value, JsonSerializerOptions options) => writer.WriteRawValue(value._json, skipInputValidation: true);
    }
}
