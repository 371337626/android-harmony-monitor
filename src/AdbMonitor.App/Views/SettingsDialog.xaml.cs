using System.Windows;
using AdbMonitor.App.ViewModels;
using AdbMonitor.Services;

namespace AdbMonitor.App.Views;

public partial class SettingsDialog : Window
{
    private readonly SettingsViewModel _vm;

    public SettingsDialog(ServicesHost host)
    {
        _vm = new SettingsViewModel(host);
        _vm.SaveRequested += CloseApproved;
        _vm.CancelRequested += CloseApproved;
        DataContext = _vm;
        InitializeComponent();
        TitleBarTheme.Attach(this);
    }

    /// <summary>未保存修改时关闭窗口需询问（与原始行为一致）。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_vm.IsCommitting && !_closeApproved)
        {
            e.Cancel = true;
            return;
        }
        if (_vm.IsSaving && !_closeApproved)
        {
            _vm.DiscardChanges();
            base.OnClosing(e);
            return;
        }
        if (_vm.Dirty && !_closeApproved)
        {
            var result = MessageBox.Show(this,
                "有未保存的修改，是否保存？",
                "未保存的修改", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (result == MessageBoxResult.Yes)
            {
                e.Cancel = true;
                _vm.Save.Execute(null);
                return;
            }
            else if (result == MessageBoxResult.No)
            {
                _vm.DiscardChanges();
            }
            else
            {
                e.Cancel = true;
                return;
            }
        }
        base.OnClosing(e);
    }

    private bool _closeApproved;

    private void CloseApproved()
    {
        _closeApproved = true;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _vm.Dispose();
        base.OnClosed(e);
    }
}
