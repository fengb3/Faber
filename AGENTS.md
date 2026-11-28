# Repository Guidelines

## Project Structure

Faber registers Bambu printers and reads LAN status. In `src/Faber.Cli/`, `Program.cs` starts SuperCli and `PrinterCommands.cs` defines commands. Use `Registry/` for registration, `Credentials/` for access codes, and `Lan/` for MQTT and report parsing. The embedded CA bundle is `Lan/printer.cer`.

Tests live in `tests/Faber.Tests/`. See `README.md` for supported commands and `docs/printer-routes.md` for proposals.

## Build, Test, and Run

Run from the repository root with .NET 10.

- `dotnet build Faber.slnx` builds the CLI and test project.
- `dotnet test tests/Faber.Tests` runs the xUnit suite.
- `dotnet run --project src/Faber.Cli -- printer --help` lists printer commands offline.
- `dotnet pack src/Faber.Cli -c Release -o artifacts/packages` creates the installable .NET tool package.

## Coding Style and Naming

Use four-space indentation, file-scoped namespaces, and new-line braces. Use PascalCase for types and methods, camelCase for parameters and locals. Write CLI help and errors in Chinese. Preserve option spellings such as `--printerName`.

## Testing Guidelines

Group tests in `<Component>Tests.cs`. Name methods for expected behavior, such as `UnknownRemoveOptionLeavesTheRegistrationIntact`. Use `[Theory]` with `[InlineData]` for input variations. There is no numeric coverage threshold.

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
