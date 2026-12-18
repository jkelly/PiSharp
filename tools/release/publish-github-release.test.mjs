import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { desktopAssets, metadataAssets, publishGitHubRelease } from './publish-github-release.mjs';

const sha = 'a'.repeat(40);
const tagObjectSha = 'b'.repeat(40);
const response = (status, body, code = status === 200 ? 0 : 1) => ({ code, stderr: '',
  stdout: `HTTP/2.0 ${status} status\r\nContent-Type: application/json\r\n\r\n${JSON.stringify(body)}\n` });
const absent = () => response(404, { message: 'Not Found' });

async function fixture(run, { version = '1.5.0.1', notes = true, desktop, metadata } = {}) {
  const cwd = await mkdtemp(join(tmpdir(), 'pisharp release '));
  try {
    await mkdir(join(cwd, 'packages'));
    await mkdir(join(cwd, 'notes'));
    await writeFile(join(cwd, 'packages', `PiSharp.AI.${version}.nupkg`), 'validated package fixture A');
    await writeFile(join(cwd, 'packages', `PiSharp.Cli.${version}.nupkg`), 'validated package fixture B');
    if (notes) await writeFile(join(cwd, 'notes', `${version}.md`), 'Prepared release notes');
    if (desktop) {
      await mkdir(join(cwd, 'desktop'));
      for (const [name, content] of Object.entries(desktop)) await writeFile(join(cwd, 'desktop', name), content);
    }
    if (metadata) await metadata(cwd, version);
    await run({ cwd, version, tag: `v${version}`, repo: 'jkelly/PiSharp', expectedSourceSha: sha,
      eventName: 'push', refType: 'tag', packageDirectory: 'packages', notesDirectory: 'notes', desktopDirectory: 'desktop',
      metadataDirectory: 'metadata' });
  } finally { await rm(cwd, { recursive: true, force: true }); }
}

function fakeGh(options, { release = null, reference, releaseResponse, uploadCode = 0, byTagMissing = false,
  listResponse, listPages, byIdResponse } = {}) {
  const commands = [];
  let refCalls = 0, releaseCalls = 0;
  const gh = async (args, context) => {
    commands.push([...args]);
    assert.equal(context.cwd, options.cwd);
    if (args[0] === 'api') {
      assert.deepEqual(args.slice(0, 4), ['api', '--include', '--method', 'GET']);
      const endpoint = args[4];
      if (endpoint === `repos/${options.repo}/git/ref/tags/${options.tag}`) {
        refCalls++;
        return reference ? reference(refCalls) : response(200, { ref: `refs/tags/${options.tag}`, object: { type: 'commit', sha } });
      }
      if (endpoint === `repos/${options.repo}/git/tags/${tagObjectSha}`)
        return response(200, { object: { type: 'commit', sha } });
      if (endpoint === `repos/${options.repo}/releases/tags/${options.tag}`) {
        releaseCalls++;
        return releaseResponse ? releaseResponse(releaseCalls) : !byTagMissing && release ? response(200, release) : absent();
      }
      const pageMatch = /^releases\?per_page=100&page=(\d+)$/.exec(endpoint.slice(`repos/${options.repo}/`.length));
      if (pageMatch) {
        const page = Number(pageMatch[1]);
        if (listResponse) return listResponse(page);
        return response(200, listPages ? listPages[page - 1] ?? [] : release ? [release] : []);
      }
      if (/^releases\/\d+$/.test(endpoint.slice(`repos/${options.repo}/`.length))) {
        releaseCalls++;
        return byIdResponse ? byIdResponse() : releaseResponse ? releaseResponse(releaseCalls) : response(200, release);
      }
      throw new Error(`Unexpected API request: ${endpoint}`);
    }
    assert.equal(args[0], 'release');
    assert.ok(['create', 'upload', 'edit'].includes(args[1]), 'no tag creation or unrelated mutation');
    return { code: args[1] === 'upload' ? uploadCode : 0, stdout: '', stderr: '' };
  };
  return { gh, commands, writes: () => commands.filter(args => args[0] === 'release') };
}

