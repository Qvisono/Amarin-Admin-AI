using System.Text.RegularExpressions;
using Amarin.Composition;
using Amarin.Core;
using Amarin.Tools;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Всё, что модель чата читает как указание, — системный промпт и описания её инструментов —
/// говорит правилом, а не разбором случая (памятка: «В системных промптах — правило, а не разбор
/// случая»).
/// </summary>
/// <remarks>
/// Пример в промпте тянет ответ к себе и к похожим формулировкам вместо того, о чём спросили.
/// Хуже всего пример, замаскированный под образец синтаксиса: в 1.33.0 описание edit_document
/// показывало fill формулой и диапазоном таблицы умножения — ровно того случая, ради которого
/// fill и появился. Поэтому формат здесь показывают обозначением (A1-style, YYYY-MM-DD, HH:mm),
/// а не значением; а процитированные по-русски фразы человека из прежних версий промпта
/// переписаны правилом, которое они иллюстрировали.
/// </remarks>
public sealed partial class ChatPromptRuleTests
{
    private static readonly string[] ExampleMarkers =
        ["e.g.", "for example", "for instance", "such as", "например", "пример"];

    public static TheoryData<string, string> SystemParts => new()
    {
        { nameof(ChatEngine.DefaultTechPrompt), ChatEngine.DefaultTechPrompt },
        { nameof(ChatEngine.TaskRules), ChatEngine.TaskRules },
        { nameof(ChatEngine.FormulaRules), ChatEngine.FormulaRules },
        { nameof(ChatEngine.FileRules), ChatEngine.FileRules },
        { nameof(ChatEngine.DeferredRules), ChatEngine.DeferredRules },
        { nameof(ChatEngine.ComputerRules), ChatEngine.ComputerRules },
        { nameof(ChatEngine.ComputerOffRules), ChatEngine.ComputerOffRules },
        { nameof(ChatEngine.ComputerPolicyRules), ChatEngine.ComputerPolicyRules }
    };

    [Theory]
    [MemberData(nameof(SystemParts))]
    public void The_chat_system_prompt_states_rules_and_quotes_no_cases(string name, string text) =>
        AssertRulesOnly(name, text);

