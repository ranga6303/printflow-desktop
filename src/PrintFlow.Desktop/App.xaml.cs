namespace PrintFlow.Desktop;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        if (!Environment.UserInteractive || System.Diagnostics.Process.GetCurrentProcess().SessionId == 0)
        {
            Shutdown(1);
            return;
        }
        base.OnStartup(e);
    }
}
