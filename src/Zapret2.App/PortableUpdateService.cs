using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Zapret2.App;

internal sealed record PortableUpdatePackage(
    string? ApplicationPath,
    string? ServiceHostPath,
    string StagingDirectory,
    string Message)
{
    public bool HasUpdates => ApplicationPath is not null || ServiceHostPath is not null;
}

internal static class PortableUpdateService
{
    private const string ReleaseApi = "https://api.github.com/repos/reikidod/Zapret2/releases/tags/continuous";
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Zapret2ControlCenter/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static async Task<PortableUpdatePackage> CheckAndStageAsync(CancellationToken cancellationToken = default)
    {
        var response = await Client.GetAsync(ReleaseApi, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var releaseStream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var release = await JsonDocument.ParseAsync(releaseStream, cancellationToken: cancellationToken);

        var assets = release.RootElement.GetProperty("assets").EnumerateArray()
            .ToDictionary(
                item => item.GetProperty("name").GetString() ?? "",
                item => item.GetProperty("browser_download_url").GetString() ?? "",
                StringComparer.OrdinalIgnoreCase);

        string AssetUrl(string name) =>
            assets.TryGetValue(name, out var url) && Uri.TryCreate(url, UriKind.Absolute, out _)
                ? url
                : throw new InvalidDataException($"В continuous-релизе отсутствует файл {name}.");

        var staging = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Zapret2GUI", "updates", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(staging);

        var sumsPath = Path.Combine(staging, "SHA256SUMS.txt");
        await DownloadAsync(AssetUrl("SHA256SUMS.txt"), sumsPath, cancellationToken);
        var sums = ParseChecksums(await File.ReadAllTextAsync(sumsPath, cancellationToken));

        var appPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить путь к portable EXE.");
        appPath = Path.GetFullPath(appPath);

        string? stagedApp = null;
        var appHash = await HashFileAsync(appPath, cancellationToken);
        if (!sums.TryGetValue("Zapret2ControlCenter.exe", out var expectedAppHash))
            throw new InvalidDataException("В SHA256SUMS.txt отсутствует хэш приложения.");

        if (!appHash.Equals(expectedAppHash, StringComparison.OrdinalIgnoreCase))
        {
            stagedApp = Path.Combine(staging, "Zapret2ControlCenter.exe");
            await DownloadAsync(AssetUrl("Zapret2ControlCenter.exe"), stagedApp, cancellationToken);
            await VerifyHashAsync(stagedApp, expectedAppHash, cancellationToken);
        }

        string? stagedService = null;
        var servicePath = Path.Combine(AppContext.BaseDirectory, "Zapret2ServiceHost.exe");
        var serviceRunning = Process.GetProcessesByName("Zapret2ServiceHost").Length > 0;
        if (File.Exists(servicePath) && !serviceRunning)
        {
            if (!sums.TryGetValue("Zapret2ServiceHost.exe", out var expectedServiceHash))
                throw new InvalidDataException("В SHA256SUMS.txt отсутствует хэш службы.");
            var currentServiceHash = await HashFileAsync(servicePath, cancellationToken);
            if (!currentServiceHash.Equals(expectedServiceHash, StringComparison.OrdinalIgnoreCase))
            {
                stagedService = Path.Combine(staging, "Zapret2ServiceHost.exe");
                await DownloadAsync(AssetUrl("Zapret2ServiceHost.exe"), stagedService, cancellationToken);
                await VerifyHashAsync(stagedService, expectedServiceHash, cancellationToken);
            }
        }

        var message = stagedApp is null && stagedService is null
            ? serviceRunning
                ? "GUI актуален. Служба Windows сейчас работает, поэтому её исполняемый файл не трогался."
                : "Установлена последняя версия."
            : serviceRunning && stagedApp is not null
                ? "Найдено обновление GUI. Служба Windows работает; её файл будет оставлен без изменений."
                : "Обновление загружено и проверено по SHA-256.";

        return new PortableUpdatePackage(stagedApp, stagedService, staging, message);
    }

    public static void LaunchInstaller(PortableUpdatePackage package)
    {
        if (!package.HasUpdates) throw new InvalidOperationException("Нет подготовленных обновлений.");
        var appPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Не удалось определить путь к portable EXE.");
        appPath = Path.GetFullPath(appPath);

        var servicePath = Path.Combine(AppContext.BaseDirectory, "Zapret2ServiceHost.exe");
        var scriptPath = Path.Combine(package.StagingDirectory, "apply-update.cmd");
        var lines = new List<string>
        {
            "@echo off",
            "setlocal",
            $"set \"APP={appPath}\"",
            $"set \"APP_NEW={package.ApplicationPath ?? ""}\"",
            $"set \"SERVICE={servicePath}\"",
            $"set \"SERVICE_NEW={package.ServiceHostPath ?? ""}\"",
            "set /a ATTEMPTS=0",
            ":retry",
            "timeout /t 2 /nobreak >nul",
            "if not \"%APP_NEW%\"==\"\" copy /y \"%APP_NEW%\" \"%APP%\" >nul",
            "if errorlevel 1 goto failed",
            "if not \"%SERVICE_NEW%\"==\"\" copy /y \"%SERVICE_NEW%\" \"%SERVICE%\" >nul",
            "if errorlevel 1 goto failed",
            "start \"\" \"%APP%\"",
            "del \"%~f0\"",
            "exit /b 0",
            ":failed",
            "set /a ATTEMPTS+=1",
            "if %ATTEMPTS% LSS 30 goto retry",
            "echo Не удалось применить обновление. Исходный EXE сохранён.",
            "pause",
            "exit /b 1"
        };
        File.WriteAllLines(scriptPath, lines);
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"\"{scriptPath}\"\"")
        {
            UseShellExecute = true,
            WorkingDirectory = AppContext.BaseDirectory,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    private static Dictionary<string, string> ParseChecksums(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length >= 2 && parts[0].Length == 64)
                result[parts[^1].TrimStart('*')] = parts[0];
        }
        return result;
    }

    private static async Task DownloadAsync(string url, string path, CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var destination = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(destination, cancellationToken);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static async Task VerifyHashAsync(string path, string expected, CancellationToken cancellationToken)
    {
        var actual = await HashFileAsync(path, cancellationToken);
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            throw new InvalidDataException($"SHA-256 файла {Path.GetFileName(path)} не совпал с опубликованной суммой.");
        }
    }
}
