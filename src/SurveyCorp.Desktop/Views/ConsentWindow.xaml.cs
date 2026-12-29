namespace SurveyCorp.Desktop.Views;

public partial class ConsentWindow : System.Windows.Window
{
    public event Action<bool>? ConsentAccepted;
    public event Action? QuitRequested;

    public ConsentWindow(string dataDirectory)
    {
        InitializeComponent();
        DataPathRun.Text = dataDirectory;
    }

    private void OnEnableClick(object sender, System.Windows.RoutedEventArgs e)
    {
        ConsentAccepted?.Invoke(StartWithWindowsCheck.IsChecked == true);
    }

    private void OnQuitClick(object sender, System.Windows.RoutedEventArgs e)
    {
        QuitRequested?.Invoke();
    }
}
