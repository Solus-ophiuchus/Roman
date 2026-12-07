using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Windows.Devices.Bluetooth;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;

// A Bluetooth device that is already paired with this PC (a speaker, earbuds, a controller...)
// Kind is a plain-words type from Windows ("speaker", "headphones or earbuds", "game controller"...) or empty
sealed record BtDevice(string Name, string Id, ulong Address, bool Connected, string Kind = "");

// "Connect to HK Onyx Studio 5": finds the paired device by (spoken) name and asks Windows to connect it.
// Only devices that are already paired are used; Roman never pairs anything new by itself.
static class BluetoothDevices
{
    static List<BtDevice> devices = new();
    static readonly object sync = new();

    public static IReadOnlyList<BtDevice> All { get { lock (sync) return devices.ToList(); } }

    // names for the language model and for Whisper's spelling hints
    public static IReadOnlyList<string> Names { get { lock (sync) return devices.Select(d => d.Name).ToList(); } }

    // Ask Windows for the paired devices and their connection state (a second or two).
    static readonly string[] Props = { "System.Devices.Aep.IsConnected", "System.Devices.Aep.DeviceAddress", "System.Devices.Aep.Category" };

    // Windows' category list ("Audio.Speakers", "Communication.Headset.Bluetooth", "Input.Gaming"...) in plain words
    static string KindOf(object? category)
    {
        string c = category is string[] arr ? string.Join(" ", arr) : category?.ToString() ?? "";
        if (c.Contains("Speakers", StringComparison.OrdinalIgnoreCase)) return "speaker";
        if (c.Contains("Headset", StringComparison.OrdinalIgnoreCase) || c.Contains("Headphones", StringComparison.OrdinalIgnoreCase)) return "headphones or earbuds";
        if (c.Contains("Gaming", StringComparison.OrdinalIgnoreCase)) return "game controller";
        if (c.Contains("Keyboard", StringComparison.OrdinalIgnoreCase)) return "keyboard";
        if (c.Contains("Mouse", StringComparison.OrdinalIgnoreCase)) return "mouse";
        return "";
    }

    // "aa:bb:cc:dd:ee:ff" or "aabbccddeeff" -> number
    static ulong ParseAddress(string? s) =>
        ulong.TryParse((s ?? "").Replace(":", "").Replace("-", ""), System.Globalization.NumberStyles.HexNumber, null, out ulong a) ? a : 0;

