using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Zapret2.Core;

public sealed class Profile
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
    [JsonPropertyName("args")]
    public string Args { get; set; } = "";
    [JsonPropertyName("note")]
    public string Note { get; set; } = "";
    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "winws2";
}

public sealed class Components
{
    public string? Winws { get; set; }
    public string? Winws2 { get; set; }
    public string? LuaDirectory { get; set; }
    public string? Blockcheck { get; set; }
    public string? Blockcheck2 { get; set; }
    public string? BinaryDirectory => (Winws2 ?? Winws) is { } executable ? Path.GetDirectoryName(executable) : null;
    public string? ListsDirectory => string.IsNullOrWhiteSpace(BinaryDirectory)
        ? null : Path.GetFullPath(Path.Combine(BinaryDirectory, "..", "lists"));
    public string GameFilterTCP => GameFilterSettings.Read(BinaryDirectory).Tcp;
    public string GameFilterUDP => GameFilterSettings.Read(BinaryDirectory).Udp;
}

public sealed record GameFilterPorts(string Tcp, string Udp);

public static class GameFilterSettings
{
    private static readonly Regex PortRangeList = new(@"^\d{1,5}(?:-\d{1,5})?(?:,\d{1,5}(?:-\d{1,5})?)*$", RegexOptions.Compiled);

    public static GameFilterPorts Read(string? binaryDirectory)
    {
        const string disabled = "12";
        if (string.IsNullOrWhiteSpace(binaryDirectory)) return new(disabled, disabled);
        var root = Path.GetFullPath(Path.Combine(binaryDirectory, ".."));
        var path = Path.Combine(root, "utils", "game_filter.enabled");
        if (!File.Exists(path)) return new(disabled, disabled);

        var mode = "disabled";
        var tcp = "1024-65535";
        var udp = "1024-65535";
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Trim().Split('=', 2);
                var key = parts[0].Trim();
                var value = parts.Length == 2 ? parts[1].Trim() : "";
                if (key.Equals("mode", StringComparison.OrdinalIgnoreCase)) mode = value;
                else if (key.Equals("all", StringComparison.OrdinalIgnoreCase)) mode = "all";
                else if (key.Equals("tcp", StringComparison.OrdinalIgnoreCase))
                {
                    if (value.Length == 0) mode = "tcp";
                    else if (Validate(value)) tcp = value;
                }
                else if (key.Equals("udp", StringComparison.OrdinalIgnoreCase))
                {
                    if (value.Length == 0) mode = "udp";
                    else if (Validate(value)) udp = value;
                }
            }
        }
        catch (IOException) { return new(disabled, disabled); }
        catch (UnauthorizedAccessException) { return new(disabled, disabled); }

        return mode.ToLowerInvariant() switch
        {
            "all" => new(tcp, udp),
            "tcp" => new(tcp, disabled),
            "udp" => new(disabled, udp),
            _ => new(disabled, disabled)
        };
    }

    private static bool Validate(string value)
    {
        if (!PortRangeList.IsMatch(value)) return false;
        foreach (var part in value.Split(','))
        {
            var bounds = part.Split('-', 2);
            if (!int.TryParse(bounds[0], out var start) || start is < 1 or > 65535) return false;
            if (bounds.Length == 2 && (!int.TryParse(bounds[1], out var end) || end is < 1 or > 65535 || end < start)) return false;
        }
        return true;
    }
}

public sealed class AppConfig
{
    [JsonPropertyName("base_dir")]
    public string BaseDirectory { get; set; } = "";
    [JsonPropertyName("active")]
    public string ActiveProfile { get; set; } = "";
    [JsonPropertyName("seeded")]
    public List<string> Seeded { get; set; } = [];
    [JsonPropertyName("debug")]
    public bool DebugEnabled { get; set; }
    [JsonPropertyName("profiles")]
    public List<Profile> Profiles { get; set; } = [];
}

public sealed class ProfileStore
{
    public const string TemplateArgs = """
# Добавьте параметры из blockcheck2 или импортируйте готовый .cmd.
# Переменные: {BIN}, {LUA}, {LISTS}, {GAMEFILTERTCP}, {GAMEFILTERUDP}.
--wf-tcp-out=80,443
--lua-init=@"{LUA}\zapret-lib.lua"
--lua-init=@"{LUA}\zapret-antidpi.lua"
""";
    public string DirectoryPath { get; }
    public string ConfigPath => Path.Combine(DirectoryPath, "config.json");
    public AppConfig Config { get; private set; } = new();

