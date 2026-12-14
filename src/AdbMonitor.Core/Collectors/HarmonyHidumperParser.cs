using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using AdbMonitor.Core.Models;

namespace AdbMonitor.Core.Collectors;

/// <summary>
/// 鸿蒙 hidumper 通道解析（OpenHarmony 6.1 / HarmonyOS NEXT 的 dumpsys 等价物）。
/// 真机输出中的字段示例：
///   WifiDevice        → WiFi active state / Connection.ssid / bssid / rssi / band / frequency / linkSpeed / macAddress
///   ifconfig          → wlan0 Link encap ... inet addr:192.0.2.12  Mask / HWaddr / MTU
///   RenderService gles→ GL_VENDOR / GL_RENDERER / GL_VERSION
///   BluetoothHost -br → Bt enable state: disabled
///   UsbService        → current function: hdc
///   DisplayManagerService -d -a → 表格列 RefreshRate / Rotation
///   PowerManagerService -a      → Current State: AWAKE
/// 取不到的项一律留空/null，由界面显示 "--"，不拿别的值代填。
/// </summary>
public static class HarmonyHidumperParser
{
    public const string MarkWifi = "__N_WIFI__";
    public const string MarkIfc = "__N_IFC__";
    public const string MarkEth = "__N_ETH__";
    public const string MarkGles = "__N_GLES__";
    public const string MarkDisplay = "__N_DISP__";
    public const string MarkPower = "__N_PWR__";
    public const string MarkBt = "__P_BT__";
    public const string MarkUsb = "__P_USB__";
    public const string MarkCamera = "__P_CAM__";
    public const string MarkAudio = "__P_AUD__";

    private static readonly Regex Marker = new(@"__[NPD]_[A-Z]+__", RegexOptions.Compiled);

