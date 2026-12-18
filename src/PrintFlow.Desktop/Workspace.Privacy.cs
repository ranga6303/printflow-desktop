using CommunityToolkit.Mvvm.Input;
using PrintFlow.Infrastructure.Storage;

namespace PrintFlow.Desktop;

public sealed partial class Workspace
{
    private void RefreshForms() => Guard(() => SavedForms = forms.List().Where(f =>
        f.Title.Contains(FormSearch, StringComparison.OrdinalIgnoreCase) ||
        f.SourceFileName.Contains(FormSearch, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Title).ToArray());

    private static readonly StudentRequest FormDefaults = new(ColorMode.Bw, false, 1, "A4", "ALL", 1, Orientation.Auto);

    [RelayCommand]
    private async Task AddForm()
    {
        try
        {
            if (SelectFormPdf?.Invoke() is not { } path) return;
            if (!string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Choose a file with a .pdf extension.");
            var file = await Task.Run(() =>
            {
                var data = File.ReadAllBytes(path);
                if (!data.AsSpan().StartsWith("%PDF-"u8))
                    throw new InvalidDataException("Invalid PDF. Missing %PDF- header.");
                return pdf.Load(Path.GetFileName(path), [.. data], FormDefaults);
            });
            if (Prompt?.Invoke("Add form · enter a title", Path.GetFileNameWithoutExtension(path)) is not { } title) return;
            var saved = await Task.Run(() => forms.Save(file, title));
            if (FormSearch.Length == 0) RefreshForms();
            else FormSearch = "";
            Status = $"Added {saved.Title} to Forms.";
        }
        catch (Exception e) { Status = $"Could not add form · {e.Message}"; }
    }

    public void FormAction(ImportantForm form, string action) => Guard(() =>
    {
        if (action == "Print")
        {
            var copy = pdf.Load(form.Title + ".pdf", forms.Read(form.Id), FormDefaults);
            AddLocal([copy with { Source = "FORM", FormTitle = form.Title }]);
            Status = "Form copied to a new draft. Review settings before printing.";
        }
        if (action == "Rename" && Prompt?.Invoke("Rename form", form.Title) is { } title) forms.Rename(form, title);
        if (action == "Remove" && confirm($"Permanently remove {form.Title} from Forms?")) forms.Remove(form.Id);
        RefreshForms();
    });

    public void Pin(OrderItem file) => Guard(() =>
    {
        if (file.IsForm) return;
        if (file.Locked) throw new InvalidOperationException("Only unlocked blank forms can be saved.");
        if (!confirm("Save a separate copy permanently? Only save blank forms without customer information.")) return;
        if (Prompt?.Invoke("Save to Forms", Path.GetFileNameWithoutExtension(file.FileName)) is not { } title) return;
        forms.Save(file, title);
        RefreshForms();
        Status = "Saved to Forms.";
    });

    private void ForgetOrder(Order o)
    {
        Orders.Remove(o);
        if (Order == o) Order = Orders.FirstOrDefault();
        foreach (var f in o.Items)
        {
            studentItems.Remove(f);
            states.Remove(f);
            edits.Remove(f);
            editOrigins.Remove(f);
            initial.Remove(f);
            verified.Remove(f);
            deliveries.Remove(f);
            recoverySources.Remove(f);
            frozen.Remove(f);
        }
        collected.Remove(o.OrderId);
        UpdateActivity();
    }

    private void Verify(OrderItem file)
    {
        if (frozen.TryGetValue(file, out var active) && !CanRecover(file, active))
            throw new InvalidOperationException("Wait until printing stops before verifying the output.");
        if (!Report(file, "READY")) return;
        if (recoverySources.Remove(file, out var previous)) frozen[file] = previous;
        if (frozen.TryGetValue(file, out var job)) journal.Remove(job.Id);
        verified.Add(file);
        deliveries[file] = Delivery.Verified;
        states[file] = "Output verified";
    }

    private bool HasOutstandingJob(OrderItem file) =>
        recoverySources.ContainsKey(file) || frozen.ContainsKey(file) && !verified.Contains(file);

    private void DeleteOrder(Order order)
    {
        if (order.Items.Any(busy.Contains)) throw new InvalidOperationException("Wait for dispatch to finish.");
        var outstanding = order.Items.Where(HasOutstandingJob).ToArray();
        if (outstanding.Any(file => StillPrinting(frozen.GetValueOrDefault(file) ?? recoverySources[file])))
            throw new InvalidOperationException("Wait until printing stops before deleting this order.");
        var message = outstanding.Length > 0
            ? "This order still has active items in Recovery. Clear them from Recovery and permanently delete this order's PDFs?"
            : $"Permanently delete {order.Label} and all incoming files? Saved forms stay available.";
        if (!confirm(message)) return;
        if (order.Items.Any(studentItems.ContainsKey)) incomingStore.Delete(order.OrderId);
        if (outstanding.Length > 0) journal.RemoveOrder(order.OrderId);
        ForgetOrder(order);
        Status = "Order removed.";
    }

    public void PickupAction(Order o, string action) => Guard(() =>
    {
        if (action == "Delete")
        {
            DeleteOrder(o);
            return;
        }
        Order = o;
        if (action == "Select") return;
        if (action == "Print")
        {
            if (!CanPrint)
                Item = o.Items.FirstOrDefault(f => !verified.Contains(f) && !frozen.ContainsKey(f) && !busy.Contains(f)) ?? Item;
            if (CanPrint) PrintCommand.Execute(null);
            else Status = "Select a draft file and printer, then review the settings.";
            return;
        }
        if (o.Items.Any(busy.Contains)) throw new InvalidOperationException("Wait for dispatch to finish.");
        if (action == "Ready")
        {
            if (o.Items.Any(f => !frozen.ContainsKey(f) && !verified.Contains(f)))
                throw new InvalidOperationException("Print and verify every file first.");
            if (!confirm($"Have you checked all printed pages for {o.Label}?")) return;
            foreach (var file in o.Items.Where(f => !verified.Contains(f))) Verify(file);
        }
        if (action == "Received")
        {
            if (State(o) != "Ready") throw new InvalidOperationException("Verify output and mark Ready before collection.");
            collected.Add(o.OrderId);
        }
        if (action == "Skip")
        {
            if (o.Items.Any(HasOutstandingJob)) throw new InvalidOperationException("Resolve outstanding jobs in Recovery first.");
            if (o.Items.Any(studentItems.ContainsKey)) incomingStore.Skip(o.OrderId);
            ForgetOrder(o);
            Status = "Skipped · scheduled for expiry.";
        }
        Estimate();
        UpdateActivity();
    });

    [RelayCommand]
    private void SaveExpiry() => Guard(() =>
    {
        if (ExpiryHours is < 1 or > 8760) throw new ArgumentException("Choose between 1 and 8760 hours.");
        CounterStore.Write(PrivacyPath, ExpiryHours);
        retention = ExpiryHours;
        Status = "Expiry updated.";
    });

    private int retention = 24;
    private bool cleaning;
    [RelayCommand]
    private Task Wipe() => Cleanup(true);
    private async Task Cleanup(bool now)
    {
        if (cleaning || now && !confirm("Permanently delete completed and skipped incoming orders? Saved forms stay available.")) return;
        cleaning = true;
        try
        {
            var protect = Orders.Where(o => o.Items.Any(f => busy.Contains(f) || HasOutstandingJob(f)))
                .Select(o => o.OrderId).ToHashSet();
            var cutoff = DateTimeOffset.UtcNow.AddHours(now ? 0 : -retention);
            var ids = await Task.Run(() => incomingStore.Wipe(cutoff, protect));
            foreach (var order in Orders.Where(x => ids.Contains(x.OrderId)).ToArray()) ForgetOrder(order);
            if (now || ids.Count > 0) Status = $"Removed {ids.Count} orders.";
        }
        catch (Exception e) { Status = $"Cleanup failed · {e.Message}"; }
        finally { cleaning = false; }
    }
}
