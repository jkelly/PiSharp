// PiSharp-only (no upstream Pi source): the current release is the exact catalog data shipped in
// @earendil-works/pi-ai@1.9.0, source 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT), byte-verified by ReleasedModelCatalog.
// Historical release catalogs retain their original package bytes.
using System.Collections.Immutable;

namespace PiSharp.AI.Catalogs;

/// <summary>The current released provider snapshot, verified against its byte-pinned package manifest.
/// Host, maintained-catalog and explicit user overrides are applied by callers after this snapshot.</summary>
public static class CurrentModelCatalog
{
    public const string PackageVersion = "1.9.0";
    public const string SourceCommit = "1a6ac0bd5f435e21e35f1f9314ac24765664820d";
    public const string PackageSha256 = "dc9c4beb852d9b97cc99a53c9950d6f7d353e30cb2bc55de8690180af66b0b5c";
    public const string PackageIntegrity = "sha512-9KCbKoXv6a79bButLXfH0qShNkpVo1H4HSJYt2vd1jTvi8UZUb9TpCozy9kydn+JbAKW2e6QJ5LCF0veyPzdqQ==";
    public const string ManifestSha256 = "d7373bd1377cd54f083baf5e12243be27b24483b57451eb0225c1aa2b8664f08";
    public const long GeneratedAtUnixMilliseconds = 1_796_849_441_618;

    internal static ReleasedModelCatalog Release { get; } = new(PackageVersion, SourceCommit, PackageSha256, PackageIntegrity,
        ManifestSha256, GeneratedAtUnixMilliseconds);

    /// <summary>Every released provider, including providers absent from historical snapshots.</summary>
    public static ImmutableArray<string> Providers => Release.Providers;

    /// <summary>The exact released provider snapshot, or null for an unknown provider.</summary>
    public static FrozenModelCatalog? Get(string provider) => Release.Get(provider);
}