    /// <summary>按标记分段；段内保留原始行序。</summary>
    public static Dictionary<string, List<string>> Split(string text)
    {
        var result = new Dictionary<string, List<string>>();
        var current = "";
        result[current] = new List<string>();
        if (string.IsNullOrEmpty(text)) return result;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (Marker.IsMatch(line) && line.StartsWith("__"))
            {
                current = line;
                if (!result.ContainsKey(current)) result[current] = new List<string>();
                continue;
            }
            result[current].Add(line);
        }
        return result;
    }

    private static string Value(List<string> lines, string pattern)
    {
        foreach (var line in lines)
        {
            var match = Regex.Match(line, pattern, RegexOptions.IgnoreCase);
            if (!match.Success) continue;
            var value = match.Groups[1].Value.Trim();
            if (value.Length > 0 && value is not "null" and not "<none>" and not "<unknown ssid>")
                return value;
        }
        return "";
    }

    private static int? IntValue(List<string> lines, string pattern)
        => int.TryParse(Value(lines, pattern), out var v) ? v : null;

    private static bool IsInterfaceName(string name)
        => !name.Contains(' ') && !name.Contains(':') && !name.Contains('@')
            && !name.StartsWith("Usage", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 网络：WifiDevice（连接详情）+ ifconfig（IP/掩码/MAC/MTU）+ EthernetManager（DNS/网关）。
    /// 实测 EthernetManager 的 GateWay/DNSServers 为空（eth0 DOWN），
    /// 此时就报空，由界面显示 "--"，不从 wlan0 的广播地址之类的地方猜。
    /// </summary>
    public static NetworkDetail? ParseNetwork(Dictionary<string, List<string>> sections, string serial)
    {
        var wifi = sections.GetValueOrDefault(MarkWifi, new List<string>());
        var ifc = sections.GetValueOrDefault(MarkIfc, new List<string>());
        var eth = sections.GetValueOrDefault(MarkEth, new List<string>());

        var detail = new NetworkDetail { AdbAddress = serial };
        var connected = Value(wifi, @"WiFi connection status:\s*(.+)");
        detail.WifiOn = connected.Length > 0
            ? connected.Equals("connected", StringComparison.OrdinalIgnoreCase) || connected == "1"
            : Value(wifi, @"WiFi active state:\s*(.+)").Equals("activated", StringComparison.OrdinalIgnoreCase)
                ? (bool?)true : null;
        detail.Ssid = Clean(Value(wifi, @"Connection\.ssid:\s*(.+)"));
        detail.Bssid = Clean(Value(wifi, @"Connection\.bssid:\s*(.+)"));
        detail.Rssi = IntValue(wifi, @"Connection\.rssi:\s*(-?\d+)");
        detail.FrequencyMHz = IntValue(wifi, @"Connection\.frequency:\s*(\d+)");
        detail.LinkSpeedMbps = IntValue(wifi, @"Connection\.linkSpeed:\s*(\d+)");

        // 承载地址的网卡：先按块切（MAC 行在 inet 行之前，单次顺序扫会漏），
        // 再跳过环回——实测 ifconfig 第一块就是 lo/127.0.0.1，
        // 不跳过去会把环回地址当成本机 IP 报上去。
        var blocks = new List<(string Name, List<string> Lines)>();
        foreach (var line in ifc)
        {
            var head = Regex.Match(line, @"^([A-Za-z0-9._\-]+)\s+Link encap");
            // 真实 ifconfig 把 HWaddr 写在 "Link encap" 同一行，标头行自身也要留下，否则 MAC 取不到
            if (head.Success) blocks.Add((head.Groups[1].Value, new List<string> { line }));
            else if (blocks.Count > 0) blocks[^1].Lines.Add(line);
        }
        foreach (var (name, lines) in blocks)
        {
            if (name.Equals("lo", StringComparison.OrdinalIgnoreCase)) continue;
            var inet = "";
            foreach (var line in lines)
            {
                var match = Regex.Match(line, @"inet addr:?(\d+\.\d+\.\d+\.\d+)");
                if (match.Success) { inet = match.Groups[1].Value; break; }
            }
            if (inet.Length == 0 || inet.StartsWith("127.")) continue;
            detail.Interface = name;
            detail.Ip = inet;
            foreach (var line in lines)
            {
                var mac = Regex.Match(line, @"(?:HWaddr|ether)\s+((?:[0-9a-fA-F]{2}:){5}[0-9a-fA-F]{2})");
                if (mac.Success) { detail.Mac = mac.Groups[1].Value.ToLowerInvariant(); break; }
            }
            break;
        }
        if (!IsInterfaceName(detail.Interface)) detail.Interface = "";
        detail.ConnectionType = detail.Interface.StartsWith("wlan", StringComparison.OrdinalIgnoreCase) ? "Wi-Fi"
            : detail.Interface.StartsWith("eth", StringComparison.OrdinalIgnoreCase) ? "以太网" : "";

        var dns = Clean(Value(eth, @"DNSServers:\s*(.+)"));
        if (dns.Length > 0) detail.Dns = dns.Replace(";", ", ");
        detail.Gateway = Clean(Value(eth, @"GateWay:\s*(.+)"));
        return HasAny(detail) ? detail : null;
    }

    private static string Clean(string value)
    {
        value = value.Trim().Trim('"');
        return value is "null" or "<none>" or "<unknown ssid>" or "unknown" ? "" : value;
    }

    private static bool HasAny(NetworkDetail n)
        => n.Ssid.Length > 0 || n.Ip.Length > 0 || n.Mac.Length > 0 || n.Bssid.Length > 0
            || n.Dns.Length > 0 || n.Gateway.Length > 0 || n.Interface.Length > 0 || n.WifiOn != null;

    /// <summary>GPU 三行：GL_VENDOR / GL_RENDERER / GL_VERSION。</summary>
    public static void ApplyGles(GpuDetail gpu, Dictionary<string, List<string>> sections)
    {
        var lines = sections.GetValueOrDefault(MarkGles, new List<string>());
        var vendor = Clean(Value(lines, @"GL_VENDOR:\s*(.+)"));
        var renderer = Clean(Value(lines, @"GL_RENDERER:\s*(.+)"));
        var version = Clean(Value(lines, @"GL_VERSION:\s*(.+)"));
        if (vendor.Length > 0) gpu.Vendor = vendor;
        if (renderer.Length > 0) gpu.Renderer = renderer;
        if (version.Length > 0) gpu.Version = version;
    }

    /// <summary>刷新率与旋转（DisplayManagerService 的 Display Info 表）；亮屏态取 PowerManagerService。</summary>
    public static void ApplyDisplayAndPower(DisplayDetail display, Dictionary<string, List<string>> sections)
    {
        var lines = sections.GetValueOrDefault(MarkDisplay, new List<string>());
        foreach (var line in lines)
        {
            // 表头：DisplayId ScreenId RefreshRate VPR Rotation ...  数据行首列是数字
            var cells = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (cells.Length < 5 || !int.TryParse(cells[0], out _)) continue;
            if (double.TryParse(cells[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var hz) && hz > 0)
                display.RefreshRate = Math.Round(hz, 1);
            break;
        }
        var power = sections.GetValueOrDefault(MarkPower, new List<string>());
        var state = Value(power, @"Current State:\s*(\w+)");
        if (state.Length > 0) display.Awake = state.Equals("AWAKE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>蓝牙/USB/摄像头/音频：外设通道。取不到的子项留空，不谎报。</summary>
    public static PeripheralDetail ParsePeripherals(Dictionary<string, List<string>> sections)
    {
        var detail = new PeripheralDetail();

        var bt = sections.GetValueOrDefault(MarkBt, new List<string>());
        var btState = Clean(Value(bt, @"Bt enable state:\s*(.+)"));
        if (btState.Length > 0) detail.BluetoothState = btState.Equals("enabled", StringComparison.OrdinalIgnoreCase) ? "已开启" : "未开启";
        var bleState = Clean(Value(bt, @"Ble enable state:\s*(.+)"));
        if (bleState.Length > 0) detail.BluetoothState += $"（BLE {bleState}）";

        var usb = sections.GetValueOrDefault(MarkUsb, new List<string>());
        detail.UsbState = Clean(Value(usb, @"current function:\s*(.+)"));

        var camera = sections.GetValueOrDefault(MarkCamera, new List<string>());
        var count = IntValue(camera, @"Number of Cameras:\[(\d+)\]");
        if (count != null) detail.CameraCount = count;
        var active = IntValue(camera, @"Number of Active Cameras:\[(\d+)\]");
        if (active == 0) detail.CameraOwner = "未占用";
        else if (active > 0) detail.CameraOwner = $"{active} 个在使用";

        var sizes = new List<string>();
        var fpsRanges = new List<string>();
        double? maxFps = null;
        var pendingFps = false;
        string? id = null;
        foreach (var line in camera)
        {
            var head = Regex.Match(line, @"^#\s*Camera ID:\[([^\]]+)\]");
            if (head.Success)
            {
                if (id != null) ApplyCamera(detail, id, sizes, fpsRanges, maxFps);
                id = head.Groups[1].Value;
                sizes = new List<string>();
                fpsRanges = new List<string>();
                maxFps = null;
                detail.Cameras.Add(new CameraInfo(id, "", "", ""));
                continue;
            }
            // 顶层段边界：# Camera ID:[…] 开一颗新镜头；# PRECONFIG_… 与后续任何单井号段一律不开给镜头
            //（PreconfigInfo 是平台预置档位，不是这颗镜头上报的能力）。-------- 分隔行不算段，跳过即可。
            if (id == null) continue;
            if (line.StartsWith("#", StringComparison.Ordinal)
                && !line.StartsWith("##", StringComparison.Ordinal)
                && !head.Success)
            {
                ApplyCamera(detail, id, sizes, fpsRanges, maxFps);
                id = null;
                continue;
            }

            var facing = Regex.Match(line, @"## Camera Position:\[([^\]]+)\]");
            if (facing.Success)
            {
                for (var i = detail.Cameras.Count - 1; i >= 0; i--)
                    if (detail.Cameras[i].Id == id) detail.Cameras[i] = detail.Cameras[i] with { Facing = facing.Groups[1].Value };
                continue;
            }

            // 能力清单：Format:[…] Size:[Width:… Height:…]。鸿蒙这段不标预览/视频用途，
            // 所以只填"预览分辨率"一行并按原文带上格式名，不把它冒充成"视频分辨率"。
            var entry = Regex.Match(line,
                @"Format:\[([^\]]*)\]\s+Size:\[Width:(\d+) Height:(\d+)\]");
            if (entry.Success)
            {
                var w = int.Parse(entry.Groups[2].Value, CultureInfo.InvariantCulture);
                var h = int.Parse(entry.Groups[3].Value, CultureInfo.InvariantCulture);
                var format = entry.Groups[1].Value.Trim();
                sizes.Add(format.Length > 0
                    ? $"{format} {w}x{h}"
                    : $"{w}x{h}");
                var current = detail.Cameras[^1].MaxResolution;
                if (current.Length == 0 || Pixels(w, h) > Pixels(current))
                    detail.Cameras[^1] = detail.Cameras[^1] with { MaxResolution = $"{w}x{h}" };
                continue;
            }

            // 帧率范围：Available FrameRateRange: 在上一行，[ 15, 30 ] 单独成行
            var fps = Regex.Match(line, @"Available FrameRateRange:");
            if (fps.Success)
            {
                pendingFps = true;
                continue;
            }
            if (pendingFps)
            {
                var pair = Regex.Match(line, @"\[\s*(\d+(?:\.\d+)?)\s*,\s*(\d+(?:\.\d+)?)\s*\]");
                if (pair.Success)
                {
                    var min = double.Parse(pair.Groups[1].Value, CultureInfo.InvariantCulture);
                    var max = double.Parse(pair.Groups[2].Value, CultureInfo.InvariantCulture);
                    fpsRanges.Add(min == max ? $"{max:0.#} fps" : $"{min:0.#}-{max:0.#} fps");
                    maxFps = maxFps == null || max > maxFps ? max : maxFps;
                }
                pendingFps = false;
            }
        }
        if (id != null) ApplyCamera(detail, id, sizes, fpsRanges, maxFps);

        var audio = sections.GetValueOrDefault(MarkAudio, new List<string>());
        var highest = Clean(Value(audio, @"Highest priority output device:\s*(.+)"));
        if (highest.Length > 0) detail.AudioOutputDevice = highest;
        var mic = Clean(Value(audio, @"device name:(MIC\w*)"));
        if (mic.Length > 0) detail.AudioInputDevice = mic;
        var inputDevices = ParseAudioDeviceBlocks(audio, "Input local Devices:");
        var outputDevices = ParseAudioDeviceBlocks(audio, "Output local Devices:");
        detail.AudioInputDevices = inputDevices;
        detail.AudioOutputDevices = outputDevices;
        detail.AvailableAudioInputs = JoinNames(inputDevices);
        detail.AvailableAudioOutputs = JoinNames(outputDevices);
        detail.AudioInputSupportedSampleRates = JoinRates(inputDevices);
        detail.AudioOutputSupportedSampleRates = JoinRates(outputDevices);
        if (detail.AudioInputSupportedSampleRates.Length == 0)
        {
            // 设备块之外的兜底：整篇里第一处 sampleRates（实测与 MIC 那颗一致）
            var rates = Clean(Value(audio, @"device sampleRates:\s*([\d\s]+)"));
            if (rates.Length > 0)
                detail.AudioInputSupportedSampleRates =
                    string.Join(", ", rates.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " Hz (支持)";
        }
        detail.Volumes = ParseVolumes(sections);
        return detail;
    }

    /// <summary>把一颗镜头的能力清单落成界面那几行；没有就不写，由 UI 显示 --。</summary>
    private static void ApplyCamera(PeripheralDetail detail, string id,
        List<string> sizes, List<string> fpsRanges, double? maxFps)
    {
        for (var i = detail.Cameras.Count - 1; i >= 0; i--)
        {
            if (detail.Cameras[i].Id != id) continue;
            detail.Cameras[i] = detail.Cameras[i] with
            {
                PreviewSizes = sizes.Count > 0 ? string.Join(", ", sizes.Distinct()) : "--",
                FpsRanges = fpsRanges.Count > 0 ? string.Join(", ", fpsRanges.Distinct()) : "--",
                MaxFps = maxFps == null ? "--" : $"{maxFps:0.#} fps",
            };
            return;
        }
    }

    // ---------- 音频设备明细（AudioPolicyService 的 Input/Output local Devices 块） ----------

    /// <summary>
    /// AudioPolicyService 每个设备一段 "- device name:X" 开头的块（实测 MIC 与 SPEAKER 各一条）。
    /// 同一键会出现两次（第二条为空），取首个非空值。
    /// device type / role 是未带名称表的数字，device channelLayouts 每次采集都在变（实测 −144955384、
    /// −144955440 —— 是指针不是声道掩码），format:255 是裸整数 —— 这三样没有公开的字符映射，
    /// 一律不猜，留给界面显示 --。
    /// </summary>
    private static List<AudioDeviceDetail> ParseAudioDeviceBlocks(List<string> lines, string sectionHeader)
    {
        var devices = new List<AudioDeviceDetail>();
        var start = lines.FindIndex(l => l.StartsWith(sectionHeader, StringComparison.Ordinal));
        if (start < 0) return devices;

        Dictionary<string, string>? current = null;
        for (var i = start + 1; i < lines.Count; i++)
        {
            var line = lines[i];
            // 段尾计数行以 "- " 开头（实测：`- 1 Input Devices (s) available`），
            // 且大小写不统一（Output 段打的是小写 output）；必须在开新块之前收口，
            // 否则输入段会一路吃过 Output 段，把 SPEAKER 当成麦克风列进去。
            if (Regex.IsMatch(line, @"^-?\s*\d+\s+(?:input|output)\s+devices\s+\(s\)\s+available", RegexOptions.IgnoreCase)) break;
            // 每个设备块里有两行 "device name"（实测：第一行是 MIC，第二行为空）。
            // 只有带值的那行才是新块的开始，否则一颗麦克风会被拆成两条设备。
            if (Regex.IsMatch(line, @"^- device name:\s*\S"))
            {
                if (current != null) devices.Add(BuildAudioDevice(current));
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            if (current == null) continue;
            var kv = Regex.Match(line, @"^- ([^:]+):(.*)$");
            if (!kv.Success) continue;
            var key = kv.Groups[1].Value.Trim();
            var value = kv.Groups[2].Value.Trim();
            if (value.Length > 0 && !current.ContainsKey(key)) current[key] = value;
        }
        if (current != null) devices.Add(BuildAudioDevice(current));
        return devices;
    }

    private static AudioDeviceDetail BuildAudioDevice(Dictionary<string, string> fields)
    {
        string First(params string[] keys)
        {
            foreach (var key in keys)
                if (fields.TryGetValue(key, out var value) && value.Length > 0) return value;
            return "";
        }

        var name = Clean(First("device name"));
        var network = Clean(First("device network"));
        var connect = Clean(First("connect type"));
        var mac = Clean(First("device mac"));
        var address = mac.Length > 0 ? mac
            : network.Length + connect.Length > 0
                ? string.Join(" / ", new[] { network, connect }.Where(part => part.Length > 0))
                : "--";
        var rates = Clean(First("device sampleRates"));

        return new AudioDeviceDetail
        {
            Id = ValueOrDash(First("device id")),
            Name = ValueOrDash(name),
            // 数字 type 无映射表，不猜枚举名；设备名本身在"当前/可用输入设备"那两行已按原文上报
            Type = "--",
            TypeName = "--",
            Address = address,
            SampleRates = rates.Length > 0 ? string.Join(", ",
                rates.Split(' ', StringSplitOptions.RemoveEmptyEntries)) + " Hz" : "--",
            Formats = "--",
            Channels = "--",
        };
    }

    private static string ValueOrDash(string value)
        => string.IsNullOrWhiteSpace(value) ? "--" : value.Trim();

    private static string JoinNames(List<AudioDeviceDetail> devices)
        => string.Join(", ", devices.Select(d => d.Name).Where(n => n != "--").Distinct());

    private static string JoinRates(List<AudioDeviceDetail> devices)
    {
        var rates = devices
            .SelectMany(d => d.SampleRates == "--"
                ? Array.Empty<string>()
                : d.SampleRates.Replace(" Hz", "").Split(',', ' '))
            .Where(r => r.Length > 0)
            .Distinct();
        var text = string.Join(", ", rates);
        return text.Length > 0 ? text + " Hz (支持)" : "";
    }

    // ---------- 音量（AudioPolicyService 的三张表） ----------

    private static readonly Regex VolumeDeviceRow = new(
        @"DeviceType:\s*(\S+).*?AudioStreamType:\s*(\S+).*?VolumeValue:\s*(-?\d+)",
        RegexOptions.Compiled);
    private static readonly Regex VolumeConfigRow = new(
        @"^\s*([A-Z_]+):\s*mute\s*=\s*(\d+)\b[^=]*?minLevel\s*=\s*(-?\d+)\s+maxLevel\s*=\s*(-?\d+)",
        RegexOptions.Compiled);
    private static readonly Regex VolumeStreamRow = new(
        @"^\s*-\s*([A-Z_]+):\s*(-?\d+)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// 鸿蒙音量。实测 AudioPolicyService 有三处可用：
    ///   Volume Info for all devices: `- DeviceType: SPEAKER  AudioStreamType: MUSIC  VolumeValue: 0`
    ///   Volume config of streams:    ` MUSIC: mute = 1  minLevel = 0  maxLevel = 15  defaultLevel = 7`
    ///   Stream Volumes:              ` - MUSIC: 0`（与上表 SPEAKER 那一行实测一致）
    /// 当前档按"Highest priority output device"那台设备取，与 Android 侧按 Devices 取档同口径；
    /// 该设备在表里没有这一路时回退 Stream Volumes 的总表，两处都没有就不报（不拿 defaultLevel 冒充当前值）。
    /// </summary>
    public static List<VolumeInfo> ParseVolumes(Dictionary<string, List<string>> sections)
    {
        var audio = sections.GetValueOrDefault(MarkAudio, new List<string>());
        if (audio.Count == 0) return new List<VolumeInfo>();

        var activeDevice = Clean(Value(audio, @"Highest priority output device:\s*(.+)"));
        var perDevice = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var streams = new List<string>();
        foreach (var line in audio)
        {
            var match = VolumeDeviceRow.Match(line);
            if (!match.Success) continue;
            var device = match.Groups[1].Value;
            var stream = match.Groups[2].Value;
            if (!int.TryParse(match.Groups[3].Value, out var value)) continue;
            // 只收当前输出设备那一列；没有别的设备行时下面用 Stream Volumes 兜底
            if (device.Equals(activeDevice, StringComparison.OrdinalIgnoreCase))
            {
                perDevice["STREAM_" + stream] = value;
                if (!streams.Contains("STREAM_" + stream)) streams.Add("STREAM_" + stream);
            }
        }

        var config = new Dictionary<string, (int? Min, int? Max, bool? Muted)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in audio)
        {
            var match = VolumeConfigRow.Match(line);
            if (!match.Success) continue;
            bool? mute = int.TryParse(match.Groups[2].Value, out var muteCode) ? muteCode != 0 : null;
            config["STREAM_" + match.Groups[1].Value] = (
                int.TryParse(match.Groups[3].Value, out var min) ? min : (int?)null,
                int.TryParse(match.Groups[4].Value, out var max) && max > 0 ? max : (int?)null,
                mute);
        }

        var fallback = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var inStreamBlock = false;
        foreach (var line in audio)
        {
            if (line.Trim().StartsWith("Stream Volumes", StringComparison.Ordinal)) { inStreamBlock = true; continue; }
            if (!inStreamBlock) continue;
            if (line.Trim().Length == 0 || line.Trim().StartsWith("Volume config", StringComparison.Ordinal)) break;
            var match = VolumeStreamRow.Match(line);
            if (!match.Success) continue;
            var id = "STREAM_" + match.Groups[1].Value;
            fallback[id] = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            if (!streams.Contains(id)) streams.Add(id);
        }

        var rows = new List<VolumeInfo>();
        foreach (var id in streams)
        {
            var name = id["STREAM_".Length..];
            if (name is "UNKNOWN" or "DEFAULT") continue;
            int? current = perDevice.TryGetValue(id, out var deviceValue) ? deviceValue
                : fallback.TryGetValue(id, out var fallbackValue) ? fallbackValue : null;
            var (min, max, muted) = config.TryGetValue(id, out var entry) ? entry : (null, null, null);
            rows.Add(new VolumeInfo(id, DetailParser.VolumeStreamDisplayName(id), current, min, max, muted,
                activeDevice.ToLowerInvariant()));
        }
        return rows;
    }

    private static long Pixels(int w, int h) => (long)w * h;

    /// <summary>
    /// 网络 + GPU + 显示/电源：一次 shell 拿回，低频通道（进详情页或 5 秒轮）。
    /// 刻意合一条：每多起一个 hdc 进程就会扰动 daemon 的目标登记（此前造成鸿蒙"等待重连"）。
    /// </summary>
    public const string NetworkBundleCommand =
        "echo __N_WIFI__; hidumper -s WifiDevice; " +
        "echo __N_IFC__; ifconfig; " +
        "echo __N_ETH__; hidumper -s EthernetManager; " +
        "echo __N_GLES__; hidumper -s RenderService -a \"gles\"; " +
        "echo __N_DISP__; hidumper -s DisplayManagerService -a \"-d -a\"; " +
        "echo __N_PWR__; hidumper -s PowerManagerService -a \"-a\"; true";

    /// <summary>外设（蓝牙/USB/摄像头/音频策略）：只在详情页打开或点"立即刷新"时读。</summary>
    public const string PeripheralBundleCommand =
        "echo __P_BT__; hidumper -s BluetoothHost -a \"-br\"; " +
        "echo __P_USB__; hidumper -s UsbService -a \"usb_device -f Q\"; " +
        "echo __P_CAM__; hidumper -s CameraService; " +
        "echo __P_AUD__; hidumper -s AudioPolicyService; true";

    private static long Pixels(string text)
    {
        var parts = text.Split('x');
        return parts.Length == 2
            && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) ? (long)w * h : 0;
    }
}