    public ProfileStore(string? directory = null)
    {
        DirectoryPath = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Zapret2GUI");
        Directory.CreateDirectory(DirectoryPath);
    }

    public void Load()
    {
        AppConfig? loaded = null;
        var primaryInvalid = false;

        if (File.Exists(ConfigPath))
        {
            try { loaded = ReadConfig(ConfigPath); }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                primaryInvalid = true;
            }
        }

        if (loaded is null && File.Exists(ConfigPath + ".bak"))
        {
            try
            {
                loaded = ReadConfig(ConfigPath + ".bak");
                if (File.Exists(ConfigPath))
                    File.Copy(ConfigPath, Path.ChangeExtension(ConfigPath, ".broken"), true);
                File.Copy(ConfigPath + ".bak", ConfigPath, true);
                primaryInvalid = false;
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
            }
        }

        if (loaded is null && primaryInvalid && File.Exists(ConfigPath))
        {
            try { File.Copy(ConfigPath, Path.ChangeExtension(ConfigPath, ".broken"), true); } catch (IOException) { }
        }

        Config = loaded ?? new AppConfig();
        Config.Seeded ??= [];
        Config.Profiles ??= [];
        Config.Profiles = Config.Profiles
            .Where(p => p is not null)
            .Select(p => new Profile
            {
                Name = string.IsNullOrWhiteSpace(p.Name) ? "Импортированный профиль" : p.Name.Trim(),
                Args = p.Args ?? "",
                Note = p.Note ?? "",
                Engine = string.Equals(p.Engine, "winws", StringComparison.OrdinalIgnoreCase) ? "winws" : "winws2"
            })
            .ToList();

        // Keep the first duplicate name and rename subsequent entries without losing their arguments.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in Config.Profiles)
        {
            var baseName = profile.Name;
            for (var suffix = 2; !names.Add(profile.Name); suffix++)
                profile.Name = $"{baseName} ({suffix})";
        }

        SeedBuiltins();
        if (Config.Profiles.Count == 0)
            Config.Profiles.Add(new Profile { Name = "Шаблон", Args = TemplateArgs });
        if (!Config.Profiles.Any(p => p.Name == Config.ActiveProfile))
            Config.ActiveProfile = Config.Profiles[0].Name;

        try { Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the loaded data in memory; the UI reports the persistence error on the next save.
        }
    }

    private static AppConfig ReadConfig(string path) =>
        JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path, Encoding.UTF8),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppConfig();

    public void Save()
    {
        Directory.CreateDirectory(DirectoryPath);
        var temp = ConfigPath + ".tmp";
        var json = JsonSerializer.Serialize(Config, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        if (File.Exists(ConfigPath))
            File.Copy(ConfigPath, ConfigPath + ".bak", true);
        File.Move(temp, ConfigPath, true);
    }

    public int ImportProfiles(string path)
    {
        var imported = JsonSerializer.Deserialize<List<Profile>>(File.ReadAllText(path, Encoding.UTF8),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (imported is null || imported.Count == 0)
            throw new InvalidDataException("Файл не содержит профилей.");
        if (imported.Count > 500)
            throw new InvalidDataException("В одном файле допускается не более 500 профилей.");

        var valid = imported.Where(item => item is not null).Select(item => new Profile
        {
            Name = string.IsNullOrWhiteSpace(item.Name) ? "Импортированный профиль" : item.Name.Trim(),
            Args = item.Args ?? "",
            Note = item.Note ?? "",
            Engine = string.Equals(item.Engine, "winws", StringComparison.OrdinalIgnoreCase) ? "winws" : "winws2"
        }).ToList();
        var oversized = valid.FirstOrDefault(item => item.Args.Length > 256_000);
        if (oversized is not null)
            throw new InvalidDataException($"Профиль «{oversized.Name}» слишком большой.");
        if (valid.Count == 0)
            throw new InvalidDataException("В файле нет корректных профилей.");

        foreach (var item in valid)
        {
            item.Name = UniqueName(item.Name);
            Config.Profiles.Add(item);
        }
        Save();
        return valid.Count;
    }

    public void ExportProfiles(string path)
    {
        var json = JsonSerializer.Serialize(Config.Profiles, new JsonSerializerOptions { WriteIndented = true });
        var temp = path + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }

    public int SeedBuiltins(bool force = false)
    {
        var added = 0;
        foreach (var strategy in StrategyCatalog.All)
        {
            if (Config.Profiles.Any(p => p.Name.Equals(strategy.Name, StringComparison.OrdinalIgnoreCase)) ||
                (!force && Config.Seeded.Contains(strategy.Name))) continue;
            Config.Profiles.Add(new Profile { Name = strategy.Name, Args = strategy.Args, Note = strategy.Note });
            if (!Config.Seeded.Contains(strategy.Name)) Config.Seeded.Add(strategy.Name);
            added++;
        }
        return added;
    }

    public string UniqueName(string candidate, Profile? ignore = null)
    {
        candidate = string.IsNullOrWhiteSpace(candidate) ? "Новый профиль" : candidate.Trim();
        var used = Config.Profiles.Where(p => !ReferenceEquals(p, ignore))
            .Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(candidate)) return candidate;
        for (var i = 2; ; i++)
            if (!used.Contains($"{candidate} ({i})")) return $"{candidate} ({i})";
    }
}

