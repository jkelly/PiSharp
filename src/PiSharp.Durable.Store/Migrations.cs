using PiSharp.Chord;
using PiSharp.Chord.Store;
using PiSharp.Durable.Chord;
using DurableJson = PiSharp.Durable.Chord.JsonValue;

namespace PiSharp.Durable.Store;

/// <summary>
/// Rewrites the address columns of <c>owner</c>'s documents in <c>chord_documents</c> that an older version laid out as JSON literals
/// (upstream <c>storage/store/migrations.ts</c>).
/// </summary>
internal static class StoreMigrations
{
    private const string CandidatesSql = """
        SELECT id, kind, key, meta FROM chord_documents WHERE id IN (
            SELECT id FROM chord_documents
            WHERE owner = ? AND (namespace = 'session' OR namespace GLOB 'conversation:*' OR namespace GLOB 'task:*')
            AND kind GLOB '"*')
        """;

    private const string RewriteSql = "UPDATE chord_documents SET kind = ?, key = ? WHERE id = ?";

    internal static async Task ApplyAsync(ChordStore store, string owner, ChordContext context)
    {
        var candidates = await store.ReadAsync(executor => executor.AllAsync(CandidatesSql, owner), context).ConfigureAwait(false);
        var rewrites = new List<(string Kind, string Key, long Id)>();
        foreach (var row in candidates)
        {
            var id = StoreValues.Integer(row["id"]);
            var kind = (string)row["kind"]!;
            var key = (string)row["key"]!;
            var record = DocumentRecord.FromJson((JsonObjectValue)DurableJson.Parse((string)row["meta"]!));
            var problem = Ids.IdentityProblem(DurableIdentityKind.DocumentKind, record.Kind)
                ?? (record.Key is null ? null : Ids.IdentityProblem(DurableIdentityKind.DocumentKey, record.Key));
            if (problem is not null) throw new InvalidOperationException($"StoreStorage: document {id} cannot be migrated: {problem}");
            var address = StoreDocuments.AddressOf(record, owner);
            var targetKey = address.Key ?? "";
            if (!string.Equals(address.Kind, kind, StringComparison.Ordinal) || !string.Equals(targetKey, key, StringComparison.Ordinal))
                rewrites.Add((address.Kind, targetKey, id));
        }
        if (rewrites.Count == 0) return;
        // Outside the commit queue: no seq, no outbox commit.
        await store.MaintainAsync(async executor =>
        {
            foreach (var (kind, key, id) in rewrites)
                await executor.RunAsync(RewriteSql, kind, key, id).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
}