test('new release requires the existing exact tag and creates with verified tag, notes and exact asset argv', async () => fixture(async options => {
  const fake = fakeGh(options);
  const result = await publishGitHubRelease(options, fake);
  assert.equal(result.action, 'created');
  assert.equal(result.assets, 2);
  assert.deepEqual(fake.writes(), [[
    'release', 'create', options.tag, '--repo', options.repo, '--verify-tag', '--title', 'PiSharp 1.5.0.1',
    '--notes-file', join(options.cwd, 'notes', '1.5.0.1.md'),
    join(options.cwd, 'packages', 'PiSharp.AI.1.5.0.1.nupkg'), join(options.cwd, 'packages', 'PiSharp.Cli.1.5.0.1.nupkg'),
  ]]);
  assert.deepEqual(fake.commands.map(args => args[0] === 'api' ? args[4] : args[1]), [
    `repos/${options.repo}/git/ref/tags/${options.tag}`, `repos/${options.repo}/releases/tags/${options.tag}`,
    `repos/${options.repo}/releases?per_page=100&page=1`, `repos/${options.repo}/git/ref/tags/${options.tag}`, 'create']);
}));

test('new prerelease uses generated notes when no notes file exists', async () => fixture(async options => {
  const fake = fakeGh(options);
  await publishGitHubRelease(options, fake);
  const create = fake.writes()[0];
  assert.ok(create.includes('--generate-notes'));
  assert.ok(create.includes('--prerelease'));
  assert.ok(!create.includes('--notes-file'));
}, { version: '1.5.0.1-rc.1', notes: false }));

test('matching draft uploads every validated asset before rechecking identity and promoting', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: options.tag, draft: true } });
  const result = await publishGitHubRelease(options, fake);
  assert.equal(result.action, 'promoted');
  assert.deepEqual(fake.commands.map(args => args[0] === 'api' ? 'GET' : args[1]), ['GET', 'GET', 'GET', 'upload', 'GET', 'GET', 'edit']);
  assert.equal(fake.commands.at(-2)[4], `repos/${options.repo}/releases/23`);
  const [upload, edit] = fake.writes();
  assert.ok(upload.includes('--clobber'));
  assert.deepEqual(upload.slice(-2), [join(options.cwd, 'packages', 'PiSharp.AI.1.5.0.1.nupkg'), join(options.cwd, 'packages', 'PiSharp.Cli.1.5.0.1.nupkg')]);
  assert.ok(edit.includes('--draft=false'));
  assert.ok(edit.includes('--prerelease=false'));
  assert.ok(edit.includes('--notes-file'));
}));

test('draft prerelease promotion preserves prepared draft notes when no file is supplied', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: options.tag, draft: true, body: 'Prepared draft notes' } });
  await publishGitHubRelease(options, fake);
  const edit = fake.writes().at(-1);
  assert.ok(edit.includes('--prerelease=true'));
  assert.ok(!edit.includes('--notes-file') && !edit.includes('--generate-notes'));
}, { version: '1.5.0.1-rc.1', notes: false }));

test('published release refuses without uploads, edits or creation', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: options.tag, draft: false } });
  await assert.rejects(publishGitHubRelease(options, fake), /already published/);
  assert.deepEqual(fake.writes(), []);
}));

test('missing or wrong-source tag refuses before any release mutation', async () => {
  for (const reference of [() => absent(), () => response(200, { ref: 'refs/tags/v1.5.0.1', object: { type: 'commit', sha: 'c'.repeat(40) } })]) {
    await fixture(async options => {
      const fake = fakeGh(options, { reference });
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes(), []);
    });
  }
});

test('annotated tag must peel to the exact source commit', async () => fixture(async options => {
  const fake = fakeGh(options, { reference: () => response(200, { ref: `refs/tags/${options.tag}`, object: { type: 'tag', sha: tagObjectSha } }) });
  await publishGitHubRelease(options, fake);
  assert.equal(fake.commands.filter(args => args[4]?.endsWith(`/git/tags/${tagObjectSha}`)).length, 2);
  assert.equal(fake.writes()[0][1], 'create');
}));

test('auth, network, malformed and nonstandard 404 gh failures are never absence', async () => {
  for (const result of [response(401, { message: 'Bad credentials' }), response(403, { message: 'API rate limit exceeded' }),
    { code: 1, stdout: '', stderr: 'network failure' }, { code: 1, stdout: '{"message":"Not Found"}', stderr: 'network failure' },
    response(404, { message: 'Not Found' }, 2), { code: 0, stdout: 'HTTP/2.0 200 OK\n\ninvalid-json', stderr: '' }]) {
    await fixture(async options => {
      const fake = fakeGh(options, { releaseResponse: () => result });
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes(), []);
    });
  }
});

