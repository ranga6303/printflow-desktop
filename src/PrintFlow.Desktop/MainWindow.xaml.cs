using System.Windows;
using System.Windows.Interop;
using PrintFlow.Infrastructure.Storage;
using PrintFlow.Infrastructure.Api;
namespace PrintFlow.Desktop;

public partial class MainWindow : Window
{
    private readonly Workspace viewModel;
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
        text => MessageBox.Show(this, text, "Confirm operation", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
        DataContext = viewModel;
        Loaded += (_, _) =>
        {
            if (server == null)
            {
                try
                {
                    var settings = LocalOrderOptions.Load();
                    server = new(settings, printer.ActiveQueues, pdf);
                    server.OrderReceived += order => Dispatcher.InvokeAsync(() => viewModel.Receive(order));
                    viewModel.StudentStatusChanged += server.UpdateItem;
                    server.StoppedUnexpectedly += reason => Dispatcher.InvokeAsync(() =>
                        viewModel.ServerStatus = $"Student API offline · {reason}");
                    server.Start();
                    viewModel.ServerStatus = $"Student API online · {settings.Url}";
                }
                catch (Exception e) { viewModel.ServerStatus = $"Student API offline · {e.Message}"; }
            }
            viewModel.RefreshCommand.Execute(null);
        };
        Closed += (_, _) =>
        {
            if (server != null) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
            viewModel.Dispose();
            http.Dispose();
        };
    }
}
