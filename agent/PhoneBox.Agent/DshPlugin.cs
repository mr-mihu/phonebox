using System.Diagnostics;
using System.Text.Json;
#if WINDOWS
using Microsoft.Win32;
#endif

namespace PhoneBox.Agent;

/// <summary>
/// Installs PhoneBox's DeepSeek Harness phone-bridge bundle into one of the computer's DSH profiles. DSH has no hook
/// file to edit: the bundle is a normal profile plugin, installed through the DSH CLI's own package command (which also
/// selects it in the profile's bundle list) from the copy of the bundle embedded in the agent.
/// </summary>
internal static class DshPlugin
{
    internal const string PluginName = "dsh-phonebox-bridge";
    internal const string BundleFolderName = "dsh-plugin";

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    /// <summary>One DSH profile the agent can install the phone-bridge into.</summary>
    internal sealed record Target(string Profile, string Kind, string Cli, bool Installed, string Dir);

    /// <summary>All install targets for one DSH home.</summary>
    internal sealed record Snapshot(string Home, Target[] Targets);

    /// <summary>Where the agent writes its embedded copy of the phone-bridge bundle before installing it by path.</summary>
    internal static string BundleDir => Path.Combine(AppPaths.LocalDir, BundleFolderName);

    /// <summary>
    /// The DSH home whose profiles are managed: the configured folder, else <c>$DSH_HOME</c>, else <c>~/.dsh</c>.
    /// A leading <c>~</c> is expanded to the user's profile; other text is kept as the existing session reader takes it.
    /// </summary>
    internal static string ResolveHome(string? configuredHome, string? envHome = null, string? userProfile = null)
    {
        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var home = configuredHome?.Trim();
        if (string.IsNullOrEmpty(home)) home = (envHome ?? Environment.GetEnvironmentVariable("DSH_HOME"))?.Trim();
        if (string.IsNullOrEmpty(home)) home = Path.Combine(profile, ".dsh");
        if (home == "~") return profile;
        if (home.StartsWith("~/", StringComparison.Ordinal) || home.StartsWith("~\\", StringComparison.Ordinal))
            return Path.Combine(profile, home[2..]);
        return home;
    }

    /// <summary>Current target list with each profile's installation state.</summary>
    public static async Task<Snapshot> SnapshotAsync(string? configuredHome, CancellationToken ct = default)
    {
        var home = ResolveHome(configuredHome);
        var desktopCli = FindDesktopCli();
        var npmCli = await FindNpmCliAsync(desktopCli, ct);
        return new Snapshot(home, DiscoverTargets(home, desktopCli, npmCli));
    }