public static class ComponentDiscovery
{
    public static Components Find(string? baseDirectory, int maxDepth = 7)
    {
        var result = new Components();
        if (string.IsNullOrWhiteSpace(baseDirectory) || !Directory.Exists(baseDirectory)) return result;
        var root = new DirectoryInfo(baseDirectory);
        if (root.Name.Equals("zapret-winws", StringComparison.OrdinalIgnoreCase) && root.Parent is not null)
            root = root.Parent;
        var stack = new Stack<(DirectoryInfo Dir, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            FileInfo[] files;
            try { files = dir.GetFiles(); } catch { continue; }
            foreach (var file in files)
            {
                if (result.Winws is null && file.Name.Equals("winws.exe", StringComparison.OrdinalIgnoreCase)) result.Winws = file.FullName;
                if (result.Winws2 is null && file.Name.Equals("winws2.exe", StringComparison.OrdinalIgnoreCase)) result.Winws2 = file.FullName;
                if (result.LuaDirectory is null && file.Name.Equals("zapret-lib.lua", StringComparison.OrdinalIgnoreCase)) result.LuaDirectory = dir.FullName;
                if (result.Blockcheck is null && file.Name.Equals("blockcheck.cmd", StringComparison.OrdinalIgnoreCase)) result.Blockcheck = file.FullName;
                if (result.Blockcheck2 is null && file.Name.Equals("blockcheck2.cmd", StringComparison.OrdinalIgnoreCase)) result.Blockcheck2 = file.FullName;
            }
            if (result.Winws is not null && result.Winws2 is not null && result.LuaDirectory is not null &&
                result.Blockcheck is not null && result.Blockcheck2 is not null) break;
            if (depth >= maxDepth) continue;
            DirectoryInfo[] children;
            try { children = dir.GetDirectories(); } catch { continue; }
            foreach (var child in children)
            {
                try { if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue; }
                catch { continue; }
                if (!child.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
                    !child.Name.Equals("cygwin", StringComparison.OrdinalIgnoreCase))
                    stack.Push((child, depth + 1));
            }
        }
        return result;
    }
}

public static class WinwsFinder
{
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    { "Windows", "$Recycle.Bin", "System Volume Information", "node_modules", ".git", "cygwin", "AppData", "WinSxS", "ProgramData", "Recovery", "$Windows.~BT" };

