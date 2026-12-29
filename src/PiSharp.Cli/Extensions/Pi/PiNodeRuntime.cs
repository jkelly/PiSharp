// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/coding-agent/src/core/extensions/loader.ts (getAliases: extensions resolve
// Pi's own packages, and jiti loads them) and packages/coding-agent/package.json (the Pi 1.12.0 dependency set).
using System.Text.Json;
using System.Text.Json.Nodes;
using PiSharp.Cli.Pi;

namespace PiSharp.Cli.Extensions.Pi;

/// <summary>
/// The Pi packages extensions run against: on first extension use the exact Pi 1.12.0 packages are
/// installed with the user's npm into a version/policy-isolated child of <c>&lt;agentDir&gt;/pisharp/pi-runtime</c>
/// (or <c>PISHARP_PI_RUNTIME_DIR</c>), the installed tree is checked against the shipped lockfile, and the result is recorded in
/// <c>provenance.json</c>. The Node host then loads extensions with Pi's own jiti and aliases, as upstream's loader does. Offline
/// (<c>PI_OFFLINE</c>) or without npm, PiSharp's built-in compatibility modules are the fallback, and the run says so.
/// Upgrade authorized 2026-11-08: pi-modules.mjs suppresses default attribution on the actual shared agent-core module before
/// extensions load. TypeBox/jiti identity stays native; explicit extension attribution is preserved. Older caches are never altered.
/// Security review 2026-12-17 (M11): the install is <c>npm ci --ignore-scripts</c> from the package-lock.json CI installs and tests
/// (tools/NodeBridge/runtime-fixture-1120, embedded in this assembly), so every one of the ~120 packages is pinned by version and
/// integrity and no package's install script runs. A plain <c>npm install</c> from <see cref="PackageJson"/> would float every
/// transitive dependency and run its scripts. None of the locked packages needs its script: protobufjs's postinstall only prints
/// version warnings, and CI runs the ABI tests on an <c>--ignore-scripts</c> install. To move to a new Pi version, commit the new
/// fixture's lockfile and point the EmbeddedResource in PiSharp.Cli.csproj at it.
/// </summary>
internal static class PiNodeRuntime
{
    internal const string PiVersion = "1.12.0";
    internal const string RuntimePolicy = "no-default-attribution-v1";
    internal const string CacheVersion = PiVersion + "-" + RuntimePolicy;
    internal const string ProvenanceFile = "provenance.json";
    /// <summary>Pi 1.12.0's packages/coding-agent/package.json undici, retained as an exact npm override.</summary>
    internal const string UndiciVersion = "8.12.4";
    /// <summary>The manifest name of the embedded package-lock.json (PiSharp.Cli.csproj).</summary>
    internal const string LockfileResource = "PiSharp.Cli.PiRuntime.package-lock.json";
    /// <summary>The npm arguments of the install: the shipped lockfile exactly, and no lifecycle scripts.</summary>
    internal static readonly IReadOnlyList<string> InstallArguments = ["ci", "--ignore-scripts", "--no-audit", "--no-fund", "--loglevel=error"];

