// PiSharp-only (no upstream Pi source): the current release is the exact catalog data shipped in
// @earendil-works/pi-ai@1.8.0, source 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT), byte-verified by ReleasedModelCatalog.
// Historical release catalogs retain their original package bytes.
using System.Collections.Immutable;

namespace PiSharp.AI.Catalogs;

/// <summary>The current released provider snapshot, verified against its byte-pinned package manifest.
/// Host, maintained-catalog and explicit user overrides are applied by callers after this snapshot.</summary>
public static class CurrentModelCatalog
{
    public const string PackageVersion = "1.8.0";
    public const string SourceCommit = "867444aa64f64a5dd69efe74a620530fa5fd37ea";
    public const string PackageSha256 = "5f8b002ff0e38fd7b6d4637c4bc0660ba5d0b833502013263827fd9f408ebcbc";
    public const string PackageIntegrity = "sha512-piJgd8RcoF4AmGB2wHXdefCa7ERua9bgnTZTTJNaEfgiTt8Q3mAcvVWSavEk43/S9WG58lK8O36RTJty6EFUDw==";
    public const string ManifestSha256 = "f7e273b86b954b29a61deafa6411d88e130d4462b3c10604265d4d0e563eb56b";
    public const long GeneratedAtUnixMilliseconds = 1_796_300_214_054;

    internal static ReleasedModelCatalog Release { get; } = new(PackageVersion, SourceCommit, PackageSha256, PackageIntegrity,
        ManifestSha256, GeneratedAtUnixMilliseconds);

    /// <summary>Every released provider, including providers absent from historical snapshots.</summary>
    public static ImmutableArray<string> Providers => Release.Providers;

    /// <summary>The exact released provider snapshot, or null for an unknown provider.</summary>
    public static FrozenModelCatalog? Get(string provider) => Release.Get(provider);
}
