using System.ServiceProcess;

namespace Zapret2.ServiceHost;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Zapret2 Service Host работает только в Windows.");

        if (args.Length > 0 && !args[0].Equals("--console", StringComparison.OrdinalIgnoreCase) && args[0].StartsWith("--", StringComparison.Ordinal))
            return ServiceInstaller.Execute(args);

        if (Environment.UserInteractive && args.Contains("--console", StringComparer.OrdinalIgnoreCase))
        {
            using var service = new Zapret2WindowsService();
            service.RunConsole();
            return 0;
        }

        ServiceBase.Run(new Zapret2WindowsService());
        return 0;
    }
}
