using System.Diagnostics;
using System.ServiceProcess;
using System.Text.Json;

namespace Zapret2.ServiceHost;

internal sealed class Zapret2WindowsService : ServiceBase
{
    public const string ServiceNameValue = "Zapret2Engine";
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Zapret2GUI", "Service");
    private static readonly string ConfigPath = Path.Combine(Root, "service.json");
    private static readonly string LogPath = Path.Combine(Root, "service.log");
    private readonly object _sync = new();
    private Process? _engine;

    public Zapret2WindowsService()
    {
        ServiceName = ServiceNameValue;
        CanStop = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        Directory.CreateDirectory(Root);
        Log("Service start requested.");
        try { StartEngine(); }
        catch (Exception ex)
        {
            Log("Service start failed: " + ex);
            throw;
        }
    }

    protected override void OnStop()
    {
        Log("Service stop requested.");
        StopEngine();
        Log("Service stopped.");
    }

    protected override void OnShutdown()
    {
        StopEngine();
        base.OnShutdown();
    }

    private void StartEngine()
    {
        lock (_sync)
        {
            if (_engine is { HasExited: false })
                throw new InvalidOperationException("Управляемый движок уже запущен.");

            var config = LoadConfig();
            var executable = Path.GetFullPath(config.ExecutablePath);
            var allowedRoot = Path.GetFullPath(Path.Combine(Root, "components")) + Path.DirectorySeparatorChar;
            if (!executable.StartsWith(allowedRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Путь к движку должен находиться внутри защищённого каталога службы.");
            if (!File.Exists(executable))
                throw new FileNotFoundException("Не найден исполняемый файл движка.", executable);

            var start = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in config.Arguments)
                start.ArgumentList.Add(argument);

            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) Log("[OUT] " + e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log("[ERR] " + e.Data); };
            process.Exited += (_, _) => Log("Engine exited with code " + SafeExitCode(process));
            if (!process.Start())
                throw new InvalidOperationException("Windows не смогла запустить движок.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _engine = process;
            Log($"Started {Path.GetFileName(executable)} (PID {process.Id}).");
        }
    }

    private void StopEngine()
    {
        lock (_sync)
        {
            var process = _engine;
            _engine = null;
            if (process is null) return;
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(10000))
                        throw new System.TimeoutException("Движок не завершился за 10 секунд.");
                }
                Log("Engine stopped.");
            }
            finally { process.Dispose(); }
        }
    }

    private static ServiceConfig LoadConfig()
    {
        if (!File.Exists(ConfigPath))
            throw new FileNotFoundException("Конфигурация службы не установлена. Сначала сохраните профиль из GUI.", ConfigPath);
        var config = JsonSerializer.Deserialize<ServiceConfig>(File.ReadAllText(ConfigPath))
            ?? throw new InvalidDataException("Пустая конфигурация службы.");
        if (string.IsNullOrWhiteSpace(config.ExecutablePath) || config.Arguments is null)
            throw new InvalidDataException("Конфигурация службы не содержит путь к движку или аргументы.");
        return config;
    }

    private void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.AppendAllText(LogPath, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    private static string SafeExitCode(Process process)
    {
        try { return process.ExitCode.ToString(); } catch { return "unknown"; }
    }

    internal void RunConsole()
    {
        OnStart([]);
        Console.WriteLine("Zapret2 service host running. Press Enter to stop.");
        Console.ReadLine();
        OnStop();
    }

    private sealed class ServiceConfig
    {
        public string ExecutablePath { get; set; } = "";
        public List<string> Arguments { get; set; } = [];
        public string ProfileName { get; set; } = "";
    }
}
