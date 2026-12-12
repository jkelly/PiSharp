// PiSharp-only (no upstream Pi source): native loader byte-verifies the exact catalog data shipped in one published
// @earendil-works/pi-ai package (MIT). Each release keeps its own embedded directory and pins; none overwrites another.
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace PiSharp.AI.Catalogs;

/// <summary>One released provider snapshot, verified against its byte-pinned package manifest before any shard is parsed.
/// <see cref="CurrentModelCatalog"/> is the release the runtime uses; earlier releases stay addressable here unchanged.</summary>
public sealed class ReleasedModelCatalog
{
    private readonly string _resourcePrefix;
    private readonly Lazy<ImmutableDictionary<string, string>> _shardHashes;
    private readonly Lazy<ImmutableArray<string>> _providers;
    private readonly ConcurrentDictionary<string, FrozenModelCatalog> _loaded = new(StringComparer.Ordinal);

    internal ReleasedModelCatalog(string packageVersion, string sourceCommit, string packageSha256, string packageIntegrity,
        string manifestSha256, long generatedAtUnixMilliseconds)
    {
        PackageVersion = packageVersion; SourceCommit = sourceCommit; PackageSha256 = packageSha256; PackageIntegrity = packageIntegrity;
        ManifestSha256 = manifestSha256; GeneratedAtUnixMilliseconds = generatedAtUnixMilliseconds;
        _resourcePrefix = "PiSharp.AI.Catalogs.Releases." + packageVersion + ".";
        _shardHashes = new(ReadManifest);
        _providers = new(() => [.. _shardHashes.Value.Keys.Order(StringComparer.Ordinal)]);
    }

    /// <summary>The complete Pi 1.5.2 release (b4afdddf44e059c67ccf5097e5317d913521b470), preserved as shipped. It was the current
    /// catalog of PiSharp 1.5.2 and is no longer consulted when models are resolved.</summary>
    public static ReleasedModelCatalog Pi152 { get; } = new("1.5.2", "b4afdddf44e059c67ccf5097e5317d913521b470",
        "d5715efa834c23bfdf10a042b49df4ee169cc99000bf16d7998fab2d533b45f8",
        "sha512-2tWPSnV3qzfiDIY3aWluBag3vC++Vs+VsXt/UquSU5onPMohPih72FUhIhaqmDdMYubOgB3Byl9uF4Vk40JLvQ==",
        "71375843feaa116c7d928e74e0500a22cc267e12bfb6869efb92dfd39acf7fee", 1_794_312_337_628);

    /// <summary>The catalog shipped with Pi 1.6.0.</summary>
    public static ReleasedModelCatalog Pi160 { get; } = new("1.6.0", "faac585884ae2c013a6b1400f3e9e77f10b34bac",
        "d68312ec574bc959cb7fee26da4f4876d067aed9bbbe76e876359e60d2294747",
        "sha512-9hL+eygFDEiFp//cydeUfmFsKmEqpmvsNPb10Y1W8+m5K9O+sx1hMStfu6nukrBD5sl6mP4RykCYBBNEgsVLfw==",
        "cc46553f3f008788e667600a873d3d83a4df8fe46c67b06c65b16fd828450e8b", 1_795_171_729_496);

    /// <summary>The catalog shipped with Pi 1.7.0.</summary>
    public static ReleasedModelCatalog Pi170 { get; } = new("1.7.0", "fb0fe823539f6d04850f6e34748c01f01f212e1f",
        "d0dd546e7c7c1dfdab6582be8a177ed1184cc857b6a876d3ef576a1cc8088a12",
        "sha512-iKryMlUYniwWbU7YU0uS7W0+cGd9c6oJ6PzRLOn8j4+1njG4c+BQq1cNawctx/npDqGeOx8ME7Gkgl6K6arPuw==",
        "d9c5aa7766128bc032ebd68e055760530bdf5b3ef56af445c01cc6ab0ba3fce3", 1_795_797_610_684);

    /// <summary>The catalog shipped with Pi 1.8.0.</summary>
    public static ReleasedModelCatalog Pi180 { get; } = new("1.8.0", "867444aa64f64a5dd69efe74a620530fa5fd37ea",
        "5f8b002ff0e38fd7b6d4637c4bc0660ba5d0b833502013263827fd9f408ebcbc",
        "sha512-piJgd8RcoF4AmGB2wHXdefCa7ERua9bgnTZTTJNaEfgiTt8Q3mAcvVWSavEk43/S9WG58lK8O36RTJty6EFUDw==",
        "f7e273b86b954b29a61deafa6411d88e130d4462b3c10604265d4d0e563eb56b", 1_796_300_214_054);

    /// <summary>The catalog shipped with Pi 1.9.0.</summary>
    public static ReleasedModelCatalog Pi190 { get; } = new("1.9.0", "1a6ac0bd5f435e21e35f1f9314ac24765664820d",
        "dc9c4beb852d9b97cc99a53c9950d6f7d353e30cb2bc55de8690180af66b0b5c",
        "sha512-9KCbKoXv6a79bButLXfH0qShNkpVo1H4HSJYt2vd1jTvi8UZUb9TpCozy9kydn+JbAKW2e6QJ5LCF0veyPzdqQ==",
        "d7373bd1377cd54f083baf5e12243be27b24483b57451eb0225c1aa2b8664f08", 1_796_849_441_618);

    /// <summary>The release <see cref="CurrentModelCatalog"/> serves.</summary>
    public static ReleasedModelCatalog Current => CurrentModelCatalog.Release;

    public string PackageVersion { get; }
    public string SourceCommit { get; }
    public string PackageSha256 { get; }
    public string PackageIntegrity { get; }
    public string ManifestSha256 { get; }
    public long GeneratedAtUnixMilliseconds { get; }

    /// <summary>Every provider of this release, in ordinal order.</summary>
    public ImmutableArray<string> Providers => _providers.Value;

    /// <summary>The exact released provider snapshot, or null for a provider this release does not have.</summary>
    public FrozenModelCatalog? Get(string provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return _shardHashes.Value.ContainsKey(provider) ? _loaded.GetOrAdd(provider, id =>
        {
            var bytes = ReadResource(id + ".json");
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != _shardHashes.Value[id])
                throw new InvalidOperationException($"Model catalog {PackageVersion} differs from its pinned package manifest: {id}");
            return FrozenModelCatalog.ReadProviderJson(id, bytes);
        }) : null;
    }

    private ImmutableDictionary<string, string> ReadManifest()
    {
        var bytes = ReadResource(".manifest.json");
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != ManifestSha256)
            throw new InvalidOperationException($"Model catalog {PackageVersion} manifest differs from its pinned package.");
        using var document = JsonDocument.Parse(bytes);
        var manifest = document.RootElement;
        if (manifest.GetProperty("schemaVersion").GetInt32() != 6 ||
            DateTimeOffset.Parse(manifest.GetProperty("generatedAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() != GeneratedAtUnixMilliseconds)
            throw new InvalidOperationException($"Model catalog {PackageVersion} manifest metadata differs from its pinned package.");
        return manifest.GetProperty("files").EnumerateObject().ToImmutableDictionary(
            entry => entry.Name[..^5], entry => entry.Value.GetString()!, StringComparer.Ordinal);
    }

    private byte[] ReadResource(string name)
    {
        using var resource = typeof(ReleasedModelCatalog).Assembly.GetManifestResourceStream(_resourcePrefix + name)
            ?? throw new InvalidOperationException($"Model catalog {PackageVersion} resource is missing: {name}");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }
}
