// Pi 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT): v1.8.0 durable & env updates:
// - Ids well-formedness & CheckIdentity / IdentityProblem across TaskKind, RequestId, DocumentKind, DocumentKey
// - Documents.ResolveAddress well-formed key normalization; Transaction / GuardedStorage identity validation
// - SqliteStorage schema v3 plain indexed strings + migration from v2 + surrogate/NUL migration rejection
// - StoreStorage v1 -> v2 table evolution (Tasks/Submissions) + StoreMigrations chord_documents rewrite + invalid identity rejection
// - IFileSystem.FlushDirAsync + JsonlStorage directory flushes
// - CodecImageProcessor actual-byte MIME detection before skipping re-encode
// - DurableCodemode nested_output_truncated warning diagnostics
using System.Text.Json.Nodes;
using PiSharp.Chord;
using PiSharp.Chord.Contracts;
using PiSharp.Chord.Data;
using PiSharp.Chord.Store;
using PiSharp.Durable;
using PiSharp.Durable.Chord;
using PiSharp.Durable.Env;
using PiSharp.Durable.Env.Local;
using PiSharp.Durable.Sqlite;
using PiSharp.Durable.Storage;
using PiSharp.Durable.Storage.Jsonl;
using PiSharp.Durable.Store;
using PiSharp.Durable.Tools;
using PiSharp.Durable.Tools.Images;
using static ChatTests;
using static CodemodeTests;
using static HarnessTests;
using static Program;
using static SessionTests;
using DurableAddress = PiSharp.Durable.DocumentAddress;
using DurablePoint = PiSharp.Durable.DocumentPoint;
using DurableScope = PiSharp.Durable.DocumentScope;
using DurableJson = PiSharp.Durable.Chord.JsonValue;