    public static IReadOnlyList<string> Find(int timeBudgetSeconds = 12, bool deep = true, IEnumerable<string>? searchRoots = null)
    {
        if (timeBudgetSeconds <= 0) return [];
        var roots = searchRoots?.ToList() ?? BuildDefaultRoots();
        roots = roots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var deadline = DateTime.UtcNow.AddSeconds(timeBudgetSeconds);
        var found = new List<string>();
        foreach (var root in roots)
        {
            Scan(root, deep ? 7 : 3, deadline, found);
            if (DateTime.UtcNow > deadline) break;
        }
        return found.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(Score)
            .ThenByDescending(p => File.GetLastWriteTimeUtc(p))
            .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static List<string> BuildDefaultRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string>
        {
            AppContext.BaseDirectory,
            Directory.GetCurrentDirectory(),
            Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)) ?? AppContext.BaseDirectory,
            Path.Combine(home, "Downloads"),
            Path.Combine(home, "Desktop"),
            Path.Combine(home, "Documents"),
            Path.Combine(home, "OneDrive", "Downloads"),
            Path.Combine(home, "OneDrive", "Desktop"),
            Path.Combine(home, "OneDrive", "Documents"),
            home
        };
        var configured = Environment.GetEnvironmentVariable("ZAPRET2_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Insert(0, configured);
        foreach (var variable in new[] { "ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA" })
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) roots.Add(value);
        }
        var pathValue = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var entry in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (File.Exists(Path.Combine(entry, "winws2.exe")) || File.Exists(Path.Combine(entry, "winws.exe"))) roots.Insert(0, entry);
        }
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
            roots.Add(drive.RootDirectory.FullName);
        return roots.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
    }

    private static int Score(string exe)
    {
        var folder = new DirectoryInfo(Path.GetDirectoryName(exe)!);
        DirectoryInfo? bundleRoot = null;
        DirectoryInfo? ancestor = folder;
        for (var i = 0; i <= 3 && ancestor is not null; i++, ancestor = ancestor.Parent)
        {
            if (!File.Exists(Path.Combine(ancestor.FullName, "blockcheck", "blockcheck2.cmd")) && !File.Exists(Path.Combine(ancestor.FullName, "blockcheck", "blockcheck.cmd"))) continue;
            bundleRoot = ancestor;
            break;
        }
        var components = ComponentDiscovery.Find(bundleRoot?.FullName ?? folder.FullName);
        return (components.LuaDirectory is not null ? 2 : 0) + (bundleRoot is not null && (components.Blockcheck is not null || components.Blockcheck2 is not null) ? 1 : 0);
    }

    private static void Scan(string root, int maxDepth, DateTime deadline, List<string> found)
    {
        var stack = new Stack<(string Path, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0 && DateTime.UtcNow < deadline)
        {
            var (path, depth) = stack.Pop();
            string[] files;
            try { files = Directory.GetFiles(path); } catch { continue; }
            foreach (var file in files)
                if (Path.GetFileName(file).Equals("winws2.exe", StringComparison.OrdinalIgnoreCase) || Path.GetFileName(file).Equals("winws.exe", StringComparison.OrdinalIgnoreCase)) found.Add(file);
            if (depth >= maxDepth) continue;
            string[] dirs;
            try { dirs = Directory.GetDirectories(path); } catch { continue; }
            foreach (var dir in dirs)
            {
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                if (!Skip.Contains(Path.GetFileName(dir))) stack.Push((dir, depth + 1));
            }
        }
    }
}

public static class TrafficScopeAnalyzer
{
    private static readonly Regex PortFilter =
        new(@"--(?:wf-(?:tcp|udp)-out|filter-(?:tcp|udp))\s*(?:=|\s)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<string> GetWarnings(string profileTemplate)
    {
        if (!PortFilter.IsMatch(profileTemplate)) return [];
        return
        [
            "Профиль использует фильтры по сетевым протоколам/портам, а не по имени приложения. Он может затрагивать трафик других программ, если тот попадает под эти правила.",
            "Совместимость Steam, Telegram Proxy, Valorant и других приложений не гарантируется. При проблемах остановите профиль и проверьте его правила."
        ];
    }
}

public static class LaunchPreflight
{
    private static readonly Regex LuaReference =
        new(@"\{LUA\}[\\/]+([^\s""]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ListReference =
        new(@"\{LISTS\}[\\/]+([^\s""]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static IReadOnlyList<string> Validate(string profileTemplate, Components components, string engine = "winws2")
    {
        var errors = new List<string>();
        var classic = engine.Equals("winws", StringComparison.OrdinalIgnoreCase);
        var executable = classic ? components.Winws : components.Winws2;
        var engineName = classic ? "winws.exe" : "winws2.exe";
        if (string.IsNullOrWhiteSpace(executable))
            errors.Add($"Не найден {engineName}.");
        else
        {
            if (!File.Exists(executable)) errors.Add($"Файл {engineName} больше не существует по сохранённому пути.");
            var directory = Path.GetDirectoryName(executable)!;
            if (!File.Exists(Path.Combine(directory, "WinDivert.dll"))) errors.Add("Не найден WinDivert.dll рядом с выбранным движком.");
            if (!File.Exists(Path.Combine(directory, "WinDivert64.sys"))) errors.Add("Не найден WinDivert64.sys рядом с выбранным движком.");
            if (!File.Exists(Path.Combine(directory, "cygwin1.dll"))) errors.Add("Не найден cygwin1.dll рядом с выбранным движком.");
        }
        if (profileTemplate.Contains("{LUA}", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(components.LuaDirectory) || !Directory.Exists(components.LuaDirectory))
                errors.Add("Профиль использует {LUA}, но каталог Lua не найден.");
            else
            {
                foreach (Match match in LuaReference.Matches(profileTemplate))
                {
                    var relativeName = match.Groups[1].Value.TrimEnd('\\', '/');
                    if (relativeName.Length > 0 && !File.Exists(Path.Combine(components.LuaDirectory, relativeName)))
                        errors.Add($"Не найден Lua-файл: {relativeName}");
                }
            }
        }
        var listMatches = ListReference.Matches(profileTemplate);
        if (listMatches.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(components.ListsDirectory) || !Directory.Exists(components.ListsDirectory))
                errors.Add("Профиль использует папку lists, но она не найдена рядом с bundle.");
            else
            {
                foreach (Match match in listMatches)
                {
                    var relativeName = match.Groups[1].Value.TrimEnd('\\', '/');
                    if (relativeName.Length > 0 && !File.Exists(Path.Combine(components.ListsDirectory, relativeName)))
                        errors.Add($"Не найден файл списка: {relativeName}. Откройте раздел «Списки» и обновите общие списки.");
                }
            }
        }
        return errors;
    }
}

public static class ArgumentParser
{
    private static readonly Regex Variable = new(@"\{(BIN|LUA|LISTS)\}([\\/]?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ValueVariable = new(@"\{(GAMEFILTERTCP|GAMEFILTERUDP)\}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Leftover = new(@"\{[A-Za-z_]+\}", RegexOptions.Compiled);

    public static List<string> Tokenize(string text, bool keepQuotes = false)
    {
        var filtered = string.Join(" ", text.Replace("\r\n", "\n").Split('\n')
            .Where(line => !line.TrimStart().StartsWith('#')));
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        var hasToken = false;
        foreach (var ch in filtered)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
                hasToken = true;
                if (keepQuotes) current.Append(ch);
            }
            else if (char.IsWhiteSpace(ch) && !inQuote)
            {
                if (hasToken) { tokens.Add(current.ToString()); current.Clear(); hasToken = false; }
            }
            else { current.Append(ch); hasToken = true; }
        }
        if (inQuote) throw new FormatException("В аргументах незакрытая кавычка (\").");
        if (hasToken) tokens.Add(current.ToString());
        return tokens;
    }