test('failed draft upload never promotes', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: options.tag, draft: true }, uploadCode: 1 });
  await assert.rejects(publishGitHubRelease(options, fake), /upload failed/);
  assert.deepEqual(fake.writes().map(args => args[1]), ['upload']);
}));

test('moved tag or changed draft after upload refuses promotion', async () => {
  for (const change of ['tag', 'published', 'replaced']) {
    await fixture(async options => {
      const fake = fakeGh(options, {
        release: { id: 23, tag_name: options.tag, draft: true },
        reference: count => response(200, { ref: `refs/tags/${options.tag}`, object: { type: 'commit', sha: change === 'tag' && count > 1 ? 'c'.repeat(40) : sha } }),
        releaseResponse: count => response(200, { id: change === 'replaced' && count > 1 ? 24 : 23, tag_name: options.tag, draft: !(change === 'published' && count > 1) }),
      });
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes().map(args => args[1]), ['upload']);
    });
  }
});

test('manual run, branch push, tag/version mismatch and invalid source SHA refuse before gh', async () => {
  for (const changed of [{ eventName: 'workflow_dispatch' }, { refType: 'branch' }, { tag: 'v1.5.0' }, { expectedSourceSha: 'main' }]) {
    await fixture(async options => {
      const fake = fakeGh(options);
      await assert.rejects(publishGitHubRelease({ ...options, ...changed }, fake));
      assert.deepEqual(fake.commands, []);
    });
  }
});

test('wrong-version package refuses before gh', async () => fixture(async options => {
  await writeFile(join(options.cwd, 'packages', 'PiSharp.Bad.1.5.0.nupkg'), 'wrong version');
  const fake = fakeGh(options);
  await assert.rejects(publishGitHubRelease(options, fake), /exact version/);
  assert.deepEqual(fake.commands, []);
}));

test('empty package or empty package directory refuses before gh', async () => {
  for (const emptyDirectory of [false, true]) {
    await fixture(async options => {
      if (emptyDirectory) {
        await rm(join(options.cwd, 'packages'), { recursive: true });
        await mkdir(join(options.cwd, 'packages'));
      } else await writeFile(join(options.cwd, 'packages', 'PiSharp.AI.1.5.0.1.nupkg'), '');
      const fake = fakeGh(options);
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.commands, []);
    });
  }
});

test('mismatched draft tag refuses without mutation', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: 'v1.5.0', draft: true } });
  await assert.rejects(publishGitHubRelease(options, fake), /mismatched release/);
  assert.deepEqual(fake.writes(), []);
}));

test('actual by-tag 404 with a listed draft uploads then promotes without creating', async () => fixture(async options => {
  const fake = fakeGh(options, { byTagMissing: true, release: { id: 23, tag_name: options.tag, draft: true } });
  assert.equal((await publishGitHubRelease(options, fake)).action, 'promoted');
  assert.deepEqual(fake.writes().map(args => args[1]), ['upload', 'edit']);
  assert.equal(fake.commands.at(-2)[4], `repos/${options.repo}/releases/23`);
}));

test('a draft on the second release page is found and promoted', async () => fixture(async options => {
  const release = { id: 23, tag_name: options.tag, draft: true };
  const first = Array.from({ length: 100 }, (_, index) => ({ id: index + 100, tag_name: `v0.0.${index}`, draft: false }));
  const fake = fakeGh(options, { byTagMissing: true, release, listPages: [first, [release]] });
  await publishGitHubRelease(options, fake);
  assert.deepEqual(fake.commands.filter(args => args[4]?.includes('?per_page=')).map(args => args[4]), [
    `repos/${options.repo}/releases?per_page=100&page=1`, `repos/${options.repo}/releases?per_page=100&page=2`]);
  assert.deepEqual(fake.writes().map(args => args[1]), ['upload', 'edit']);
}));

