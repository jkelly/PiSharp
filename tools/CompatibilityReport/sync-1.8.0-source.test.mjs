import { defineSourceChecks } from './sync-source-checks.mjs';

defineSourceChecks({
  lockPath: 'compatibility/target.v1.8.0.lock.json',
  previousLockPath: 'compatibility/target.v1.7.0.lock.json',
  previousLockSha256: '87bd3bf742cd1d5637a0da64b97b51e498429f4b2fa8abe849c4a1acfa38440a',
  inventoryPath: 'compatibility/sync-1.8.0-files.json',
  inventoryLockPath: 'compatibility/target.v1.5.0.lock.json',
  tag: 'v1.8.0', commit: '867444aa64f64a5dd69efe74a620530fa5fd37ea', files: 2314, version: '1.8.0',
  preservedRelease: { version: '1.7.0.7', tagCommit: 'a91b3c4fdcaa7adf3b17d15eb7b68d46f463894c', lockPath: 'compatibility/target.v1.7.0.lock.json' },
  upstreamEnv: 'PI_UPSTREAM_V1_8_0',
});
