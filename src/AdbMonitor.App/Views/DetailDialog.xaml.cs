using System.Windows;
using AdbMonitor.App.ViewModels;
using AdbMonitor.Services;

namespace AdbMonitor.App.Views;

public partial class DetailDialog : Window
{
    private readonly DetailViewModel _vm;
    private readonly ServicesHost _host;
    private readonly string _serial;

    public DetailDialog(ServicesHost host, string serial)
    {
        _host = host;
        _serial = serial;
        _vm = new DetailViewModel(host, serial);
        _vm.CloseRequested += Close;
        DataContext = _vm;
        InitializeComponent();
        TitleBarTheme.Attach(this);
        Closed += (_, _) =>
        {
            _vm.CloseRequested -= Close;
            _vm.Dispose();
            host.Detail.Stop(serial);
        };
        Loaded += (_, _) => host.Detail.Start(serial);
    }

    private void TempScaleBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _vm.UpdateTempPointer(e.NewSize.Width);
    }
}