    public static List<string> Render(string template, Components components)
    {
        var tokens = Tokenize(template);
        var result = new List<string>();
        foreach (var token in tokens)
        {
            var replaced = Variable.Replace(token, match =>
            {
                var name = match.Groups[1].Value.ToUpperInvariant();
                var path = name switch
                {
                    "BIN" => components.BinaryDirectory,
                    "LUA" => components.LuaDirectory,
                    "LISTS" => components.ListsDirectory,
                    _ => null
                };
                if (path is null)
                    throw new InvalidOperationException($"Используется {{{name}}}, но компонент не найден в выбранной папке.");
                return path.TrimEnd('\\', '/') + (match.Groups[2].Value.Length > 0 ? "\\" : "");
            });
            replaced = ValueVariable.Replace(replaced, match =>
                match.Groups[1].Value.Equals("GAMEFILTERTCP", StringComparison.OrdinalIgnoreCase)
                    ? components.GameFilterTCP
                    : components.GameFilterUDP);
            var leftover = Leftover.Match(replaced);
            if (leftover.Success) throw new FormatException($"Неизвестная переменная {leftover.Value} (доступны {{BIN}}, {{LUA}}, {{LISTS}}, {{GAMEFILTERTCP}}, {{GAMEFILTERUDP}}).");
            result.Add(replaced);
        }
        return result;
    }

