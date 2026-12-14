using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AdbMonitor.App.ViewModels;

namespace AdbMonitor.App.Views;

public partial class MonitorView : UserControl
{
    private MonitorViewModel? _viewModel;

    public MonitorView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => Reflow();
        Loaded += (_, _) => Reflow();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel != null)
            _viewModel.LocateRequested -= OnLocateRequested;
        _viewModel = e.NewValue as MonitorViewModel;
        if (_viewModel != null)
            _viewModel.LocateRequested += OnLocateRequested;
    }

    private void OnLocateRequested(string serial)
    {
        if (_viewModel == null) return;
        var item = _viewModel.VisibleDevices.FirstOrDefault(device => device.Serial == serial);
        if (item == null) return;

        CardGrid.UpdateLayout();
        var container = CardGrid.ItemContainerGenerator.ContainerFromItem(item);
        var card = container as DeviceCard
                   ?? (container == null ? null : FindVisualChild<DeviceCard>(container));
        if (card == null) return;
        card.BringIntoView();
        card.HighlightLocate();
    }

    /// <summary>响应式卡片网格：卡片内容至少 400px，最多 6 列。</summary>
    private void Reflow()
    {
        var panel = FindVisualChild<WrapPanel>(CardGrid);
        if (panel == null) return;
        var avail = CardGrid.ActualWidth;
        if (avail <= 0) return;
        var (_, itemWidth) = CalculateCardLayout(avail);
        panel.ItemWidth = itemWidth;
    }

    internal static (int Columns, double ItemWidth) CalculateCardLayout(double availableWidth)
    {
        const double cardMinWidth = 400;
        const double gap = 12;
        var columns = Math.Max(1, Math.Min(6,
            (int)Math.Floor(availableWidth / (cardMinWidth + gap))));
        return (columns, availableWidth / columns);
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) return match;
            var inner = FindVisualChild<T>(child);
            if (inner != null) return inner;
        }
        return null;
    }
}