    /// <summary>Discover profiles under the DSH home and pick the CLI that may manage each one.</summary>
    internal static Target[] DiscoverTargets(string home, string? desktopCli, string? npmCli)
    {
        var profilesRoot = Path.Combine(home, "profiles");
        if (!Directory.Exists(profilesRoot)) return [];
        var targets = new List<Target>();
        foreach (var dir in Directory.EnumerateDirectories(profilesRoot))
        {
            var name = Path.GetFileName(dir);
            if (name.Length == 0 || name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)) continue;
            if (!File.Exists(Path.Combine(dir, "package.json"))) continue;
            string? cli;
            string kind;
            // The npm CLI refuses the desktop profile; the desktop installation's bundled CLI is the one that manages it.
            if (name.Equals("desktop", StringComparison.OrdinalIgnoreCase))
            {
                cli = desktopCli;
                kind = "desktop";
            }
            else if (npmCli is not null)
            {
                cli = npmCli;
                kind = "cli";
            }
            else
            {
                cli = desktopCli;
                kind = "desktop";
            }
            if (cli is null) continue;
            targets.Add(new Target(name, kind, cli, Installed(dir), dir));
        }
        return targets.OrderBy(t => t.Profile.Equals("desktop", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(t => t.Profile, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>Whether the profile declares the phone-bridge dependency and selects its bundle layer.</summary>
    internal static bool Installed(string profileDir)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(profileDir, "package.json")),
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Object
                || !deps.TryGetProperty(PluginName, out _)) return false;
            if (!root.TryGetProperty("dsh", out var dsh) || dsh.ValueKind != JsonValueKind.Object
                || !dsh.TryGetProperty("profile", out var profile) || profile.ValueKind != JsonValueKind.Object
                || !profile.TryGetProperty("bundles", out var bundles) || bundles.ValueKind != JsonValueKind.Array) return false;
            foreach (var bundle in bundles.EnumerateArray())
                if (bundle.ValueKind == JsonValueKind.String && bundle.GetString() == PluginName) return true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    /// <summary>The pnpm spec that links a profile to the agent's extracted bundle directory.</summary>
    internal static string BundleSpec(string bundleDir) => "link:" + Path.GetFullPath(bundleDir).Replace('\\', '/');

    /// <summary>Install or remove the phone-bridge in the named discovered profile.</summary>
    /// <returns>installed, absent, failed or not-found.</returns>
    public static async Task<string> ChangeAsync(string? configuredHome, string profile, bool install, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(configuredHome, ct);
        return await ChangeCoreAsync(snapshot, profile, install, BundleDir,
            () => ExtractBundle(BundleDir),
            (start, token) => ToolProcess.RunAsync(start, CliTimeout, token, null),
            ct);
    }

    /// <summary>Testable core of <see cref="ChangeAsync"/>, with extraction and the CLI runner supplied by the caller.</summary>
    internal static async Task<string> ChangeCoreAsync(Snapshot snapshot, string profile, bool install, string bundleDir,
        Action extract, Func<ProcessStartInfo, CancellationToken, Task<ToolProcess.Result>> run, CancellationToken ct)
    {
        var target = snapshot.Targets.FirstOrDefault(t => t.Profile == profile);
        if (target is null) return "not-found";
        await Gate.WaitAsync(ct);
        try
        {
            if (install)
            {
                extract();
                var start = StartInfo(target, snapshot.Home, "add", BundleSpec(bundleDir));
                var result = await run(start, ct);
                if (result.ExitCode != 0) return "failed";
                return Installed(target.Dir) ? "installed" : "failed";
            }
            else
            {
                var start = StartInfo(target, snapshot.Home, "remove", PluginName);
                var result = await run(start, ct);
                if (result.ExitCode != 0) return "failed";
                return Installed(target.Dir) ? "failed" : "absent";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or TimeoutException or InvalidOperationException)
        {
            return "failed";
        }
        finally { Gate.Release(); }
    }

    private static ProcessStartInfo StartInfo(Target target, string home, string action, string spec)
    {
        var start = new ProcessStartInfo(target.Cli);
        start.ArgumentList.Add("plugin");
        start.ArgumentList.Add("--profile");
        start.ArgumentList.Add(target.Profile);
        start.ArgumentList.Add(action);
        start.ArgumentList.Add(spec);
        start.Environment["DSH_HOME"] = home;
        return start;
    }

    /// <summary>Write the embedded phone-bridge bundle into <paramref name="dir"/>, replacing older files of the same names.</summary>
    internal static void ExtractBundle(string dir)
    {
        Directory.CreateDirectory(dir);
        const string prefix = "dsh-plugin/";
        var assembly = typeof(DshPlugin).Assembly;
        var found = false;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
        {
            var relative = name[prefix.Length..].Replace('/', Path.DirectorySeparatorChar);
            var path = Path.Combine(dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var source = assembly.GetManifestResourceStream(name)!;
            using var destination = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            source.CopyTo(destination);
            found = true;
        }
        if (!found || !File.Exists(Path.Combine(dir, "package.json")) || !File.Exists(Path.Combine(dir, "index.js")))
            throw new InvalidOperationException("The embedded DeepSeek Harness plugin bundle is missing");
    }

    /// <summary>The desktop application's bundled DSH CLI, if that application is installed on this computer.</summary>
    internal static string? FindDesktopCli()
    {
        var isWindows = OperatingSystem.IsWindows();
        var relative = Path.Combine("resources", "runtime", "cli", "bin", isWindows ? "dsh.cmd" : "dsh");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? Check(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var full = Path.GetFullPath(path);
            if (!seen.Add(full)) return null;
            var candidate = Path.Combine(full, relative);
            return File.Exists(candidate) ? candidate : null;
        }

        // An environment path may point inside the installation (for example app.asar/dsh/node_modules/...), so walk up.
        string? Climb(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var dir = File.Exists(path) ? Path.GetDirectoryName(Path.GetFullPath(path)) : Path.GetFullPath(path);
            for (var i = 0; i < 12 && !string.IsNullOrEmpty(dir); i++)
            {
                if (Check(dir) is { } found) return found;
                dir = Path.GetDirectoryName(dir);
            }
            return null;
        }

        foreach (var env in new[] { "DSH_NODE_EXECUTABLE", "DSH_INSTALL_DIR" })
            if (Climb(Environment.GetEnvironmentVariable(env)) is { } envCli) return envCli;

        try
        {
            foreach (var process in Process.GetProcessesByName("DeepSeek Harness"))
            {
                using (process)
                {
                    try
                    {
                        if (Climb(process.MainModule?.FileName) is { } runningCli) return runningCli;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                        or NotSupportedException or IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }

#if WINDOWS
        foreach (var location in RegistryInstallLocations())
            if (Climb(location) is { } registryCli) return registryCli;
#endif

        foreach (var programFiles in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (Check(Path.Combine(programFiles, "DeepSeek Harness")) is { } pfCli) return pfCli;

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (var root in new[] { Path.Combine(local, "Programs", "DeepSeek Harness"), Path.Combine(local, "DeepSeek Harness") })
            if (Check(root) is { } localCli) return localCli;

        return null;
    }

#if WINDOWS
    private static List<string> RegistryInstallLocations()
    {
        var found = new List<string>();
        foreach (var (hive, view) in new[]
        {
            (RegistryHive.LocalMachine, RegistryView.Registry64), (RegistryHive.LocalMachine, RegistryView.Registry32),
            (RegistryHive.CurrentUser, RegistryView.Registry64), (RegistryHive.CurrentUser, RegistryView.Registry32),
        })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var sub in uninstall.GetSubKeyNames())
                {
                    try
                    {
                        using var key = uninstall.OpenSubKey(sub);
                        if (key?.GetValue("DisplayName") is not string display
                            || !display.StartsWith("DeepSeek Harness", StringComparison.OrdinalIgnoreCase)) continue;
                        if (key.GetValue("InstallLocation") is string location && !string.IsNullOrWhiteSpace(location))
                            found.Add(location);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return found;
    }
#endif

    /// <summary>The <c>dsh</c> command on PATH, if it starts and answers --version (a package-manager shim with no version does not).</summary>
    private static async Task<string?> FindNpmCliAsync(string? desktopCli, CancellationToken ct)
    {
        var isWindows = OperatingSystem.IsWindows();
        var names = isWindows ? new[] { "dsh.exe", "dsh.cmd" } : ["dsh"];
        var dirs = new List<string>();
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        dirs.AddRange(pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => d.Trim().Trim('"')).Where(d => d.Length > 0));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (isWindows)
        {
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pnpm"));
            dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Volta", "bin"));
            dirs.Add(Path.Combine(home, ".bun", "bin"));
            dirs.Add(Path.Combine(home, ".local", "share", "pnpm"));
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in dirs)
        {
            if (!seen.Add(dir)) continue;
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (!File.Exists(candidate)) continue;
                var full = Path.GetFullPath(candidate);
                if (desktopCli is not null && string.Equals(full, Path.GetFullPath(desktopCli), StringComparison.OrdinalIgnoreCase)) continue;
                if (await ProbeAsync(full, ct)) return full;
            }
        }
        return null;
    }

    private static async Task<bool> ProbeAsync(string path, CancellationToken ct)
    {
        try
        {
            var start = new ProcessStartInfo(path);
            start.ArgumentList.Add("--version");
            // ToolProcess bounds the run, closes its pipes and reaps a hung shim.
            var result = await ToolProcess.RunAsync(start, ProbeTimeout, ct);
            return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Output);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
