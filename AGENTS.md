# Repository Guidelines

## Project Structure

Faber registers printers and reads status through Native AOT driver plugins. In `src/Faber.Cli/`, `Program.cs` starts SuperCli, `DriverCatalog.cs` discovers bundled and user plugins, `PrinterDrivers.cs` resolves keyed drivers, and `PrinterCommands.cs` defines the generic commands. Use `Registry/` for registration and `Credentials/` for credential storage. `src/Faber.Sdk/` defines the driver contracts and component model. `src/Faber.Drivers.Bambu/` implements Bambu LAN via MQTT and embeds `printer.cer`. `src/Faber.Drivers.Moonraker/` reads Klipper status through the Moonraker HTTP API. Both are published as plugins and own their brand commands.

See `README.md` for usage and `docs/printer-routes.md` for proposals.

## Build, Test, and Run

From the root, use .NET 10.

- `dotnet build Faber.slnx` builds the solution.
- `dotnet test tests/Faber.Tests` runs xUnit tests.
- `python -B -m unittest discover -s tests/release -v` tests release eligibility and hooks (Python 3, Git, PowerShell 7.4+).
- `dotnet run --project src/Faber.Cli -- printer --help` shows printer commands.
- `python -B scripts/publish_bundle.py --rid win-x64 --verify` builds and checks the native CLI bundle and the platform-specific .NET tool packages. Use the matching RID on Linux and macOS.

## Coding Style and Naming

Use four spaces, file-scoped namespaces, and new-line braces. Use PascalCase for types and methods, camelCase for parameters and locals. Write CLI help and errors in Chinese. Preserve options such as `--printerName`.

## Testing Guidelines

Group xUnit tests in `<Component>Tests.cs`. Name tests for expected behavior. Use `[Theory]` and `[InlineData]` for input variations. No coverage threshold is configured.

Point `FABER_HOME` at a temporary directory in CLI tests. Use fake access codes and the loopback broker in `BrokerPrinter.cs` for LAN tests.

## Commits and Pull Requests

Use one Gitmoji and a short imperative subject, such as `🐛 Handle empty printer reports`. Use ✨ for features, 📝 for documentation, and 💥 for breaking changes. [Gitmoji reference](https://gitmoji.dev/)

Describe behavior changes, report tests, and link related issues in PRs. Include a redacted example for CLI output changes.

The current plan lacks branch protection for this private repository.

- [ ] If Faber becomes public, activate a branch ruleset for `main`. Enable **Require a pull request before merging** and leave the bypass list empty. [GitHub ruleset setup](https://docs.github.com/en/repositories/configuring-branches-and-merges-in-your-repository/managing-rulesets/creating-rulesets-for-a-repository)

## Versioning

With Python 3 installed, run `git config --local core.hooksPath .githooks` once per clone. The hooks reject CLI version changes when committing on `main` or pushing directly to `main` from any branch.

1. Set the release branch’s target `<Version>` in `src/Faber.Cli/Faber.Cli.csproj`. Use a patch for fixes, a minor for features, and a major for breaking changes (minor during `0.x`).
2. Keep the target fixed through review and acceptance. Update the `README.md` install example in the same PR.
3. After a PR merges, **Release eligibility** compares the CLI versions immediately before and after the merge. It reports eligibility only for an increase. Publishing is a separate step.
