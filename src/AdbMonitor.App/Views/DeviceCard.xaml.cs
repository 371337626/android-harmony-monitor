using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace AdbMonitor.App.Views;

public partial class DeviceCard : UserControl
{
    public DeviceCard()
    {
        InitializeComponent();
    }

    public void HighlightLocate()
    {
        var animation = new DoubleAnimation
        {
            From = 1,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(1200),
        };
        LocateHighlight.BeginAnimation(OpacityProperty, animation);
    }
}
