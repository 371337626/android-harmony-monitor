using System.Windows;

namespace AdbMonitor.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        TitleBarTheme.Attach(this);
    }
}
