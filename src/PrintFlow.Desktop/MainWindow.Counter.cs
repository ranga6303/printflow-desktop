using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PrintFlow.Infrastructure.Storage;

namespace PrintFlow.Desktop;

public sealed class EmptyVisibility : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type type, object parameter, System.Globalization.CultureInfo culture) =>
        value is 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type type, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class MainWindow
{
    private void Pick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        viewModel.PickupAction(((Pickup)button.DataContext).Order, (string)button.Tag);
    }
    private void FilterQueue(object sender, RoutedEventArgs e) {
        if (viewModel != null) viewModel.Filter = (string)((RadioButton)sender).Content;
    }
    private void Pin(object sender, RoutedEventArgs e) {
        if (viewModel.Item != null) viewModel.Pin(viewModel.Item);
    }
    private void FormClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        viewModel.FormAction((ImportantForm)button.DataContext, (string)button.Content);
    }
    private void RecoveryClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var panel = (StackPanel)button.Tag;
        viewModel.Recover((RecoveryCard)button.DataContext, (string)button.CommandParameter,
            ((TextBox)panel.FindName("Page")).Text, ((ComboBox)panel.FindName("Destination")).SelectedItem as string);
    }

    private bool Ask(string title, Control editor, string accept)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Owner = this, Title = "PrintFlow", Width = 410, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            Content = panel, ShowInTaskbar = false, FontFamily = FontFamily, FontSize = 14
        };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 19, FontWeight = FontWeights.SemiBold });
        editor.Margin = new Thickness(0, 14, 0, 16);
        editor.Padding = new Thickness(9);
        panel.Children.Add(editor);
        var actions = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = accept, IsDefault = true, Style = (Style)FindResource("Primary") };
        ok.Click += (_, _) => dialog.DialogResult = true;
        actions.Children.Add(new Button { Content = "Cancel", IsCancel = true, Style = (Style)FindResource(typeof(Button)) });
        actions.Children.Add(ok);
        panel.Children.Add(actions);
        dialog.Loaded += (_, _) => editor.Focus();
        return dialog.ShowDialog() == true;
    }

    private string? Prompt(string title, string initial)
    {
        var editor = new TextBox { Text = initial, MaxLength = 120 };
        editor.SelectAll();
        return Ask(title, editor, "Save") ? editor.Text : null;
    }

    private void PreviewClick(object sender, RoutedEventArgs e) => viewModel.Preview((config, pdf) =>
    {
        using var pages = new PdfPaginator(config, pdf);
        var panel = new DockPanel { Margin = new Thickness(16) };
        var dialog = new Window { Owner = this, Title = "Print preview", Width = 700, Height = 760,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        var bar = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        DockPanel.SetDock(bar, Dock.Bottom);
        panel.Children.Add(bar);
        var back = new Button { Content = "Previous", Style = (Style)FindResource(typeof(Button)) };
        var next = new Button { Content = "Next", Style = back.Style };
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12) };
        bar.Children.Add(back);
        bar.Children.Add(count);
        bar.Children.Add(next);
        var paper = new Border { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(paper);
        int index = 0;
        System.Windows.Documents.DocumentPage? page = null;
        void ShowPage(int number)
        {
            paper.Background = null;
            page?.Dispose();
            page = pages.GetPage(number);
            paper.Background = new System.Windows.Media.VisualBrush(page.Visual) { Stretch = System.Windows.Media.Stretch.Uniform };
            index = number;
            count.Text = $"Side {index + 1} of {pages.PageCount}";
            back.IsEnabled = index > 0;
            next.IsEnabled = index + 1 < pages.PageCount;
        }
        void Navigate(int number)
        {
            try { ShowPage(number); }
            catch (Exception ex) { viewModel.Status = ex.Message; dialog.Close(); }
        }
        back.Click += (_, _) => Navigate(index - 1);
        next.Click += (_, _) => Navigate(index + 1);
        try { ShowPage(0); dialog.ShowDialog(); }
        finally { paper.Background = null; page?.Dispose(); }
    });

    private byte[]? Unlock(LockedPdf envelope)
    {
        var editor = new PasswordBox();
        try
        {
            if (!Ask("Enter password to unlock", editor, "Unlock")) return null;
            using var secret = editor.SecurePassword;
            var chars = new char[secret.Length];
            var ptr = Marshal.SecureStringToBSTR(secret);
            try
            {
                Marshal.Copy(ptr, chars, 0, chars.Length);
                return envelope.Unlock(chars);
            }
            finally
            {
                Array.Clear(chars);
                Marshal.ZeroFreeBSTR(ptr);
            }
        }
        finally { editor.Clear(); }
    }
}
