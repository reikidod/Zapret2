using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Zapret2.ServiceHost;

internal static class ServiceInstaller
{
    private const string Name = Zapret2WindowsService.ServiceNameValue;
    private const string DisplayName = "Zapret2 Engine Service";
    private static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Zapret2GUI", "Service");
    private static readonly string Components = Path.Combine(Root, "components");
    private static readonly string ConfigPath = Path.Combine(Root, "service.json");
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static int Execute(string[] args)
    {
        try
        {
            if (args[0].Equals("--install", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length != 5) throw new ArgumentException("Использование: --install <bundle-root> <engine-relative-path> <profile-name> <base64-args-json>");
                Install(args[1], args[2], args[3], args[4]);
            }
            else if (args[0].Equals("--uninstall", StringComparison.OrdinalIgnoreCase))
                Uninstall();
            else if (args[0].Equals("--start", StringComparison.OrdinalIgnoreCase))
                RunSc("start", Name);
            else if (args[0].Equals("--stop", StringComparison.OrdinalIgnoreCase))
                StopService();
            else
                throw new ArgumentException("Неизвестная команда Service Host: " + args[0]);
            Console.WriteLine("OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.GetBaseException().Message);
            return 1;
        }
    }

    private static void Install(string sourceRoot, string relativeEngine, string profileName, string encodedArguments)
    {
        sourceRoot = Path.GetFullPath(sourceRoot);
        if (!Directory.Exists(sourceRoot)) throw new DirectoryNotFoundException("Папка bundle не найдена: " + sourceRoot);
        if (string.IsNullOrWhiteSpace(profileName)) throw new InvalidDataException("Не задано имя профиля.");

        var engineName = Path.GetFileName(relativeEngine);
        if (!engineName.Equals("winws2.exe", StringComparison.OrdinalIgnoreCase) &&
            !engineName.Equals("winws.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Служба может запускать только winws.exe или winws2.exe.");

        var sourceEngine = Path.GetFullPath(Path.Combine(sourceRoot, relativeEngine));
        var sourcePrefix = sourceRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!sourceEngine.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(sourceEngine))
            throw new InvalidDataException("Исполняемый файл движка должен находиться внутри выбранного bundle.");

        var arguments = JsonSerializer.Deserialize<List<string>>(Encoding.UTF8.GetString(Convert.FromBase64String(encodedArguments)))
            ?? throw new InvalidDataException("Не удалось прочитать аргументы профиля.");
        if (arguments.Count > 512 || arguments.Any(a => a is null || a.Length > 8192))
            throw new InvalidDataException("Аргументы профиля превышают допустимый размер.");

        StopAndDeleteExistingService();
        Directory.CreateDirectory(Root);
        ApplyProtectedAcl(Root);
        if (Directory.Exists(Components)) Directory.Delete(Components, recursive: true);
        CopyDirectory(sourceRoot, Components);

        var installedEngine = Path.GetFullPath(Path.Combine(Components, relativeEngine));
        var componentPrefix = Path.GetFullPath(Components).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!installedEngine.StartsWith(componentPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(installedEngine))
            throw new InvalidDataException("После копирования не найден исполняемый файл движка.");

        var installedHost = Path.Combine(Root, "Zapret2ServiceHost.exe");
        var currentHost = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь Service Host.");
        if (!Path.GetFullPath(currentHost).Equals(Path.GetFullPath(installedHost), StringComparison.OrdinalIgnoreCase))
            File.Copy(currentHost, installedHost, overwrite: true);

        var rewrittenArguments = arguments.Select(a => a.Replace(sourceRoot, Components, StringComparison.OrdinalIgnoreCase)).ToList();
        if (rewrittenArguments.Any(a => a.Contains(sourceRoot, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("В аргументах остались ссылки на исходную папку bundle.");

        var config = new ServiceConfiguration
        {
            ExecutablePath = installedEngine,
            Arguments = rewrittenArguments,
            ProfileName = profileName,
            Engine = engineName,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(config, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, ConfigPath, overwrite: true);
        ApplyProtectedAcl(Root);

        RunSc("create", Name, "binPath=", "\"" + installedHost + "\"", "start=", "auto",
            "obj=", "LocalSystem", "DisplayName=", DisplayName);
        RunSc("description", Name, "Запускает выбранный профиль Zapret2 при старте Windows.");
        RunSc("start", Name);
        WaitForServiceState("RUNNING", TimeSpan.FromSeconds(20));
    }

    private static void Uninstall()
    {
        StopAndDeleteExistingService();
        if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
    }

    private static void StopAndDeleteExistingService()
    {
        var query = RunScAllowFailure("query", Name);
        if (query.ExitCode != 0) return;
        StopService();
        RunSc("delete", Name);
        var until = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < until)
        {
            if (RunScAllowFailure("query", Name).ExitCode != 0) return;
            Thread.Sleep(250);
        }
        throw new TimeoutException("SCM не завершила удаление предыдущей службы. Повторите операцию через несколько секунд.");
    }

    private static void StopService()
    {
        var query = RunScAllowFailure("query", Name);
        if (query.ExitCode != 0) return;
        if (!query.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return;
        RunSc("stop", Name);
        var until = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < until)
        {
            var state = RunScAllowFailure("query", Name);
            if (state.ExitCode != 0 || state.Output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return;
            Thread.Sleep(300);
        }
        throw new TimeoutException("Служба не остановилась за 20 секунд. Файлы не будут заменены.");
    }

    private static void WaitForServiceState(string expected, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var state = RunScAllowFailure("query", Name);
            if (state.ExitCode != 0)
                throw new InvalidOperationException("Служба исчезла из Service Control Manager во время запуска.");
            if (state.Output.Contains(expected, StringComparison.OrdinalIgnoreCase)) return;
            if (expected.Equals("RUNNING", StringComparison.OrdinalIgnoreCase) &&
                state.Output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase))
            {
                var log = File.Exists(Path.Combine(Root, "service.log"))
                    ? string.Join(Environment.NewLine, File.ReadLines(Path.Combine(Root, "service.log")).TakeLast(20))
                    : "Журнал службы пока отсутствует.";
                throw new InvalidOperationException("Служба завершила запуск с ошибкой. " + log);
            }
            Thread.Sleep(300);
        }
        throw new TimeoutException("Не удалось дождаться состояния службы: " + expected);
    }

    private static (int ExitCode, string Output) RunScAllowFailure(string command, params string[] arguments)
        => RunSc(command, arguments, allowFailure: true);

    private static (int ExitCode, string Output) RunSc(string command, params string[] arguments)
        => RunSc(command, arguments, allowFailure: false);

    private static (int ExitCode, string Output) RunSc(string command, string[] arguments, bool allowFailure)
    {
        var sc = Path.Combine(Environment.SystemDirectory, "sc.exe");
        var start = new ProcessStartInfo(sc) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(command);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Не удалось запустить sc.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var output = stdoutTask.GetAwaiter().GetResult() + Environment.NewLine + stderrTask.GetAwaiter().GetResult();
        if (!allowFailure && process.ExitCode != 0)
            throw new InvalidOperationException($"sc.exe {command} завершился с кодом {process.ExitCode}: {output.Trim()}");
        return (process.ExitCode, output);
    }

    private static void ApplyProtectedAcl(string directory)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (var child in Directory.EnumerateDirectories(source))
        {
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
            CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
        }
    }

    private sealed class ServiceConfiguration
    {
        public string ExecutablePath { get; set; } = "";
        public List<string> Arguments { get; set; } = [];
        public string ProfileName { get; set; } = "";
        public string Engine { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
    }
}
