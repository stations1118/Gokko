using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Gokko.Common;
using Vosk;

namespace Gokko.Client;

/// <summary>
/// 駅名だけに絞った聞き取り（Vosk の grammar）。司令機で、ふつうの聞き取りと同じ声を並べて聞き、抑止の駅を拾う（<see cref="RadioStations"/>）。
/// Vosk の C# の部品は grammar の文字列を Windows の文字コードで渡すため日本語が化ける。そこで libvosk を UTF-8 のバイト列で直接呼ぶ。
/// 使えなければ（部品の作りが変わったときなど）何も拾わないだけで、ふつうの聞き取りはそのまま動く。
/// </summary>
internal sealed class StationListener : IDisposable
{
    [DllImport("libvosk")] private static extern IntPtr vosk_recognizer_new_grm(HandleRef model, float sampleRate, byte[] grammar);
    [DllImport("libvosk")] private static extern bool vosk_recognizer_accept_waveform_s(IntPtr recognizer, short[] data, int length);
    [DllImport("libvosk")] private static extern IntPtr vosk_recognizer_final_result(IntPtr recognizer);
    [DllImport("libvosk")] private static extern void vosk_recognizer_reset(IntPtr recognizer);
    [DllImport("libvosk")] private static extern void vosk_recognizer_free(IntPtr recognizer);

    private IntPtr _recognizer;

    /// <summary>作れなければ null。</summary>
    public static StationListener? TryCreate(Model model)
    {
        try
        {
            // Vosk 0.3.38 の Model は、libvosk のモデルを private の handle に持っている
            if (typeof(Model).GetField("handle", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(model) is not HandleRef handle) return null;
            var recognizer = vosk_recognizer_new_grm(handle, TrainRadioFormat.SampleRate, Encoding.UTF8.GetBytes(RadioStations.Grammar() + "\0"));
            return recognizer == IntPtr.Zero ? null : new StationListener { _recognizer = recognizer };
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void Feed(short[] samples)
    {
        if (_recognizer != IntPtr.Zero) vosk_recognizer_accept_waveform_s(_recognizer, samples, samples.Length);
    }

    /// <summary>ひとことの終わり: 拾えた駅名（なければ null）。次のひとことのために聞き直す。</summary>
    public string? End()
    {
        if (_recognizer == IntPtr.Zero) return null;
        var json = Marshal.PtrToStringUTF8(vosk_recognizer_final_result(_recognizer)) ?? "";
        vosk_recognizer_reset(_recognizer);
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("text", out var text) ? RadioStations.FromGrammar(text.GetString()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        if (_recognizer == IntPtr.Zero) return;
        vosk_recognizer_free(_recognizer);
        _recognizer = IntPtr.Zero;
    }
}
