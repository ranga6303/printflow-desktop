# Contributing

Branch from main using a focused name such as feat/queue-profiles.
Keep related changes and regression tests together. Check the staged diff
and exclude real orders, PDF outputs, credentials, drivers and machine settings.

```powershell
git config commit.template .gitmessage
git config core.hooksPath .githooks
dotnet restore
dotnet build --no-restore --configuration Release
dotnet test --no-build --configuration Release
git diff --cached --check
```

Use Git for Windows. The commit-msg hook and Windows CI share one validator.
CI checks the PR title and body on pull requests and the head commit on pushes.
Use squash merges with a compliant title and body. Reviewers verify that the
summary is imperative. The hook enforces syntax and lowercase spelling.

Use `type(scope): short imperative summary` with no trailing period and at
most 72 characters. Choose feat, fix, refactor, test, docs, ci, chore, style
or perf. Valid scopes are domain, caps, devmode, spooler, pdf, pricing,
profile, api, ui, tests, ci, docs and deps.

```text
fix(pricing): round duplex sheets before multiplying copies
```

Breaking changes require both a bang and a footer.

```text
feat(api)!: require stable file keys

BREAKING CHANGE: clients must supply an immutable file key per upload.
```

Push builds publish framework-dependent win-x64 artifacts. Run the hardware
checklist before distributing any release to a shop.
