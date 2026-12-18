// Called only by the gated tag-push release job, after validated packages reach NuGet.
// This helper never creates a Git tag; a prepared draft is published only after asset upload succeeds.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream } from 'node:fs';
import { lstat, readdir, readFile } from 'node:fs/promises';
import { basename, join, resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

export function runGh(args, { cwd } = {}) {
  return new Promise((resolveResult, reject) => {
    const child = spawn('gh', args, { cwd, shell: false, windowsHide: true,
      stdio: ['ignore', 'pipe', 'pipe'], timeout: 600000 });
    let stdout = '', stderr = '', bytes = 0, overflow = false;
    const collect = key => data => {
      bytes += data.length;
      if (bytes > 4 * 1024 * 1024) { overflow = true; child.kill(); return; }
      if (key === 'stdout') stdout += data.toString('utf8'); else stderr += data.toString('utf8');
    };
    child.stdout.on('data', collect('stdout')); child.stderr.on('data', collect('stderr'));
    child.on('error', reject);
    child.on('close', code => overflow ? reject(new Error('gh output exceeded the bounded response size'))
      : resolveResult({ code, stdout, stderr }));
  });
}

async function regularFile(path) {
  try {
    const stat = await lstat(path);
    if (!stat.isFile() || stat.isSymbolicLink()) throw new Error(`Expected a regular release input file: ${path}`);
    return stat;
  } catch (error) { if (error.code === 'ENOENT') return null; throw error; }
}

// PiSharp Desktop release assets (decision 0019) built by the release's desktop job:
// PiSharp.Desktop-<rid>-<version>.zip and PiSharp.Desktop-<rid>-<version>-setup.exe, nothing else.
// The directory is optional unless required; when it exists, every file in it must match one of these assets.
export async function desktopAssets(directory, version, required = false) {
  let stat;
  try { stat = await lstat(directory); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  if (!stat) {
    if (required) throw new Error('The PiSharp Desktop assets are required but no desktop directory was supplied');
    return [];
  }
  if (!stat.isDirectory() || stat.isSymbolicLink()) throw new Error('Desktop assets must be in a regular directory');
  const pattern = new RegExp(`^PiSharp\\.Desktop-win-(?:x64|arm64)-${version.replace(/[.]/g, '\\.')}(?:\\.zip|-setup\\.exe)$`);
  const found = [];
  for (const name of (await readdir(directory)).sort()) {
    if (!pattern.test(name)) throw new Error(`Unexpected file in the desktop directory: ${name}`);
    const path = join(directory, name);
    if (!(await regularFile(path))?.size) throw new Error('Desktop assets must be nonempty regular files');
    found.push(path);
  }
  if (required) {
    if (!found.some(path => path.endsWith(`-win-x64-${version}.zip`)))
      throw new Error(`PiSharp.Desktop-win-x64-${version}.zip is required but was not supplied`);
    if (!found.some(path => path.endsWith(`-win-x64-${version}-setup.exe`)))
      throw new Error(`PiSharp.Desktop-win-x64-${version}-setup.exe is required but was not supplied`);
  }
  return found;
}

const sha256File = path => new Promise((resolveDigest, reject) => {
  const hash = createHash('sha256');
  createReadStream(path).on('error', reject).on('data', chunk => hash.update(chunk)).on('end', () => resolveDigest(hash.digest('hex')));
});

// Security review 2026-12-17 (M13): the release metadata written by the release's provenance job, the CycloneDX SBOM
// PiSharp-<version>.cdx.json and SHA256SUMS, nothing else. SHA256SUMS must list every other asset of the release, the SBOM
// included, by file name with its exact SHA-256, and nothing more, so the published checksums and the attested digests
// always describe the published bytes. The directory is optional unless required; when it exists, both files must be in it.
export async function metadataAssets(directory, version, otherAssets, required = false) {
  let stat;
  try { stat = await lstat(directory); }
  catch (error) { if (error.code !== 'ENOENT') throw error; }
  if (!stat) {
    if (required) throw new Error('The release SBOM and SHA256SUMS are required but no metadata directory was supplied');
    return [];
  }
  if (!stat.isDirectory() || stat.isSymbolicLink()) throw new Error('Release metadata must be in a regular directory');
  const sbomName = `PiSharp-${version}.cdx.json`;
  const names = (await readdir(directory)).sort();
  for (const name of names) {
    if (name !== sbomName && name !== 'SHA256SUMS') throw new Error(`Unexpected file in the release metadata directory: ${name}`);
    if (!(await regularFile(join(directory, name)))?.size) throw new Error('Release metadata must be nonempty regular files');
  }
  if (!names.includes(sbomName)) throw new Error(`${sbomName} is required but was not supplied`);
  if (!names.includes('SHA256SUMS')) throw new Error('SHA256SUMS is required but was not supplied');
  const sbom = join(directory, sbomName), sums = join(directory, 'SHA256SUMS');
  const listed = new Map();
  for (const line of (await readFile(sums, 'utf8')).split('\n')) {
    if (line === '') continue;
    const match = /^([0-9a-f]{64}) [ *]([A-Za-z0-9_.+-]+)$/.exec(line);
    if (!match) throw new Error('SHA256SUMS has a malformed line');
    if (listed.has(match[2])) throw new Error(`SHA256SUMS lists ${match[2]} twice`);
    listed.set(match[2], match[1]);
  }
  const assets = [...otherAssets, sbom];
  const byName = new Map(assets.map(path => [basename(path), path]));
  if (byName.size !== assets.length) throw new Error('Two release assets share a file name');
  for (const name of listed.keys())
    if (!byName.has(name)) throw new Error(`SHA256SUMS lists ${name}, which is not a release asset`);
  for (const [name, path] of byName) {
    if (!listed.has(name)) throw new Error(`SHA256SUMS does not list ${name}`);
    if (listed.get(name) !== await sha256File(path)) throw new Error(`SHA256SUMS does not match ${name}`);
  }
  return [sbom, sums];
}

export async function publishGitHubRelease(options, { gh = runGh } = {}) {
  const { repo, version, tag, expectedSourceSha, eventName, refType } = options;
  if (eventName !== 'push' || refType !== 'tag') throw new Error('Release publication requires a tag push');
  if (!/^[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repo ?? '')) throw new Error('An explicit GitHub repository is required');
  if (!/^\d+\.\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$/.test(version ?? '') || tag !== `v${version}`)
    throw new Error('The pushed tag must exactly match the release version');
  if (!/^[0-9a-f]{40}$/.test(expectedSourceSha ?? '')) throw new Error('An exact source commit SHA is required');
  const cwd = resolve(options.cwd ?? process.cwd());
  const packages = resolve(cwd, options.packageDirectory ?? 'artifacts/packages');
  const packageStat = await lstat(packages);
  if (!packageStat.isDirectory() || packageStat.isSymbolicLink()) throw new Error('Release packages must be in a regular directory');
  const assets = [];
  for (const name of (await readdir(packages)).sort()) {
    if (!name.endsWith('.nupkg')) continue;
    if (!/^[A-Za-z0-9_.-]+\.nupkg$/.test(name) || !name.endsWith(`.${version}.nupkg`))
      throw new Error('Every release package must match the exact version');
    const path = join(packages, name);
    if (!(await regularFile(path))?.size) throw new Error('Release packages must be nonempty regular files');
    assets.push(path);
  }
  if (!assets.length) throw new Error('No validated release packages were supplied');
  assets.push(...await desktopAssets(resolve(cwd, options.desktopDirectory ?? 'artifacts/desktop'), version, options.requireDesktop));
  assets.push(...await metadataAssets(resolve(cwd, options.metadataDirectory ?? 'artifacts/release-metadata'), version, [...assets],
    options.requireMetadata));
  const notes = resolve(cwd, options.notesDirectory ?? 'docs/release-notes', `${version}.md`);
  const hasNotes = Boolean(await regularFile(notes));
  const prerelease = version.includes('-');
  const base = `repos/${repo}`;

  async function api(path, { missing = false } = {}) {
    const result = await gh(['api', '--include', '--method', 'GET', path], { cwd });
    const output = result.stdout.replace(/\r\n/g, '\n');
    const header = /^HTTP\/[0-9.]+\s+(\d{3})[^\n]*\n/.exec(output);
    const boundary = output.indexOf('\n\n');
    if (!header || boundary < 0) throw new Error('GitHub API did not return an HTTP response; publication refused');
    const status = Number(header[1]);
    let body;
    try { body = JSON.parse(output.slice(boundary + 2)); }
    catch { throw new Error(`GitHub API returned invalid JSON (HTTP ${status}); publication refused`); }
    // Only an actual API HTTP 404 is absence. Auth, network, rate-limit and gh failures stay failures.
    if (missing && status === 404 && result.code === 1 && body?.message === 'Not Found') return null;
    if (result.code !== 0 || status !== 200) throw new Error(`GitHub API request failed (HTTP ${status}, gh exit ${result.code}); publication refused`);
    return body;
  }

  async function verifyTag() {
    const reference = await api(`${base}/git/ref/tags/${encodeURIComponent(tag)}`);
    if (reference.ref !== `refs/tags/${tag}`) throw new Error('GitHub returned a different tag reference');
    let object = reference.object;
    const seen = new Set();
    for (let depth = 0; object?.type === 'tag' && depth < 8; depth++) {
      if (!/^[0-9a-f]{40}$/.test(object.sha ?? '') || seen.has(object.sha)) throw new Error('Invalid or cyclic annotated tag');
      seen.add(object.sha);
      object = (await api(`${base}/git/tags/${object.sha}`)).object;
    }
    if (object?.type !== 'commit' || object.sha !== expectedSourceSha)
      throw new Error('The existing release tag does not resolve to the expected source commit');
  }

  function validateRelease(value, { expectedTag, expectedId } = {}) {
    if (!value || Array.isArray(value) || !Number.isSafeInteger(value.id) || value.id <= 0 ||
      typeof value.tag_name !== 'string' || !value.tag_name.length || typeof value.draft !== 'boolean' ||
      (expectedTag !== undefined && value.tag_name !== expectedTag) || (expectedId !== undefined && value.id !== expectedId))
      throw new Error('GitHub returned an invalid or mismatched release');
    return value;
  }

  async function release() {
    const byTag = await api(`${base}/releases/tags/${encodeURIComponent(tag)}`, { missing: true });
    if (byTag !== null) {
      validateRelease(byTag, { expectedTag: tag });
      if (!byTag.draft) return byTag;
    }
    // The by-tag endpoint can return 404 for an authenticated, visible draft.
    // Establish absence and uniqueness using the full bounded release listing.
    const seen = new Set();
    let matching = null;
    for (let page = 1; page <= 20; page++) {
      const values = await api(`${base}/releases?per_page=100&page=${page}`);
      if (!Array.isArray(values) || values.length > 100) throw new Error('GitHub returned an invalid release list');
      for (const value of values) {
        validateRelease(value);
        if (seen.has(value.id)) throw new Error('GitHub returned duplicate release identities; publication refused');
        seen.add(value.id);
        if (byTag && value.id === byTag.id && (value.tag_name !== byTag.tag_name || value.draft !== byTag.draft))
          throw new Error('GitHub release lookups disagree; publication refused');
        if (value.tag_name !== tag) continue;
        if (matching) throw new Error('GitHub returned ambiguous releases for the tag; publication refused');
        matching = value;
      }
      if (values.length < 100) {
        if (byTag && (!matching || matching.id !== byTag.id || matching.draft !== byTag.draft))
          throw new Error('GitHub release lookups disagree; publication refused');
        return matching;
      }
    }
    throw new Error('GitHub release pagination exceeded the bounded lookup; publication refused');
  }

  async function mutate(args) {
    const result = await gh(args, { cwd });
    if (result.code !== 0) throw new Error(`gh release ${args[1]} failed (exit ${result.code}); publication stopped`);
  }

  await verifyTag();
  const existing = await release();
  if (existing && !existing.draft) throw new Error('The release is already published; refusing to mutate it');
  if (!existing) {
    await verifyTag();
    await mutate(['release', 'create', tag, '--repo', repo, '--verify-tag', '--title', `PiSharp ${version}`,
      ...(hasNotes ? ['--notes-file', notes] : ['--generate-notes']), ...(prerelease ? ['--prerelease'] : []), ...assets]);
    return { action: 'created', tag, sourceSha: expectedSourceSha, assets: assets.length };
  }

  await mutate(['release', 'upload', tag, '--repo', repo, '--clobber', ...assets]);
  // An interrupted upload leaves the draft unpublished. Recheck both identities before promotion.
  await verifyTag();
  const current = validateRelease(await api(`${base}/releases/${existing.id}`), { expectedTag: tag, expectedId: existing.id });
  if (!current.draft) throw new Error('The draft changed during upload; refusing promotion');
  await mutate(['release', 'edit', tag, '--repo', repo, '--title', `PiSharp ${version}`, '--draft=false',
    `--prerelease=${prerelease}`, ...(hasNotes ? ['--notes-file', notes] : [])]);
  return { action: 'promoted', tag, sourceSha: expectedSourceSha, assets: assets.length };
}

if (process.argv[1] && import.meta.url === pathToFileURL(resolve(process.argv[1])).href) {
  const result = await publishGitHubRelease({ repo: process.env.GITHUB_REPOSITORY, version: process.env.VERSION,
    tag: process.env.GITHUB_REF_NAME, expectedSourceSha: process.env.GITHUB_SHA,
    eventName: process.env.GITHUB_EVENT_NAME, refType: process.env.GITHUB_REF_TYPE, requireDesktop: true, requireMetadata: true });
  console.log(JSON.stringify(result));
}
