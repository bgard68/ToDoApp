# GitHub Actions workflows on the `dapper` branch

> **← Back to the main [README](../README.md).**

**This branch does not deploy.** The live API runs `main` (EF Core), and `dapper` is kept as a working
comparison. Its API workflow builds, tests, audits and publishes an artifact, and has no deploy job.

## What runs on a pull request into `dapper`

| Workflow | File | What it does | Required to merge |
|----------|------|--------------|-------------------|
| **Build and Test (dapper)** | `api-ci-cd.yml` | Locked restore, build, unit and integration tests, vulnerable-package audit, publish check | ✅ `Build & Test` |
| **CodeQL** | `codeql.yml` | Static analysis of the C# code | ✅ `Analyze C#` |
| **Secret scan** | `secret-scan.yml` | gitleaks over the history | ✅ `gitleaks` |
| **Script syntax** | `scripts-lint.yml` | Parses every `.sh` and `.ps1` file | no |

CodeQL, and the script check when a matching file changed, also run on a push to `dapper`. The secret
scan runs on every push. `api-ci-cd.yml` runs on pull requests or by hand
(**Actions → Build and Test (dapper) → Run workflow**).

## Workflow files that do nothing here

GitHub runs scheduled workflows only from the default branch, so these copies have no effect on `dapper`:

- `keep-warm.yml`
- `cleanup-runs.yml`

`dependabot-auto-merge.yml` acts only on Dependabot pull requests, and Dependabot no longer tracks this
branch. Package and action updates are made by hand.

The frontend's workflows live on the `frontend` branch.

## Why there is no deploy job

Earlier versions of this page described deploying either branch to the same App Service on demand. That
route was removed: this branch has never been deployed, and a manual run could have put it live by
accident. The reasoning is recorded at the end of `api-ci-cd.yml` and under finding M1 in
[security-remediation.md](development/security-remediation.md).

`main` has since moved to PostgreSQL in production, which this branch does not support. Its providers are
SQLite and SQL Server / Azure SQL.
