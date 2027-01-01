using System.Net.WebSockets;
using System.Text.Json;

namespace Amarin.Core;

public sealed partial class VeniceClient
{
    /// <summary>
    /// OpenRouter Realtime использует отдельный WebSocket на каждую запись. В него идут
    /// сырые отсчёты микрофона, без заголовков WAV и без повторной отправки после остановки.
    /// </summary>
    internal async Task<string> TranscribeRealtimeAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        RealtimeStt model,
        string? language,
        ApiCredential credential,
        Action<string>? preview,
        CancellationToken cancellationToken)
    {
        var provider = ModelRef.Of(model.Model.Id);
        if (credential.Provider != provider || credential.IsEmpty ||
            ProviderSpec.For(provider).RealtimePath is not { } path)
        {
            throw new VeniceApiException(Loc.Get("S.Voice.NoKey"));
        }

        // Realtime принимает ограничения рабочей области, но не флаги zdr/data_collection
        // отдельного запроса. При включённой защите нельзя передавать звук без этих гарантий.
        if (NoRetention)
        {
            throw new VeniceApiException(Loc.Get("S.Voice.StreamPrivacy"));
        }

        using var request = Request(HttpMethod.Get, "", RequireKey(credential, model.Model.Id));
        var address = new UriBuilder(request.RequestUri!)
        {
            Scheme = "wss",
            Path = path,
            Query = "model=" + Uri.EscapeDataString(ModelRef.Bare(model.Model.Id))
        };
        await GuardSpendAsync(credential, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", request.Headers.Authorization!.ToString());
        socket.Options.AddSubProtocol("openrouter-events");
        socket.Options.CollectHttpResponseDetails = true;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var transcript = new RealtimeTranscript(model, preview);
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(address.Uri, _http, lifetime.Token).ConfigureAwait(false);
            if (model.IsVoxtral)
            {
                await WaitForSessionAsync("session.created").ConfigureAwait(false);
            }

            await socket.SendAsync(model.Configure(language).AsMemory(), WebSocketMessageType.Text, true, lifetime.Token)
                .ConfigureAwait(false);
            if (model.IsVoxtral)
            {
                // До подтверждения частоты Voxtral отбрасывает поступивший звук.
                await WaitForSessionAsync("session.updated").ConfigureAwait(false);
            }

            lifetime.CancelAfter(WavFile.MaxLength + TimeSpan.FromMinutes(1));
            await StreamAudioAsync(socket, audio, model, transcript, lifetime).ConfigureAwait(false);
            return transcript.Result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(Loc.Get("S.Voice.TimedOut"));
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = (int)socket.HttpStatusCode;
            if (status >= 400)
            {
                throw new VeniceApiException(Loc.Format("S.Voice.StreamAccess", status)) { StatusCode = status };
            }

            throw RealtimeTranscript.Incomplete();
        }
        finally
        {
            if (transcript.EstimatedUsd is { } usd)
            {
                AddCost(new VeniceCost { Usd = usd, HasData = true, Estimated = true }, VeniceSku.Transcription, credential);
            }
        }

        async Task WaitForSessionAsync(string expected)
        {
            while (true)
            {
                using var frame = await ReadFrameAsync(socket, lifetime.Token).ConfigureAwait(false)
                    ?? throw RealtimeTranscript.Incomplete();
                transcript.Accept(frame.RootElement);
                if (frame.RootElement.TryGetProperty("type", out var type) &&
                    type.ValueKind == JsonValueKind.String && type.ValueEquals(expected))
                {
                    return;
                }
            }
        }
    }

    private static async Task StreamAudioAsync(
        WebSocket socket,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        RealtimeStt model,
        RealtimeTranscript transcript,
        CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        var receive = ReceiveAsync();
        var send = SendAsync();
        try
        {
            // Отказ сервера во время записи должен остановить микрофон сразу, даже когда
            // отправитель ждёт следующего буфера. Обычный конец наступает только после Finish.
            if (await Task.WhenAny(receive, send).ConfigureAwait(false) == receive)
            {
                await receive.ConfigureAwait(false);
                throw RealtimeTranscript.Incomplete();
            }

            await send.ConfigureAwait(false);
            lifetime.CancelAfter(TimeSpan.FromSeconds(20));
            await socket.SendAsync(model.Finish, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            await receive.ConfigureAwait(false);
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", token).ConfigureAwait(false);
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(receive, send).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task SendAsync()
        {
            await foreach (var chunk in audio.WithCancellation(token).ConfigureAwait(false))
            {
                await socket.SendAsync(chunk, WebSocketMessageType.Binary, true, token).ConfigureAwait(false);
            }
        }

        async Task ReceiveAsync()
        {
            while (!transcript.Done)
            {
                using var frame = await ReadFrameAsync(socket, token).ConfigureAwait(false);
                if (frame is null)
                {
                    return;
                }

                transcript.Accept(frame.RootElement);
            }
        }
    }

    private static async Task<JsonDocument?> ReadFrameAsync(WebSocket socket, CancellationToken token)
    {
        using var data = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close && socket.CloseStatus == WebSocketCloseStatus.NormalClosure)
            {
                return null;
            }

            if (part.MessageType != WebSocketMessageType.Text || data.Length + part.Count > 256 * 1024)
            {
                throw RealtimeTranscript.Incomplete();
            }

            data.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
            {
                return JsonDocument.Parse(data.GetBuffer().AsMemory(0, (int)data.Length));
            }
        }
    }
}
