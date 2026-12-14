using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using AdbMonitor.App.ViewModels;

namespace AdbMonitor.App.Views;

public partial class DevicesView : UserControl
{
    public DevicesView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    // 单击行任意位置（复选框/操作按钮除外）→ 切换该行勾选状态：未选中则勾选，已选中则取消
    private void DevicesGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        while (src != null)
        {
            if (src is CheckBox or Button) return; // 复选框自行切换、按钮自行触发，不劫持
            if (src is DataGridRow { DataContext: DeviceRowViewModel vm })
            {
                vm.IsSelected = !vm.IsSelected;
                DevicesGrid.UnselectAll(); // 清掉系统级单选选中，背景只由勾选状态驱动
                return;
            }
            src = VisualTreeHelper.GetParent(src);
        }
    }

    // 窗口级鼠标按下（隧道，早于任何按钮处理）：点在非数据行位置 → 取消选中高亮与所有勾选。
    // 覆盖：顶部导航、筛选 tab、批量按钮、表格空白、RootGrid 空白；点程序外屏幕由窗口失焦处理。
    private void Window_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var src = e.OriginalSource as DependencyObject;
        while (src != null)
        {
            // 点按钮/复选框不取消：用户要对选中行执行批量操作（加入/停止监控等）
            if (src is CheckBox or Button) return;
            // 点中数据行：由 DevicesGrid_PreviewMouseLeftButtonDown 负责 toggle，不取消
            if (src is DataGridRow { DataContext: DeviceRowViewModel }) return;
            src = VisualTreeHelper.GetParent(src);
        }
        ClearSelection();
    }

    // 窗口失焦（点击程序外屏幕）→ 取消选中高亮与所有勾选
    private void Window_Deactivated(object? sender, EventArgs e) => ClearSelection();

    private void ClearSelection()
    {
        DevicesGrid.UnselectAll();
        if (DataContext is DevicesViewModel vm)
        {
            foreach (var row in vm.Rows) row.IsSelected = false;
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window != null)
        {
            window.Deactivated += Window_Deactivated;
            window.PreviewMouseLeftButtonDown += Window_PreviewMouseLeftButtonDown;
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window != null)
        {
            window.Deactivated -= Window_Deactivated;
            window.PreviewMouseLeftButtonDown -= Window_PreviewMouseLeftButtonDown;
        }
    }
}
