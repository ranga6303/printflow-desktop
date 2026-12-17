using System.Text.Json;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
namespace PrintFlow.Desktop;

public sealed partial class Workspace
{
    [RelayCommand]
    private async Task OpenFiles()
    {
        var dialog = new OpenFileDialog { Filter = "PDF files|*.pdf", Multiselect = true };
        if (dialog.ShowDialog() != true)
            return;
        Ready = false;
        try
        {
            var files = dialog.FileNames;
            var items = await Task.Run(() => files.Select(path => pdf.Load(Path.GetFileName(path),
            [.. File.ReadAllBytes(path)], new(ColorMode.Bw, false, 1, "A4", "ALL", 1, Orientation.Auto))).ToArray());
            var local = new Order(Guid.NewGuid().ToString("N"), "L-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant(), [.. items]);
            Orders.Add(local);
            Order = local;
            Status = "Local order · verify rates before printing.";
        }
        catch (Exception e) { Status = e.Message; }
        finally { Ready = true; }
    }

    [RelayCommand]
    private async Task Sync()
    {
        if (api == null)
        {
            Status = "Set PRINTFLOW_BASE_URL and PRINTFLOW_SHOP_ID to load a shop.";
            return;
        }
        Ready = false;
        try
        {
            var rules = await api.Policy(shop, lifetime.Token);
            var orders = await api.Orders(shop, lifetime.Token);
            if (rules.FirstPageSec <= 0 || rules.PerPageSec <= 0)
                throw new InvalidDataException("Invalid heartbeat intervals.");
            shopPolicy = rules;
            RefreshRateSource();
            foreach (var incoming in orders)
                if (!Orders.Any(o => o.OrderId == incoming.OrderId))
                    Orders.Add(incoming);
            Order ??= Orders.FirstOrDefault();
            Watch();
            Estimate();
            Status = $"Loaded policy and orders for {shop}.";
        }
        catch (Exception e) { Status = e.Message; }
        finally { Ready = true; }
    }

    [RelayCommand]
    private void SaveProfile() => Guard(() =>
    {
        if (!CanPrint || details == null)
            throw new InvalidOperationException("Select a valid draft first.");
        var next = new QueueProfile(details.Name, changes);
        if (!confirm("Replace the queue profile with these explicit overrides?\n" + JsonSerializer.Serialize(changes)))
            return;
        profiles.Save(next);
        profile = next;
        Estimate();
        Status = "Queue profile saved.";
    });

    [RelayCommand]
    private void Settings() => Guard(() =>
    {
        if (Printer == null)
            throw new InvalidOperationException("Select a printer first.");
        var result = preferences.Show(Printer, owner());
        Inspect();
        Diagnostic = result.Message + "\n" + JsonSerializer.Serialize(result.ReadBack, new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
        Status = result.Message;
    });

    [RelayCommand]
    private void Diagnose(string source) => Guard(() =>
    {
        PrinterCapabilities caps;
        if (source == "file")
        {
            var dialog = new OpenFileDialog { Filter = "PrintCapabilities XML|*.xml" };
            if (dialog.ShowDialog() != true)
                return;
            using var input = File.OpenRead(dialog.FileName);
            caps = parser.Parse(input);
        }
        else
        {
            Inspect();
            caps = details?.Capabilities ?? throw new InvalidOperationException("No live capabilities.");
        }
        Diagnostic = string.Join("\n", caps.Papers.Select(x => x.ToString() + "\n" + x.Key)
     .Concat(caps.Options.Select(x => $"{x.Feature}\n{x.Token}   {x.Constraint ?? "available"}")));
    });

    private static Task Dispatch(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception e) { completion.SetException(e); }
        });
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }

    [RelayCommand]
    private async Task Print()
    {
        if (!CanPrint || Item == null || details == null || profile == null || quote == null)
            return;
        var file = Item;
        var queue = details;
        var saved = profile;
        var approved = quote;
        var rules = policy;
        var overrides = changes;
        if (!confirm($"Print {file.FileName} on {queue.Name}?\n{Summary}\n{Price}\n{RateSource}\nConfirm the price and print now."))
            return;
        Ready = false;
        try
        {
            Status = "Preparing the original PDF…";
            var job = await Task.Run(() => submission.Confirm(Guid.NewGuid(), queue, saved, file, overrides, rules, approved));
            // Persist the dispatch decision before Windows can receive any pages.
            if (!Report(file, "PROCESSING", job.Price.NewPrice))
            {
                Status = "Print stopped. Could not save the order status.";
                return;
            }
            frozen.Add(file, job);
            Estimate();
            Status = "Sending to Windows…";
            await Dispatch(() => submission.Submit(job.Id));
            states[file] = Status = "Sent to Windows. Verify output before marking done.";
        }
        catch (Exception e)
        {
            if (frozen.ContainsKey(file)) Report(file, "FAILED");
            states[file] = Status = (frozen.ContainsKey(file) ? "Check the spooler before recovery. " : "Preparation failed. ") + e.Message;
        }
        finally { Ready = true; }
    }

    [RelayCommand]
    private void Recover(string action) => Guard(() =>
    {
        if (Item == null || !CanRecover)
            return;
        var job = frozen[Item];
        var plan = RecoveryService.Plan(job, Enum.Parse<RecoveryAction>(action), int.TryParse(FromPage, out int n) ? n : null, Printer);
        if (plan.Done)
        {
            if (confirm("Mark this file done after verifying the output?"))
            {
                if (!Report(Item, "READY")) return;
                states[Item] = Status = "Done";
                Estimate();
            }
            return;
        }
        if (!confirm("Create a new recovery draft? Check for duplicate output first. Printing requires another confirmation."))
            return;
        var recovery = Item with
        {
            QuotedPrice = job.Price.NewPrice,
            FileKey = Item.FileKey + "-" + Guid.NewGuid().ToString("N")
        };
        edits[recovery] = plan.Changes;
        if (studentItems.TryGetValue(Item, out var source)) studentItems[recovery] = source;
        var next = Order! with
        {
            Items = Order!.Items.Add(recovery)
        };
        Orders[Orders.IndexOf(Order!)] = next;
        Order = next;
        Printer = plan.Printer;
        Item = recovery;
        Status = "Recovery draft · review and confirm before printing.";
    });

    public void Dispose()
    {
        monitor.Alert -= Alert;
        lifetime.Cancel();
        watching?.Dispose();
        lifetime.Dispose();
    }
}
