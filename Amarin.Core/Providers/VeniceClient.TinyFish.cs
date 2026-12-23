using System.Text;
using System.Text.Json;

namespace Amarin.Core;

public sealed partial class VeniceClient
{
    private ApiCredential TinyFishCredential(string? keyId)
    {
        if (string.IsNullOrWhiteSpace(keyId))
        {
            return new ApiCredential(LlmProvider.TinyFish, "");
        }

        // Перенос настроек не переносит секреты. Не меняем ни счёт, ни режим доступа,
        // если указанный ключ удалён или остался в другом профиле.
        foreach (var key in _options.Keys?.Keys ?? [])
        {
            if (key.Provider == LlmProvider.TinyFish && key.Id == keyId && !key.Credential.IsEmpty)
            {
                return key.Credential;
            }
        }

        throw new VeniceApiException(Loc.Get("S.Search.TinyFish.MissingKey"));
    }

    // Как и в OpenCode, анонимный search выполняется одним вызовом. Для запроса с ключом
    // TinyFish требует Mcp-Session-Id. Сессия принадлежит одному поиску и одному ключу.
    private async Task<string> TinyFishAsync(ApiCredential credential, string? query, CancellationToken cancellationToken)
    {
        query = query?.Trim();
        if (query is { Length: 0 or > 2000 })
        {
            throw new VeniceApiException(Loc.Get("S.Search.TinyFish.Query"));
        }

        if (query is not null && !credential.IsEmpty)
        {
            await GuardSpendAsync(credential, cancellationToken).ConfigureAwait(false);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var transport = new McpHttpTransport(
            _options.TinyFishHttp ?? _http,
            () => Request(HttpMethod.Post, "", credential))
        {
            RequireSessionId = !credential.IsEmpty
        };
        await using var session = new McpSession(transport);
        try
        {
            if (!credential.IsEmpty)
            {
                await session.InitializeAsync(deadline.Token).ConfigureAwait(false);
            }

            if (query is null)
            {
                return "";
            }

            var result = await session.CallToolRawAsync(
                "search", JsonSerializer.SerializeToElement(new { query }), deadline.Token).ConfigureAwait(false);
            return TinyFishResults(result);
        }
        catch (McpException exception)
        {
            // Тело ошибки сервера нельзя пересылать модели: оно может повторять заголовки запроса.
            var message = exception.StatusCode switch
            {
                429 when credential.IsEmpty => Loc.Get("S.Search.TinyFish.Limit"),
                429 => Loc.Format("S.Models.LoadBusy", "TinyFish"),
                401 or 403 => Loc.Get("S.Search.TinyFish.Access"),
                _ => Loc.Get("S.Search.TinyFish.Failed")
            };
            throw new VeniceApiException(message) { StatusCode = exception.StatusCode };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VeniceApiException(Loc.Format("S.Key.Unreachable", "TinyFish"));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            throw new VeniceApiException(Loc.Get("S.Search.TinyFish.Failed"));
        }
    }

    private static string TinyFishResults(JsonElement result)
    {
        if (result.TryGetProperty("isError", out var error) && error.ValueKind == JsonValueKind.True)
        {
            throw new VeniceApiException(Loc.Get("S.Search.TinyFish.Failed"));
        }

        if (result.TryGetProperty("structuredContent", out var structured) &&
            structured.ValueKind == JsonValueKind.Object && structured.TryGetProperty("results", out var items))
        {
            return FormatTinyFishResults(items);
        }

        if (result.TryGetProperty("content", out var content))
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.TryGetProperty("text", out var text) && text.GetString() is { Length: > 0 } json)
                {
                    using var document = JsonDocument.Parse(json);
                    if (document.RootElement.TryGetProperty("results", out items))
                    {
                        return FormatTinyFishResults(items);
                    }
                }
            }
        }

        throw new VeniceApiException(Loc.Get("S.Search.TinyFish.Failed"));
    }

    private static string FormatTinyFishResults(JsonElement items)
    {
        var text = new StringBuilder();
        var links = new List<string>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("url", out var address) || address.ValueKind != JsonValueKind.String ||
                address.GetString() is not { Length: > 0 } url || url.Any(char.IsControl) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                links.Contains(url, StringComparer.Ordinal))
            {
                continue;
            }

            links.Add(url);
            text.Append('[').Append(links.Count).Append("] ");
            text.AppendLine(item.TryGetProperty("title", out var title) ? title.GetString() : uri.Host);
            if (item.TryGetProperty("snippet", out var snippet) && snippet.ValueKind == JsonValueKind.String)
            {
                text.AppendLine(snippet.GetString());
            }
        }

        return links.Count == 0
            ? Loc.Get("S.Tool.Search.Nothing")
            : text.AppendLine().AppendLine(Loc.Get("S.Search.TinyFish.Sources")).AppendJoin(Environment.NewLine, links).ToString();
    }
}