    public static (string Args, List<string> Warnings) ImportCmd(string text)
    {
        text = Regex.Replace(text, @"\^[ \t]*\r?\n", " ");
        string? best = null;
        var bestCount = 0;
        foreach (var line in text.Split('\n'))
        {
            var stripped = line.Trim();
            if (stripped.StartsWith("rem ", StringComparison.OrdinalIgnoreCase) ||
                stripped.StartsWith("@rem ", StringComparison.OrdinalIgnoreCase) ||
                stripped.StartsWith("::", StringComparison.Ordinal) ||
                !stripped.Contains("--", StringComparison.Ordinal)) continue;
            var count = Regex.Matches(stripped, @"(?:^|\s)--[a-z]", RegexOptions.IgnoreCase).Count;
            if (count > bestCount) { best = stripped; bestCount = count; }
        }
        if (best is null) throw new FormatException("В файле не найдена строка с параметрами вида --option.");
        var args = best[best.IndexOf("--", StringComparison.Ordinal)..];
        args = Regex.Replace(args, @"\^([&|<>^])", "$1");
        args = args.Replace("%~dp0", "{BIN}\\", StringComparison.OrdinalIgnoreCase);
        args = Regex.Replace(args, @"%(BIN|LUA)%(?![\\/])", m => "{" + m.Groups[1].Value.ToUpperInvariant() + "}\\", RegexOptions.IgnoreCase);
        args = Regex.Replace(args, @"%(BIN|LUA)%", m => "{" + m.Groups[1].Value.ToUpperInvariant() + "}", RegexOptions.IgnoreCase);
        var warnings = Regex.Matches(args, @"%[^%\s]+%").Cast<Match>().Select(m => m.Value).Distinct().ToList();
        if (warnings.Count > 0) warnings.Insert(0, "Остались переменные cmd — замените их вручную на пути или {BIN}/{LUA}.");
        var lines = new List<string>();
        foreach (var token in Tokenize(args, true))
        {
            if (token.StartsWith("--", StringComparison.Ordinal) || lines.Count == 0) lines.Add(token);
            else lines[^1] += " " + token;
        }
        return (string.Join(Environment.NewLine, lines) + Environment.NewLine, warnings);
    }
}

public sealed class WinwsRunner : IDisposable
{
    private Process? _process;
    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private volatile bool _stopRequested;
    private readonly object _sync = new();

    public bool IsRunning
    {
        get
        {
            try { return _process is { HasExited: false }; }
            catch { return false; }
        }
    }

    public event Action<string>? OutputReceived;
    public event Action<int?, bool>? Exited;

    public void Start(string exe, IReadOnlyList<string> args)
    {
        if (!File.Exists(exe)) throw new FileNotFoundException("Исполняемый файл выбранного движка не найден.", exe);

        lock (_sync)
        {
            // Do not tear down a previous reader task: it may still be draining the
            // process pipes and delivering the final diagnostics to the UI.
            if (_process is not null)
            {
                bool previousExited;
                try { previousExited = _process.HasExited; }
                catch (InvalidOperationException) { previousExited = true; }

                if (!previousExited)
                    throw new InvalidOperationException("DPI-движок уже запущен.");

                if (_pumpTask is { IsCompleted: false })
                    throw new InvalidOperationException("Предыдущий процесс завершился, но журнал ещё обрабатывается. Повторите запуск через несколько секунд.");

                _pumpCts?.Dispose();
                _process.Dispose();
                _pumpCts = null;
                _process = null;
                _pumpTask = null;
            }

            var start = new ProcessStartInfo(exe)
            {
                WorkingDirectory = Path.GetDirectoryName(exe)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) start.ArgumentList.Add(arg);

            _stopRequested = false;
            var process = new Process { StartInfo = start, EnableRaisingEvents = true };
            try
            {
                if (!process.Start()) throw new InvalidOperationException("Windows не смог запустить выбранный DPI-движок.");
            }
            catch
            {
                process.Dispose();
                throw;
            }

            _process = process;
            _pumpCts = new CancellationTokenSource();
            _pumpTask = PumpAsync(process, _pumpCts.Token);
        }
    }

    private async Task PumpAsync(Process process, CancellationToken token)
    {
        int? exitCode = null;
        try
        {
            var stdout = ReadLines(process.StandardOutput, token);
            var stderr = ReadLines(process.StandardError, token);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            OutputReceived?.Invoke("[runner] " + ex.Message);
            try { if (process.HasExited) exitCode = process.ExitCode; } catch { }
        }
        finally
        {
            var hasExited = false;
            try { hasExited = process.HasExited; } catch { }
            if (hasExited)
            {
                try { exitCode ??= process.ExitCode; } catch { }
                Exited?.Invoke(exitCode, _stopRequested);
            }
            else if (token.IsCancellationRequested)
            {
                OutputReceived?.Invoke("[runner] Чтение вывода остановлено до подтверждённого завершения процесса.");
            }
        }
    }

