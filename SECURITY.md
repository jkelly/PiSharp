# Security policy

## Report a vulnerability

Please report security problems privately, through GitHub's private vulnerability reporting: on the repository's
[Security tab](https://github.com/jkelly/PiSharp/security), choose **Report a vulnerability**, or go straight to
[the report form](https://github.com/jkelly/PiSharp/security/advisories/new). Don't open a public issue, discussion or pull request
about it.

Say what is affected (package, app or workflow, and version), how to reproduce it, and what an attacker gains. We reply in the advisory
and work out the fix and a disclosure date with you there.

## Supported versions

Only the newest release line gets security fixes. Today that is **1.9.0.x**; the [latest release](https://github.com/jkelly/PiSharp/releases/latest)
is the one to run. A fix ships as a new release on that line, such as 1.9.0.3. Older lines aren't patched, so upgrade to get a fix.
Experimental parts (PiSharp Desktop, `pisharp durable`, the durable and custom agent libraries) are covered the same way.

## Scope

In scope: everything this repository builds and ships, which is the `PiSharp.*` NuGet packages, the `pisharp` CLI tool, PiSharp Desktop and
its host, the Web Agent and the Durable servers, the release workflows and their assets, and the pisharp.ai site. For an agent that runs
tools on your machine, the bugs we most want to hear about are ways around a boundary PiSharp sets: approvals and allow lists, project trust,
workspace and path checks, the local servers' host, origin and token checks, and the protection of stored secrets.

Out of scope:

- Commands, edits and tool calls that a user or an allow rule approved. Running approved work is the product's job.
- Upstream Pi itself. Report those to [earendil-works/pi](https://github.com/earendil-works/pi); tell us too if PiSharp's port is affected.
- Third-party packages, model providers and coding-agent CLIs. Report them to their owners, but tell us if the way PiSharp uses one makes it
  exploitable.
- `tests/`, `benchmarks/`, fixtures and samples, unless something shipped depends on them.

## Check a download

From the release after 1.9.0.2, every GitHub release carries `SHA256SUMS` and a signed build provenance attestation for each asset. Check a
file with `sha256sum -c SHA256SUMS --ignore-missing`, or with `gh attestation verify <file> --repo jkelly/PiSharp`. A package downloaded
from nuget.org has nuget.org's repository signature added, so its hash differs from the GitHub copy; check it with
`dotnet nuget verify --all <file>`. The Desktop zip and installer are not code-signed yet, so Windows SmartScreen may warn.