    [Fact]
    public void The_chat_tools_describe_themselves_by_rule_and_notation()
    {
        var root = Path.Combine(Path.GetTempPath(), "amarin-prompt-rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            List<ITool> tools =
            [
                .. AppComposition.FileTools(new FileToolState()),
                new AnalyzeTableTool(),
                new RecognizeTextTool(),
                new WebSearchTool((_, _) => Task.FromResult("")),
                new FetchImageTool(),
                new YouTubeTranscriptTool(),
                new InitAgentTool(new AgentSlotLimiter(), null!),
                new MessageAgentTool(new AgentSlotLimiter(), null!),
                new AgentRefusedTool(new AgentSlotLimiter(), null!),
                new ReadInstructionTool(new InstructionLibrary(root)),
                new DeferredTaskTool(new DeferredBook(root))
            ];

            // Новый инструмент чата обязан попасть и сюда, иначе его описание никто не проверит.
            // Инструменты без своего переключателя (ToolCatalog.SwitchOf) — тоже.
            Assert.Equal(
                ToolCatalog.Chat.Concat(ToolCatalog.SwitchOf.Keys).Order(StringComparer.Ordinal),
                tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
            foreach (var tool in tools)
            {
                AssertRulesOnly(tool.Name, tool.Description + "\n" + tool.ParametersSchema.GetRawText());
            }

            // i_refuse — не инструмент реестра, но его описание модель читает так же.
            AssertRulesOnly(
                Refusals.ToolName,
                Refusals.Definition.Function.Description + "\n" + Refusals.Definition.Function.Parameters.GetRawText());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Images_are_fetched_and_displayed_without_a_generator()
    {
        Assert.Contains("fetch_image", ChatEngine.DefaultTechPrompt, StringComparison.Ordinal);
        Assert.Contains("![short caption](handle)", ChatEngine.DefaultTechPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("generate_image", ChatEngine.DefaultTechPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("generate_image", ToolCatalog.All);
        Assert.Contains("save_image", ToolCatalog.Chat);
        Assert.Contains("recognize_text", ToolCatalog.Chat);
        Assert.Contains("language chart", ChatEngine.FileRules, StringComparison.Ordinal);
    }

    [Fact]
    public void Disabled_tools_are_not_prescribed_by_built_in_rules()
    {
        var settings = AppSettings.CreateDefault();
        settings.DisabledTools = ["init_agent", "search_web", "read_file", "deferred_task", "fetch_image"];
        settings.ComputerControl = true;
        settings.AgentBrowser = true;
        using var http = new HttpClient();
        var options = new AgentOptions { ApiKey = "test", Model = "test" };
        var engine = new ChatEngine(new VeniceClient(http, options), options, () => settings,
            new ToolRegistry([new InitAgentTool(new AgentSlotLimiter(), null!), new FetchImageTool()]));
        var prompt = engine.CurrentSystemPrompt();
        foreach (var name in settings.DisabledTools.Concat(["agent_refused", "message_agent", "AGENT LIFETIME", "AGENT BROWSER"]))
        {
            Assert.DoesNotContain(name, prompt, StringComparison.Ordinal);
        }
        Assert.DoesNotContain(engine.ToolsFor([]), item => settings.DisabledTools.Contains(item.Function.Name));
        settings.DisabledTools.Clear();
        Assert.Contains("init_agent", engine.CurrentSystemPrompt(), StringComparison.Ordinal);
        Assert.Contains(engine.ToolsFor([]), item => item.Function.Name == "init_agent");
    }

    /// <summary>
    /// Правило «делать, а не отвечать «не знаю»» доходит и до техпромпта, сохранённого человеком,
    /// и стоит после него: в старой копии остаётся «ответы из своих знаний инструментов не
    /// требуют», и чат отвечал «проверьте сами» вместо поиска и агента.
    /// </summary>
    [Fact]
    public void The_task_rules_reach_a_saved_old_tech_prompt_and_come_after_it()
    {
        var settings = AppSettings.CreateDefault();
        settings.TechAiPrompt = LegacyTechPrompts.V18;
        var options = new AgentOptions { ApiKey = "test", BaseUrl = "https://api.venice.ai/api/v1", Model = "grok-4-6", MaxToolRounds = 3 };
        var engine = new ChatEngine(
            new VeniceClient(new HttpClient { BaseAddress = new Uri("https://api.venice.ai/api/v1/") }, options),
            options,
            () => settings,
            new ToolRegistry([]),
            agents: null);

        var prompt = engine.CurrentSystemPrompt(new ChatSession());

        var tech = prompt.IndexOf(LegacyTechPrompts.V18.Trim(), StringComparison.Ordinal);
        var rules = prompt.IndexOf(ChatEngine.TaskRules, StringComparison.Ordinal);
        Assert.True(tech >= 0, "the saved tech prompt is missing");
        Assert.True(rules > tech, "the task rules must come after the saved tech prompt they override");
        Assert.True(rules < prompt.IndexOf(ChatEngine.FileRules, StringComparison.Ordinal));
    }

    [Fact]
    public void Operational_failures_are_distinct_from_model_refusals()
    {
        foreach (var rules in new[] { ChatEngine.TaskRules, Agent.ExecutorRules })
        {
            Assert.Contains("You refuse only by calling i_refuse with your reasons", rules, StringComparison.Ordinal);
            Assert.Contains("policy restrictions", rules, StringComparison.Ordinal);
            Assert.DoesNotContain("check with search_web every fact", rules, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("re-run init_agent", ChatEngine.DefaultTechPrompt, StringComparison.Ordinal);
    }

    private static void AssertRulesOnly(string name, string text)
    {
        foreach (var marker in ExampleMarkers)
        {
            Assert.False(text.Contains(marker, StringComparison.OrdinalIgnoreCase), $"{name}: \"{marker}\"");
        }

        // Промпт и описания пишутся по-английски: кириллица в них — процитированная фраза человека.
        Assert.False(text.Any(c => c is >= 'Ѐ' and <= 'ӿ'), $"{name} quotes Cyrillic text");

        var sample = SampleValue().Match(text);
        Assert.False(sample.Success, $"{name} shows a sample value instead of notation: {sample.Value}");
    }

    /// <summary>Значение вместо обозначения: адрес ячейки, время, дата, длительность, формула.</summary>
    [GeneratedRegex(@"(?<![A-Za-z])\$?[A-Z]{1,3}\$?\d+(?![\d-])|\b\d{1,2}:\d{2}\b|\b\d{4}-\d{2}-\d{2}\b|\b\d+(?:\.\d+)?\s?(?:m|h|d|s|w|min|minutes?|hours?|days?)\b|=[A-Z]+\(", RegexOptions.CultureInvariant)]
    private static partial Regex SampleValue();
}
