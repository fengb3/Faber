# Repository Guidelines

## Project Structure

Faber registers printers and reads status through Native AOT driver plugins. In `src/Faber.Cli/`, `Program.cs` starts SuperCli, `DriverCatalog.cs` discovers bundled and user plugins, `PrinterDrivers.cs` resolves keyed drivers, and `PrinterCommands.cs` defines the generic commands. Use `Registry/` for registration and `Credentials/` for credential storage. `src/Faber.Sdk/` defines the driver contracts and component model. `src/Faber.Drivers.Bambu/` implements Bambu LAN via MQTT and embeds `printer.cer`. `src/Faber.Drivers.Moonraker/` reads Klipper status through the Moonraker HTTP API. Both are published as plugins and own their brand commands.

## Documentation and Roadmap

- Keep installation, available commands and migration instructions in [README.md](README.md). Link to the roadmap for planned work. Keep historical design and implementation records in `docs/superpowers/` accurate for the version they describe.
- Use [ROADMAP.md](ROADMAP.md) as the index through the first 1.0 release. Give each series a level-two heading, such as `## 0.1.x`, and each agreed patch a level-three heading under its series, such as `### 0.1.3`. Link each series to its plan and each listed patch to its scope. Leave a series without patch headings until its split is agreed.
- Keep one plan per series in `docs/versions/`. Start the filename with the series and add a short topic when known, as in [0.1.x printer routes](docs/versions/0.1.x-printer-routes.md) and [0.2.x print jobs](docs/versions/0.2.x-print-jobs.md). Use a version-only filename for a reserved series, as in [0.4.x](docs/versions/0.4.x.md) or [1.0](docs/versions/1.0.md). State the series in the document title, identify agreed patches in the text or headings, and link back to the roadmap.
- Maintain detailed scope, proposed command or API examples, and acceptance criteria in the owning series plan. Distinguish planned, implemented and verified behavior. For hardware claims, identify what was observed on the printer, what was checked by replay or simulation, and what still needs verification.
- Keep ideas without an agreed version in [unscheduled.md](docs/versions/unscheduled.md). Once scheduled, move the detail into the owning plan and update the roadmap. If scope moves between releases, update both affected sections or plans and their roadmap entries together.
- When moving or renaming a document, update incoming references and relative links inside the moved file. Check that local links and section anchors resolve, including those in the README, roadmap and historical records.

## Build, Test, and Run

From the root, use the .NET 10 SDK selected by `global.json` (10.0.405 or later in the 10.0 line).

- `dotnet build Faber.slnx` builds the solution.
- `dotnet build Faber.slnx -c Release -warnaserror -p:FaberBuildPlugins=false -p:FaberStrictBuild=true` runs the **Code quality** PR check locally. It builds all solution projects and runs the configured analyzers without publishing the native plugins.
- `dotnet test tests/Faber.Tests` runs xUnit tests.
- `python -B -m unittest discover -s tests/release -v` tests release eligibility and hooks (Python 3, Git, PowerShell 7.4+).
- `dotnet run --project src/Faber.Cli -- printer --help` shows printer commands.
- `python -B scripts/publish_bundle.py --rid win-x64 --verify` builds and checks the native CLI bundle and the platform-specific .NET tool packages. Use the matching RID on Linux and macOS.

The **Driver bundles** workflow runs the native checks on all three platforms by manual dispatch. Both .NET workflows set `FaberStrictBuild=true` so build warnings, including trimming and AOT diagnostics during a native publish, fail the job.

## Coding Style and Naming

Use four spaces, file-scoped namespaces, and new-line braces. Use PascalCase for types and methods, camelCase for parameters and locals. Write CLI help and errors in Chinese. Preserve options such as `--printerName`.

`Directory.Build.props` enables the .NET SDK, SonarAnalyzer.CSharp, Meziantou.Analyzer and StyleCop.Analyzers for every C# project. Configure rule ownership and severity in `.editorconfig`. When a rule conflicts with a required protocol or error contract, document the exception at the narrowest applicable scope.

## Testing Guidelines

Group xUnit tests in `<Component>Tests.cs`. Name tests for expected behavior. Use `[Theory]` and `[InlineData]` for input variations. No coverage threshold is configured.

Point `FABER_HOME` at a temporary directory in CLI tests. Use fake access codes and the loopback broker in `BrokerPrinter.cs` for LAN tests.

## Commits and Pull Requests

Use one Gitmoji and a short imperative subject, such as `🐛 Handle empty printer reports`. Use ✨ for features, 📝 for documentation, and 💥 for breaking changes. [Gitmoji reference](https://gitmoji.dev/)

Describe behavior changes, report tests, and link related issues in PRs. Include a redacted example for CLI output changes.

Merge changes into `main` through a pull request after **Code quality** passes. The current private repository plan requires contributors to follow this convention until branch protection becomes available.

- [ ] When the repository plan or visibility supports rulesets, activate a ruleset for `main`. Enable **Require a pull request before merging** and **Require status checks to pass**, select the **Code quality** check from GitHub Actions, and leave the bypass list empty. [GitHub ruleset setup](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/creating-rulesets-for-a-repository)

## Versioning

With Python 3 installed, run `git config --local core.hooksPath .githooks` once per clone. The hooks reject CLI version changes when committing on `main` or pushing directly to `main` from any branch.

1. Set the release branch’s target `<Version>` in `src/Faber.Cli/Faber.Cli.csproj`. Use a patch for fixes, a minor for features, and a major for breaking changes (minor during `0.x`).
2. Keep the target fixed through review and acceptance. Update the `README.md` install example in the same PR.
3. After a PR merges, **Release eligibility** compares the CLI versions immediately before and after the merge. It reports eligibility only for an increase. Publishing is a separate step.
