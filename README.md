# Copilot SDK `--plugin-dir` / `--config-dir` Isolation Tests

Integration tests that verify whether the [GitHub Copilot SDK](https://www.nuget.org/packages/GitHub.Copilot.SDK) properly observes `--plugin-dir` and `--config-dir` CLI flags when the SDK launches the Copilot CLI in ACP (server) mode.

## Background

The Copilot CLI supports `--plugin-dir` and `--config-dir` flags to isolate where plugins are loaded from and where session/config state is stored. When the CLI is used interactively, both flags are honored. However, when the SDK starts the CLI as an ACP server process, **`--plugin-dir` is silently ignored** (as of SDK `0.1.33-preview.1` / CLI `1.0.4`).

## Tests

| Test | What it verifies | Expected |
|------|-----------------|----------|
| `ConfigDir_IsObserved_WhenPassedViaCliArgs` | `--config-dir` via `CopilotClientOptions.CliArgs` | ✅ PASS |
| `PluginDir_IsObserved_WhenPassedViaCliArgs` | `--plugin-dir` via `CopilotClientOptions.CliArgs` | ❌ FAIL — flag ignored in ACP mode |
| `BothFlags_AreObserved_WhenPassedTogether` | Both flags simultaneously | ❌ FAIL — plugin-dir part fails |
| `SessionConfigDir_IsObserved_AsBaseline` | `SessionConfig.ConfigDir` (session-level, control) | ✅ PASS |
| `SessionSkillDirectories_IsObserved_AsBaseline` | `SessionConfig.SkillDirectories` (session-level, control) | ✅ PASS |

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (or later)
- A GitHub token with Copilot access — either:
  - `GITHUB_TOKEN` environment variable, **or**
  - [GitHub CLI](https://cli.github.com/) logged in (`gh auth login`)

## Running

```bash
# Build
dotnet build

# Run all tests
dotnet exec bin/Debug/net10.0/CopilotSdkIsolation.dll

# Run a single test
dotnet exec bin/Debug/net10.0/CopilotSdkIsolation.dll -method "*.PluginDir_IsObserved_WhenPassedViaCliArgs"

# Enable verbose CLI logging
COPILOT_SDK_ISOLATION_DEBUG=1 dotnet exec bin/Debug/net10.0/CopilotSdkIsolation.dll
```

Tests skip automatically when no GitHub token is available.

## SDK Version

Tested against `GitHub.Copilot.SDK 0.1.33-preview.1` (bundles Copilot CLI `1.0.4`).