    static BtDevice? ToDevice(DeviceInformation info)
    {
        string name = (info.Name ?? "").Trim();
        info.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out object? addr);
        info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out object? conn);
        ulong address = ParseAddress(addr as string);
        if (address == 0)   // the device id ends in "-<address>"
        {
            int i = info.Id.LastIndexOf('-');
            if (i >= 0) address = ParseAddress(info.Id[(i + 1)..]);
        }
        info.Properties.TryGetValue("System.Devices.Aep.Category", out object? cat);
        return name.Length == 0 || address == 0 ? null : new BtDevice(name, info.Id, address, conn is true, KindOf(cat));
    }

    // Ask Windows for the paired devices and whether each is connected right now (a moment). A device that is switched off
    // is still listed: it is paired, just not connected.
    public static async Task RefreshAsync()
    {
        try
        {
            var infos = await DeviceInformation.FindAllAsync(BluetoothDevice.GetDeviceSelectorFromPairingState(true), Props);
            var found = infos.Select(ToDevice).Where(d => d != null).Select(d => d!).ToList();
            lock (sync) devices = found.GroupBy(d => d.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        }
        catch (Exception ex) { Log.Write($"bluetooth device list failed: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}"); }
    }

    internal static void SetDevicesForTest(IEnumerable<BtDevice> list) { lock (sync) devices = list.ToList(); }

    static DateTime lastRefresh = DateTime.MinValue;

    // Refresh the list in the background if it hasn't been done for a while (called when the wake word is heard)
    public static void RefreshIfStale(TimeSpan age)
    {
        if (DateTime.UtcNow - lastRefresh < age) return;
        lastRefresh = DateTime.UtcNow;
        _ = RefreshAsync();
    }

    // ---------- finding a device from what was said ----------

    // lowercase letters and digits only, numbers spelled out ("HK Onyx Studio 5" -> "hkonyxstudiofive"), so "H K onyx studio 5." matches
    static string Compact(string s) => CommandMatcher.Normalize(s).Replace(" ", "");

    static readonly Regex Verb = new(@"\b(reconnect|connect|disconnect|hook\s+up|link\s+up)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Best paired device for a sentence ("connect bluetooth to HK Onyx studio five"): the best-matching stretch of words wins.
    public static (BtDevice? Device, double Score, double Margin) Best(string said)
    {
        var tokens = CommandMatcher.Normalize(said).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        BtDevice? best = null; double s1 = 0, s2 = 0;
        foreach (var d in All)
        {
            string key = Compact(d.Name);
            if (key.Length < 3) continue;
            double score = 0;
            for (int start = 0; start < tokens.Length; start++)
            {
                string window = "";
                for (int end = start; end < tokens.Length && end < start + 7; end++)
                {
                    window += tokens[end];
                    if (window.Length < 3 || window.Length > key.Length * 1.5 + 2) { if (window.Length > key.Length * 1.5 + 2) break; continue; }
                    double s = CommandMatcher.Similarity(window, key);
                    // part of a longer name ("onyx" for "HK Onyx Studio 5"): fine if it is a distinctive 4+ letter piece
                    if (window.Length >= 4 && key.Contains(window, StringComparison.Ordinal) && window.Length >= key.Length * 0.25) s = Math.Max(s, 0.82);
                    score = Math.Max(score, s);
                }
            }
            if (score > s1) { s2 = s1; s1 = score; best = d; } else if (score > s2) s2 = score;
        }
        return (best, s1, s1 - s2);
    }

    // "connect to HK Onyx Studio 5" / "disconnect my speaker": only when a verb AND one clearly matching paired device are there.
    public static (bool Connect, BtDevice Device)? Interpret(string said)
    {
        var v = Verb.Match(said);
        if (!v.Success) return null;
        var (dev, score, margin) = Best(said);
        if (dev == null || score < 0.8 || margin < 0.05) return null;
        bool connect = !v.Value.StartsWith("disconnect", StringComparison.OrdinalIgnoreCase);
        return (connect, dev);
    }

    public static BtDevice? ByName(string name) =>
        All.FirstOrDefault(d => d.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    // ---------- connecting ----------

    // The services that carry audio to a speaker or headset. NOTE the GUID is the one Windows builds its device entry for:
    // for stereo sound that is "Audio Source" (110A, this PC is the source). Toggling 110B (the other role) does nothing -
    // checked by watching the device entry appear and disappear.
    static readonly Guid A2dp = new("0000110a-0000-1000-8000-00805f9b34fb");        // stereo audio from this PC to a speaker / headphones
    static readonly Guid Handsfree = new("0000111e-0000-1000-8000-00805f9b34fb");   // calls / microphone
    static readonly Guid Headset = new("00001108-0000-1000-8000-00805f9b34fb");     // older headset profile
    static readonly Guid[] AudioServices = { A2dp, Handsfree, Headset };

    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEMTIME { public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize; public ulong Address; public uint ulClassofDevice; public int fConnected, fRemembered, fAuthenticated;
        public SYSTEMTIME stLastSeen, stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string szName;
    }

    [StructLayout(LayoutKind.Sequential)] struct BLUETOOTH_FIND_RADIO_PARAMS { public uint dwSize; }

    [DllImport("bthprops.cpl", SetLastError = true)] static extern IntPtr BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS p, out IntPtr radio);
    [DllImport("bthprops.cpl")] static extern bool BluetoothFindRadioClose(IntPtr find);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern uint BluetoothGetDeviceInfo(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info);
    [DllImport("bthprops.cpl", SetLastError = true)] static extern uint BluetoothSetServiceState(IntPtr radio, ref BLUETOOTH_DEVICE_INFO info, ref Guid service, uint flags);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

    const uint ServiceDisable = 0, ServiceEnable = 1;

    // The result of an attempt, in plain words (for the log and the balloon)
    public sealed record ConnectResult(bool Ok, string Message);

    // is it connected right now? (asks Windows again; a device that is off or out of range is simply "not connected")
    static async Task<bool> IsConnectedAsync(BtDevice device)
    {
        try
        {
            var info = await DeviceInformation.CreateFromIdAsync(device.Id, Props);
            return info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out object? c) && c is true;
        }
        catch { return false; }
    }

    // Is this PC's Bluetooth radio switched on? If not, and asked to, switch it on and wait for the adapter to come up.
    static async Task<(bool On, bool SwitchedOn)> EnsureRadioAsync()
    {
        var access = await Radio.RequestAccessAsync();
        if (access != RadioAccessStatus.Allowed) return (false, false);
        var radio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
        if (radio == null) return (false, false);
        if (radio.State == RadioState.On) return (true, false);
        if (await radio.SetStateAsync(RadioState.On) != RadioAccessStatus.Allowed) return (false, false);
        for (int i = 0; i < 20; i++)   // the adapter needs a few seconds to be usable
        {
            await Task.Delay(500);
            if (radio.State == RadioState.On) { await Task.Delay(1500); return (true, true); }
        }
        return (false, false);
    }

    // Does Windows have a playback output for this device right now? (a connected Bluetooth speaker or headset appears as one)
    internal static async Task<bool> AudioOutputAsync(string name)
    {
        try
        {
            var outputs = await DeviceInformation.FindAllAsync(Windows.Media.Devices.MediaDevice.GetAudioRenderSelector());
            return outputs.Any(o => o.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    static bool IsAudioDevice(BtDevice d) => d.Kind is "speaker" or "headphones or earbuds" || d.Kind.Length == 0;

    // "Connected" in the sense that matters: an audio device has its sound output, anything else has a link.
    internal static async Task<bool> IsReallyConnectedAsync(BtDevice d) =>
        IsAudioDevice(d) ? await AudioOutputAsync(d.Name) : await IsConnectedAsync(d);

    // Switch the audio services of the device off and on again through the same Windows call the Bluetooth settings use.
    // With a live link this makes Windows connect the audio profile (or drop it, for a disconnect).
    internal static string ToggleServices(BtDevice device, bool leaveOn, IEnumerable<Guid>? serviceList = null)
    {
        IntPtr find = IntPtr.Zero, radio = IntPtr.Zero;
        try
        {
            var prm = new BLUETOOTH_FIND_RADIO_PARAMS { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>() };
            find = BluetoothFindFirstRadio(ref prm, out radio);
            if (find == IntPtr.Zero) return $"no adapter (error {Marshal.GetLastWin32Error()})";
            var info = new BLUETOOTH_DEVICE_INFO { dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>(), Address = device.Address, szName = "" };
            if (BluetoothGetDeviceInfo(radio, ref info) != 0) return "device unknown to Windows";
            var codes = new List<string>();
            foreach (var s in serviceList ?? AudioServices) { var g = s; codes.Add($"off:{BluetoothSetServiceState(radio, ref info, ref g, ServiceDisable)}"); }
            Thread.Sleep(400);
            if (leaveOn)
                foreach (var s in serviceList ?? AudioServices) { var g = s; codes.Add($"on:{BluetoothSetServiceState(radio, ref info, ref g, ServiceEnable)}"); }
            return string.Join(" ", codes);
        }
        finally
        {
            if (find != IntPtr.Zero) BluetoothFindRadioClose(find);
            if (radio != IntPtr.Zero) CloseHandle(radio);
        }
    }

    // Connect (or disconnect) a device that is already paired with this PC.
    public static async Task<ConnectResult> SetConnectedAsync(BtDevice device, bool connect, int timeoutSeconds = 24)
    {
        bool already = await IsReallyConnectedAsync(device);
        if (connect && already) return new(true, $"{device.Name} is already connected");
        if (!connect && !already && !await IsConnectedAsync(device)) return new(true, $"{device.Name} is already disconnected");

        string note = "";
        if (connect)
        {
            // "connect to my speaker" while Bluetooth is off: turn it on first
            var (on, switched) = await EnsureRadioAsync();
            if (!on) return new(false, "Bluetooth is off and I couldn't switch it on");
            if (switched) note = " (Bluetooth was off; I switched it on)";
        }

        var until = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        for (int attempt = 1; attempt <= 3 && DateTime.UtcNow < until; attempt++)
        {
            if (connect)
            {
                // 1. bring up a link to the device (this also tells us whether it is switched on and in range at all)
                using var link = await BluetoothDevice.FromBluetoothAddressAsync(device.Address);
                if (link == null) return new(false, $"Windows can't open {device.Name}" + note);
                var services = await link.GetRfcommServicesAsync(BluetoothCacheMode.Uncached);
                bool answered = services.Error == BluetoothError.Success || link.ConnectionStatus == BluetoothConnectionStatus.Connected;
                if (!answered) return new(false, $"{device.Name} didn't answer - is it switched on and in range?" + note);
                // 2. while the link is up, ask for the audio connection
                string codes = ToggleServices(device, leaveOn: true);
                Log.Write($"        bluetooth: attempt {attempt} for {device.Name}: {codes}");
                // 3. wait for it to show up
                for (int i = 0; i < 10 && DateTime.UtcNow < until; i++)
                {
                    await Task.Delay(700);
                    if (await IsReallyConnectedAsync(device)) return new(true, $"connected to {device.Name}" + note);
                }
            }
            else
            {
                string codes = ToggleServices(device, leaveOn: true);   // off drops the connection; on makes it usable again next time
                Log.Write($"        bluetooth: disconnect {device.Name}: {codes}");
                for (int i = 0; i < 8; i++)
                {
                    await Task.Delay(700);
                    if (!await IsReallyConnectedAsync(device)) return new(true, $"disconnected from {device.Name}");
                }
            }
        }
        return new(false, connect
            ? $"{device.Name} answered but its audio didn't connect - is it connected to another device?" + note
            : $"{device.Name} is still connected");
    }
}
