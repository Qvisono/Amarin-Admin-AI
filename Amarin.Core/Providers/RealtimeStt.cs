using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Amarin.Core;

/// <summary>
/// У OpenRouter один адрес для нескольких несовместимых протоколов. По слову realtime
/// отличить распознавание от озвучки или разговора нельзя. Вариант :free сохраняем целиком.
/// </summary>
internal sealed record RealtimeStt(AudioModel Model, bool IsVoxtral)
{
    internal static readonly IReadOnlyList<RealtimeStt> Models =
    [
        Create("inworld/inworld-stt-1.5-realtime:free", "Inworld STT 1.5 Realtime (free)"),
        Create("inworld/inworld-stt-1.5-realtime", "Inworld STT 1.5 Realtime"),
        Create("inworld/inworld-stt-1", "Inworld STT 1 Realtime"),
        Create("mistralai/voxtral-mini-transcribe-realtime-3-1", "Voxtral Mini Realtime 3.1", voxtral: true),
        Create("mistralai/voxtral-mini-transcribe-realtime-3", "Voxtral Mini Realtime 3", voxtral: true)
    ];

    private static RealtimeStt Create(string id, string name, bool voxtral = false) =>
        new(new AudioModel(ModelRef.Qualify(LlmProvider.OpenRouter, id), name, LlmProvider.OpenRouter, [], null), voxtral);

    internal static RealtimeStt? Find(string? id) =>
        Models.FirstOrDefault(entry => string.Equals(entry.Model.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    internal byte[] Configure(string? language)
    {
        var settings = IsVoxtral
            ? new JsonObject
            {
                ["type"] = "session.update",
                ["audio_format"] = new JsonObject { ["encoding"] = "pcm_s16le", ["sample_rate"] = WavFile.SampleRate }
            }
            : new JsonObject
            {
                ["audioEncoding"] = "LINEAR16",
                ["sampleRateHertz"] = WavFile.SampleRate,
                ["numberOfChannels"] = 1
            };
        if (!string.IsNullOrWhiteSpace(language))
        {
            settings["language"] = language.Trim();
        }

        // Модель выбирает URL соединения. Inworld ждёт только параметры звука, без modelId.
        var frame = IsVoxtral ? settings : new JsonObject { ["audioProtocol"] = "BINARY", ["transcribeConfig"] = settings };
        return Encoding.UTF8.GetBytes(frame.ToJsonString());
    }

    internal ReadOnlyMemory<byte> Finish => IsVoxtral
        ? "{\"type\":\"input_audio.end\"}"u8.ToArray()
        : "{\"closeStream\":{}}"u8.ToArray();
}

/// <summary>Состояние одной диктовки. В поле ввода попадает только подтверждённый текст.</summary>
internal sealed class RealtimeTranscript(RealtimeStt model, Action<string>? preview)
{
    private readonly StringBuilder _confirmed = new();
    private string _interim = "";

    internal decimal? EstimatedUsd { get; private set; }
    internal bool Done { get; private set; }

    internal string Result =>
        _interim.Length > 0 || (model.IsVoxtral && !Done)
            ? throw Incomplete()
            : _confirmed.ToString().Trim();

    internal static VeniceApiException Incomplete() => new(Loc.Get("S.Voice.StreamInterrupted"));

    internal void Accept(JsonElement frame)
    {
        if (frame.ValueKind != JsonValueKind.Object)
        {
            throw Incomplete();
        }

        var type = Text(frame, "type");
        if (type == "error" || frame.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
        {
            throw new VeniceApiException(Loc.Get("S.Voice.StreamRejected"));
        }

        if (type == "openrouter.session.cost" && frame.TryGetProperty("cost_dollars", out var amount) &&
            decimal.TryParse(amount.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var usd) && usd >= 0)
        {
            // OpenRouter присылает нарастающую оценку за всё соединение.
            EstimatedUsd = usd;
        }
        else if (model.IsVoxtral)
        {
            if (type == "transcription.text.delta" && Text(frame, "text") is { } delta)
            {
                _confirmed.Append(delta);
                preview?.Invoke(_confirmed.ToString());
            }
            else if (type == "transcription.done" && Text(frame, "text") is { } text)
            {
                _confirmed.Clear().Append(text);
                Done = true;
            }
        }
        else if (frame.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object &&
                 result.TryGetProperty("transcription", out var segment) && segment.ValueKind == JsonValueKind.Object)
        {
            // Inworld присылает фразу целиком при каждом уточнении, а пауза завершает только эту фразу.
            _interim = Text(segment, "transcript")?.Trim() ?? "";
            if (_interim.Length > 0 && _confirmed.Length > 0)
            {
                _interim = " " + _interim;
            }

            if (segment.TryGetProperty("isFinal", out var final) && final.ValueKind == JsonValueKind.True)
            {
                _confirmed.Append(_interim);
                _interim = "";
            }

            preview?.Invoke(_confirmed.ToString() + _interim);
        }
    }

    private static string? Text(JsonElement frame, string name) =>
        frame.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
