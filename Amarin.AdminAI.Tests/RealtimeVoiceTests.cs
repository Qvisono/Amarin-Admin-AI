using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

public sealed class RealtimeVoiceTests
{
    internal const string Inworld = "openrouter:inworld/inworld-stt-1.5-realtime:free";
    private static readonly ApiCredential Key = new(LlmProvider.OpenRouter, "test-or");

    [Fact]
    public void Realtime_choices_are_only_in_openrouter_transcription_even_without_a_loaded_catalog()
    {
        using var http = new HttpClient(new RealtimeSocketHandler());
        var catalog = new AudioModelCatalog(http);
        var choices = catalog.Choices(AudioKind.Transcription, LlmProvider.OpenRouter).ToList();
        var model = Assert.Single(choices, entry => entry.Id == Inworld);
        Assert.Contains("free", model.Name, StringComparison.OrdinalIgnoreCase);
        Assert.Same(model, catalog.Find(AudioKind.Transcription, Inworld));
        Assert.Contains(choices, entry => entry.Id == "openrouter:inworld/inworld-stt-1");
        Assert.Contains(choices, entry => entry.Id == "openrouter:inworld/inworld-stt-1.5-realtime");
        Assert.Empty(catalog.Choices(AudioKind.Speech, LlmProvider.OpenRouter));
        Assert.Empty(catalog.Choices(AudioKind.Transcription, LlmProvider.Venice));
        Assert.Null(RealtimeStt.Find("openrouter:inworld/inworld-stt-1.5"));
        Assert.Null(RealtimeStt.Find("openrouter:inworld/inworld-tts-2-realtime:free"));
        Assert.Null(RealtimeStt.Find("inworld/inworld-stt-1.5-realtime:free"));
    }

    [Theory]
    [InlineData(VoiceEngine.Auto, false, true, true)]
    [InlineData(VoiceEngine.Auto, true, true, false)]
    [InlineData(VoiceEngine.Cloud, true, true, true)]
    [InlineData(VoiceEngine.Local, false, true, false)]
    [InlineData(VoiceEngine.Cloud, false, false, false)]
    public void Recording_follows_the_selected_route(VoiceEngine engine, bool local, bool key, bool live)
    {
        var settings = new AppSettings { VoiceModel = Inworld, VoiceEngine = engine };
        var chosen = VoiceAvailability.RealtimeModel(settings, CultureInfo.GetCultureInfo("ru-RU"), _ => local, _ => key);
        Assert.Equal(live ? Inworld : null, chosen?.Model.Id);
    }

    [Fact]
    public async Task Microphone_sends_pcm_while_recording_and_waits_for_the_last_final_after_close_stream()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var handler = new RealtimeSocketHandler();
        using var http = new HttpClient(handler);
        var charges = new List<(string Key, VeniceCost Cost, string Sku)>();
        var guard = new List<ApiCredential>();
        var client = new VeniceClient(http, new AgentOptions
        {
            ApiKey = "test-venice",
            SpendGate = (key, _) => { guard.Add(key); return Task.CompletedTask; },
            SpendSink = (secret, cost, sku) => charges.Add((secret, cost, sku))
        });
        var audio = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var previews = Channel.CreateUnbounded<string>();
        var task = client.TranscribeRealtimeAsync(audio.Reader.ReadAllAsync(), RealtimeStt.Find(Inworld)!, "ru", Key,
            text => previews.Writer.TryWrite(text), token);

        using var config = JsonDocument.Parse(await handler.ReadTextAsync(token));
        Assert.Equal(Key, Assert.Single(guard));
        var request = handler.Request!;
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("openrouter.ai", request.RequestUri!.Host);
        Assert.Equal("/api/alpha/realtime?model=inworld%2Finworld-stt-1.5-realtime%3Afree", request.RequestUri.PathAndQuery);
        Assert.Equal("Bearer test-or", request.Headers.Authorization?.ToString());
        Assert.Null(http.DefaultRequestHeaders.Authorization);
        Assert.Equal("BINARY", config.RootElement.GetProperty("audioProtocol").GetString());
        var format = config.RootElement.GetProperty("transcribeConfig");
        Assert.False(format.TryGetProperty("modelId", out _));
        Assert.Equal("LINEAR16", format.GetProperty("audioEncoding").GetString());
        Assert.Equal(16000, format.GetProperty("sampleRateHertz").GetInt32());
        Assert.Equal(1, format.GetProperty("numberOfChannels").GetInt32());
        Assert.Equal("ru", format.GetProperty("language").GetString());

        await audio.Writer.WriteAsync(new byte[] { 1, 2 }, token);
        Assert.Equal([1, 2], await handler.ReadAsync(WebSocketMessageType.Binary, token));
        await handler.WriteAsync("""{"result":{"speechStarted":{}}}""", token);
        await handler.WriteAsync("""{"result":{"transcription":{"transcript":"При","isFinal":false}}}""", token);
        Assert.Equal("При", await previews.Reader.ReadAsync(token));
        await handler.WriteAsync("""{"result":{"transcription":""", token, end: false);
        await handler.WriteAsync("""{"transcript":"Привет!","isFinal":true}}}""", token);
        Assert.Equal("Привет!", await previews.Reader.ReadAsync(token));
        await handler.WriteAsync("""{"result":{"transcription":{"transcript":"Как"}}}""", token);
        Assert.Equal("Привет! Как", await previews.Reader.ReadAsync(token));
        Assert.False(task.IsCompleted);

