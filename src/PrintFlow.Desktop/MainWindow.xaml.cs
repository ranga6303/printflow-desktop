using System.Windows;
using System.Windows.Interop;
using PrintFlow.Infrastructure.Storage;
using PrintFlow.Infrastructure.Api;
namespace PrintFlow.Desktop;

public partial class MainWindow : Window
{
    private readonly Workspace viewModel;
    private readonly System.Net.Http.HttpClient http = new();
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
        viewModel = new(new WindowsPrinter(parser), new NativeDevModeService(), new Win32SpoolerMonitor(),
        new JsonQueueProfileStore(), parser, pdf, api, () => new WindowInteropHelper(this).Handle,
        text => MessageBox.Show(this, text, "Confirm operation", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes);
        DataContext = viewModel;
        Loaded += (_, _) => viewModel.RefreshCommand.Execute(null);
        Closed += (_, _) => { viewModel.Dispose(); http.Dispose(); };
    }
}