    private async Task ReadLines(StreamReader reader, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line is null) break;
            OutputReceived?.Invoke(line);
        }
    }

    public async Task StopAsync()
    {
        var process = _process;
        if (process is null) return;
        try
        {
            // A process can exit on its own between the UI status poll and this call.
            // Still wait for the output pump so the final stdout/stderr lines are not lost.
            if (!process.HasExited)
            {
                _stopRequested = true;
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            }

            if (_pumpTask is not null)
                await _pumpTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception ex)
        {
            OutputReceived?.Invoke("[runner] Не удалось остановить процесс: " + ex.Message);
        }
        catch (TimeoutException)
        {
            _pumpCts?.Cancel();
            OutputReceived?.Invoke("[runner] Истекло время ожидания завершения процесса.");
        }
    }

    public void Dispose()
    {
        // Last-resort cleanup: closing the GUI must not leave an unmanaged winws2
        // process behind if a caller forgot to invoke StopAsync first.
        var process = _process;
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    _stopRequested = true;
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5000);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or System.NotSupportedException)
            {
                OutputReceived?.Invoke("[runner] Не удалось завершить процесс при закрытии: " + ex.Message);
            }
        }

        _pumpCts?.Cancel();
        try { _pumpTask?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        _process?.Dispose();
        _pumpCts?.Dispose();
        _process = null;
        _pumpCts = null;
        _pumpTask = null;
    }
}

public sealed record RunningProcessInfo(string Name, int Id, string? ExecutablePath);

public static class WindowsIntegration
{
    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public static bool RelaunchAsAdministrator(string? arguments = null)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = arguments ?? ""
            });
            return true;
        }
        catch { return false; }
    }

    public static void LaunchBlockcheck(string script)
    {
        if (!File.Exists(script)) throw new FileNotFoundException("Файл blockcheck не найден.", script);
        var quoted = "\"\"" + script + "\"\"";
        Process.Start(new ProcessStartInfo("cmd.exe", $"/d /s /k {quoted}")
        {
            WorkingDirectory = Path.GetDirectoryName(script)!,
            UseShellExecute = true
        });
    }

    public static IReadOnlyList<RunningProcessInfo> GetRunningDpiProcesses()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "winws", "winws2" };
        var found = new List<RunningProcessInfo>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (!names.Contains(process.ProcessName)) continue;
                string? path = null;
                try { path = process.MainModule?.FileName; } catch { }
                found.Add(new RunningProcessInfo(process.ProcessName, process.Id, path));
            }
            catch { }
            finally { process.Dispose(); }
        }
        return found.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToList();
    }

    public static IReadOnlyList<string> RunningDpiProcesses() =>
        GetRunningDpiProcesses().Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed record Strategy(string Key, string Name, string Note, string Args);

public static class StrategyCatalog
{
    private const string Head = """
--wf-tcp-out=80,443
--wf-udp-out=443
--lua-init=@"{LUA}\zapret-lib.lua" --lua-init=@"{LUA}\zapret-antidpi.lua"
--lua-init="fake_default_tls = tls_mod(fake_default_tls,'rnd,rndsni')"
""";
    private const string Http = """
--filter-tcp=80 --filter-l7=http
--out-range=-d10
--payload=http_req
--lua-desync=fake:blob=fake_default_http:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:tcp_md5
--lua-desync=fakedsplit:ip_autottl=-2,3-20:ip6_autottl=-2,3-20:tcp_md5
--new
""";
    private const string Quic = """
--filter-udp=443 --filter-l7=quic
--payload=quic_initial
--lua-desync=fake:blob=fake_default_quic:repeats=11
""";
    private static string Tls(params string[] desync) =>
        "--filter-tcp=443 --filter-l7=tls\n--out-range=-d10\n--payload=tls_client_hello\n" +
        string.Join("\n", desync.Select(d => "--lua-desync=" + d)) + "\n--new\n";
    private static string Build(string tls) => Head + "\n" + Http + "\n" + tls + "\n" + Quic;

