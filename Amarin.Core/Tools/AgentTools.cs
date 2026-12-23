using Amarin.Core;

namespace Amarin.Tools;

internal static class AgentTools
{
    /// <param name="webSearch">
    /// Закреплённый способ поиска в интернете. Читается на каждый вызов: человек мог сменить
    /// его, пока агент работает.
    /// </param>
    /// <param name="readSettings">
    /// Текущий профиль на каждый вызов загрузки: настройки и сам профиль могут смениться,
    /// пока уже собранный набор инструментов продолжает жить.
    /// </param>
    public static ToolRegistry Create(
        VeniceClient venice,
        HttpClient downloadHttp,
        DownloadOptions download,
        Func<WebSearchPlan>? webSearch = null,
        Func<IEnumerable<string?>>? knownSecrets = null,
        InstructionLibrary? instructions = null,
        IReadOnlyList<Instruction>? agentInstructions = null,
        Func<AppSettings>? readSettings = null,
        bool includeContentSearch = false,
        RunPowerShellProcess? runProcess = null,
        Func<string?>? findPwsh = null) =>
        new(
        [
            // Инструкции — только если человек открыл агенту хоть одну: без них и инструмента нет.
            .. instructions is not null && agentInstructions is { Count: > 0 }
                ? [new ReadInstructionTool(instructions, agentInstructions)]
                : Array.Empty<ITool>(),
            new PowerShellTool { RunProcess = runProcess, FindPwsh = findPwsh },
            new RegistryTool(),
            new ServiceTool(),
            new FileSystemTool(),
            // У рецептов общий конструктор, но массовое чтение доступно только агенту.
            .. includeContentSearch && readSettings is not null
                ? [new SearchContentTool(readSettings)]
                : Array.Empty<ITool>(),
            new SystemInfoTool(),
            new WebDownloadTool(downloadHttp, download, readSettings),
            new ScreenshotTool(),
            new ClipboardTool(),
            new ClipboardWriteTool(knownSecrets ?? (() => [])),
            new FolderAnalysisTool(),
            new WebSearchTool((query, ct) =>
                venice.SearchWebAsync(query, webSearch?.Invoke(), ct)),
            new ScrapeUrlTool(venice.ScrapeUrlAsync),
            new FetchImageTool(),
            new EventLogTool { CompactEvents = () => readSettings?.Invoke().CompactEventLog == true },
            new NetworkTool(),
            new ScheduledTaskTool(),
            new WmiTool(),
            new ProcessTool(),
            new VirtualizationTool(),
            new ReliabilityTool(),
            new WindowsUpdateTool(),
            new SecurityTool(),
            new DevicesTool(),
            new DnsConfigTool(),
            new PortListenerTool(),
            new RemoteAccessTool(),
            new ChangeRollbackTool(),
            new PerformanceTool(),
            new StartupProgramsTool(),
            new CredentialsTool(),
            new SystemRepairTool(),
            new RestorePointTool(),
            new DiskManagementTool(),
            new DiskSpaceTool(),
            new SoftwareInventoryTool(),
            new FirewallRulesTool(),
            new WindowsFeaturesTool(),
            new LocalUsersTool(),
            new AudioTool(),
            new PowerTool(),
            new FileLocksTool(),
            new PermissionsTool(),
            new EnvironmentTool(knownSecrets ?? (() => [])),
            new StoreAppsTool(),
            new PrintQueueTool(),
            new SharesTool(),
            new BluetoothTool(),
            new PerfRecordTool(),
            new NetworkQualityTool()
        ]);
}
