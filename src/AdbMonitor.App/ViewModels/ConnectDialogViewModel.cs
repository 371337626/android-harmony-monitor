using System;
using System.Windows;
using System.Windows.Threading;
using AdbMonitor.Services;

namespace AdbMonitor.App.ViewModels;

/// <summary>「连接设备」弹窗：填 IP 与端口，按平台走 adb connect 或 hdc tconn。</summary>
public sealed class ConnectDialogViewModel : ObservableObject
{
    /// <summary>实测常见无线端口，仅作输入默认值；地址合法性仍只在 DeviceManager 判定一处。</summary>
    public const string DefaultPort = "5555";

    private readonly ServicesHost _host;
    private readonly Dispatcher _ui;
    private bool _connecting;
    private bool _busy;

    private string _ip = "";
    private string _port = DefaultPort;
    private bool _isAndroid = true;
    private string _resultText = "";
    private string _resultKind = "";

    public event Action? RequestedClose;

    /// <summary>真正发起连接的出口，供单测替换以断言平台→通道分派（否则用例会真起 adb/hdc 进程）。</summary>
    internal Action<string, bool> Dispatch { get; set; }

    public ConnectDialogViewModel(ServicesHost host)
        : this(host, Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher)
    {
    }

    /// <summary>调度器可注入：一个 AppDomain 只允许一个 Application，单测不能靠新建 Application 来拿稳定的调度器。</summary>
    internal ConnectDialogViewModel(ServicesHost host, Dispatcher ui)
    {
        _host = host;
        _ui = ui;
        Dispatch = (address, useHdc) =>
        {
            if (useHdc) host.Manager.ConnectHdc(address);
            else host.Manager.ConnectTcp(address);
        };

        Connect = new RelayCommand(OnConnect, () => !_busy && CanSubmit());
        Cancel = new RelayCommand(() => RequestedClose?.Invoke());
        _host.Manager.ConnectFinished += OnConnectFinished;
    }

    /// <summary>窗口关闭时解除订阅：Manager 与应用同寿命，不解绑会让每次打开弹窗都多留一个订阅者。</summary>
    public void Detach() => _host.Manager.ConnectFinished -= OnConnectFinished;

    public RelayCommand Connect { get; }
    public RelayCommand Cancel { get; }

    public string Ip
    {
        get => _ip;
        set { if (Set(ref _ip, value)) RefreshSubmitState(); }
    }

    public string Port
    {
        get => _port;
        set { if (Set(ref _port, value)) RefreshSubmitState(); }
    }

    public bool IsAndroid
    {
        get => _isAndroid;
        set { if (Set(ref _isAndroid, value)) OnPropertyChanged(nameof(IsHarmony)); }
    }

    public bool IsHarmony
    {
        get => !_isAndroid;
        set => IsAndroid = !value;
    }

    public bool Busy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value)) return;
            Connect.RaiseCanExecuteChanged();
        }
    }

    /// <summary>结果文字的颜色档位（"" / busy / ok / fail），由 XAML 映射到主题色。</summary>
    public string ResultKind
    {
        get => _resultKind;
        private set
        {
            if (Set(ref _resultKind, value)) OnPropertyChanged(nameof(HasResult));
        }
    }

    public string ResultText
    {
        get => _resultText;
        private set => Set(ref _resultText, value);
    }

    public bool HasResult => !string.IsNullOrEmpty(_resultKind);

    internal static string BuildAddress(string? ip, string? port)
        => (ip ?? "").Trim() + ":" + (port ?? "").Trim();

    /// <summary>只做“别白跑一趟”的前置检查；ip:port 的合法性判定不在此重复实现。</summary>
    internal static bool IsPortUsable(string? port)
    {
        var value = (port ?? "").Trim();
        return value.Length <= 5 && int.TryParse(value, out var number)
               && number is >= 1 and <= 65535;
    }

    private bool CanSubmit() => !string.IsNullOrWhiteSpace(_ip) && IsPortUsable(_port);

    private void RefreshSubmitState() => Connect.RaiseCanExecuteChanged();

    private void OnConnect()
    {
        var address = BuildAddress(Ip, Port);
        ResultKind = "busy";
        ResultText = "正在连接 " + address + "…";
        Busy = true;
        // 先置位再发起：格式不合法时 DeviceManager 会在当前调用栈内同步回抛结果
        _connecting = true;
        Dispatch(address, IsHarmony);
    }

    private void OnConnectFinished(bool ok, string message) => _ui.BeginInvoke(() =>
    {
        // ConnectFinished 是全局广播（卡片重连、设置页连接都会走到这里），只消费本弹窗发起的那次
        if (!_connecting) return;
        _connecting = false;
        // 后端消息原样透传，含 adb 的 already connected
        ResultText = message;
        ResultKind = ok ? "ok" : "fail";
        Busy = false;
        if (ok) Ip = "";
    });
}
