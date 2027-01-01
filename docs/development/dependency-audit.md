# Frontend Dependency Audit — Running `npm audit` & Upgrading

_[← Back to the main README](../../README.md)_

How to check the frontend's npm dependencies for known vulnerabilities, read the report, and apply
fixes safely — plus a worked example of the **Vite 8 / Vitest 4 security upgrade** that cleared all
findings. The frontend is the only part of the stack with an npm dependency tree; the .NET side is
audited separately via NuGet lock files.

For the background on *why* `package.json` and `package-lock.json` both belong in git, see
[§5 of the testing guide](testing.md#5-dependencies--packagejson--package-lockjson).

---

## 1. Running the audit

`npm audit` cross-references your installed dependency tree against the GitHub Advisory Database.
Run it from the `frontend/` directory:

```bash
cd frontend
npm audit
```

Useful variants:

```bash
npm audit --json          # machine-readable, full advisory detail (source, CWE, CVSS, ranges)
npm audit --omit=dev      # production dependencies only — the deps that actually ship
npm audit --audit-level=high   # exit non-zero only at/above a severity (handy as a CI gate)
```

> **Dev vs. prod matters.** This app's runtime dependencies are just `react` and `react-dom`;
> everything else (`vite`, `vitest`, the testing-library packages, `jsdom`) is a **dev/build**
> dependency. A vulnerability in the dev toolchain does **not** ship to users — the exposure is on
> developer and CI machines running the dev server or test runner. `npm audit --omit=dev` is the
> fastest way to separate "ships to production" from "local tooling only."

---

## 2. Reading the report

Each finding lists the package, a **severity** (low / moderate / high / critical), whether it's a
**direct** or transitive dependency, the advisory (with CVSS score and a GHSA link), the affected
**version range**, and — critically — the **`fixAvailable`** field, which tells you the version that
resolves it and whether that's a **semver-major** bump:

```jsonc
"fixAvailable": { "name": "vite", "version": "8.1.5", "isSemVerMajor": true }
```

`isSemVerMajor: true` is the important flag: `npm audit fix` **won't** apply major upgrades
automatically (they can contain breaking changes), so those need a deliberate bump plus verification.

---

## 3. Applying fixes

```bash
npm audit fix          # safe, in-range patches only (no major bumps)
npm audit fix --force  # also applies semver-major bumps — can break; verify afterward
```

Prefer **explicit, targeted upgrades** over `--force` when the fix is a major version — you stay in
control of exactly what changes:

```bash
npm install -D <pkg>@<version>
```

**Always verify after any upgrade** — install alone doesn't prove the app still builds or passes:

```bash
npm run build && npm test
```

And commit **both** `package.json` and `package-lock.json` together — CI runs `npm ci`, which fails
if they're out of sync.

---

## 4. Worked example — the Vite 8 / Vitest 4 upgrade (July 2026)

### What the audit found

`npm audit` reported **5 vulnerabilities — 1 critical, 1 high, 3 moderate**, all in the **dev
toolchain** (`vite`/`vitest` and their transitive deps). Production deps (`react`, `react-dom`) were
clean, so nothing was exposed in the deployed Azure Static Web App — the risk was limited to the
local dev server and test runner.

| Severity | Package | Advisory | Notes |
| -------- | ------- | -------- | ----- |
| **Critical** (9.8) | `vitest` | [GHSA-5xrq-8626-4rwp](https://github.com/advisories/GHSA-5xrq-8626-4rwp) — arbitrary file read/execute when the Vitest **UI** server is listening | We run `vitest run` (no UI), so real exposure was low |
| **High** (7.5) | `vite` | [GHSA-fx2h-pf6j-xcff](https://github.com/advisories/GHSA-fx2h-pf6j-xcff) — `server.fs.deny` bypass on Windows alternate paths | Dev server only |
| Moderate | `vite` | launch-editor NTLMv2 hash disclosure (Windows UNC) + path traversal in `.map` handling | Dev server only |
| Moderate | `esbuild` | [GHSA-67mh-4wv8-2f99](https://github.com/advisories/GHSA-67mh-4wv8-2f99) — any website could send requests to the dev server and read responses | Dev server only |
| Moderate | `@vitest/mocker`, `vite-node` | transitive via `vite` | — |

Both fixes were **semver-major** (`vite` → 8, `vitest` → 4), so `npm audit fix` alone wouldn't touch
them.

### The fix

```bash
cd frontend
npm install -D vite@^8 vitest@^4 @vitejs/plugin-react@latest
npm run build && npm test
```

Result:

- `vite` `^5.4.11` → **8.1.5**
- `vitest` `^2.1.8` → **4.1.10**
- `@vitejs/plugin-react` `^4.3.4` → **6.0.4**
- `react` / `react-dom` — unchanged

### Why the fix removed the vulnerabilities rather than just patching them

This was an **architecture shift**, not only a version bump — which is why the install tree actually
*shrank* (218 → 164 packages):

- **Vite 8 replaced esbuild with Rolldown** (a Rust/oxc bundler). `esbuild` is now only an *optional
  peer dependency* and isn't installed, so the esbuild dev-server advisory is eliminated entirely,
  not merely upgraded.
- **Vitest 4 dropped `vite-node`**, removing that transitive vulnerability source from the tree.

After the upgrade: **`npm audit` reports 0 vulnerabilities**, `npm run build` succeeds, and the full
Vitest suite passes.

### One follow-up to watch — Node engine

Vite 8 raises the required Node version to **`^20.19.0 || >=22.12.0`**. CI pins `node-version: '20'`
in [`frontend-ci-cd.yml`](../../.github/workflows/frontend-ci-cd.yml), which `actions/setup-node`
resolves to the latest 20.x (currently ≥ 20.19, so it passes) — but pinning to `'20.19'` or `'22'`
makes that guarantee explicit rather than incidental.

---

## 5. Worked example — the stuck Dependabot queue (August 2026)

Twenty-two Dependabot pull requests were open and red. None of them was individually wrong; they were
blocked by four separate causes, none of which a rebase could fix. It is worth reading as a
troubleshooting order, because the first check would have saved most of the time.

### Check the base branch before any individual PR

> **Historical.** The container build and its scan have since been removed — the Dockerfile was
> never on the deployment path (App Service takes a `dotnet publish` zip), and the base image
> repeatedly lagged upstream CVE fixes, blocking unrelated PRs. The lesson below still applies to
> any required check.

`Build API image & scan` was a required check, and it had gone red on `main` on a scheduled scan. A
required check failing on the base branch blocks **every** open pull request behind it. Nineteen of
the twenty-two were queued behind a failure none of them caused and none could clear.

```bash
gh run list --workflow container-build.yml --branch main --limit 5
```

The cause was **CVE-2026-62901** (HIGH, .NET denial of service) in runtime 10.0.10, inside the
digest-pinned `aspnet:10.0` base image. Microsoft had already published 10.0.11; nothing was
rebuilding to collect it. Digest pinning buys reproducibility and costs automatic patches, so the
pins need refreshing as routine maintenance:

```bash
docker buildx imagetools inspect mcr.microsoft.com/dotnet/sdk:10.0 --format '{{.Manifest.Digest}}'
docker buildx imagetools inspect mcr.microsoft.com/dotnet/aspnet:10.0 --format '{{.Manifest.Digest}}'
```

> **Re-running the workflow does not help.** A re-run replays the original commit — same stale
> digests, same old workflow file. Only a new head commit picks up a fixed base.

### `NU1004` — one bump, several lock files

```
error NU1004: The project references todoapp.application whose dependencies has changed.
The packages lock file is inconsistent with the project dependencies
so restore can't be run in locked mode.
```

Bumping `Microsoft.EntityFrameworkCore` in one project changes **every** `packages.lock.json` that
resolves it transitively — five of them here. Dependabot regenerates only the lock file belonging to
the project it edited, so the pull request is born failing and stays that way. Nothing about the base
branch is wrong, so rebasing changes nothing.

Fix by hand, moving the whole family in one commit:

```bash
dotnet restore TodoApp.sln --force-evaluate   # regenerate every lock file
dotnet restore TodoApp.sln --locked-mode      # prove the CI check now passes
dotnet build TodoApp.sln -c Release && dotnet test TodoApp.sln -c Release
```

### `codeql-action` sub-actions must move together

```
Loaded a configuration file for version '4.37.6', but running version '4.37.4'
```

`init`, `analyze` and `upload-sarif` must run the same version. Dependabot opens one pull request per
sub-action, so each one *creates* that mismatch on its own branch — whichever lands first breaks the
build. They cannot go green separately and have to move in one commit. Verify the tag SHA rather than
trusting the PR title; those said 4.37.6 while 4.37.7 was current.

### The npm side — a real advisory, held open by nothing rebuilding

`deploy.yml` gates the SPA on `npm audit --audit-level=high`, and it had been red since 8 August on:

| Severity | Package | Advisory | Path |
| -------- | ------- | -------- | ---- |
| **High** | `nanoid` 3.3.16 | [GHSA-2v37-7h3g-55p8](https://github.com/advisories/GHSA-2v37-7h3g-55p8) — custom generators can loop indefinitely when size is zero | transitive via `postcss` 8.5.25 |

Patched in **3.3.18**, which `postcss`'s `^3.3.16` range already accepts — so it is a lock-file-only
change with no `package.json` edit. Same shape as the base image: the fix existed, nothing had
rebuilt to collect it.

> **Watch what `npm audit fix` touches.** It made the right `nanoid` change, but the npm in use
> (11.x on node 24) *also* stripped `libc` fields from six optional platform-specific packages —
> metadata selecting between glibc and musl builds of native binaries. Unrelated churn inside a
> security fix is how a platform-resolution bug arrives unnoticed. Check the diff; if it reaches
> beyond the advisory, patch the single entry by hand and verify the integrity hash against
> `registry.npmjs.org`.

### Two Dependabot behaviours worth knowing

- **`@dependabot rebase` can be a silent no-op.** It replies *"already up-to-date with `<branch>`"*
  when its change still applies cleanly — which is **not** the same as containing your base commits.
  Verify rather than believe it, and use `@dependabot recreate` to rebuild from the current base:

  ```bash
  git fetch origin "+refs/pull/<n>/head:refs/remotes/pr/<n>"
  git merge-base --is-ancestor <fix-commit> pr/<n> && echo "has the fix" || echo "does NOT"
  ```

- **Check results belong to a commit, not a branch.** Merging a fix into the base does not turn a
  pull request's stale red X green. Here that mattered: two branches still carried the vulnerable
  `nanoid` 3.3.16 while displaying checks from a week earlier, so merging either would have
  **reverted** the security fix.

### The durable fix

Both structural problems — lock files and the `codeql-action` trio — recur every time those packages
update. `groups` in `dependabot.yml` makes Dependabot open one pull request per group rather than one
per package, so related updates move together by default.

---

## 6. Worked example — an advisory three levels down (October 2026)

The .NET side has its own audit, and this is what it looks like when it fires on something nobody
wrote down anywhere.

### What went red

A pull request that touched no `PackageReference` and no `packages.lock.json` came back with
`Build & Test` failing. Build, unit tests and integration tests had all passed — the failure was the
later **Audit dependencies for known vulnerabilities** step. Branch protection then refuses the
merge (`405 Repository rule violations found`), so the PR is stuck on something it did not cause.

The audit is two independent gates, which is why it fires reliably:

- `NuGetAudit` / `NuGetAuditMode=all` in `Directory.Build.props`, with `NU1901`–`NU1904` promoted to
  errors, so a vulnerable package fails the **restore**;
- an explicit CI step that runs `dotnet list package --vulnerable --include-transitive` and greps
  the output for `Critical|High|Moderate`, so it fails even where restore-time warnings do not
  inherit `TreatWarningsAsErrors`.

### Finding what and where

```bash
dotnet restore TodoApp.sln
dotnet list package --vulnerable --include-transitive
```

`System.Security.Cryptography.Pkcs` 9.0.11, flagged in four projects. Nothing references it. The
chain matters more than the name, and `dotnet nuget why` prints it:

```bash
dotnet nuget why TodoApp.sln System.Security.Cryptography.Pkcs
```

```
Microsoft.EntityFrameworkCore.SqlServer (v10.0.12)
  └── Microsoft.Data.SqlClient (v6.1.6)
      └── System.Security.Cryptography.Pkcs (v9.0.11)
```

Two advisories, both denial of service by quadratic work on attacker-supplied input:
**GHSA-846f-f764-76mx** (High — repeated reparsing of malicious X.509 data in
`SignedCms.CheckSignature`) and **GHSA-2fmv-rv2c-59x7** (Moderate, CVSS 5.9 —
`EnvelopedCms.Decode` over CMS/PKCS#7 attributes, pre-authentication on Windows). Patched in
8.0.2, 9.0.21 and 10.0.13.

### The fix

A **direct** `PackageReference` wins over a transitive one, so pin the patched version in the
project that *roots* the chain — here `TodoApp.Infrastructure`. That one pin then covers `WebApi`
and both test projects through their project references, rather than needing four.

```xml
<PackageReference Include="System.Security.Cryptography.Pkcs" Version="10.0.13" />
```

Pinned on the 10.0.x line to match the `net10.0` target; 9.0.21 is the equivalent fix on 9.0.x.
Leave a comment saying which advisory it answers and when it can go away — this repository already
had the same shape of override for `SQLitePCLRaw.lib.e_sqlite3`, and the comment is what stops a
future cleanup from quietly reintroducing the vulnerability.

Then refresh the lock files, because `Directory.Build.props` sets `RestoreLockedMode` on CI:

```bash
dotnet restore TodoApp.sln --force-evaluate
```

`--force-evaluate` regenerates **every** project's lock file in one pass. Doing it per project is
how you get `NU1004` in CI — see [§5](#nu1004--one-bump-several-lock-files).

> **Watch for a no-op diff.** `--force-evaluate` rewrote six lock files here, but two of them
> differed only by line endings, with no content change. Stage and check `git diff --cached --stat`
> before committing, so the commit carries the four real changes and not two files of CRLF churn.

### Two things worth keeping from it

- **The bump you need is not always the package named in the advisory's dependency chain.**
  `Microsoft.Data.SqlClient` is in this repo's Dependabot `ignore` list, which looked like it would
  force a hand-made major bump. It did not: SqlClient never needed touching. Pinning the vulnerable
  *leaf* directly satisfies its declared `>= 9.0.11` and leaves it at 6.1.6. Check the leaf before
  assuming you have to move its parent.
- **A transitive advisory is almost never "this branch's problem."** The pull request's merge-base
  *was* `origin/main`, and the package arrives through a dependency both share — so `main` was
  equally affected and the same failure would have hit any PR opened that day. Confirm with
  `git merge-base`, fix it on the branch that is already open, and it clears for everything behind
  it. (The matching symptom from the npm side is in
  [§5](#check-the-base-branch-before-any-individual-pr): a required check failing on `main` blocks
  every open PR.)
- **Verify the pin is still load-bearing before anyone removes it.** A later Dependabot PR bumped
  SqlClient to 6.1.7, which reads like the override's expiry condition. Its `.nuspec` still declares
  `System.Security.Cryptography.Pkcs` 9.0.11 (and 8.0.1 on older frameworks — also unpatched), so
  the pin still does real work. `curl` the nuspec and check before deleting a security override:
  ```bash
  curl -sL https://api.nuget.org/v3-flatcontainer/microsoft.data.sqlclient/6.1.7/microsoft.data.sqlclient.nuspec | grep -i pkcs
  ```

## 7. Worked example — advisories the alerts did not show (December 2026)

`npm audit` on the `frontend` branch reported 3 high-severity vulnerabilities in development-only
packages: `ws`, and `parse5` through `jsdom`. GitHub's alerts showed none of them, because those
alerts cover the default branch and the web packages live on `frontend`.

**Fix:** update `ws`, and move `jsdom` to 27.0.1. `jsdom` 31.3.0 was tried and rejected because two
ColorPicker pointer tests fail on it. The fix belongs to the `frontend` branch and was not yet
published there when this was written.

**Prevention:** an empty alerts page says nothing about `frontend`. The deploy workflow there
runs `npm audit`, but only on a push or pull request, so an advisory published in between goes unseen.
Run `npm audit` on that branch regularly as well.

---

_See also: [Testing guide](testing.md) · [CI/CD pipeline testing](../deployment/pipeline.md) ·
[Lessons learned](../lessons.md#security-scanning-codeql-gitleaks--dependabot)._

> **← Back to the main [README](../../README.md).**
