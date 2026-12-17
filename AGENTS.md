# PrintFlow desktop

Read README.md and docs/architecture.md before changes. Preserve unrelated
edits and keep work inside this repository. Build in a Windows 11 x64 user
session. No printing or UI in Session 0.

## Boundaries

Domain contains immutable records and ports without Windows references.
Application implements precedence, validation, pricing, freeze and recovery.
Keep P/Invoke, print tickets, PDF processing, JSON storage and HTTP in
Infrastructure. Desktop owns WPF, MVVM, operator confirmation and composition.

## Invariants

- Select an installed queue explicitly. Never install, ship or change vendor
  drivers, global defaults, queue retention or spooler service state.
- Only an accepted native preferences dialog may write level 9. Read actual
  settings back. Never store a binary DEVMODE in a profile.
- Preserve native option identifiers, dimensions and constraints. Keep both
  Legal sizes distinct. Never downgrade duplex or color silently.
- Preserve StudentRequest, sparse OperatorOverrides and EffectiveConfig.
  Apply each transformation once, starting from original PDF bytes.
- Confirm the INR delta and freeze config, price, queue and processed PDF.
  Never retry automatically on timeout, failure or reconnect. A vanished
  job cannot establish physical completion. Use operator-led recovery.
- Keep production hardware marked NOT_VALIDATED pending documented checks.

## Verification

```powershell
dotnet restore
dotnet build
dotnet test
git diff --check
```

See docs/driver-testing.md for read-only diagnostics. Do not send test
output to physical devices or change user preferences without approval.

## Commit conventions

Create focused local commits for verified changes. Use lowercase
`type(scope): imperative summary`, at most 72 characters, no trailing period.
Breaking changes require ! and a BREAKING CHANGE: footer. Follow the type
and scope allowlists in docs/contributing.md and .githooks/commit-msg.
Check staged files and report tests, known gaps and commit IDs. Do not push
unless requested.
