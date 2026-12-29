using System.Text;
using System.Text.Json.Nodes;
using PiSharp.Cli.Extensions.Pi;

// The Pi packages extensions run against (owner decision: install the exact Pi 1.9.0 packages with the user's npm on first extension
// use and load extensions with Pi's own jiti and getAliases; PiSharp's compatibility modules only offline or without npm).
internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> RuntimeCases() =>
    [
        ("runtime.pi-packages-installed-with-verified-provenance", InstalledProvenance),
        ("runtime.tsx-extension-through-pi-jiti-and-real-packages", RealPackagesTsx),
        ("runtime.offline-fallback-is-reported", OfflineFallback),
        ("runtime.integrity-mismatch-rejects-the-install", IntegrityMismatch),
        ("runtime.install-is-npm-ci-ignore-scripts-from-the-shipped-lockfile", LockedInstall),
    ];

    private static Task InstalledProvenance()
    {
        RequireNode();
        var modules = SharedPiRuntime.Value.GetAwaiter().GetResult()
            ?? throw new SkipException("NO_PRODUCTION_RUNTIME", "Production installer provenance requires explicit PISHARP_TEST_INSTALL_PI_RUNTIME=1; local fixture admission is tested separately.");
        var provenance = JsonNode.Parse(File.ReadAllText(Path.Combine(SharedPiRuntimeDirectory, PiNodeRuntime.ProvenanceFile)))!;
        Equal("1.12.0", provenance["pi"]!.GetValue<string>(), "Pi version");
        Equal(true, provenance["verified"]!.GetValue<bool>(), "verified");
        Equal(SharedPiRuntimeDirectory, provenance["directory"]!.GetValue<string>(), "install directory");
        var packages = provenance["packages"]!.AsArray().Select(item => item!).ToList();
        string Version(string name) => packages.Single(item => item["name"]!.GetValue<string>() == name)["version"]!.GetValue<string>();
        foreach (var name in new[] { "@earendil-works/pi-coding-agent", "@earendil-works/pi-ai", "@earendil-works/pi-tui", "@earendil-works/pi-agent-core" })
            Equal("1.12.0", Version(name), name);
        Equal("1.3.27", Version("typebox"), "typebox");
        Equal("2.7.0", Version("jiti"), "jiti");
        Check(packages.All(item => item["integrity"]!.GetValue<string>().StartsWith("sha512-", StringComparison.Ordinal) || item["integrity"]!.GetValue<string>().StartsWith("sha1-", StringComparison.Ordinal)), "integrity hashes");
        Check(File.Exists(Path.Combine(modules, "@earendil-works", "pi-coding-agent", "dist", "core", "extensions", "loader.js")), "coding agent installed");
        // The installer's own pins: every @earendil-works package of the release at exactly 1.7.0, and undici at Pi 1.7.0's 8.12.4
        // (bridge.undici-gondolin-advisories). Pi 1.7.0, like 1.5.2, does not depend on @earendil-works/chord, so neither the overrides nor the
        // install name it.
        var manifest = PiNodeRuntime.PackageJson();
        Equal("1.12.0", manifest["dependencies"]!["@earendil-works/pi-coding-agent"]!.GetValue<string>(), "pinned coding agent");
        Names(["@earendil-works/pi-agent-core", "@earendil-works/pi-ai", "@earendil-works/pi-codemode", "@earendil-works/pi-mcp", "@earendil-works/pi-schema", "@earendil-works/pi-telemetry", "@earendil-works/pi-tui", "undici"],
            manifest["overrides"]!.AsObject().Select(item => item.Key).Order(StringComparer.Ordinal), "overrides");
        Check(manifest["overrides"]!.AsObject().Where(item => item.Key.StartsWith("@earendil-works/", StringComparison.Ordinal)).All(item => item.Value!.GetValue<string>() == "1.12.0"), "every Pi override at 1.12.0");
        Check(packages.Where(item => item["name"]!.GetValue<string>() == "undici").Select(item => item["version"]!.GetValue<string>()).DefaultIfEmpty("none").All(version => version == "8.12.4"),
            "undici installed at 8.12.4");
        Check(packages.Where(item => item["name"]!.GetValue<string>().StartsWith("@earendil-works/", StringComparison.Ordinal)).All(item => item["version"]!.GetValue<string>() == "1.12.0"), "every Pi package at 1.12.0");
        Check(!packages.Any(item => item["name"]!.GetValue<string>() == "@earendil-works/chord"), "chord is not installed");
        return Task.CompletedTask;
    }

    // loader.ts loadExtensionModule: jiti transforms .tsx (non-erasable syntax such as enums included) and resolves Pi's packages through
    // getAliases to the installed dist; ctx.ui.theme is the coding agent's own Theme.
    private static async Task RealPackagesTsx()
    {
        RequirePiRuntime();
        using var sandbox = NodeSandbox("real-tsx");
        var extension = sandbox.Write(Path.Combine(sandbox.Cwd, "real.tsx"), """
            import { VERSION, Theme, getAgentDir } from "@earendil-works/pi-coding-agent";
            import { Type } from "@sinclair/typebox";
            import { Text } from "@mariozechner/pi-tui";
            import { appendFileSync } from "node:fs";
            enum Kind { Probe = "probe" }
            const first = <T,>(items: T[]): T => items[0];
            export default function (pi: any) {
              pi.registerCommand("probe", { description: "Probe", handler: async (_args: string, ctx: any) => {
                appendFileSync(process.cwd() + "/probe.log", JSON.stringify([Kind.Probe, VERSION, ctx.ui.theme instanceof Theme,
                  typeof ctx.ui.theme.fg("accent", "x"), first([Type.String().type]), typeof Text, getAgentDir() === process.env.PI_CODING_AGENT_DIR]) + "\n");
              } });
            }
            """);
        await using var host = await StartHost(sandbox, extension);
        Equal("pi@1.12.0", host.Modules, "modules");
        Check(host.RuntimeFallback is null, "no fallback");
        var (code, _, stderr) = await sandbox.Run([.. new[] { "-p" }, .. Model, "-e", extension, "/probe"]);
        Equal(0, code, "exit; " + stderr);
        Check(!stderr.Contains("compatibility modules", StringComparison.Ordinal), "no fallback warning: " + stderr);
        Equal("""["probe","1.12.0",true,"string","string","function",true]""", LogLines(sandbox).Single(), "real packages");
    }

    // PI_OFFLINE: nothing is installed, the compatibility modules run the extension, and the run says so.
    private static async Task OfflineFallback()
    {
        using var sandbox = NodeSandbox("offline");
        sandbox.Vars["PI_OFFLINE"] = "1";
        sandbox.Vars["PISHARP_PI_RUNTIME_DIR"] = Path.Combine(sandbox.Root, "no-runtime");
        var extension = sandbox.Write(Path.Combine(sandbox.Cwd, "offline.ts"), """
            import { appendFileSync } from "node:fs";
            import { truncateToWidth } from "@earendil-works/pi-tui";
            export default function (pi: any) {
              pi.registerCommand("probe", { description: "Probe", handler: async () => appendFileSync(process.cwd() + "/probe.log", JSON.stringify(["offline", truncateToWidth("abcdef", 3)]) + "\n") });
            }
            """);
        var (code, _, stderr) = await sandbox.Run([.. new[] { "-p" }, .. Model, "-e", extension, "/probe"]);
        Equal(0, code, "exit; " + stderr);
        Check(stderr.Contains("Warning: Extensions are not running against the Pi 1.12.0 packages: offline (PI_OFFLINE)", StringComparison.Ordinal), "fallback warning: " + stderr);
        Check(!Directory.Exists(Path.Combine(sandbox.Root, "no-runtime")), "nothing installed offline");
        Check(LogLines(sandbox).Single().StartsWith("""["offline",""", StringComparison.Ordinal), "extension ran: " + string.Join("|", LogLines(sandbox)));
    }

    // Security review 2026-12-17 (M11): the installed tree must be exactly the shipped lockfile's packages, at its versions and integrity.
    private static Task IntegrityMismatch()
    {
        using var sandbox = new Sandbox("integrity");
        var directory = Path.Combine(sandbox.Root, "runtime");
        var lockfile = Encoding.UTF8.GetBytes("""
            {"lockfileVersion":3,"packages":{"":{"name":"x"},
              "node_modules/@earendil-works/pi-ai":{"version":"1.1.0","resolved":"https://registry.example/@earendil-works/pi-ai/-/pi-ai-1.1.0.tgz","integrity":"sha512-good"},
              "node_modules/a/node_modules/b":{"version":"2.0.0","resolved":"https://registry.example/b/-/b-2.0.0.tgz","integrity":"sha512-bee"}}}
            """);
        FakeNpmCi(directory, lockfile);
        var provenance = PiNodeRuntime.Verify(directory, lockfile);
        Names(["@earendil-works/pi-ai", "b"], provenance["packages"]!.AsArray().Select(item => item!["name"]!.GetValue<string>()), "verified packages");
        Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(lockfile)), provenance["lockfileSha256"]!.GetValue<string>(), "lockfile hash");
        Equal("npm ci --ignore-scripts --no-audit --no-fund --loglevel=error", provenance["install"]!.GetValue<string>(), "install command");
        void Rejects(string what, Action tamper, string message)
        {
            FakeNpmCi(directory, lockfile);
            tamper();
            var error = Assert<InvalidDataException>(() => PiNodeRuntime.Verify(directory, lockfile));
            Check(error.Message.Contains(message, StringComparison.Ordinal), what + ": " + error.Message);
        }
        var hidden = Path.Combine(directory, "node_modules", ".package-lock.json");
        Rejects("another version installed", () => File.WriteAllText(Path.Combine(directory, "node_modules", "a", "node_modules", "b", "package.json"), """{"name":"b","version":"2.0.1"}"""),
            "b installed at 2.0.1, not the locked 2.0.0");
        Rejects("a locked package missing", () => Directory.Delete(Path.Combine(directory, "node_modules", "a"), true), "b@2.0.0 was not installed");
        Rejects("a package the lockfile lacks", () => File.WriteAllText(hidden, File.ReadAllText(hidden).Replace("\"node_modules/a/node_modules/b\"", "\"node_modules/evil\":{\"version\":\"1.0.0\"},\"node_modules/a/node_modules/b\"", StringComparison.Ordinal)),
            "node_modules/evil was installed but is not in package-lock.json");
        Rejects("another integrity recorded", () => File.WriteAllText(hidden, File.ReadAllText(hidden).Replace("sha512-bee", "sha512-other", StringComparison.Ordinal)),
            "node_modules/a/node_modules/b was installed with another version or integrity");
        Rejects("the lockfile rewritten", () => File.WriteAllText(Path.Combine(directory, "package-lock.json"), "{}"), "package-lock.json changed during the install");
        Rejects("no install record", () => File.Delete(hidden), "npm left no node_modules/.package-lock.json");
        Check(!PiNodeRuntime.IsInstalled(directory), "an unverified folder is not an installed runtime");
        return Task.CompletedTask;
    }

    // Security review 2026-12-17 (M11, H2): the first install is `npm ci --ignore-scripts` of the shipped lockfile (the committed fixture's),
    // and the npm and node probes run in the runtime cache's parent folder, never in the current folder.
    private static async Task LockedInstall()
    {
        using var sandbox = new Sandbox("locked-install");
        var agentDir = Path.Combine(sandbox.Root, "agent-dir");
        var runtimes = Path.Combine(sandbox.Root, "runtimes");
        string? Env(string name) => name == "PISHARP_PI_RUNTIME_DIR" ? runtimes : null;
        var npm = new FakeNpm();
        var (modules, fallback) = await PiNodeRuntime.EnsureAsync(agentDir, Env, TextWriter.Null, npm, CancellationToken.None);
        Equal(null, fallback, "no fallback");
        var directory = PiNodeRuntime.Directory(agentDir, Env);
        Equal(Path.Combine(directory, "node_modules"), modules, "installed node_modules");
        var install = npm.Installs.Single();
        Names(["ci", "--ignore-scripts", "--no-audit", "--no-fund", "--loglevel=error"], install.Args, "npm ci without scripts");
        Check(install.LockfileWritten, "the shipped lockfile was in place before npm ran");
        Check(npm.Probes.Count == 3 && npm.Probes.All(probe => probe.Cwd == Path.GetDirectoryName(Path.GetFullPath(directory))),
            "probes in the runtime cache's parent folder: " + string.Join("|", npm.Probes));
        Check(PiNodeRuntime.IsInstalled(directory), "verified and admitted");
        var provenance = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, PiNodeRuntime.ProvenanceFile)))!;
        Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(PiNodeRuntime.Lockfile())), provenance["lockfileSha256"]!.GetValue<string>(), "provenance names the lockfile");
        Check(PiNodeRuntime.Lockfile().AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(directory, "package-lock.json"))), "installed from the shipped lockfile");

        // The production installer case passes the target itself as the agent folder: the probes must not create the target before the
        // install, or the install refuses it as an unverified cache.
        var sameRoot = Path.Combine(sandbox.Root, "same-runtimes");
        string? SameEnv(string name) => name == "PISHARP_PI_RUNTIME_DIR" ? sameRoot : null;
        var target = PiNodeRuntime.Directory(sameRoot, SameEnv);
        var (_, sameFallback) = await PiNodeRuntime.EnsureAsync(target, SameEnv, TextWriter.Null, new FakeNpm(), CancellationToken.None);
        Equal(null, sameFallback, "an agent folder that is the target still installs");
        Check(PiNodeRuntime.IsInstalled(target), "the target is verified and admitted");
    }

    /// <summary>What <c>npm ci</c> leaves: every locked package's package.json and npm's own record of the install.</summary>
    private static void FakeNpmCi(string directory, byte[] lockfile)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, true);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(Path.Combine(directory, "package-lock.json"), lockfile);
        var packages = JsonNode.Parse(lockfile)!["packages"]!.AsObject();
        var record = new JsonObject();
        foreach (var (key, value) in packages)
        {
            if (key.Length == 0) continue;
            var folder = Path.Combine(directory, key.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "package.json"), new JsonObject { ["name"] = key[(key.LastIndexOf("node_modules/", StringComparison.Ordinal) + 13)..], ["version"] = value!["version"]!.GetValue<string>() }.ToJsonString());
            record[key] = value.DeepClone();
        }
        File.WriteAllText(Path.Combine(directory, "node_modules", ".package-lock.json"), new JsonObject { ["lockfileVersion"] = 3, ["packages"] = record }.ToJsonString());
    }

    private sealed class FakeNpm : PiSharp.Cli.Packages.PiPackageProcesses
    {
        internal List<(string Command, string? Cwd)> Probes { get; } = [];
        internal List<(IReadOnlyList<string> Args, bool LockfileWritten)> Installs { get; } = [];
        internal override string RunSync(string command, IReadOnlyList<string> args, string? cwd)
        { Probes.Add((command, cwd)); return "10.9.0"; }
        internal override Task RunAsync(string command, IReadOnlyList<string> args, string? cwd, CancellationToken cancellationToken)
        {
            var lockfile = File.ReadAllBytes(Path.Combine(cwd!, "package-lock.json"));
            Installs.Add((args.ToArray(), lockfile.AsSpan().SequenceEqual(PiNodeRuntime.Lockfile())));
            var manifest = File.ReadAllBytes(Path.Combine(cwd!, "package.json"));
            FakeNpmCi(cwd!, lockfile);
            File.WriteAllBytes(Path.Combine(cwd!, "package.json"), manifest);
            return Task.CompletedTask;
        }
    }

    private static T Assert<T>(Action run) where T : Exception
    {
        try { run(); } catch (T error) { return error; }
        throw new InvalidOperationException("expected " + typeof(T).Name);
    }
}
