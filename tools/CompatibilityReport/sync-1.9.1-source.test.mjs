import { defineSourceChecks } from './sync-source-checks.mjs';

defineSourceChecks({
  lockPath: 'compatibility/target.lock.json',
  previousLockPath: 'compatibility/target.v1.9.0.lock.json',
  previousLockSha256: 'f07fefbedb2d223f3f1d3882498cff87e610029ebe88d00a44333cb7bc99ce17',
  inventoryPath: 'compatibility/sync-1.9.1-files.json',
  inventoryLockPath: 'compatibility/target.v1.5.0.lock.json',
  tag: 'v1.9.1', commit: '85d8aa1104042064da11f68c1f77cbd931dbb769', files: 923, version: '1.9.1',
  preservedRelease: { version: '1.8.0', tagCommit: '42d615bab142c9315040ad6ec107837338dc31e5', lockPath: 'compatibility/target.v1.8.0.lock.json' },
  upstreamEnv: 'PI_UPSTREAM_V1_9_1',
});
