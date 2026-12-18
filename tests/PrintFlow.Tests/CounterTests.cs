using System.Security.Cryptography;
using System.Text.Json;
using PrintFlow.Infrastructure.Api;
using PrintFlow.Infrastructure.Storage;
using Xunit;

namespace PrintFlow.Tests;

public class CounterTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("counter-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static Order Draft() => new("ord_" + Guid.NewGuid().ToString("N"), "#104",
        [new("item", "form.pdf", new(ColorMode.Bw, true, 1, "A4", "ALL", 1, Orientation.Auto),
            [.. "%PDF-sample"u8], 2, Orientation.Portrait, 2)], "Ravi");

    private Desktop.Workspace Counter(Func<string, bool> confirm)
    {
        var parser = new PrintCapabilitiesXmlParser();
        return new(new WindowsPrinter(parser), new NativeDevModeService(), new Win32SpoolerMonitor(),
            new JsonQueueProfileStore(Path.Combine(root, "profiles")), parser, new PdfProcessor(), null,
            () => 0, confirm, storageRoot: root) { Sound = false };
    }

    [Fact]
    public async Task ImportCreatesIndependentLabeledDraftWithoutRepinningOrChangingMaster()
    {
        var path = Path.Combine(root, "Application.PDF");
        using (var doc = new PdfSharp.Pdf.PdfDocument())
        {
            doc.AddPage();
            doc.AddPage();
            doc.Save(path);
        }
        var bytes = File.ReadAllBytes(path);
        using var vm = Counter(_ => true);
        vm.FormSearch = "hidden by this filter";
        vm.SelectFormPdf = () => path;
        string? suggested = null;
        vm.Prompt = (_, initial) => { suggested = initial; return "Admission"; };
        await vm.AddFormCommand.ExecuteAsync(null);
        Assert.Equal("Application", suggested);
        var form = Assert.Single(vm.SavedForms);
        Assert.Equal("Admission", form.Title);
        Assert.Equal("Application.PDF", form.SourceFileName);
        Assert.Equal(2, form.PageCount);
        Assert.Empty(vm.Orders);

        vm.FormAction(form, "Print");
        var order = Assert.Single(vm.Cards).Order;
        var file = Assert.Single(order.Items);
        Assert.Equal("FORM", file.Source);
        Assert.Equal("Admission", file.FormTitle);
        Assert.Equal("Form · Admission", order.FormBadge);
        Assert.Equal("Form defaults", vm.RequestHeading);
        Assert.False(vm.CanPin);
        vm.Pin(file);
        Assert.Single(vm.SavedForms);
        vm.Copies = "3";
        vm.PickupAction(order, "Delete");
        Assert.Empty(vm.Cards);
        var forms = new JsonImportantFormsStore(Path.Combine(root, "forms"));
        Assert.Equal(form, Assert.Single(forms.List()));
        Assert.Equal(bytes, forms.Read(form.Id).ToArray());
        Assert.Equal(bytes, File.ReadAllBytes(path));
        vm.Receive(Draft());
        Assert.Equal("Student request", vm.RequestHeading);
        Assert.True(vm.CanPin);
    }

    [Theory]
    [InlineData("wrong.txt", "%PDF-sample", ".pdf extension")]
    [InlineData("bad.pdf", "not a pdf", "%PDF- header")]
    public async Task InvalidFormIsRejectedBeforeTitlePrompt(string name, string content, string expected)
    {
        using var vm = Counter(_ => false);
        var path = Path.Combine(root, name);
        File.WriteAllText(path, content);
        vm.SelectFormPdf = () => path;
        vm.Prompt = (_, _) => "Unexpected";
        await vm.AddFormCommand.ExecuteAsync(null);
        Assert.Contains(expected, vm.Status);
        Assert.Empty(vm.SavedForms);
        Assert.False(Directory.Exists(Path.Combine(root, "forms")));
    }

    [Fact]
    public void RecoveryDeleteRequiresConsentAndOnlyClearsTheChosenOrder()
    {
        var incoming = new IncomingOrders(Path.Combine(root, "incoming"));
        var forms = new JsonImportantFormsStore(Path.Combine(root, "forms"));
        var journal = new RecoveryJournal(Path.Combine(root, "recovery"));
        var draft = Draft();
        var file = draft.Items.Single();
        draft = draft with { Items = [file, file with { FileKey = "second" }] };
        var saved = forms.Save(file, "Blank");
        incoming.Save(draft);
        var config = ConfigPrecedenceResolver.Resolve(Queue(), new("q", new()), file, new());
        void SaveAttempt(Order order, OrderItem source, string? studentKey)
        {
            var job = new PrintJobRecord(Guid.NewGuid(), source.FileKey, source.Request, new(), config,
                new(2, 1, 1, 2, 2, 2), "q", new([], 2, new(Orientation.Portrait)), DateTimeOffset.UtcNow);
            journal.Save(new(order.OrderId, order.TokenId, null, studentKey, source, job));
        }
        foreach (var item in draft.Items)
        {
            incoming.Update(draft.OrderId, item.FileKey, "FAILED", null);
            SaveAttempt(draft, item, item.FileKey);
        }
        var other = Draft() with { TokenId = "#105" };
        SaveAttempt(other, file with { Source = "FORM", FormTitle = "Blank" }, null);
        var allow = false;
        var messages = new List<string>();
        using var vm = Counter(message => { messages.Add(message); return allow; });
        vm.StartCounter();
        var target = vm.Orders.Single(o => o.OrderId == draft.OrderId);
        var selected = vm.Orders.Single(o => o.OrderId == other.OrderId);
        vm.Order = selected;
        Assert.Equal("Form · Blank", selected.FormBadge);
        Assert.Equal("Form defaults", vm.RequestHeading);
        vm.PickupAction(target, "Delete");
        Assert.Equal("This order still has active items in Recovery. Clear them from Recovery and permanently delete this order's PDFs?",
            Assert.Single(messages));
        Assert.Same(selected, vm.Order);
        Assert.Equal(2, vm.Cards.Length);
        Assert.Equal(3, vm.Recovery.Length);
        Assert.Equal(3, journal.Read().Count());
        var folder = Path.Combine(root, "incoming", draft.OrderId);
        Assert.Equal(2, Directory.GetFiles(folder, "*.pdf").Length);

        allow = true;
        vm.PickupAction(target, "Delete");
        Assert.Equal(2, messages.Count);
        Assert.False(Directory.Exists(folder));
        Assert.Equal(other.OrderId, Assert.Single(journal.Read()).OrderId);
        Assert.Same(selected, Assert.Single(vm.Cards).Order);
        Assert.Same(selected, Assert.Single(vm.Recovery).Order);
        Assert.Equal(saved, Assert.Single(forms.List()));
        Assert.Equal(file.OriginalPdf.ToArray(), forms.Read(saved.Id).ToArray());
    }

    [Fact]
    public void TokenPersistsAndResetsAtMidnight()
    {
        var clock = new Clock();
        Assert.Equal("#001", new DailyTokens(root, clock).Next());
        Assert.Equal("#002", new DailyTokens(root, clock).Next());
        clock.Now = clock.Now.AddDays(1);
        Assert.Equal("#001", new DailyTokens(root, clock).Next());
        Assert.Equal("Ravi · #104", Draft().Label);
        Assert.Equal("#105", (Draft() with { TokenId = "#105", CustomerName = null }).Label);
    }

    [Fact]
    public void WipeProtectsDraftsAndIndependentForms()
    {
        var incoming = new IncomingOrders(Path.Combine(root, "incoming"));
        var forms = new JsonImportantFormsStore(Path.Combine(root, "forms"));
        var ready = Draft();
        var pending = Draft();
        var skipped = Draft();
        var form = forms.Save(ready.Items[0], "Blank");
        incoming.Save(ready);
        incoming.Save(pending);
        incoming.Save(skipped);
        incoming.Skip(skipped.OrderId);
        incoming.Update(ready.OrderId, "item", "READY", 3);
        Assert.Empty(incoming.Wipe(DateTimeOffset.UtcNow.AddHours(-24), new HashSet<string>()));
        Assert.Equal(2, incoming.Wipe(DateTimeOffset.UtcNow, new HashSet<string>()).Count);
        Assert.Single(incoming.Pending());
        incoming.Delete(pending.OrderId);
        Assert.Empty(Directory.GetDirectories(Path.Combine(root, "incoming")));
        Assert.Throws<ArgumentException>(() => incoming.Delete("../forms"));
        forms.Rename(form, "Updated");
        Assert.Equal("Updated", forms.List().Single().Title);
        Assert.Equal(ready.Items[0].OriginalPdf.ToArray(), forms.Read(form.Id).ToArray());
        forms.Remove(form.Id);
        Assert.Empty(forms.List());
    }

    private static QueueDetails Queue()
    {
        using var xml = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "global.xml"));
        return new("q", new PrintCapabilitiesXmlParser().Parse(xml), new());
    }

    [Fact]
    public void CalibrationFiltersAndInvertsWithoutLosingDuplex()
    {
        var queue = Queue();
        var profile = new QueueProfile("q", new(), ["ISOA4"], true, true);
        var store = new JsonQueueProfileStore(root);
        store.Save(profile);
        profile = store.Load("q");
        Assert.Single(profile.Filter(queue).Capabilities.Papers);
        var file = Draft().Items[0];
        var config = ConfigPrecedenceResolver.Resolve(queue, profile, file, new());
        Assert.True(config.ForceNoDriverScaling);
        Assert.Equal(Sides.TwoSidedShortEdge, config.Sides);
        Assert.Throws<InvalidOperationException>(() => ConfigPrecedenceResolver.Resolve(queue, profile, file,
            new(PaperSize: "IndianLegal")));
    }

    [Fact]
    public void SentToPrinterSurvivesRestartAndRequiresVerification()
    {
        var draft = Draft();
        var file = draft.Items[0];
        var config = ConfigPrecedenceResolver.Resolve(Queue(), new("q", new()), file, new());
        var job = new PrintJobRecord(Guid.NewGuid(), "item", file.Request, new(), config,
            new(2, 1, 1, 2, 2, 2), "q", new([1, 2], 2, new(Orientation.Portrait)), DateTimeOffset.UtcNow);
        var journal = new RecoveryJournal(root);
        journal.Save(new(draft.OrderId, draft.TokenId, draft.CustomerName, "item", file, job));
        var recovered = new RecoveryJournal(root).Read().Single();
        Assert.Equal(job.Id, recovered.Job.Id);
        Assert.Empty(recovered.Job.Pdf.Bytes);
        Assert.Equal(file.OriginalPdf.ToArray(), recovered.Source.OriginalPdf.ToArray());
        Assert.True(Delivery.SentToPrinter.NeedsRecovery());
        Assert.False(Delivery.Verified.NeedsRecovery());
        journal.Remove(job.Id);
        Assert.Empty(journal.Read());
    }

    [Fact]
    public void TemporaryEmptyProbesNeverExtendCacheLifetime()
    {
        var clock = new Clock();
        var cache = new LastGood<QueueDetails>(TimeSpan.FromSeconds(10), clock);
        var queue = Queue();
        cache.Probe("q", queue, out _);
        clock.Now = clock.Now.AddSeconds(8);
        Assert.Same(queue, cache.Probe("q", null, out var stale));
        Assert.True(stale);
        Assert.Null(cache.Probe("other", null, out _));
        clock.Now = clock.Now.AddSeconds(3);
        Assert.Null(cache.Probe("q", null, out _));
    }

    [Fact]
    public async Task IndependentPrintersDoNotBlockEachOther()
    {
        var queues = new QueueDispatch();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = queues.Run("Printer", () => gate.Task);
        var next = queues.Run("printer", () => Task.CompletedTask);
        await queues.Run("Other", () => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(next.IsCompleted);
        gate.SetResult();
        await Task.WhenAll(first, next);
    }

    [Fact]
    public void EncryptedPayloadAuthenticatesAndStaysEncryptedOnDisk()
    {
        var input = Draft().Items[0].OriginalPdf.ToArray();
        var salt = RandomNumberGenerator.GetBytes(16);
        var iv = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2("correct", salt, 100000, HashAlgorithmName.SHA256, 32);
        using var aes = new AesGcm(key, 16);
        var ciphertext = new byte[input.Length + 16];
        aes.Encrypt(iv, input, ciphertext.AsSpan(0, input.Length), ciphertext.AsSpan(input.Length));
        var data = JsonSerializer.SerializeToUtf8Bytes(new { salt, iv, ciphertext, iterations = 100000, password = "correct" });
        var envelope = LockedPdf.Read(data);
        Assert.Equal(input, envelope.Unlock("correct"));
        Assert.Equal("Wrong password — file could not be unlocked",
            Assert.Throws<InvalidDataException>(() => envelope.Unlock("wrong")).Message);
        var upload = new StudentUpload(new("local", [new("k", "form.pdf",
            new("BW", "SIMPLEX", 1, "A4", "ALL", 1, "AUTO"))], "Ravi"), [("form.pdf", data)]);
        var order = upload.Prepare(new PdfProcessor(), new([Queue()], StudentCatalog.DefaultPolicy())) with { TokenId = "#104" };
        var store = new IncomingOrders(root);
        store.Save(order);
        Assert.Equal("Ravi · #104", store.Pending().Single().Label);
        var persisted = File.ReadAllBytes(Path.Combine(root, order.OrderId, "001.locked"));
        Assert.DoesNotContain("correct", System.Text.Encoding.UTF8.GetString(persisted));
        Assert.Equal(input, LockedPdf.Read(persisted).Unlock("correct"));
        Assert.Empty(Directory.GetFiles(root, "*.pdf", SearchOption.AllDirectories));
        Assert.DoesNotContain("correct", File.ReadAllText(Path.Combine(root, order.OrderId, "order.json")));
    }
}
