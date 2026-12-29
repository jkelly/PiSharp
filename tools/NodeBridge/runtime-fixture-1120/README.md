# Published Pi 1.12.0 extension runtime fixture

This directory holds the committed manifest and lockfile for the exact Pi `1.12.0` npm package set used by `ExtensionParity` ABI tests. The fixture folder itself is test-only and never bypasses production cache admission.

`package-lock.json` is also the production lockfile: `PiSharp.Cli` embeds it, and on first use of a TypeScript extension `PiNodeRuntime` installs it with `npm ci --ignore-scripts` and checks the installed tree against it (security review 2026-12-17, M11). `package.json` must stay equal to `PiNodeRuntime.PackageJson()`; `gap.runtime-committed-fixture-matches-production-manifest` checks both. For a new Pi version, add a fixture folder and point the `EmbeddedResource` in `src/PiSharp.Cli/PiSharp.Cli.csproj` at its lockfile.

Install locally with:

```pwsh
New-Item -ItemType Directory -Path artifacts/node-runtime-1120 -Force | Out-Null
Copy-Item tools/NodeBridge/runtime-fixture-1120/package*.json artifacts/node-runtime-1120/
npm ci --prefix artifacts/node-runtime-1120 --ignore-scripts --no-audit --no-fund
node tools/NodeBridge/installed-runtime-abi.mjs artifacts/node-runtime-1120/node_modules
```

`ExtensionParity` uses `PISHARP_TEST_PI1120_NODE_MODULES` or the default `artifacts/node-runtime-1120/node_modules`. The test harness compares the manifest, dependency lock and installed package versions before admitting the fixture. CI runs the standalone ABI check before .NET suites, so an absent or wrong runtime fails instead of silently skipping the required ABI check.
