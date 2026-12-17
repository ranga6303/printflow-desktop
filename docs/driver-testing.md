# Windows driver acceptance

**Physical printer status — NOT_VALIDATED**

Use a signed-in operator account and non-sensitive fixtures. Record OS build,
queue, driver version, port, operator and date per queue. The shop owns
installation. Repeat for each large and small production machine.

## Read-only checks

- [ ] Inspect both XML fixtures in tests/PrintFlow.Tests/Fixtures. Compare
  dimensions, namespace URIs, color tokens and tray constraints.
- [ ] Inspect the live queue and compare with installed driver settings.
- [ ] Run the optional test against an A4 queue. It reads a queue snapshot
  and validates a ticket without dispatching or changing preferences.

```powershell
$env:PRINTFLOW_TEST_QUEUE = 'Microsoft Print to PDF'
dotnet test --filter FullyQualifiedName~QueueDiagnostics
Remove-Item Env:PRINTFLOW_TEST_QUEUE
```

## Per-user preference round trip

- [ ] Record current preferences. Open Settings, change an option and cancel.
  Reopen and verify the original setting remains.
- [ ] Open Preferences + verify. Change a reversible setting and accept.
  DocumentPropertiesW uses DM_IN_PROMPT. Only IDOK allows SetPrinterW level 9.
  Compare selected values against the parsed settings from a fresh GetPrinterW
  level 9 DEVMODE via PrintTicketConverter. A hash alone cannot verify this.
- [ ] Restart and verify persistence. Check a second user is unaffected.
  Restore the original settings through the same dialog.
- [ ] Never write levels 2 or 8. Level 8 controls global defaults and needs
  elevation. If the dialog is unavailable, the operator can use
  `rundll32 printui.dll,PrintUIEntry /e /n "<Queue>"` and refresh manually.

## Controlled output

- [ ] Use numbered mixed-orientation pages and a color chart. Check margins,
  reverse order, actual size, fit, 1/2/4-up and rotation.
- [ ] Measure both Legal formats separately. Verify tray, paper type, quality,
  edge binding, odd-count duplex copies and collation.
- [ ] Switch to a printer lacking color or duplex. Require an explicit
  correction and review the changed price before confirming.
- [ ] Observe paused, offline, paper-out and stalled jobs. Check alerts and
  confirm that reconnecting never causes an automatic reprint.
- [ ] Compare global defaults, default queue, driver installation and
  KEEPPRINTEDJOBS with the initial snapshot. Record any private driver
  settings not exposed by the standard ticket.
