using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Amarin.Core;

internal enum ContextBucket { Messages, Files, Shell, Tools, Agents, System, Catalog, Summary }
internal enum ContextSection { System, Tools, Messages }

internal sealed record ContextItem(ContextSection Section, ContextBucket Bucket, string Label, string Text, int Tokens, int Step);

/// <summary>Текстовые части следующего запроса до преобразования под протокол провайдера.</summary>
internal sealed record ContextInspection(ContextUsage Usage, IReadOnlyList<ContextItem> Items,
    IReadOnlyList<PromptSample> Samples, bool HasAttachments)
{
    // Схемы встроенных инструментов общие между ходами. Динамические схемы не удерживаем в памяти.
    private static readonly ConditionalWeakTable<ToolDefinition, string> Schemas = new();

    internal static string Schema(ToolDefinition definition) =>
        Schemas.GetValue(definition, static tool => JsonSerializer.Serialize(tool, VeniceJsonContext.Default.ToolDefinition));

    /// <summary>Только видимый снимок. Сеанс, ключи провайдера и двоичные вложения сюда не попадают.</summary>
    internal string ExportJson() => JsonSerializer.Serialize(new
    {
        Usage,
        HasAttachments,
        Samples,
        Parts = Items.Select(item => new
        {
            Section = item.Section.ToString(), Category = item.Bucket.ToString(),
            item.Label, item.Text, EstimatedTokens = item.Tokens
        })
    }, AppJson.Options);

    internal static ContextBucket BucketFor(string name) => name switch
    {
        "read_file" or "edit_file" or "write_file" or "search_content" or "create_document" or "edit_document"
            or "analyze_table" or "analyze_folder" or "create_folder" or "save_image" => ContextBucket.Files,
        "run_powershell" => ContextBucket.Shell,
        _ when ToolCatalog.IsAgentCall(name) => ContextBucket.Agents,
        _ => ContextBucket.Tools
    };

    internal static ContextInspection Build(ContextUsage usage, IReadOnlyList<string> sections, string? summary,
        IReadOnlyList<ToolDefinition> tools, IReadOnlyList<string> schemas, IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<PromptSample> samples)
    {
        var items = new List<ContextItem>();
        var step = 1;
        var attachments = false;
        foreach (var section in sections)
        {
            Add(ContextSection.System, ContextBucket.System, "", section);
        }
        if (summary is not null)
        {
            Add(ContextSection.System, ContextBucket.Summary, "", summary);
        }

        for (var i = 0; i < tools.Count; i++)
        {
            Add(ContextSection.Tools, ContextBucket.Catalog, tools[i].Function.Name, schemas[i]);
        }

        var calls = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == "assistant")
            {
                step++;
            }

            // Мультимодальные части содержат base64, в просмотр и буфер обмена идёт только текст.
            var media = message.Content is { ValueKind: JsonValueKind.Array } parts &&
                parts.EnumerateArray().Any(part => part.ValueKind == JsonValueKind.Object &&
                    part.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                    type.GetString() is "file" or "image_url");
            attachments |= media;
            var text = ChatContent.ReadText(message.Content) ?? "";
            var tool = message.Name ?? calls.GetValueOrDefault(message.ToolCallId ?? "") ?? "";
            var category = message.Role == "tool" ? BucketFor(tool) :
                media ? ContextBucket.Files : ContextBucket.Messages;
            if (text.Length != 0 || media)
            {
                Add(ContextSection.Messages, category, message.Role == "tool" ? tool : message.Role, text);
            }
            foreach (var call in message.ToolCalls ?? [])
            {
                var function = call.Function;
                calls[call.Id] = function.Name;
                Add(ContextSection.Messages, BucketFor(function.Name), function.Name + " →", function.Arguments);
            }
        }

        // Провайдер сообщает только сумму. Раздаём её по накопленной доле символов:
        // даже на тысячах маленьких частей округления не расходятся с кольцом.
        var weight = items.Sum(item => (long)item.Tokens);
        long seen = 0;
        var assigned = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            seen += item.Tokens;
            var next = (int)Math.Round(usage.Used * (seen / (double)weight));
            items[i] = item with { Tokens = next - assigned };
            assigned = next;
        }
        return new ContextInspection(usage, items, samples, attachments);

        void Add(ContextSection section, ContextBucket bucket, string label, string content) =>
            items.Add(new ContextItem(section, bucket, label, content, Math.Max(1, content.Length + label.Length), step));
    }
}
