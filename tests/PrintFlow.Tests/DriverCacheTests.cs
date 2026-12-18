using System.Collections.Concurrent;
using PrintFlow.Desktop;
using Xunit;

namespace PrintFlow.Tests;

public sealed class DriverCacheTests
{
    private sealed class Devices : IPrinter, IQueueProfileStore, IDevModeService, ISpoolerMonitor
    {
        public int Enumerations;
        public ConcurrentDictionary<string, int> Reads { get; } = new();
        public bool Saved;
        public bool FailB;
        public ManualResetEventSlim? HoldA;
        public string[] List()
        {
            Interlocked.Increment(ref Enumerations);
            return ["A", "B"];
        }
        public QueueDetails Inspect(string name)
        {
            Reads.AddOrUpdate(name, 1, (_, count) => count + 1);
            if (name == "A") HoldA?.Wait(TimeSpan.FromSeconds(10));
            if (name == "B" && FailB) throw new IOException("Disconnected");
            using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "global.xml"));
            return new(name, new PrintCapabilitiesXmlParser().Parse(stream), new());
        }
        public void Submit(PrintJobRecord job, QueueDetails snapshot, Action validated) => throw new NotSupportedException();
        public QueueProfile Load(string queue) => new(queue, new());
        public void Save(QueueProfile profile) => throw new NotSupportedException();
        public PreferenceResult Show(string printer, nint owner) => new(Saved, Saved ? "Saved" : "Cancelled", null);
        public event Action<QueueSnapshot>? Alert { add { } remove { } }
        public Task WatchAsync(string queue, int first, int perPage, Action<QueueSnapshot> publish, CancellationToken token) =>
            Task.CompletedTask;
        public Workspace Open() => new(this, this, this, this, new PrintCapabilitiesXmlParser(), new PdfProcessor(),
            null, () => 0, _ => true) { Sound = false };
    }

    [Fact]
    public async Task ChangesUseCachedXmlAndOnlyConfirmedSettingsRefreshOneQueue()
    {
        var devices = new Devices();
        using var vm = devices.Open();
        await vm.LoadDriversCommand.ExecuteAsync(null);
        var initial = vm.ActiveQueues();
        Assert.Equal(2, initial.Length);
        Assert.Contains("MediaSizeWidth", initial[0].Capabilities.Xml);
        var file = new OrderItem("f", "notes.pdf", new(ColorMode.Bw, false, 1, "A4", "ALL", 1, Orientation.Auto),
            [1], 1, Orientation.Portrait, 2);
        vm.Receive(new("1", "#001", [file, file with { FileKey = "second" }]));
        vm.Receive(new("2", "#002", [file with { FileKey = "third" }]));
        foreach (var name in new[] { "A", "B", "A" })
        {
            vm.Printer = name;
            foreach (var order in vm.Orders)
            {
                vm.Order = order;
                foreach (var item in order.Items)
                {
                    vm.Item = item;
                    var color = vm.Fields.Single(f => f.Label == "Color");
                    color.Selection = color.Choices.Last();
                    Assert.True(vm.CanPrint, vm.Summary);
                }
            }
            vm.DiagnoseCommand.Execute("live");
            Assert.Same(initial[1], vm.ActiveQueues()[1]);
        }
        await vm.SettingsCommand.ExecuteAsync(null);
        Assert.Equal((1, 1, 1), (devices.Enumerations, devices.Reads["A"], devices.Reads["B"]));
        devices.Saved = true;
        await vm.SettingsCommand.ExecuteAsync(null);
        Assert.Equal((1, 2, 1), (devices.Enumerations, devices.Reads["A"], devices.Reads["B"]));
        Assert.NotSame(initial[0], vm.ActiveQueues()[0]);
        Assert.Same(initial[1], vm.ActiveQueues()[1]);
        await vm.LoadDriversCommand.ExecuteAsync(null);
        Assert.Equal((2, 3, 2), (devices.Enumerations, devices.Reads["A"], devices.Reads["B"]));
    }

    [Fact]
    public async Task PartialResultsAreAvailableAndDuplicateLoadsAreIgnored()
    {
        using var release = new ManualResetEventSlim();
        var devices = new Devices { HoldA = release };
        using var vm = devices.Open();
        var progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.DriverLabel) && vm.DriverLabel.Contains("1 / 2")) progress.TrySetResult();
        };
        var loading = vm.LoadDriversCommand.ExecuteAsync(null);
        try
        {
            await progress.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.LoadingDrivers);
            Assert.False(vm.LoadDriversCommand.CanExecute(null));
            Assert.False(vm.SettingsCommand.CanExecute(null));
            Assert.Equal("B", Assert.Single(vm.ActiveQueues()).Name);
            await vm.LoadDriversCommand.ExecuteAsync(null);
            Assert.Equal(1, devices.Enumerations);
        }
        finally { release.Set(); await loading; }
        Assert.False(vm.LoadingDrivers);
        Assert.Equal("Load drivers", vm.DriverLabel);
        Assert.True(vm.LoadDriversCommand.CanExecute(null));
        Assert.Equal(2, vm.ActiveQueues().Length);
        devices.FailB = true;
        await vm.LoadDriversCommand.ExecuteAsync(null);
        Assert.Equal("A", Assert.Single(vm.ActiveQueues()).Name);
        Assert.Contains("Disconnected", vm.Diagnostic);
        Assert.True(vm.LoadDriversCommand.CanExecute(null));
    }
}
