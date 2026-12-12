import { defineSourceChecks } from './sync-source-checks.mjs';

defineSourceChecks({
  lockPath: 'compatibility/target.v1.9.0.lock.json',
  previousLockPath: 'compatibility/target.v1.8.0.lock.json',
  previousLockSha256: '56d11ca7601cba2aa64c01d6be34725f2a02f074cba6bece385b122548e4aa3d',
  inventoryPath: 'compatibility/sync-1.9.0-files.json',
  inventoryLockPath: 'compatibility/target.v1.5.0.lock.json',
  tag: 'v1.9.0', commit: '1a6ac0bd5f435e21e35f1f9314ac24765664820d', files: 3384, version: '1.9.0',
  preservedRelease: { version: '1.8.0', tagCommit: '42d615bab142c9315040ad6ec107837338dc31e5', lockPath: 'compatibility/target.v1.8.0.lock.json' },
  upstreamEnv: 'PI_UPSTREAM_V1_9_0',
});
