using System.Windows;
using AdbMonitor.App.ViewModels;
using AdbMonitor.Services;

namespace AdbMonitor.App.Views;

public partial class HistoryDialog : Window
{
    private readonly HistoryViewModel _vm;

    public HistoryDialog(ServicesHost host, string serial)
    {
        _vm = new HistoryViewModel(host, serial);
        _vm.CloseRequested += Close;
        DataContext = _vm;
        InitializeComponent();
        TitleBarTheme.Attach(this);
        Closed += (_, _) =>
        {
            _vm.CloseRequested -= Close;
            _vm.Dispose();
        };
    }
}