        await audio.Writer.WriteAsync(new byte[] { 3, 4 }, token);
        audio.Writer.Complete();
        Assert.Equal([3, 4], await handler.ReadAsync(WebSocketMessageType.Binary, token));
        Assert.Equal("""{"closeStream":{}}""", await handler.ReadTextAsync(token));
        await handler.WriteAsync("""{"result":{"transcription":{"transcript":"Как дела?","isFinal":true}}}""", token);
        await handler.WriteAsync("""{"result":{"usage":{"transcribedAudioMs":2500}}}""", token);
        await handler.WriteAsync("""{"type":"openrouter.session.cost","cost_dollars":0}""", token);
        await handler.Server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        Assert.Equal("Привет! Как дела?", await task.WaitAsync(token));
        var charge = Assert.Single(charges);
        Assert.Equal(Key.Secret, charge.Key);
        Assert.Equal(VeniceSku.Transcription, charge.Sku);
        Assert.Equal(0m, charge.Cost.Usd);
    }

    [Fact]
    public async Task Voxtral_waits_for_session_updated_then_sends_wav_payload_only_and_books_one_cumulative_estimate()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var handler = new RealtimeSocketHandler();
        using var http = new HttpClient(handler);
        var spent = new List<VeniceCost>();
        var client = new VeniceClient(http, new AgentOptions { SpendSink = (_, cost, _) => spent.Add(cost) });
        var pcm = new byte[3202];
        pcm[^1] = 9;
        var task = client.TranscribeAsync(WavFile.Build(pcm), "openrouter:mistralai/voxtral-mini-transcribe-realtime-3-1", "en", Key, token);
        await handler.WriteAsync("""{"type":"session.created"}""", token);
        using var config = JsonDocument.Parse(await handler.ReadTextAsync(token));
        Assert.Equal("session.update", config.RootElement.GetProperty("type").GetString());
        Assert.Equal(16000, config.RootElement.GetProperty("audio_format").GetProperty("sample_rate").GetInt32());
        await handler.WriteAsync("""{"type":"session.updated"}""", token);
        Assert.Equal(pcm[..3200], await handler.ReadAsync(WebSocketMessageType.Binary, token));
        Assert.Equal([0, 9], await handler.ReadAsync(WebSocketMessageType.Binary, token));
        Assert.Equal("""{"type":"input_audio.end"}""", await handler.ReadTextAsync(token));
        await handler.WriteAsync("""{"type":"openrouter.session.cost","cost_dollars":0.001}""", token);
        await handler.WriteAsync("""{"type":"transcription.text.delta","text":"Hello"}""", token);
        await handler.WriteAsync("""{"type":"openrouter.session.cost","cost_dollars":"0.003"}""", token);
        await handler.WriteAsync("""{"type":"transcription.done","text":"Hello!"}""", token);
        Assert.Equal("Hello!", await task.WaitAsync(token));
        var charge = Assert.Single(spent);
        Assert.True(charge.Estimated);
        Assert.Equal(0.003m, charge.Usd);
    }

    [Fact]
    public async Task Gate_privacy_and_key_mismatch_all_stop_before_the_handshake()
    {
        var handler = new RealtimeSocketHandler();
        using var http = new HttpClient(handler);
        var blocked = new VeniceClient(http, new AgentOptions
        {
            SpendGate = (_, _) => throw new SpendLimitException(new SpendBreach(SpendLimitKind.ProfileDay, 1, 1))
        });
        var privateOnly = new VeniceClient(http, new AgentOptions { NoRetention = () => true });
        var wav = WavFile.Build(new byte[320]);
        await Assert.ThrowsAsync<SpendLimitException>(() => blocked.TranscribeAsync(wav, Inworld, null, Key));
        await Assert.ThrowsAsync<VeniceApiException>(() => privateOnly.TranscribeAsync(wav, Inworld, null, Key));
        await Assert.ThrowsAsync<VeniceApiException>(() => blocked.TranscribeAsync(wav, Inworld, null, new ApiCredential(LlmProvider.Venice, "wrong")));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task A_rejected_handshake_preserves_the_status_and_does_not_retry_as_http()
    {
        var handler = new RealtimeSocketHandler { Status = HttpStatusCode.Forbidden };
        using var http = new HttpClient(handler);
        var client = new VeniceClient(http, new AgentOptions());
        var ex = await Assert.ThrowsAsync<VeniceApiException>(() => client.TranscribeAsync(WavFile.Build([1, 2]), Inworld, null, Key));
        Assert.Equal(403, ex.StatusCode);
        Assert.Contains("403", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Key.Secret, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("error")]
    [InlineData("cancel")]
    [InlineData("early-close")]
    [InlineData("partial-only")]
    public async Task Disconnection_and_cancel_do_not_wait_for_more_audio_or_commit_an_interim(string reason)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var cancel = new CancellationTokenSource();
        var token = timeout.Token;
        var handler = new RealtimeSocketHandler();
        using var http = new HttpClient(handler);
        var client = new VeniceClient(http, new AgentOptions());
        var audio = Channel.CreateUnbounded<ReadOnlyMemory<byte>>();
        var task = client.TranscribeRealtimeAsync(audio.Reader.ReadAllAsync(), RealtimeStt.Find(Inworld)!, null, Key, null, cancel.Token);
        _ = await handler.ReadTextAsync(token);
        await handler.WriteAsync("""{"result":{"transcription":{"transcript":"Ещё не всё"}}}""", token);
        if (reason == "cancel")
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(token));
            return;
        }

        if (reason == "error")
        {
            await handler.WriteAsync("""{"error":{"code":3,"message":"internal provider error"}}""", token);
        }
        else
        {
            if (reason == "partial-only")
            {
                audio.Writer.Complete();
                _ = await handler.ReadTextAsync(token);
            }

            await handler.Server.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token);
        }

        await Assert.ThrowsAsync<VeniceApiException>(() => task.WaitAsync(token));
    }
}