test('release list auth, network, malformed JSON and HTTP failures never permit creation', async () => {
  for (const result of [response(401, { message: 'Bad credentials' }), response(403, { message: 'Forbidden' }), absent(),
    { code: 1, stdout: '', stderr: 'network failure' }, { code: 0, stdout: 'HTTP/2.0 200 OK\n\ninvalid-json', stderr: '' }]) {
    await fixture(async options => {
      const fake = fakeGh(options, { listResponse: () => result });
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes(), []);
    });
  }
});

test('release listings require arrays and valid tag, ID and draft fields on every entry', async () => {
  for (const body of [{ releases: [] }, null, [null], [{ id: 0, tag_name: 'v0', draft: true }],
    [{ id: 23, tag_name: '', draft: true }], [{ id: 23, tag_name: 'v0', draft: 'true' }],
    Array.from({ length: 101 }, (_, index) => ({ id: index + 1, tag_name: `v${index}`, draft: false }))]) {
    await fixture(async options => {
      const fake = fakeGh(options, { listResponse: () => response(200, body) });
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes(), []);
    });
  }
});

test('ambiguous tags, duplicate IDs and inconsistent by-tag/list identities refuse mutation', async () => {
  await fixture(async options => {
    const release = { id: 23, tag_name: options.tag, draft: true };
    for (const setup of [
      { byTagMissing: true, listPages: [[release, { ...release, id: 24 }]] },
      { byTagMissing: true, listPages: [[release, release]] },
      { release, listPages: [[{ ...release, id: 24 }]] },
      { release, listPages: [[{ ...release, tag_name: 'v0' }]] },
      { release, listPages: [[{ ...release, draft: false }]] },
      { release, listPages: [[]] },
    ]) {
      const fake = fakeGh(options, setup);
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes(), []);
    }
  });
});

test('a published release discovered in the listing refuses mutation', async () => fixture(async options => {
  const fake = fakeGh(options, { byTagMissing: true, release: { id: 23, tag_name: options.tag, draft: false } });
  await assert.rejects(publishGitHubRelease(options, fake), /already published/);
  assert.deepEqual(fake.writes(), []);
}));

test('full release pages stop at the lookup bound without treating it as absence', async () => fixture(async options => {
  const fake = fakeGh(options, { listResponse: page => response(200, Array.from({ length: 100 }, (_, index) => ({
    id: (page - 1) * 100 + index + 1, tag_name: `v0.${page}.${index}`, draft: false,
  }))) });
  await assert.rejects(publishGitHubRelease(options, fake), /bounded lookup/);
  assert.equal(fake.commands.filter(args => args[4]?.includes('?per_page=')).length, 20);
  assert.deepEqual(fake.writes(), []);
}));

test('by-ID recheck failures or changed tag refuse promotion after upload', async () => {
  await fixture(async options => {
    for (const result of [absent(), response(401, { message: 'Bad credentials' }),
      response(200, { id: 23, tag_name: 'v0', draft: true })]) {
      const fake = fakeGh(options, { byTagMissing: true, release: { id: 23, tag_name: options.tag, draft: true },
        byIdResponse: () => result });
      await assert.rejects(publishGitHubRelease(options, fake));
      assert.deepEqual(fake.writes().map(args => args[1]), ['upload']);
    }
  });
});

