using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace Amarin.Tools;

internal static partial class PowerShellHelper
{
    /// <summary>
    /// Shared preamble prepended by <see cref="WrapScript"/> to every script run via
    /// <see cref="Run"/> / <see cref="RunAsync"/>. Suppresses progress CLIXML on stderr and forces UTF-8.
    /// Do not set ErrorActionPreference here — callers choose Stop vs SilentlyContinue per action.
    /// </summary>
    internal const string ScriptPreamble = """
        $ProgressPreference = 'SilentlyContinue'
        $InformationPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
        if ($Host -and $Host.UI -and $Host.UI.RawUI) {
          try { $Host.UI.RawUI.WindowTitle = $Host.UI.RawUI.WindowTitle } catch { }
        }
        $OutputEncoding = [System.Text.Encoding]::UTF8
        $PSDefaultParameterValues['*:Encoding'] = 'utf8'
        """;

    public static Task<ToolResult> RunAsync(
        string script,
        int timeoutSeconds = 120,
        CancellationToken cancellationToken = default,
        int maxOutput = 48_000) =>
        RunOnTargetAsync(script, timeoutSeconds, cancellationToken, maxOutput, longOperation: false);

    /// <summary>
    /// Исполняет скрипт там, где идёт ход: здесь или на удалённой машине из
    /// <see cref="Core.ExecutionTarget"/>. Решается в одном месте, чтобы ни один инструмент на
    /// PowerShell не прошёл мимо цели.
    /// </summary>
    internal static Task<ToolResult> RunOnTargetAsync(
        string script,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        int maxOutput,
        bool longOperation,
        bool wrapLocal = true,
        RunPowerShellProcess? runProcess = null,
        Func<string?>? findPwsh = null)
    {
        runProcess ??= PowerShellProcessRunner.RunAsync;
        if (Core.ExecutionTarget.Current is not { } machine)
        {
            return runProcess(wrapLocal ? WrapScript(script) : script, timeoutSeconds, cancellationToken,
                maxOutput, maxOutput / 2, longOperation, null, "powershell.exe");
        }

        var executable = "powershell.exe";
        if (machine.Method == Core.RemoteMethod.Ssh)
        {
            findPwsh ??= Core.RemoteScript.FindPwsh;
            if (findPwsh() is not { } pwsh)
            {
                return Task.FromResult(ToolResult.Fail(Core.Loc.Get("S.Remote.NoPwsh")));
            }

            executable = pwsh;
        }

        return runProcess(
            WrapScript(Core.RemoteScript.Wrap(script, machine)),
            timeoutSeconds,
            cancellationToken,
            maxOutput,
            maxOutput / 2,
            longOperation,
            Core.RemoteScript.Input(machine),
            executable);
    }

    /// <summary>
    /// Долгая системная операция (DISM, SFC, chkdsk): свой потолок времени и отмена вместе с ходом.
    /// </summary>
    /// <remarks>
    /// Асинхронно и с токеном, в отличие от <see cref="Run"/>: синхронный вызов отмену хода не
    /// слышал, и остановленный человеком ход продолжал ждать DISM до конца.
    /// </remarks>
    public static Task<ToolResult> RunLongAsync(
        string script,
        int timeoutSeconds,
        CancellationToken cancellationToken,
        int maxOutput = 48_000) =>
        RunOnTargetAsync(script, timeoutSeconds, cancellationToken, maxOutput, longOperation: true);

    /// <summary>
    /// Синхронный запуск для путей, которые сами синхронны: снимки отката и их применение.
    /// </summary>
    /// <remarks>
    /// Раньше здесь жила вторая, своя копия запуска процесса — без токена, и остановленный
    /// человеком ход продолжал ждать скрипт до таймаута. Теперь это тот же
    /// <see cref="PowerShellProcessRunner"/>: инструменты зовут <see cref="RunAsync"/> с токеном
    /// хода, а здесь ждут его результата. Раннер не возвращается в контекст синхронизации, так
    /// что ожидание с потока интерфейса не встаёт в самоблокировку.
    /// </remarks>
    public static ToolResult Run(
        string script,
        int timeoutSeconds = 120,
        int maxOutput = 48_000,
        CancellationToken cancellationToken = default) =>
        RunAsync(script, timeoutSeconds, cancellationToken, maxOutput).GetAwaiter().GetResult();

    public static string ExtractStdout(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return string.Empty;
        }

        const string stdoutMarker = "--- stdout ---";
        var markerIndex = output.IndexOf(stdoutMarker, StringComparison.Ordinal);
        if (markerIndex < 0)
        {
            return output.Trim();
        }