internal static partial class Program
{
    private static IEnumerable<(string, Func<Task>)> Sync180DurableCases()
    {
        const string prefix = "sync180.durable.";

        yield return Case(prefix + "ids-validates-surrogates-nul-and-empty-identities", () =>
        {
            const string loneHigh = "\ud800";
            const string loneLow = "\udc00";
            const string astral = "\U0001F600";

            Check(Ids.IsWellFormed("plain-" + astral), "surrogate pair is well-formed");
            Check(!Ids.IsWellFormed("bad" + loneHigh), "lone high surrogate is ill-formed");
            Check(!Ids.IsWellFormed("bad" + loneLow), "lone low surrogate is ill-formed");
            Equal("ok\uFFFD" + astral, Ids.ToWellFormed("ok" + loneHigh + astral), "ToWellFormed replaces lone surrogate");

            Equal(null, Ids.IdentityProblem(DurableIdentityKind.TaskKind, ""), "empty task kind allowed");
            Equal(null, Ids.IdentityProblem(DurableIdentityKind.DocumentKind, ""), "empty document kind allowed");
            Equal("Request ID must not be empty", Ids.IdentityProblem(DurableIdentityKind.RequestId, ""), "empty request id refused");
            Equal("Document key must not be empty", Ids.IdentityProblem(DurableIdentityKind.DocumentKey, ""), "empty document key refused");

            Contains(Ids.IdentityProblem(DurableIdentityKind.TaskKind, "task\0")!, "contains a lone surrogate or NUL", "task NUL");
            Contains(Ids.IdentityProblem(DurableIdentityKind.RequestId, "req" + loneHigh)!, "contains a lone surrogate or NUL", "request surrogate");
            Throws<ArgumentException>(() => Ids.CheckIdentity(DurableIdentityKind.DocumentKind, "doc\0"), "CheckIdentity throws");
            Throws<ArgumentException>(() => Documents.DefineSessionDoc("doc" + loneHigh, 1, () => JsonObjectValue.Empty, (_, _, _) => false),
                "DefineSessionDoc validates kind");

            var family = Documents.DefineConversationDocFamily("cache", 1, DocumentFork.Current, _ => JsonObjectValue.Empty, (_, _, _) => false);
            var resolved = Documents.ResolveAddress(family.Definition, 3, "k" + loneHigh);
            Equal("k\uFFFD", resolved.Address.Key, "ResolveAddress normalizes lone surrogate key");
            Throws<ArgumentException>(() => Documents.ResolveAddress(family.Definition, 3, ""), "ResolveAddress rejects empty key");
            Throws<ArgumentException>(() => Documents.ResolveAddress(family.Definition, 3, "k\0"), "ResolveAddress rejects NUL key");

            Throws<ArgumentException>(() => Tasks.DefineTask(new TaskDefinition { Name = "task\0", Version = 1, Initial = _ => JsonObjectValue.Empty }),
                "Tasks.DefineTask rejects NUL task kind");
            Throws<ArgumentException>(() => Tasks.DefineTask(new TaskDefinition { Name = "task" + loneHigh, Version = 1, Initial = _ => JsonObjectValue.Empty }),
                "Tasks.DefineTask rejects lone surrogate task kind");
        });

        yield return Case(prefix + "transaction-and-guarded-storage-reject-bad-identities", async () =>
        {
            var bg = DurableContext.Background;
            var raw = new MemoryStorage();
            await raw.CommitAsync([[new ConversationWrite(new(ConversationId.Root))]], (_, _) => { }, bg);
            var (_, session, _) = Open(() => raw);

            await session.CommitAsync(async tx =>
            {
                await ThrowsAsync<ArgumentException>(() => tx.CreateSubmissionAsync(new SubmissionCreate
                {
                    ConversationId = ConversationId.Root,
                    Type = SubmissionType.Write,
                    Status = SubmissionStatus.Queued,
                    RequestId = "req\0",
                }), "CreateSubmission rejects NUL requestId");
                await ThrowsAsync<ArgumentException>(() => tx.CreateSubmissionAsync(new SubmissionCreate
                {
                    ConversationId = ConversationId.Root,
                    Type = SubmissionType.Write,
                    Status = SubmissionStatus.Queued,
                    RequestId = "req\ud800",
                }), "CreateSubmission rejects lone surrogate requestId");
                await ThrowsAsync<ArgumentException>(() => tx.CreateSubmissionAsync(new SubmissionCreate
                {
                    ConversationId = ConversationId.Root,
                    Type = SubmissionType.Write,
                    Status = SubmissionStatus.Queued,
                    RequestId = "",
                }), "CreateSubmission rejects empty requestId");
            }, bg);

            using (var lease = session.HoldStorageOpen())
            {
                var kindError = await ThrowsAsync<StorageRequestException>(() => lease.Storage.ScanTasksAsync(new TaskQuery { Kind = "task\0" }, 10, null, bg),
                    "ScanTasks rejects NUL task kind");
                Contains(kindError.Message, "contains a lone surrogate or NUL", "ScanTasks error");

                var docSurrogate = await ThrowsAsync<StorageRequestException>(() =>
                    lease.Storage.FindDocumentAsync(new DurableAddress("kind\ud800", DurableScope.Session, null), DurablePoint.Current, bg),
                    "FindDocument rejects lone surrogate kind");
                Contains(docSurrogate.Message, "contains a lone surrogate or NUL", "doc kind error");

                var keyError = await ThrowsAsync<StorageRequestException>(() =>
                    lease.Storage.FindDocumentAsync(new DurableAddress("kind", DurableScope.Session, "k\0"), DurablePoint.Current, bg),
                    "FindDocument rejects NUL key");
                Contains(keyError.Message, "contains a lone surrogate or NUL", "doc key error");

                var reqError = await ThrowsAsync<StorageRequestException>(() =>
                    lease.Storage.GetSubmissionByRequestAsync(ConversationId.Root, "", bg),
                    "GetSubmissionByRequest rejects empty requestId");
                Contains(reqError.Message, "must not be empty", "req error");
            }

            await session.CloseAsync(bg);
        });

        yield return Case(prefix + "sqlite-v2-to-v3-migrates-plain-indexed-strings-and-rejects-bad-identities", async () =>
        {
            Equal(3, SqliteMigrations.CurrentSchemaVersion, "current schema version");
            await using (var temp = new SqliteTemp())
            {
                var path = temp.NewPath();
                var db = await SqliteConnectionDatabase.OpenAsync(path);
                try
                {
                    await SqliteMigrations.ApplyAsync(db, [SqliteMigrations.Migrations[0], SqliteMigrations.Migrations[1]]);
                    await db.RunAsync("INSERT INTO conversations (id, owner_conversation_id, owner_task_id, record) VALUES (1, 0, 0, '{\"id\":1}')");
                    await db.RunAsync(
                        "INSERT INTO tasks (id, conversation_id, kind, status, abort_requested, background, record) VALUES (2, 1, '\"work\"', 'pending', 0, 0, '{}')");
                    await db.RunAsync(
                        "INSERT INTO submissions (id, conversation_id, request_id, status, record) VALUES (3, 1, NULL, 'queued', '{}')");
                    await db.RunAsync(
                        "INSERT INTO submissions (id, conversation_id, request_id, status, record) VALUES (4, 1, '\"req-1\"', 'queued', '{}')");
                }
                finally
                {
                    await db.CloseAsync();
                }

                var storage = await SqliteStorage.OpenAsync(path);
                await storage.CloseAsync(SqliteContext);

                var migrated = await SqliteConnectionDatabase.OpenAsync(path);
                try
                {
                    Equal("{\"version\":3}", (await migrated.GetAsync("SELECT version FROM durable_schema WHERE singleton = 1"))?.ToString(), "version 3");
                    Equal("{\"kind\":\"work\"}", (await migrated.GetAsync("SELECT kind FROM tasks WHERE id = 2"))?.ToString(), "plain task kind");
                    Equal("{\"request_id\":null}", (await migrated.GetAsync("SELECT request_id FROM submissions WHERE id = 3"))?.ToString(), "absent request_id");
                    Equal("{\"request_id\":\"req-1\"}", (await migrated.GetAsync("SELECT request_id FROM submissions WHERE id = 4"))?.ToString(), "plain request_id");
                }
                finally
                {
                    await migrated.CloseAsync();
                }
            }

            await using (var badTemp = new SqliteTemp())
            {
                var badPath = badTemp.NewPath();
                var db = await SqliteConnectionDatabase.OpenAsync(badPath);
                try
                {
                    await SqliteMigrations.ApplyAsync(db, [SqliteMigrations.Migrations[0], SqliteMigrations.Migrations[1]]);
                    await db.RunAsync("INSERT INTO conversations (id, owner_conversation_id, owner_task_id, record) VALUES (1, 0, 0, '{\"id\":1}')");
                    await db.RunAsync(
                        "INSERT INTO tasks (id, conversation_id, kind, status, abort_requested, background, record) VALUES (2, 1, '\"bad\\ud800\"', 'pending', 0, 0, '{}')");
                }
                finally
                {
                    await db.CloseAsync();
                }

                await ThrowsAsync<Exception>(() => SqliteStorage.OpenAsync(badPath), "v3 check constraint rejects lone surrogate");
            }
        });

        yield return Case(prefix + "store-v1-to-v2-evolves-tables-and-rewrites-chord-documents", async () =>
        {
            await using var temp = new SqliteTemp();
            var path = temp.NewPath();

            var store1 = await Tables.OpenStoreAsync(await StoreBackends.OpenSqliteAsync(path), ChordContext.Background);
            try
            {
                var owner = new SeedTableOwner();
                (TableDefinition Def, string Name)[] v1Defs =
                [
                    (StoreTables.RecordIds, StoreTestOwner + ":record_ids"),
                    (StoreTables.Conversations, StoreTestOwner + ":conversations"),
                    (StoreTables.Entries, StoreTestOwner + ":entries"),
                    (StoreTables.EntryHeads, StoreTestOwner + ":entry_heads"),
                    (StoreTables.TasksV1, StoreTestOwner + ":tasks"),
                    (StoreTables.SubmissionsV1, StoreTestOwner + ":submissions"),
                ];
                await StoreInternal.PrepareTablesAsync(
                    [.. v1Defs.Select(pair => new DeclaredTable(pair.Def, pair.Name))],
                    store1, CommitFence.Open, StoreTestOwner, ChordContext.Background);
                var handles = v1Defs.ToDictionary(p => p.Def.Name, p => new TableHandle(p.Def, p.Name, store1, owner));

                var staged = new List<IStagedWrite>();
                new TableChanges(handles["record_ids"], staged).Put(new JsonObject { ["id"] = 1, ["record_type"] = "conversation" });
                new TableChanges(handles["conversations"], staged).Put(new JsonObject
                {
                    ["id"] = 1, ["owner_conversation_id"] = 0, ["owner_task_id"] = 0, ["record"] = new JsonObject { ["id"] = 1 },
                });
                new TableChanges(handles["tasks"], staged).Put(new JsonObject
                {
                    ["id"] = 2, ["conversation_id"] = 1, ["kind"] = "\"worker\"", ["status"] = "pending", ["abort_requested"] = 0, ["background"] = 0,
                    ["record"] = new JsonObject { ["id"] = 2, ["conversationId"] = 1, ["kind"] = "worker", ["version"] = 1, ["input"] = null, ["background"] = false, ["abortRequested"] = false, ["state"] = new JsonObject { ["status"] = "pending", ["checkpoint"] = null } },
                });
                new TableChanges(handles["submissions"], staged).Put(new JsonObject
                {
                    ["id"] = 3, ["conversation_id"] = 1, ["request_id"] = "", ["status"] = "queued",
                    ["record"] = new JsonObject { ["id"] = 3, ["conversationId"] = 1, ["type"] = "write", ["status"] = "queued" },
                });
                new TableChanges(handles["submissions"], staged).Put(new JsonObject
                {
                    ["id"] = 4, ["conversation_id"] = 1, ["request_id"] = "\"req-1\"", ["status"] = "queued",
                    ["record"] = new JsonObject { ["id"] = 4, ["conversationId"] = 1, ["requestId"] = "req-1", ["type"] = "write", ["status"] = "queued" },
                });
                await store1.CommitAsync(staged, CommitFence.Open, ChordContext.Background);

                await store1.MaintainAsync(async executor =>
                {
                    var docMeta = new PiSharp.Durable.DocumentRecord
                    {
                        Id = new DocumentId(10),
                        Kind = "memo",
                        Key = "k1",
                        Scope = DurableScope.Session,
                        CreatedAt = Ids.SeqFromNumber(1),
                    }.ToJson().ToJson();
                    await executor.RunAsync(
                        "INSERT INTO chord_documents (id, owner, namespace, kind, key, history, created_at, meta, revision, version, fingerprint) VALUES (10, ?, 'session', '\"memo\"', '\"k1\"', 'latest', 1, ?, 1, 1, '')",
                        StoreTestOwner,
                        docMeta);
                });
            }
            finally
            {
                await store1.CloseAsync(ChordContext.Background);
            }

            var storage = await OpenStoreStorageAsync(path);
            try
            {
                var foundSub = await storage.GetSubmissionByRequestAsync(ConversationId.Root, "req-1", StoreContext);
                Equal(4L, foundSub?.Id.Value, "plain submission request lookup works after v2 evolution");

                var scannedTasks = await storage.ScanTasksAsync(new TaskQuery { Kind = "worker" }, 10, null, StoreContext);
                Equal(1, scannedTasks.Items.Length, "plain task kind lookup works after v2 evolution");

                var foundDoc = await storage.FindDocumentAsync(new DurableAddress("memo", DurableScope.Session, "k1"), DurablePoint.Current, StoreContext);
                Equal(10L, foundDoc?.Id.Value, "chord_documents address rewritten to plain columns");
            }
            finally
            {
                await storage.CloseAsync(StoreContext);
            }
        });

        yield return Case(prefix + "fs-flush-dir-and-jsonl-sidecar-flushes", async () =>
        {
            var dir = Temp("sync180-fs");
            try
            {
                var spy = new DirSyncSpyFileSystem(dir);
                var ok = await spy.FlushDirAsync(".", EnvContext);
                Check(ok.IsOk, "FlushDirAsync succeeds on existing dir");
                var missing = await spy.FlushDirAsync("does-not-exist", EnvContext);
                Check(!missing.IsOk, "FlushDirAsync fails cleanly on missing dir");
                spy.FlushedDirs.Clear();

                var storeDir = Path.Combine(dir, "jsonl", "nested");
                var storage = await JsonlStorage.OpenAsync(storeDir, spy, JsonlContext, new JsonlStorageOptions { Fsync = true });
                var openFlushes = spy.FlushedDirs.ToArray();
                spy.FlushedDirs.Clear();

                await storage.CommitAsync([[new ConversationWrite(new(ConversationId.Root))]], (_, _) => { }, JsonlContext);
                var taskId = await storage.MintIdAsync<TaskId>();
                await storage.CommitAsync([[
                    new TaskWrite(new TaskRecord
                    {
                        Id = taskId,
                        ConversationId = ConversationId.Root,
                        Kind = "work",
                        State = new PendingTaskState(DurableJson.Null),
                        Version = 1,
                        Input = DurableJson.Null,
                        Background = false,
                        AbortRequested = false,
                    })
                ]], (_, _) => { }, JsonlContext);
                Check(openFlushes.Length > 0 && spy.FlushedDirs.Count > 0,
                    $"Expected OpenAsync ({string.Join(",", openFlushes)}) and sidecar commit ({string.Join(",", spy.FlushedDirs)}) to flush dirs");
                await storage.CloseAsync(JsonlContext);
            }
            finally
            {
                DeleteDirectory(dir);
            }
        });

        yield return Case(prefix + "images-checks-detected-mime-before-skipping-codec", async () =>
        {
            var jpeg = EncodeImage(8, 6, "jpeg");
            var fitted = await FitImages.FitImageAsync(jpeg, "image/png", ImageLimits.Default, Processor) as FittedImage.Fitted;
            Check(fitted is not null, "mislabeled bytes trigger re-encode instead of passthrough");
            var actualMime = S(fitted!.Image["mimeType"]);
            var outBytes = ImageFormats.FromBase64(S(fitted.Image["data"]))!;
            Equal(actualMime, ImageDetection.DetectSupportedImageMimeType(outBytes), "output mimeType matches actual encoded bytes");
        });

        yield return Case(prefix + "codemode-warns-on-nested-output-truncation", async () =>
        {
            var bg = DurableContext.Background;
            var chat = new CodemodeTests.Chat();
            chat.Holds.Block = false;
            var big = new string('x', 80_000);
            AddTool(chat.Setup.Registry, CodemodeTests.Tool("big_tool", (_, _, _) => Task.FromResult(CodemodeTests.TextResult(big))));
            AddTool(chat.Setup.Registry, CodemodeTests.Tool("small_tool", (_, _, _) => Task.FromResult(CodemodeTests.TextResult("ok"))));
            chat.Setup.Faux.SetResponses(Script("await tools.big_tool({}); await tools.small_tool({}); return 'done';"), Done);

            var (harness, root) = await OpenChat(await SqliteStorage.OpenAsync(SqlitePath()), chat.Setup);
            await (await root.SubmitAsync(SubmissionDraft.Input("go"), bg)).WaitAsync(bg);
            var entry = (await AllEntries(root)).First(candidate => candidate.Kind == "pi.tool-result");
            var diagnostics = (JsonArrayValue)((JsonObjectValue)entry.Data!)["diagnostics"];
            Check(diagnostics.OfType<JsonObjectValue>().Any(d =>
                d.TryGetValue("code", out var code) && S(code) == "nested_output_truncated" &&
                d.TryGetValue("severity", out var severity) && S(severity) == "warn" &&
                d.TryGetValue("message", out var msg) && S(msg).Contains("big_tool", StringComparison.Ordinal)),
                "emitted nested_output_truncated warning diagnostic for big_tool");
            await harness.CloseAsync(bg);
        });
    }

    private sealed class DirSyncSpyFileSystem(string cwd) : LocalFileSystem(cwd)
    {
        public List<string> FlushedDirs { get; } = [];
        public override Task<Result<Unit, FileError>> FlushDirAsync(string path, DurableContext context)
        {
            lock (FlushedDirs) FlushedDirs.Add(path);
            return base.FlushDirAsync(path, context);
        }
    }

    private sealed class SeedTableOwner : ITableOwner
    {
        public string Label => StoreTestOwner;
        public object Scope { get; } = new();
        public void AssertLive() { }
        public void Fail(ChordError error) { }
    }
}