test('the PiSharp Desktop zip and Windows installer are attached after the packages when the release is created', async () => fixture(async options => {
  const fake = fakeGh(options);
  const result = await publishGitHubRelease({ ...options, requireDesktop: true }, fake);
  assert.equal(result.assets, 4);
  assert.deepEqual(fake.writes()[0].slice(-4), [
    join(options.cwd, 'packages', 'PiSharp.AI.1.5.0.1.nupkg'),
    join(options.cwd, 'packages', 'PiSharp.Cli.1.5.0.1.nupkg'),
    join(options.cwd, 'desktop', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe'),
    join(options.cwd, 'desktop', 'PiSharp.Desktop-win-x64-1.5.0.1.zip'),
  ]);
}, { desktop: { 'PiSharp.Desktop-win-x64-1.5.0.1.zip': 'desktop zip fixture', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': 'desktop installer fixture' } }));

test('the PiSharp Desktop zip and Windows installer are uploaded to a matching draft', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: options.tag, draft: true } });
  await publishGitHubRelease({ ...options, requireDesktop: true }, fake);
  assert.deepEqual(fake.writes()[0].slice(-2), [
    join(options.cwd, 'desktop', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe'),
    join(options.cwd, 'desktop', 'PiSharp.Desktop-win-x64-1.5.0.1.zip'),
  ]);
}, { desktop: { 'PiSharp.Desktop-win-x64-1.5.0.1.zip': 'desktop zip fixture', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': 'desktop installer fixture' } }));

test('required desktop assets that are missing stop publication before any GitHub call', async () => fixture(async options => {
  const fake = fakeGh(options);
  await assert.rejects(publishGitHubRelease({ ...options, requireDesktop: true }, fake), /PiSharp Desktop assets are required/);
  assert.equal(fake.commands.length, 0);
}));

test('desktop assets for another version, missing zip or installer, stray files and empty files are refused', async () => {
  for (const [desktop, message] of [
    [{ 'PiSharp.Desktop-win-x64-1.5.0.zip': 'zip', 'PiSharp.Desktop-win-x64-1.5.0-setup.exe': 'exe' }, /Unexpected file in the desktop directory/],
    [{ 'PiSharp.Desktop-win-x64-1.5.0.1.zip': 'zip', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': 'exe', 'notes.txt': 'stray' }, /Unexpected file in the desktop directory: notes\.txt/],
    [{ 'PiSharp.Desktop-win-x64-1.5.0.1.zip': '', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': 'exe' }, /nonempty regular files/],
    [{ 'PiSharp.Desktop-win-x64-1.5.0.1.zip': 'zip', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': '' }, /nonempty regular files/],
    [{ 'PiSharp.Desktop-win-arm64-1.5.0.1.zip': 'zip', 'PiSharp.Desktop-win-arm64-1.5.0.1-setup.exe': 'exe' }, /win-x64-1\.5\.0\.1\.zip is required/],
    [{ 'PiSharp.Desktop-win-x64-1.5.0.1.zip': 'zip' }, /win-x64-1\.5\.0\.1-setup\.exe is required/],
    [{ 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': 'exe' }, /win-x64-1\.5\.0\.1\.zip is required/],
  ]) await fixture(async options => {
    const fake = fakeGh(options);
    await assert.rejects(publishGitHubRelease({ ...options, requireDesktop: true }, fake), message);
    assert.equal(fake.commands.length, 0);
  }, { desktop });
});

test('without a desktop directory an optional run attaches packages only', async () => {
  const cwd = await mkdtemp(join(tmpdir(), 'pisharp desktop '));
  try { assert.deepEqual(await desktopAssets(join(cwd, 'missing'), '1.5.0.1'), []); }
  finally { await rm(cwd, { recursive: true, force: true }); }
});
// Security review 2026-12-17 (M13): the SBOM and SHA256SUMS from the release's provenance job.
const desktopFiles = { 'PiSharp.Desktop-win-x64-1.5.0.1.zip': 'desktop zip fixture', 'PiSharp.Desktop-win-x64-1.5.0.1-setup.exe': 'desktop installer fixture' };
const digest = async path => createHash('sha256').update(await readFile(path)).digest('hex');

// Writes the SBOM and a SHA256SUMS that lists every asset, then lets a case change either before publication.
const releaseMetadata = ({ edit = lines => lines, extra } = {}) => async (cwd, version) => {
  await mkdir(join(cwd, 'metadata'));
  await writeFile(join(cwd, 'metadata', `PiSharp-${version}.cdx.json`), '{"bomFormat":"CycloneDX"}');
  const files = [];
  for (const directory of ['packages', 'desktop', 'metadata']) {
    let names = [];
    try { names = await readdir(join(cwd, directory)); } catch (error) { if (error.code !== 'ENOENT') throw error; }
    for (const name of names) files.push([name, join(cwd, directory, name)]);
  }
  const lines = [];
  for (const [name, path] of files.sort(([a], [b]) => a < b ? -1 : 1)) lines.push(`${await digest(path)}  ${name}`);
  await writeFile(join(cwd, 'metadata', 'SHA256SUMS'), edit(lines).join('\n') + '\n');
  if (extra) await writeFile(join(cwd, 'metadata', extra), 'stray');
};

test('the SBOM and SHA256SUMS are attached after the packages and Desktop files', async () => fixture(async options => {
  const fake = fakeGh(options);
  const result = await publishGitHubRelease({ ...options, requireDesktop: true, requireMetadata: true }, fake);
  assert.equal(result.assets, 6);
  assert.deepEqual(fake.writes()[0].slice(-2), [
    join(options.cwd, 'metadata', 'PiSharp-1.5.0.1.cdx.json'), join(options.cwd, 'metadata', 'SHA256SUMS'),
  ]);
}, { desktop: desktopFiles, metadata: releaseMetadata() }));

test('a draft gets the SBOM and SHA256SUMS too', async () => fixture(async options => {
  const fake = fakeGh(options, { release: { id: 23, tag_name: options.tag, draft: true } });
  await publishGitHubRelease({ ...options, requireDesktop: true, requireMetadata: true }, fake);
  assert.deepEqual(fake.writes()[0].slice(-2), [
    join(options.cwd, 'metadata', 'PiSharp-1.5.0.1.cdx.json'), join(options.cwd, 'metadata', 'SHA256SUMS'),
  ]);
}, { desktop: desktopFiles, metadata: releaseMetadata() }));

test('required release metadata that is missing stops publication before any GitHub call', async () => fixture(async options => {
  const fake = fakeGh(options);
  await assert.rejects(publishGitHubRelease({ ...options, requireDesktop: true, requireMetadata: true }, fake), /SBOM and SHA256SUMS are required/);
  assert.equal(fake.commands.length, 0);
}, { desktop: desktopFiles }));

test('SHA256SUMS that does not match the assets exactly refuses publication before any GitHub call', async () => {
  const wrong = 'f'.repeat(64);
  for (const [metadata, message] of [
    [releaseMetadata({ edit: lines => lines.map(line => line.endsWith('PiSharp.AI.1.5.0.1.nupkg') ? `${wrong}  PiSharp.AI.1.5.0.1.nupkg` : line) }), /does not match PiSharp\.AI/],
    [releaseMetadata({ edit: lines => lines.filter(line => !line.endsWith('-setup.exe')) }), /does not list PiSharp\.Desktop-win-x64-1\.5\.0\.1-setup\.exe/],
    [releaseMetadata({ edit: lines => [...lines, `${wrong}  PiSharp.Extra.1.5.0.1.nupkg`] }), /lists PiSharp\.Extra\.1\.5\.0\.1\.nupkg, which is not a release asset/],
    [releaseMetadata({ edit: lines => [...lines, lines[0]] }), /twice/],
    [releaseMetadata({ edit: lines => [...lines, 'not a checksum line'] }), /malformed/],
    [releaseMetadata({ edit: lines => lines.map(line => line.replace('  ', '  ../')) }), /malformed/],
    [releaseMetadata({ edit: lines => lines.filter(line => !line.endsWith('.cdx.json')) }), /does not list PiSharp-1\.5\.0\.1\.cdx\.json/],
    [releaseMetadata({ extra: 'notes.txt' }), /Unexpected file in the release metadata directory: notes\.txt/],
    [releaseMetadata({ extra: 'PiSharp-1.5.0.cdx.json' }), /Unexpected file in the release metadata directory/],
  ]) await fixture(async options => {
    const fake = fakeGh(options);
    await assert.rejects(publishGitHubRelease({ ...options, requireDesktop: true, requireMetadata: true }, fake), message);
    assert.equal(fake.commands.length, 0);
  }, { desktop: desktopFiles, metadata });
});

test('an empty SBOM or SHA256SUMS is refused', async () => {
  for (const name of ['PiSharp-1.5.0.1.cdx.json', 'SHA256SUMS']) {
    await fixture(async options => {
      const fake = fakeGh(options);
      await assert.rejects(publishGitHubRelease({ ...options, requireMetadata: true }, fake), /nonempty regular files/);
      assert.equal(fake.commands.length, 0);
    }, { metadata: async (cwd, version) => { await releaseMetadata()(cwd, version); await writeFile(join(cwd, 'metadata', name), ''); } });
  }
});

test('without a metadata directory an optional run attaches no metadata', async () => {
  const cwd = await mkdtemp(join(tmpdir(), 'pisharp metadata '));
  try { assert.deepEqual(await metadataAssets(join(cwd, 'missing'), '1.5.0.1', []), []); }
  finally { await rm(cwd, { recursive: true, force: true }); }
});