        var text = output[(markerIndex + stdoutMarker.Length)..];
        var stderrIndex = text.IndexOf("--- stderr ---", StringComparison.Ordinal);
        if (stderrIndex >= 0)
        {
            text = text[..stderrIndex];
        }

        return text.Trim();
    }

    /// <summary>
    /// Отказ доступа в выводе PowerShell — по коду и категории ошибки, а не по тексту: текст
    /// ошибки на языке системы, а «PermissionDenied» и 0x80070005 одинаковы на любой.
    /// </summary>
    internal static bool IsAccessDenied(string? output) =>
        !string.IsNullOrEmpty(output) &&
        (output.Contains("PermissionDenied", StringComparison.Ordinal) ||
         output.Contains("UnauthorizedAccess", StringComparison.Ordinal) ||
         output.Contains("0x80070005", StringComparison.OrdinalIgnoreCase));

    internal static string WrapScript(string script) =>
        ScriptPreamble + Environment.NewLine + script;

    /// <summary>
    /// Содержимое для строки PowerShell в одинарных кавычках: <c>'…'</c>. Каждая кавычка удвоена.
    /// </summary>
    /// <remarks>
    /// Одинарной кавычкой PowerShell считает не только <c>'</c>, но и типографские
    /// <c>‘ ’ ‚ ‛</c> (U+2018–U+201B). Прежнее <c>Replace("'", "''")</c> их пропускало, и значение
    /// от модели вида <c>x’; Remove-Item …; ’</c> закрывало строку и дописывало в скрипт свою
    /// команду. Удвоенная кавычка любого из этих видов внутри строки — буквальная кавычка.
    /// </remarks>
    internal static string QuoteLiteral(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            builder.Append(ch);
            if (ch is '\'' or '‘' or '’' or '‚' or '‛')
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    internal static string EncodeUtf16Base64(string command)
    {
        var byteCount = Encoding.Unicode.GetByteCount(command);
        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.Unicode.GetBytes(command.AsSpan(), rented.AsSpan());
            return Convert.ToBase64String(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// Exit code is authoritative. Stderr that is only PowerShell progress CLIXML is ignored
    /// (and can turn a spurious non-zero exit into success when there is no real error record).
    /// </summary>
    internal static ToolResult BuildResult(
        int exitCode,
        string stdout,
        string stderr,
        int maxStdout,
        int maxStderr)
    {
        // Exit code is authoritative. Progress CLIXML alone is not a failure and may
        // accompany a spurious non-zero exit (Get-ComputerRestorePoint, Repair-Volume, etc.).
        // Empty stderr does NOT override a non-zero exit.
        var progressOnlyStderr = IsCliXmlProgressOnly(stderr);
        var success = exitCode == 0 || progressOnlyStderr;
        var reportStderr = progressOnlyStderr ? string.Empty : stderr;

        var result = new StringBuilder();
        result.AppendLine($"Exit code: {exitCode}");

        if (stdout.Length > 0)
        {
            result.AppendLine("--- stdout ---");
            result.Append(Truncate(stdout, maxStdout));
        }

        if (reportStderr.Length > 0)
        {
            result.AppendLine("--- stderr ---");
            result.Append(Truncate(reportStderr, maxStderr));
        }

        var text = result.ToString().TrimEnd();
        return DiagnosticView.Shell(new ToolResult(success, text), exitCode, stdout, reportStderr, maxStdout, maxStderr);
    }

    /// <summary>
    /// True when stderr is empty or contains only PowerShell CLIXML progress/informational records
    /// (no Error records). Common for Get-ComputerRestorePoint, Repair-Volume, winget, etc.
    /// </summary>
    internal static bool IsCliXmlProgressOnly(string? stderr)
    {
        // Empty is not "progress-only" — do not override a real non-zero exit.
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return false;
        }

        var trimmed = stderr.Trim();
        if (!trimmed.Contains("CLIXML", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Any non-whitespace text outside CLIXML documents → not progress-only.
        var withoutCliXml = CliXmlDocument().Replace(trimmed, string.Empty);

        if (!string.IsNullOrWhiteSpace(withoutCliXml))
        {
            return false;
        }

        return !HasRealErrorIndicators(trimmed);
    }

    private static bool HasRealErrorIndicators(string text) =>
        text.Contains("S=\"Error\"", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("S='Error'", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("FullyQualifiedErrorId", StringComparison.OrdinalIgnoreCase);

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "\n... [truncated]";

    [GeneratedRegex(@"#<\s*CLIXML[\s\S]*?(?=(#<\s*CLIXML)|$)", RegexOptions.IgnoreCase)]
    private static partial Regex CliXmlDocument();
}
