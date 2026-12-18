using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PrintFlow.Desktop;

public sealed partial class Workspace
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(LoadDriversCommand))]
    [NotifyCanExecuteChangedFor(nameof(SettingsCommand))]
    private bool loadingDrivers;

    [ObservableProperty] private string driverLabel = "Load drivers";
    private bool CanLoadDrivers => !LoadingDrivers;
    public QueueDetails[] ActiveQueues() => drivers.ActiveQueues();

    [RelayCommand(CanExecute = nameof(CanLoadDrivers))]
    private Task LoadDrivers() => ReloadDrivers(null);

    private async Task ReloadDrivers(string? only)
    {
        if (LoadingDrivers) return;
        LoadingDrivers = true;
        DriverLabel = "Loading drivers…";
        var token = lifetime.Token;
        int total = 0, done = 0;
        var failures = new List<string>();
        var drift = false;
        try
        {
            await drivers.ReloadAsync(only, names =>
            {
                total = names.Length;
                if (only == null)
                {
                    var previous = Printer;
                    drift = names.Any(q => q.Contains("(Copy ", StringComparison.OrdinalIgnoreCase)) ||
                        previous != null && !names.Contains(previous);
                    if (!Queues.SequenceEqual(names)) Queues = names;
                    Printer = previous != null && names.Contains(previous) ? previous : null;
                    Watch();
                }
                if (only == null || only == Printer) Inspect();
            }, (name, error) =>
            {
                if (error != null) failures.Add($"{name} · {error}");
                DriverLabel = $"Loading drivers… {++done} / {total}";
                if (Printer == name) OnPrinterChanged(name);
            }, token);

            if (failures.Count > 0)
            {
                Diagnostic = string.Join(Environment.NewLine, failures);
                Status = $"{failures.Count} driver(s) unavailable. See Advanced for details.";
            }
            else if (drift) Status = "Printer name changed or a copy appeared. Verify the USB queue before printing.";
            else if (only == null) Status = total == 0 ? "No installed queues found." : $"Loaded {total} printer drivers.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Status = $"Driver loading failed · {ex.Message}"; }
        finally
        {
            DriverLabel = "Load drivers";
            LoadingDrivers = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadDrivers))]
    private async Task Settings()
    {
        if (LoadingDrivers) return;
        var name = Printer;
        if (name == null) { Status = "Select a printer first."; return; }
        try
        {
            var result = preferences.Show(name, owner());
            Diagnostic = result.Message + "\n" + JsonSerializer.Serialize(result.ReadBack, new JsonSerializerOptions
            {
                WriteIndented = true,
                Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
            });
            Status = result.Message;
            if (result.Saved) await ReloadDrivers(name);
        }
        catch (Exception e) { Status = e.Message; }
    }

    private void EndValidation(OrderItem file)
    {
        if (validating.Remove(file) && Item == file) OnPropertyChanged(nameof(PrintLabel));
    }
}
