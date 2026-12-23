using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Amarin.AdminAI.Benchmarks;

/// <summary>Только стенд с синтетическими данными. Файлы EXE берутся из подготовленного каталога.</summary>
internal sealed class FastToolsProcess : IDisposable
{
    internal sealed record Result(int Exit, string Output, string Error, double CpuMs, long PeakBytes);
    private readonly FileStream _lock;
    private readonly string _work;

    internal FastToolsProcess(string directory, string name, string work)
    {
        var digest = name switch
        {
            "dust" => "AF5813E77B7E65BA68D13052FD61BB97074E96EAE530148B1693783454A5333F",
            "diskus" => "BFFA52A98BA28208D1BC3C6569438D478DB424B4931ABB1D28878C6AD2D143F4",
            "dua" => "C036636B1DA568B5344E59EFCD966EC28EBF1FAED0C91476544F79CD7B5C6003",
            "jaq" => "81DB75319013C11236BAF0F71F371F53E1B794E0A1333546E0FC96147822A7AD",
            "hyperfine" => "E42ED192500A7191296B95D7B60D3A3466423535C7BA2B7D0E97AB389CFEC5CA",
            "rtk" => "170AA3D740EBEEA2AB33828BE5EA5AFD5FC7B953A47D58D53E196BB8411042AB",
            "fd" => "2FE8ED92C57E0D1B3A84B66CF69EC8FAC15330D0012147A64B4BE521BBDDFA83",
            "rg" => "26402B94F1A2B8EBEEBD3585E23CAD276F93E9885B4493F4B63E2536087565C2",
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        _work = work;
        _lock = File.OpenRead(Path.Combine(directory, name + ".exe"));
        if (Convert.ToHexString(SHA256.HashData(_lock)) != digest)
        {
            _lock.Dispose();
            throw new InvalidDataException("Unexpected SHA-256: " + name);
        }
    }

    public void Dispose() => _lock.Dispose();

    internal async Task<Result> RunAsync(string[] args, string input = "")
    {
        var start = new ProcessStartInfo(_lock.Name)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _work,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false, true),
            StandardErrorEncoding = new UTF8Encoding(false, true)
        };
        start.Environment.Clear();
        start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TMP", "TEMP", "XDG_DATA_HOME", "XDG_CONFIG_HOME" })
        {
            start.Environment[key] = _work;
        }
        start.Environment["RTK_RECALL"] = "0";
        start.Environment["RTK_TEE"] = "0";
        start.Environment["RTK_DB_PATH"] = Path.Combine(_work, "tracking.db");
        start.Environment["RTK_TELEMETRY_DISABLED"] = "1";
        start.Environment["RTK_SUPPRESS_HOOK_WARNING"] = "1";
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Process not started");
        using var stop = token.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Завершился при отмене.
            }
        });
        var output = DrainAsync(process.StandardOutput, token);
        var error = DrainAsync(process.StandardError, token);
        try
        {
            if (input.Length != 0)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), token);
            }
            process.StandardInput.Close();
            var finished = Task.WhenAll(output, error, process.WaitForExitAsync(token));
            long peak = 0;
            while (!finished.IsCompleted)
            {
                try
                {
                    process.Refresh();
                    peak = Math.Max(peak, process.PeakWorkingSet64);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    break;
                }
                await Task.WhenAny(finished, Task.Delay(10, token));
            }
            await finished;
            return new Result(process.ExitCode, await output, await error, process.TotalProcessorTime.TotalMilliseconds, peak);
        }
        finally
        {
            if (!process.HasExited)
            {
                await timeout.CancelAsync();
            }
        }
    }

    private static async Task<string> DrainAsync(StreamReader stream, CancellationToken token)
    {
        const int limit = 2 * 1024 * 1024;
        var buffer = new char[4096];
        var text = new StringBuilder();
        var overflow = false;
        int n;
        while ((n = await stream.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            overflow |= text.Length + n > limit;
            if (!overflow)
            {
                text.Append(buffer, 0, n);
            }
        }
        return overflow ? throw new InvalidDataException("Output limit exceeded") : text.ToString();
    }
}
