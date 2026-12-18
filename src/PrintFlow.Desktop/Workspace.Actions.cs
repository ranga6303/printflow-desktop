using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PrintFlow.Infrastructure.Storage;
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
            AddLocal(items);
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
            Guard(() =>
            {
                var count = Orders.Count;
                foreach (var draft in incomingStore.Pending()) Receive(draft);
                Status = $"Loaded {Orders.Count - count} new local orders.";
            });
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
                    AddOrder(incoming with { TokenId = tokens.Next() }, false);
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
        var next = profile! with { Settings = changes };
        if (!confirm($"Save only changed settings as defaults for {details.Name}?"))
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

    private readonly Dictionary<OrderItem, PrintJobRecord> recoverySources = new();

    private readonly Dictionary<OrderItem, (string Printer, PaperSizeSpec? Paper)> editOrigins = new();

    private void RemapDraft(PaperSizeSpec? previous)
    {
        var target = details!.Capabilities;
        changes = RecoveryService.Remap(changes, previous, target);
        if (Item != null && recoverySources.TryGetValue(Item, out var prior) &&
            prior.Overrides.Binding == null && changes.Binding == prior.Config.Sides)
            changes = changes with { Binding = null };
        if (previous == null || target.ResolvePaper(changes.PaperSize) != null) return;
        var alternative = target.ResolvePaper("A4") ?? target.Papers.FirstOrDefault(p => p.StudentId != null);
        if (alternative != null && confirm($"{previous} is unavailable on {details.Name}.\nUse {alternative} for this draft?"))
            changes = changes with { PaperSize = alternative.Key };
    }

    private void OpenRecoveryDraft(OrderItem file, PrintJobRecord job, OperatorOverrides draft)
    {
        if (details == null || staleDetails || !CanRecover(file, job)) return;
        changes = draft;
        if (details.Name != job.Printer)
        {
            // An automatic edge must use the destination calibration, not the old driver's edge.
            changes = changes with { Binding = job.Overrides.Binding };
            RemapDraft(job.Config.Paper);
        }
        initial[file] = job.Price.NewPrice;
        edits[file] = changes;
        editOrigins.Remove(file);
        populating = true;
        Copies = changes.Copies?.ToString() ?? "";
        Range = changes.PageRange ?? "";
        populating = false;
        frozen.Remove(file);
        recoverySources[file] = job;
        states[file] = Status = "Recovery draft · check for duplicate output before confirming.";
        BuildFields();
        UpdateActivity();
    }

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

    private OrderItem? OpenSource(OrderItem file, out byte[]? plain)
    {
        plain = null;
        if (!file.Locked) return file;
        plain = Unlock?.Invoke(LockedPdf.Read(file.OriginalPdf.AsSpan()));
        if (plain == null) return null;
        return pdf.Load(file.FileName, ImmutableCollectionsMarshal.AsImmutableArray(plain), file.Request)
            with { FileKey = file.FileKey };
    }

    public void Preview(Action<EffectiveConfig, ProcessedPdf> display) => Guard(() =>
    {
        if (Item == null || details == null || profile == null || !CanPrint) return;
        byte[]? plain = null;
        ProcessedPdf? result = null;
        try
        {
            var source = OpenSource(Item, out plain);
            if (source == null) return;
            var config = ConfigPrecedenceResolver.Resolve(details, profile, source, changes);
            result = pdf.Process(source, config);
            display(config, result);
        }
        finally
        {
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
            if (result != null) CryptographicOperations.ZeroMemory(ImmutableCollectionsMarshal.AsArray(result.Bytes)!);
        }
    });

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task Print()
    {
        if (!CanPrint || Item == null || Order == null || details == null || profile == null) return;
        var file = Item;
        var order = Order;
        var queue = details;
        var saved = profile;
        var rules = policy;
        var overrides = changes;
        if (!busy.Add(file)) return;
        Estimate();
        UpdateActivity();
        try
        {
            await dispatch.Run(queue.Name, async () =>
            {
                byte[]? plain = null;
                PrintJobRecord? job = null;
                try
                {
                    if (recoverySources.TryGetValue(file, out var previous) && StillPrinting(previous))
                        throw new InvalidOperationException("The original job is still printing.");
                    var source = OpenSource(file, out plain);
                    if (source == null) return;
                    var config = ConfigPrecedenceResolver.Resolve(queue, saved, source, overrides);
                    var original = initial.TryGetValue(file, out var priorPrice) ? priorPrice :
                        file.QuotedPrice ?? pricing.Original(source, rules).NewPrice;
                    var approved = pricing.Estimate(config, rules, original);
                    if (!confirm($"Print {order.Label} · {file.FileName} on {queue.Name}?\n" +
                        $"{config.Paper.DisplayName} · {Friendly(config.ColorMode)} · {Friendly(config.Sides)} · {config.Orientation}\n" +
                        $"{config.Pages.Length} pages · {config.PagesPerSheet}-up · {config.Copies} copies · {approved.TotalSheets} sheets\n" +
                        $"₹{approved.OldPrice:0.##} → ₹{approved.NewPrice:0.##}\nConfirm the price and print now.")) return;
                    Status = $"Preparing {order.Label}…";
                    job = await Task.Run(() => submission.Confirm(Guid.NewGuid(), queue, saved, source, overrides, rules, approved));
                    var record = job with { Pdf = job.Pdf with { Bytes = [] } };
                    var key = studentItems.TryGetValue(file, out var student) ? student.Key : null;
                    await Task.Run(() => journal.Save(new(order.OrderId, order.TokenId, order.CustomerName, key, file, record)));
                    if (!Report(file, "PROCESSING", job.Price.NewPrice))
                    {
                        journal.Remove(record.Id);
                        throw new IOException("Could not save order status.");
                    }
                    frozen.Add(file, record);
                    if (recoverySources.Remove(file, out var old)) journal.Remove(old.Id);
                    deliveries[file] = Delivery.Sending;
                    Status = $"Sending {order.Label} to {queue.Name}…";
                    await Dispatch(() => submission.Submit(record.Id));
                    deliveries[file] = Delivery.SentToPrinter;
                    states[file] = Status = "Sent to printer · verify the output";
                }
                finally
                {
                    if (plain != null) CryptographicOperations.ZeroMemory(plain);
                    if (job != null)
                    {
                        submission.Forget(job.Id);
                        CryptographicOperations.ZeroMemory(ImmutableCollectionsMarshal.AsArray(job.Pdf.Bytes)!);
                    }
                }
            }, lifetime.Token);
        }
        catch (Exception e)
        {
            if (frozen.ContainsKey(file))
            {
                deliveries[file] = Delivery.NeedsAttention;
                Report(file, "FAILED");
            }
            states[file] = Status = (frozen.ContainsKey(file) ? "Check output · " : "") + e.Message;
        }
        finally { busy.Remove(file); Estimate(); UpdateActivity(); }
    }

    public void Recover(RecoveryCard card, string action, string page, string? target) => Guard(() =>
    {
        if (busy.Contains(card.File) || !deliveries.GetValueOrDefault(card.File).NeedsRecovery()) return;
        var job = frozen.GetValueOrDefault(card.File) ?? recoverySources[card.File];
        if (!CanRecover(card.File, job)) throw new InvalidOperationException("This job is still printing.");
        var plan = RecoveryService.Plan(job, Enum.Parse<RecoveryAction>(action), int.TryParse(page, out int n) ? n : null, target);
        if (plan.Done)
        {
            if (!confirm($"Mark {card.Order.Label} · {card.File.FileName} done after verifying output?")) return;
            Verify(card.File);
        }
        else
        {
            if (!Queues.Contains(plan.Printer)) throw new InvalidOperationException("Printer unavailable. Choose Move to printer.");
            if (!confirm("Create a recovery draft? Check for duplicate output first. Printing requires another confirmation.")) return;
            Order = card.Order;
            Item = card.File;
            selectingRecovery = true;
            try
            {
                if (Printer == plan.Printer) Inspect();
                else Printer = plan.Printer;
            }
            finally { selectingRecovery = false; }
            OpenRecoveryDraft(card.File, job, plan.Changes);
        }
        Estimate();
        UpdateActivity();
    });

    public void Dispose()
    {
        cleanup.Stop();
        monitor.Alert -= Alert;
        lifetime.Cancel();
        watching?.Dispose();
        lifetime.Dispose();
    }
}