    public static readonly IReadOnlyList<Strategy> All =
    [
        new("01_official_example", "01 Официальный пример", "Копия логики preset2_example.cmd: fake (md5, seq-10000) + multidisorder. Начните с неё.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:tcp_seq=-10000:repeats=6", "multidisorder:pos=midsld"))),
        new("02_youtube_style", "02 Стиль YouTube", "fake с SNI www.google.com (11 повторов) + multidisorder. При проблемах с YouTube.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:repeats=11:tls_mod=rnd,dupsid,sni=www.google.com", "multidisorder:pos=1,midsld"))),
        new("03_datanoack", "03 Фейк без ACK", "Фулинг через сброс ACK вместо md5. Если md5 не работает у провайдера.",
            Build(Tls("fake:blob=fake_default_tls:tcp_flags_unset=ack:tls_mod=rnd,rndsni,dupsid,padencap:repeats=6", "multidisorder:pos=midsld"))),
        new("04_badack", "04 Битый ACK + ts_up", "Искажённый ACK (-66000), tcp_ts_up и auto TTL. Экспериментальная.",
            Build(Tls("fake:blob=fake_default_tls:tcp_ack=-66000:tcp_ts_up:tls_mod=rnd:repeats=6", "multidisorder:pos=7,sld+1:tcp_ack=-66000:tcp_ts_up:ip_autottl=-1,3-20:ip6_autottl=-1,3-20"))),
        new("05_multisplit_seqovl", "05 Multisplit seqovl", "Без фейков: разрез ClientHello с перекрытием seqovl.",
            Build(Tls("multisplit:pos=1:seqovl=5:seqovl_pattern=0x1603030000"))),
        new("06_syndata_tls", "06 Syndata + multisplit", "Данные в SYN + multisplit. Экспериментальная.",
            Build("--filter-tcp=443\n--out-range=-d10\n" +
                "--lua-desync=syndata:blob=fake_default_tls:tls_mod=rnd,rndsni\n" +
                "--lua-desync=multisplit:pos=1,midsld\n--new")),
        new("07_ts_fooling", "07 Фулинг по timestamp", "Требует включённых TCP timestamps через enable_timestamps.cmd из бандла.",
            Build(Tls("fake:blob=fake_default_tls:tcp_ts=-1000:tls_mod=rnd,sni=www.google.com:repeats=6", "multidisorder:pos=midsld"))),
        new("08_disorder_only", "08 Только disorder", "Лёгкий вариант без fake: multidisorder по середине SLD.",
            Build(Tls("multidisorder:pos=midsld"))),
        new("09_fake_light", "09 Fake · лёгкий", "Низкое число повторов fake и один проход disorder. Отдельный вариант для сравнения нагрузки.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:repeats=3", "multidisorder:pos=midsld"))),
        new("10_fake_balanced", "10 Fake · сбалансированный", "Среднее число повторов fake без дополнительных модификаторов TCP.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:repeats=8", "multidisorder:pos=midsld"))),
        new("11_seq_offset_5000", "11 Seq offset −5000", "Fake с альтернативным TCP sequence offset и disorder.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:tcp_seq=-5000:repeats=6", "multidisorder:pos=midsld"))),
        new("12_disorder_start", "12 Disorder · начало", "Fake с md5 и disorder в начальной позиции TLS.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:repeats=6", "multidisorder:pos=1"))),
        new("13_disorder_sld_plus", "13 Disorder · SLD+1", "Fake с md5 и смещением disorder относительно SLD.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:repeats=11", "multidisorder:pos=sld+1"))),
        new("14_noack_light", "14 No-ACK · лёгкий", "Сброс ACK вместо md5 с небольшим числом повторов.",
            Build(Tls("fake:blob=fake_default_tls:tcp_flags_unset=ack:tls_mod=rnd,rndsni:repeats=3", "multidisorder:pos=midsld"))),
        new("15_noack_heavy", "15 No-ACK · усиленный", "Сброс ACK с большим числом повторов; экспериментальный вариант.",
            Build(Tls("fake:blob=fake_default_tls:tcp_flags_unset=ack:tls_mod=rnd,rndsni:repeats=11", "multidisorder:pos=midsld"))),
        new("16_badack_start", "16 Bad ACK · начало", "Искажённый ACK с disorder в начальной позиции. Экспериментальная.",
            Build(Tls("fake:blob=fake_default_tls:tcp_ack=-66000:tls_mod=rnd:repeats=6", "multidisorder:pos=1:tcp_ack=-66000"))),
        new("17_timestamp_500", "17 Timestamp −500", "Вариант TCP timestamp с меньшим отрицательным смещением. Требует совместимости TCP timestamps.",
            Build(Tls("fake:blob=fake_default_tls:tcp_ts=-500:tls_mod=rnd,rndsni:repeats=6", "multidisorder:pos=midsld"))),
        new("18_multisplit_dual", "18 Multisplit · два разреза", "Multisplit по началу и середине ClientHello без fake.",
            Build(Tls("multisplit:pos=1,midsld"))),
        new("19_multisplit_seqovl3", "19 Multisplit · seqovl 3", "Multisplit с меньшим перекрытием и TLS-паттерном.",
            Build(Tls("multisplit:pos=1:seqovl=3:seqovl_pattern=0x1603030000"))),
        new("20_fake_split_mix", "20 Fake + split mix", "Комбинация fake и multisplit для отдельного сравнительного теста.",
            Build(Tls("fake:blob=fake_default_tls:tcp_md5:repeats=6", "multisplit:pos=1,midsld")))
    ];
}
