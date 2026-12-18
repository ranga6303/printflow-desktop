# printflow-desktop

PrintFlow is a .NET 8 WPF shop console for Windows 11 x64. One pickup token
groups multiple PDFs. Each file has its own request, overrides, INR quote and
confirmation. Printing runs in the signed-in user's desktop session.

## Build and run

Install the .NET 8 SDK and Windows Desktop runtime. The shop provisions
Windows print queues and drivers independently. In Windows PowerShell run
the following commands from the folder containing PrintFlow.Desktop.sln.

```powershell
dotnet restore
dotnet build
dotnet test
dotnet run --project src/PrintFlow.Desktop
```

For a framework-dependent deployment use
`dotnet publish src/PrintFlow.Desktop -c Release -o artifacts`.
Keep all output files and third-party license notices together. The PDF
pipeline uses PDFsharp and PDFium. No vendor drivers are included.

## Loading printers

The counter opens first. **Load drivers** shows progress as it reads printer
capabilities and per-user defaults in the background. You can use a queue
as soon as its settings load. Spooler monitoring runs continuously. Optional IPP queries run only for sent jobs.
Use **Load drivers** again after installing printers or changing settings
outside the application. Saving the native **Settings** dialog refreshes
that printer automatically. Check **Advanced** for load failures.

## First order

1. **Open PDFs** creates a local token. Each file starts as A4, black and
   white, single-sided, one copy, all pages.
2. Choose an installed queue. Review the inherited request and override only
   the fields that need changes. Unsupported requests block printing.
3. Review the original and new INR prices. **Confirm and print** asks for
   explicit approval. Yes can produce physical output immediately.
4. Verify actual output before marking a file done. Recovery actions create
   reviewable drafts and require a new confirmation.

Local mode uses the student UI's **example rates** for A4 and both Legal
identifiers. Black and white costs ₹2 per sheet, color simplex ₹10 and
color duplex ₹8. Verify the shop policy before taking paid orders.

## Connect the student UI

Start PrintFlow and check **Student API online** in the status bar. In a
second PowerShell window, from this repository, run the following with
the sibling student UI's npm dependencies installed.

```powershell
Invoke-RestMethod http://localhost:5050/api/shops/local/capabilities
$env:VITE_API_BASE_URL = 'http://localhost:5050/api'
$env:VITE_USE_MOCK = 'false'
$env:VITE_SHOP_ID = 'local'
npm --prefix ../printflow-student-ui run dev
```

Open http://localhost:5173 on the same PC. Student uploads appear in the
operator queue automatically. No Spring Boot process is required. Change
`LocalOrderServer` in `appsettings.json` beside the executable and restart
to change the loopback URL, allowed browser origins, shop name or IDs.
The default IDs `local` and `demo-shop` refer to the same shop.

Original PDFs and order records persist under
`%LocalAppData%\PrintFlow\incoming\<orderId>`. Protect this directory and
check **Advanced → Storage & Privacy** before the first launch with real
orders. Cleanup runs at startup and every ten minutes. Completed and
skipped incoming orders expire after 24 hours by default. **Delete** asks
for confirmation and removes the incoming folder and status lookup. When
an order has unresolved Recovery items, confirming also clears its saved
recovery attempts. Wait for active printing to stop before deleting. Wiping
does not remove saved forms or files opened from the operator's own disk.
Deletion is ordinary filesystem deletion. Windows print spool files,
backups and printer storage have independent retention policies.

## Optional live IPP monitoring

The default `"LivePrinters": {}` in appsettings.json uses only the Windows
spooler. To opt in, map an installed queue name to a trusted physical
printer endpoint and restart the app. For example, replace the empty object
with `"LivePrinters": { "Copy room": "ipps://192.0.2.9/ipp/print" }`.
Prefer IPPS with a trusted certificate. Plain IPP uses unencrypted HTTP.
Use a direct device, never an intermediary print server.

The Windows port must match the IPP URI, its numeric IP address, or
`IP_` followed by that address. **Live IPP** appears only after a matching
device response. Activity shows reported impressions, which can differ
from PDF pages. Automatic completion requires a unique job name matching
the frozen attempt ID, completed state, only the successful completion
reason and a positive impression count. Printers that rewrite job names,
omit history or fail to respond stay on manual verification. For these
and USB queues, check the output and use **Mark Done** in Recovery.
Validate this behavior on each device before relying on it.

## Working at the counter

- **Counter** shows the daily token and optional customer name. Select the
  name to open the order. Print one file at a time, with explicit approval.
  Use **Confirm and print** in the middle panel. Each verified file gets a ✓.
  A partial order stays **Printing** unless a file **Needs attention**.
  The last ✓ makes the order **Ready** automatically. **Received** records
  pickup for this session. **Skip** sets aside an unprinted order for expiry.
- **Recovery** keeps sent and interrupted jobs available until verified.
  A sent job can still be waiting for paper. Inspect physical output before
  marking it done or creating a replacement draft. No job reprints on launch.
- **Forms → + Add Form** imports a blank PDF. Review the suggested title
  and choose **Save**. The library keeps an independent master under
  `%LocalAppData%\PrintFlow\forms`. **Print** opens a **Form · title** draft
  on the counter. Editing or deleting the draft leaves the master intact.
  Locked files cannot be pinned. Use **Remove** to delete a saved master.
- **Advanced** supports queue-specific stock filtering, an explicit 100%
  scaling request and automatic duplex edge inversion. An explicit binding
  overrides automatic edge selection. Confirm calibration on each device.
- Locked uploads require a compatible client. The password is entered at
  the counter for each preview or print. Review the page count and INR quote after unlocking. See
  [the upload format](docs/api-contract.md) for interoperability details.

## Optional remote integration

Set `PRINTFLOW_BASE_URL` to the server origin and `PRINTFLOW_SHOP_ID` to
the shop identifier. Restart and select **Load orders**. See the
[API notes](docs/api-contract.md). Unresolved local and remote attempts
are restored to Recovery from `%LocalAppData%\PrintFlow\recovery`.

Complete the [driver checklist](docs/driver-testing.md) before production
use. See [architecture](docs/architecture.md) and [contributing](docs/contributing.md).

```powershell
git config commit.template .gitmessage
git config core.hooksPath .githooks
```
