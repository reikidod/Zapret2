using System.ServiceProcess;

namespace Zapret2.ServiceHost;

internal static class Program
{
    private static void Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Zapret2 Service Host работает только в Windows.");

        if (Environment.UserInteractive && args.Contains("--console", StringComparer.OrdinalIgnoreCase))
        {
            using var service = new Zapret2WindowsService();
            service.RunConsole();
            return;
        }

        ServiceBase.Run(new Zapret2WindowsService());
    }
}
