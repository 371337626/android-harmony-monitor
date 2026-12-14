using System.Windows;
using AdbMonitor.App.ViewModels;
using AdbMonitor.Services;

namespace AdbMonitor.App.Views;

public partial class ConnectDialog : Window
{
    private readonly ConnectDialogViewModel _vm;

    public ConnectDialog(ServicesHost host)
    {
        _vm = new ConnectDialogViewModel(host);
        _vm.RequestedClose += Close;
        DataContext = _vm;
        InitializeComponent();
        TitleBarTheme.Attach(this);
        Closed += (_, _) => _vm.Detach();
    }
}
