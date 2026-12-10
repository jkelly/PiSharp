# Published Pi 1.9.0 extension runtime fixture

This directory holds the committed manifest and lockfile for the exact Pi `1.9.0` npm package set used by `ExtensionParity` ABI tests. It is test-only and never bypasses production cache admission.

Install locally with:

```pwsh
New-Item -ItemType Directory -Path artifacts/node-runtime-190 -Force | Out-Null
Copy-Item tools/NodeBridge/runtime-fixture-190/package*.json artifacts/node-runtime-190/
npm ci --prefix artifacts/node-runtime-190 --ignore-scripts --no-audit --no-fund
node tools/NodeBridge/installed-runtime-abi.mjs artifacts/node-runtime-190/node_modules
```

`ExtensionParity` uses `PISHARP_TEST_PI190_NODE_MODULES` or the default `artifacts/node-runtime-190/node_modules`. The test harness compares the manifest, dependency lock and installed package versions before admitting the fixture. CI runs the standalone ABI check before .NET suites, so an absent or wrong runtime fails instead of silently skipping the required ABI check.
