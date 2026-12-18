using System.Windows;
using System.Windows.Interop;
using PrintFlow.Infrastructure.Storage;
using PrintFlow.Infrastructure.Api;
namespace PrintFlow.Desktop;

public partial class MainWindow : Window
{
    private readonly Workspace viewModel;
    private readonly System.Net.Http.HttpClient ipp = new(new System.Net.Http.HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false
    }) { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 1024 * 1024 };
    private readonly System.Net.Http.HttpClient http = new();
    private LocalOrderServer? server;

    public MainWindow()
    {
        InitializeComponent();
        var parser = new PrintCapabilitiesXmlParser();
        var pdf = new PdfProcessor();
        SpringBootOrderApiClient? api = null;
        if (Uri.TryCreate(Environment.GetEnvironmentVariable("PRINTFLOW_BASE_URL"), UriKind.Absolute, out var url))
        {
            http.BaseAddress = url;
            api = new(http, pdf);
        }
        var printer = new WindowsPrinter(parser);
        viewModel = new(printer, new NativeDevModeService(), new Win32SpoolerMonitor(),
        new JsonQueueProfileStore(), parser, pdf, api, () => new WindowInteropHelper(this).Handle,
        text => MessageBox.Show(this, text, "Confirm operation", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes,
        liveProvider: IppStatusProvider.Load(ipp));
        viewModel.Prompt = Prompt;
        viewModel.SelectFormPdf = () =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Add a blank form", Filter = "PDF files (*.pdf)|*.pdf", CheckFileExists = true
            };
            return picker.ShowDialog(this) == true ? picker.FileName : null;
        };
        viewModel.Unlock = Unlock;
        DataContext = viewModel;
        Closing += (_, e) =>
        {
            if (viewModel.IsDispatching)
            {
                e.Cancel = true;
                viewModel.Status = "Wait for active submissions to finish before closing.";
            }
        };
        ContentRendered += (_, _) =>
        {
            if (server == null)
            {
                try
                {
                    viewModel.LoadDriversCommand.Execute(null);
                    viewModel.StartCounter();
                    var settings = LocalOrderOptions.Load();
                    server = new(settings, viewModel.ActiveQueues, pdf);
                    server.OrderReceived += order => Dispatcher.InvokeAsync(() =>
                    {
                        try { viewModel.Receive(order); }
                        catch (Exception e) { viewModel.Status = $"Could not load order · {e.Message}"; }
                    });
                    viewModel.StudentStatusChanged += server.UpdateItem;
                    server.StoppedUnexpectedly += reason => Dispatcher.InvokeAsync(() =>
                        viewModel.ServerStatus = $"Student API offline · {reason}");
                    server.Start();
                    viewModel.ServerStatus = $"Student API online · {settings.Url}";
                }
                catch (Exception e) { viewModel.ServerStatus = $"Student API offline · {e.Message}"; }
            }
        };
        Closed += (_, _) =>
        {
            if (server != null) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            viewModel.Dispose();
            ipp.Dispose();
            http.Dispose();
        };
    }
}