    /// <summary>The bytes of the shipped package-lock.json for <see cref="PackageJson"/>.</summary>
    internal static byte[] Lockfile()
    {
        using var stream = typeof(PiNodeRuntime).Assembly.GetManifestResourceStream(LockfileResource)
            ?? throw new InvalidDataException("the Pi runtime package-lock.json is missing from this build");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>The pinned set: the packages upstream's getAliases resolves for extensions, their loader (jiti) and, through overrides,
    /// every @earendil-works package in the aliases at exactly 1.12.0 and
    /// undici at exactly <see cref="UndiciVersion"/>.</summary>
    internal static JsonObject PackageJson() => new()
    {
        ["name"] = "pisharp-pi-runtime", ["private"] = true,
        ["description"] = "Pi " + PiVersion + " packages for PiSharp extensions, with undici " + UndiciVersion + " (installed by PiSharp; do not edit)",
        ["dependencies"] = new JsonObject
        {
            ["@earendil-works/pi-coding-agent"] = PiVersion, ["@earendil-works/pi-ai"] = PiVersion, ["@earendil-works/pi-tui"] = PiVersion,
            ["@earendil-works/pi-agent-core"] = PiVersion, ["typebox"] = "1.3.27", ["jiti"] = "2.7.0"
        },
        ["overrides"] = new JsonObject
        {
            ["@earendil-works/pi-ai"] = PiVersion, ["@earendil-works/pi-tui"] = PiVersion, ["@earendil-works/pi-agent-core"] = PiVersion,
            ["@earendil-works/pi-mcp"] = PiVersion, ["@earendil-works/pi-codemode"] = PiVersion, ["@earendil-works/pi-schema"] = PiVersion,
            ["@earendil-works/pi-telemetry"] = PiVersion,
            ["undici"] = UndiciVersion
        }
    };

    internal static string Directory(string agentDir, Func<string, string?> environment) => Path.Combine(
        environment("PISHARP_PI_RUNTIME_DIR") is { Length: > 0 } configured ? Path.GetFullPath(configured)
            : Path.Combine(agentDir, "pisharp", "pi-runtime"), CacheVersion);

    /// <summary>The installed and verified <c>node_modules</c>, installing first when needed. Null with a reason when the run falls
    /// back to the built-in compatibility modules.</summary>
    internal static async Task<(string? NodeModules, string? Fallback)> EnsureAsync(string agentDir, Func<string, string?> environment,
        TextWriter output, PiSharp.Cli.Packages.PiPackageProcesses? processes, CancellationToken token)
    {
        var directory = Directory(agentDir, environment);
        var nodeModules = Path.Combine(directory, "node_modules");
        if (IsInstalled(directory)) return (nodeModules, null);
        if (System.IO.Directory.Exists(directory))
            return (null, "the unverified runtime cache was preserved for inspection: " + directory + "; extensions use PiSharp's built-in compatibility modules");
        if (PiCommand.IsTruthyEnvFlag(environment("PI_OFFLINE")))
            return (null, "offline (PI_OFFLINE): Pi " + PiVersion + " packages are not installed; extensions use PiSharp's built-in compatibility modules");
        processes ??= new() { Output = output, ErrorOutput = output };
        var npm = OperatingSystem.IsWindows() ? "npm.cmd" : "npm";
        // Security review 2026-12-17 (H2): the probes run in the runtime cache's parent folder (under the agent folder, or the configured
        // PISHARP_PI_RUNTIME_DIR), not in the (possibly untrusted) current folder. Never in the target itself: creating it here would make
        // the install below refuse it as an unverified cache.
        var probeDirectory = Path.GetDirectoryName(Path.GetFullPath(directory)) ?? Path.GetFullPath(agentDir);
        try
        {
            System.IO.Directory.CreateDirectory(probeDirectory);
            processes.RunSync(npm, ["--version"], probeDirectory);
        }
        catch (Exception error) when (error is PiSharp.Cli.Packages.PiPackageException or System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return (null, "npm is not available: Pi " + PiVersion + " packages cannot be installed; extensions use PiSharp's built-in compatibility modules"); }
        // Installed into a staging folder and moved into place, so a concurrent or interrupted install never leaves a partial runtime.
        var staging = directory + ".staging-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var lockfile = Lockfile();
            System.IO.Directory.CreateDirectory(staging);
            await File.WriteAllTextAsync(Path.Combine(staging, "package.json"), PackageJson().ToJsonString(Indented) + "\n", token).ConfigureAwait(false);
            await File.WriteAllBytesAsync(Path.Combine(staging, "package-lock.json"), lockfile, token).ConfigureAwait(false);
            await output.WriteLineAsync($"Installing Pi {PiVersion} packages for extensions into {directory} (npm ci)...").ConfigureAwait(false);
            await processes.RunAsync(npm, InstallArguments, staging, token).ConfigureAwait(false);
            var provenance = Verify(staging, lockfile);
            // The override must have applied: every undici the lockfile resolves is the pinned version.
            var undici = provenance["packages"]!.AsArray().Where(item => item!["name"]!.GetValue<string>() == "undici").Select(item => item!["version"]!.GetValue<string>()).ToList();
            if (undici.Count == 0 || undici.Any(version => version != UndiciVersion))
                throw new InvalidDataException($"undici resolved to {(undici.Count == 0 ? "nothing" : string.Join(", ", undici))}, not the pinned {UndiciVersion}");
            provenance["directory"] = directory;
            provenance["policy"] = RuntimePolicy;
            provenance["node"] = Capture(processes, OperatingSystem.IsWindows() ? "node.exe" : "node", probeDirectory);
            provenance["npm"] = Capture(processes, npm, probeDirectory);
            await File.WriteAllTextAsync(Path.Combine(staging, ProvenanceFile), provenance.ToJsonString(Indented) + "\n", token).ConfigureAwait(false);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
            // Never delete an old/corrupt/custom cache. A failed upgrade leaves every existing runtime available for rollback.
            if (System.IO.Directory.Exists(directory) && !IsInstalled(directory))
                throw new InvalidDataException("the target runtime cache already exists and is not verified; it was preserved: " + directory);
            if (!System.IO.Directory.Exists(directory)) System.IO.Directory.Move(staging, directory);
            if (!IsInstalled(directory)) throw new InvalidDataException("the installed packages could not be moved into " + directory);
            var packages = provenance["packages"]!.AsArray().Count;
            await output.WriteLineAsync($"Installed Pi {PiVersion} packages ({packages} packages, matching PiSharp's pinned package-lock.json); provenance: {Path.Combine(directory, ProvenanceFile)}").ConfigureAwait(false);
            return (nodeModules, null);
        }
        catch (Exception error) when (error is PiSharp.Cli.Packages.PiPackageException or IOException or UnauthorizedAccessException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException)
        {
            if (IsInstalled(directory)) return (nodeModules, null);
            return (null, $"installing Pi {PiVersion} packages failed ({error.Message}); extensions use PiSharp's built-in compatibility modules");
        }
        finally
        {
            try { if (System.IO.Directory.Exists(staging)) System.IO.Directory.Delete(staging, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static string? Capture(PiSharp.Cli.Packages.PiPackageProcesses processes, string command, string cwd)
    {
        try { return processes.RunSync(command, ["--version"], cwd); }
        catch (Exception error) when (error is PiSharp.Cli.Packages.PiPackageException or System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }

    /// <summary>Installed: a provenance record of this version whose packages verified, installed from this <see cref="PackageJson"/>,
    /// and the coding agent present. A runtime installed from another manifest, such as an earlier PiSharp's without the undici
    /// override, is not, so the next extension use installs it again.</summary>
    internal static bool IsInstalled(string directory)
    {
        try
        {
            var provenance = Path.Combine(directory, ProvenanceFile); var manifest = Path.Combine(directory, "package.json");
            if (!File.Exists(provenance) || JsonNode.Parse(File.ReadAllText(provenance)) is not JsonObject record) return false;
            return record["pi"]?.GetValue<string>() == PiVersion && record["policy"]?.GetValue<string>() == RuntimePolicy && record["verified"]?.GetValue<bool>() == true &&
                File.Exists(manifest) && JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(manifest)), PackageJson()) &&
                File.Exists(Path.Combine(directory, "node_modules", "@earendil-works", "pi-coding-agent", "package.json"));
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// Checks an <c>npm ci</c> of <paramref name="lockfile"/> in <paramref name="directory"/> against that lockfile (security review
    /// 2026-12-17, M11): its package-lock.json is still those bytes, every locked package is installed at its locked version, and
    /// npm's record of the install (<c>node_modules/.package-lock.json</c>) holds no package the lockfile lacks or with another version
    /// or integrity. npm itself refused any tarball whose hash differs from the lockfile's. Returns the provenance record; a mismatch
    /// throws <see cref="InvalidDataException"/>.
    /// </summary>
    internal static JsonObject Verify(string directory, byte[] lockfile)
    {
        if (!File.ReadAllBytes(Path.Combine(directory, "package-lock.json")).AsSpan().SequenceEqual(lockfile))
            throw new InvalidDataException("package-lock.json changed during the install");
        var locked = new SortedDictionary<string, (string Name, string Version, string Resolved, string Integrity, bool Optional)>(StringComparer.Ordinal);
        foreach (var (key, value) in JsonNode.Parse(lockfile)!["packages"]!.AsObject())
        {
            if (key.Length == 0) continue;
            var name = key[(key.LastIndexOf("node_modules/", StringComparison.Ordinal) + "node_modules/".Length)..];
            // The shipped lockfile has only registry packages: no links, bundled or git dependencies.
            if (value is not JsonObject entry || entry["link"] is not null || entry["inBundle"] is not null || !key.StartsWith("node_modules/", StringComparison.Ordinal))
                throw new InvalidDataException($"{key} in package-lock.json is not a registry package");
            var version = entry["version"]?.GetValue<string>(); var resolved = entry["resolved"]?.GetValue<string>(); var integrity = entry["integrity"]?.GetValue<string>();
            if (version is null || resolved is null || integrity is null) throw new InvalidDataException($"{name} has no registry provenance in package-lock.json");
            locked[key] = (name, version, resolved, integrity, entry["optional"]?.GetValue<bool>() == true);
        }
        foreach (var (key, row) in locked)
        {
            var manifest = Path.Combine(directory, key.Replace('/', Path.DirectorySeparatorChar), "package.json");
            // npm skips an optional package another platform needs.
            if (!File.Exists(manifest)) { if (row.Optional) continue; throw new InvalidDataException($"{row.Name}@{row.Version} was not installed"); }
            var installed = JsonNode.Parse(File.ReadAllText(manifest))?["version"]?.GetValue<string>();
            if (installed != row.Version) throw new InvalidDataException($"{row.Name} installed at {installed ?? "no version"}, not the locked {row.Version}");
        }
        var record = Path.Combine(directory, "node_modules", ".package-lock.json");
        if (!File.Exists(record)) throw new InvalidDataException("npm left no node_modules/.package-lock.json to check");
        foreach (var (key, value) in JsonNode.Parse(File.ReadAllText(record))!["packages"]!.AsObject())
        {
            if (key.Length == 0) continue;
            if (!locked.TryGetValue(key, out var row)) throw new InvalidDataException($"{key} was installed but is not in package-lock.json");
            if (value?["version"]?.GetValue<string>() != row.Version || value?["integrity"]?.GetValue<string>() is { } integrity && integrity != row.Integrity)
                throw new InvalidDataException($"{key} was installed with another version or integrity than package-lock.json locks");
        }
        return new JsonObject
        {
            ["pi"] = PiVersion, ["verified"] = true, ["installedAt"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["install"] = "npm " + string.Join(' ', InstallArguments),
            ["lockfileSha256"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(lockfile)),
            ["verification"] = "npm ci from PiSharp's package-lock.json (every tarball checked against its integrity, no install scripts run); " +
                "every installed package matches the lockfile's version and integrity",
            ["packages"] = new JsonArray([.. locked.Values.OrderBy(row => row.Name, StringComparer.Ordinal).Select(row => (JsonNode)new JsonObject
            { ["name"] = row.Name, ["version"] = row.Version, ["resolved"] = row.Resolved, ["integrity"] = row.Integrity })])
        };
    }
}

/// <summary>Install progress and npm output, line by line, to the run's standard error (or this process's when the run has none).</summary>
internal sealed class PiNodeRuntimeOutput(Action<string>? line) : TextWriter
{
    private readonly System.Text.StringBuilder _pending = new();
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    public override void Write(char value)
    {
        lock (_pending)
        {
            if (value == '\r') return;
            if (value != '\n') { _pending.Append(value); return; }
            var text = _pending.ToString(); _pending.Clear();
            if (line is null) Console.Error.WriteLine(text); else line(text);
        }
    }
}
