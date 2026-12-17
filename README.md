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
remove completed orders according to the shop's retention policy. Removing
an order also removes status lookup. On restart only received files return
to the queue. Reconcile interrupted jobs manually before any reprint.

## Optional remote integration

Set `PRINTFLOW_BASE_URL` to the server origin and `PRINTFLOW_SHOP_ID` to
the shop identifier. Restart and select **Load orders**. See the
[API notes](docs/api-contract.md). Remote orders, frozen print attempts
and duplicate-attempt guards are in memory.

Complete the [driver checklist](docs/driver-testing.md) before production
use. See [architecture](docs/architecture.md) and [contributing](docs/contributing.md).

```powershell
git config commit.template .gitmessage
git config core.hooksPath .githooks
```
