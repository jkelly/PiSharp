// PiSharp-only (no upstream Pi source): the current release is the exact catalog data shipped in
// @earendil-works/pi-ai@1.10.0, source 23b38e60d3506a7fefc2b31db65e680f4d7a8350 (MIT), byte-verified by ReleasedModelCatalog.
// Historical release catalogs retain their original package bytes.
using System.Collections.Immutable;

namespace PiSharp.AI.Catalogs;

/// <summary>The current released provider snapshot, verified against its byte-pinned package manifest.
/// Host, maintained-catalog and explicit user overrides are applied by callers after this snapshot.</summary>
public static class CurrentModelCatalog
{
    public const string PackageVersion = "1.10.0";
    public const string SourceCommit = "23b38e60d3506a7fefc2b31db65e680f4d7a8350";
    public const string PackageSha256 = "f420440083d4019e957ebaa8cad67d81873c666232f088b9bc4dd4ae558d7c11";
    public const string PackageIntegrity = "sha512-hLqgzg3X5kNHgNAHo38LX/er0U3nDpsoO/bWRpGu79LcHzXv95oN1kuGx3xJBBIOu4TdEWhbZ0os2Bz7DEon8g==";
    public const string ManifestSha256 = "39bf272fc5a6e8e00f0f59d415883f75d5828c68aceb2664c66514820dca524d";
    public const long GeneratedAtUnixMilliseconds = 1_797_026_730_887;

    internal static ReleasedModelCatalog Release { get; } = new(PackageVersion, SourceCommit, PackageSha256, PackageIntegrity,
        ManifestSha256, GeneratedAtUnixMilliseconds);

    /// <summary>Every released provider, including providers absent from historical snapshots.</summary>
    public static ImmutableArray<string> Providers => Release.Providers;

    /// <summary>The exact released provider snapshot, or null for an unknown provider.</summary>
    public static FrozenModelCatalog? Get(string provider) => Release.Get(provider);
}
