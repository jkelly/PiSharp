// Generate or check the scoped Durable overlay from immutable upstream Git objects.
// Usage: node tools/DurablePortMap/sync-1.12.0.mjs <upstream-git-directory> [--check]
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { resolve } from 'node:path';

const root = fileURLToPath(new URL('../../', import.meta.url));
const upstream = process.argv[2];
if (!upstream) throw new Error('Supply an upstream Pi Git checkout with tags v1.9.0 and v1.12.0');
const git = (...args) => execFileSync('git', ['-C', upstream, ...args], { encoding: 'utf8' }).trim();
const read = path => JSON.parse(readFileSync(resolve(root, path), 'utf8'));
const immutable = tag => ({ tag, commit: git('rev-parse', tag + '^{commit}'), tree: git('rev-parse', tag + '^{tree}') });
const previous = immutable('v1.9.0');
const source = immutable('v1.12.0');
if (previous.commit !== '1a6ac0bd5f435e21e35f1f9314ac24765664820d' || source.commit !== '145f6b3a1f9239e82e587ad60a17290227ae1b55')
  throw new Error('Upstream tags do not match the frozen source commits');
const preservedMap = 'compatibility/durable-port-map.v1.5.0.json';
const previousOverlay = 'compatibility/durable-sync-1.9.0-overlay.json';
const mappings = new Map(read(preservedMap).files.map(row => [row.upstream, row.pisharp]));
for (const row of read('compatibility/durable-sync-1.6.0-overlay.json').rows) {
  const mapping = row.nativeMapping ?? row.historicalMapping;
  if (mapping) mappings.set(row.upstream[0], mapping.pisharp ?? mapping.tests ?? null);
}
for (const overlayFile of ['compatibility/durable-sync-1.7.0-overlay.json', 'compatibility/durable-sync-1.8.0-overlay.json', previousOverlay]) {
  for (const row of read(overlayFile).rows) {
    if (row.nativeLocation) mappings.set(row.upstream, row.nativeLocation);
  }
}
mappings.set('packages/durable/src/search.ts', 'src/PiSharp.Durable.Tools/ToolSearch/ToolSearch.cs');
mappings.set('packages/durable/test/search.test.ts', 'tests/PiSharp.Durable.Tests/ToolSearchCases.cs');
mappings.set('packages/durable/src/codemode/deadline.ts', 'src/PiSharp.Durable.Tools/Codemode/Deadline.cs');
mappings.set('packages/durable/src/codemode/nested-status.ts', 'src/PiSharp.Durable.Tools/Codemode/NestedStatus.cs');
mappings.set('packages/durable/src/harness/namespaces.ts', 'src/PiSharp.Durable/Harness/Types.cs');
mappings.set('packages/durable/src/harness/run-ends.ts', 'src/PiSharp.Durable/Harness/RunEnds.cs');
mappings.set('packages/durable/test/codemode-park.test.ts', 'tests/PiSharp.Durable.Tests/CodemodeParkCases.cs');
mappings.set('packages/durable/test/codemode-park-deadline.test.ts', 'tests/PiSharp.Durable.Tests/CodemodeParkCases.cs');
mappings.set('packages/durable/test/codemode-park-kill.test.ts', 'tests/PiSharp.Durable.Tests/CodemodeParkCases.cs');
mappings.set('packages/durable/test/codemode-park-restart.test.ts', 'tests/PiSharp.Durable.Tests/CodemodeParkCases.cs');
mappings.set('packages/durable/test/codemode-park-support.ts', 'tests/PiSharp.Durable.Tests/CodemodeParkCases.cs');
mappings.set('packages/durable/test/fixtures/codemode-park-process.ts', 'tests/PiSharp.Durable.Tests/CodemodeParkCases.cs');
mappings.set('packages/durable/test/harness-nested-subject.test.ts', 'tests/PiSharp.Durable.Tests/HarnessNestedSubjectCases.cs');
mappings.set('packages/durable/test/harness-run-end.test.ts', 'tests/PiSharp.Durable.Tests/HarnessRunEndCases.cs');
mappings.set('packages/durable/test/tools-path-utils.test.ts', 'tests/PiSharp.Durable.Tests/ToolsPathUtilsCases.cs');
mappings.set('packages/durable/test/tools-images-processors.test.ts', 'tests/PiSharp.Durable.Tests/ToolsImagesCases.cs');
mappings.set('packages/durable/test/tools-images-support.ts', 'tests/PiSharp.Durable.Tests/ToolsImagesCases.cs');
mappings.set('packages/durable/test/sqlite-commit-reference.test.ts', 'tests/PiSharp.Durable.Tests/SqliteSessionCases.cs');
mappings.set('packages/durable/test/sqlite-commit-support.ts', 'tests/PiSharp.Durable.Tests/SqliteSessionCases.cs');

const rows = [];
for (const line of git('diff', '--no-renames', '--name-status', previous.commit, source.commit, '--', 'packages/durable', 'packages/chord').split('\n')) {
  const [change, path] = line.split('\t');
  if (!path || (!path.startsWith('packages/durable/') && !mappings.has(path))) continue;
  rows.push({
    upstream: path,
    change,
    beforeBlob: change === 'A' ? null : git('rev-parse', previous.commit + ':' + path),
    afterBlob: change === 'D' ? null : git('rev-parse', source.commit + ':' + path),
    nativeLocation: mappings.get(path) ?? null,
  });
}
const overlay = {
  schemaVersion: 1,
  source,
  previous,
  targetLock: 'compatibility/target.lock.json',
  preservedMap,
  preservedMapSha256: createHash('sha256').update(readFileSync(resolve(root, preservedMap))).digest('hex'),
  previousOverlay,
  scope: 'Changed Durable files and mapped Chord files used by Durable. Locations identify native counterparts; the overlay records source coverage, not execution evidence.',
  rows,
};
const mapPath = 'compatibility/durable-port-map.json';
const overlayPath = 'compatibility/durable-sync-1.12.0-overlay.json';
const map = read(mapPath);
const implementation = map.currentImplementation;
if (implementation.candidate.overlay !== overlayPath) implementation.previousCandidates.unshift(implementation.candidate);
implementation.candidate = {
  source,
  status: 'source-mapped',
  overlay: overlayPath,
  preservedMap,
  note: 'The overlay identifies immutable upstream deltas. Row-level historical evidence remains pinned to its original release.',
};
for (const [path, data] of [[mapPath, map], [overlayPath, overlay]]) {
  const rendered = JSON.stringify(data, null, 2) + '\n';
  if (process.argv.includes('--check')) {
    if (readFileSync(resolve(root, path), 'utf8') !== rendered) throw new Error('Stale ' + path);
  } else writeFileSync(resolve(root, path), rendered);
}
console.log('Verified ' + rows.length + ' changed Durable and mapped Chord paths.');
