using System.Runtime.InteropServices;
using Windows.Devices.Radios;
using Windows.Media.Control;

// Built-in actions, reachable from config.json with Target = "roman:<action> [arg]".
static class SystemControl
{
    public static async Task<bool> Run(string spec)
    {
        var p = spec.Trim().ToLowerInvariant().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        string action = p.Length > 0 ? p[0] : "";
        string arg = p.Length > 1 ? p[1] : "";

        switch (action)
        {
            case "wifi-on":        return await SetRadio(RadioKind.WiFi, true);
            case "wifi-off":       return await SetRadio(RadioKind.WiFi, false);
            case "bluetooth-on":   return await SetRadio(RadioKind.Bluetooth, true);
            case "bluetooth-off":  return await SetRadio(RadioKind.Bluetooth, false);
            case "bt-connect":
            case "bt-disconnect":  return await BluetoothDevice(action == "bt-connect", arg);
            case "music-play":     return await PlayInAppleMusic(arg);
            case "volume-up":      return SetVolume(GetVolume() + 0.10f);
            case "volume-down":    return SetVolume(GetVolume() - 0.10f);
            case "volume-set":     return int.TryParse(arg, out int pct) && SetVolume(Math.Clamp(pct, 0, 100) / 100f);
            case "volume-by":      return int.TryParse(arg, out int delta) && SetVolume(GetVolume() + delta / 100f);
            case "mute-toggle":    return SetMute(!GetMute());
            case "mute":           return SetMute(true);
            case "unmute":         return SetMute(false);
            case "media-play":     return await Media("play");
            case "media-pause":    return await Media("pause");
            case "media-next":     return await Media("next");
            case "media-previous": return await Media("previous");
            default: throw new ArgumentException("Unknown action: " + spec);
        }
    }

    // ---------- Wi-Fi / Bluetooth (same radio API the Settings toggles use; no admin needed) ----------
    static async Task<bool> SetRadio(RadioKind kind, bool on)
    {
        var access = await Radio.RequestAccessAsync();
        if (access != RadioAccessStatus.Allowed)
            throw new InvalidOperationException("Windows denied radio access (Settings > Privacy & security > Radios)");

        var radios = (await Radio.GetRadiosAsync()).Where(r => r.Kind == kind).ToList();
        if (radios.Count == 0) throw new InvalidOperationException($"No {kind} radio found");

        bool ok = true;
        foreach (var r in radios)
            ok &= await r.SetStateAsync(on ? RadioState.On : RadioState.Off) == RadioAccessStatus.Allowed;
        return ok;
    }

    // is this radio switched on right now? (a routine notes it before changing it, so that it can put it back)
    public static async Task<bool> IsRadioOnAsync(RadioKind kind)
    {
        if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed) return false;
        return (await Radio.GetRadiosAsync()).Any(r => r.Kind == kind && r.State == RadioState.On);
    }

    // ---------- connect / disconnect a Bluetooth device that is already paired with this PC ----------
    static async Task<bool> BluetoothDevice(bool connect, string name)
    {
        var device = BluetoothDevices.ByName(name);
        if (device == null)
        {
            await BluetoothDevices.RefreshAsync();   // maybe it was paired after Roman started
            device = BluetoothDevices.ByName(name);
        }
        if (device == null) throw new InvalidOperationException($"no Bluetooth device called \"{name}\" is paired with this PC");
        var r = await BluetoothDevices.SetConnectedAsync(device, connect);
        Log.Write("        bluetooth: " + r.Message);
        if (!r.Ok) throw new InvalidOperationException(r.Message);   // the tray balloon shows the reason
        await BluetoothDevices.RefreshAsync();
        return true;
    }

    // ---------- "play Michael Jackson in Apple Music" ----------
    static async Task<bool> PlayInAppleMusic(string query)
    {
        var r = await AppleMusic.PlayAsync(query);
        Log.Write("        apple music: " + r.Message);
        if (!r.Ok) throw new InvalidOperationException(r.Message);   // the tray balloon shows the reason
        return true;
    }

    // ---------- play / pause / next / previous (the same session the Windows media overlay controls) ----------
    static async Task<bool> Media(string what)
    {
        var mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var s = mgr.GetCurrentSession();
        if (s == null)
        {
            if (what == "play") { MediaKey(0xB3); return true; }   // nothing registered: let the media key try
            return false;
        }
        var status = s.GetPlaybackInfo().PlaybackStatus;
        bool playing = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        switch (what)
        {
            case "pause":
                if (!playing) return true;                    // already not playing: nothing to do
                if (await s.TryPauseAsync()) return true;
                MediaKey(0xB3); return true;                  // app ignores the request: press the media key instead
            case "play":
                if (playing) return true;
                if (await s.TryPlayAsync()) return true;
                MediaKey(0xB3); return true;
            case "next":     return await s.TrySkipNextAsync();
            case "previous": return await s.TrySkipPreviousAsync();
            default:         return false;
        }
    }

    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    static void MediaKey(byte vk) { keybd_event(vk, 0, 1, UIntPtr.Zero); keybd_event(vk, 0, 1 | 2, UIntPtr.Zero); }

    // ---------- volume (Core Audio, default playback device) ----------
    public static float GetVolume()
    {
        var v = Endpoint();
        try { Check(v.GetMasterVolumeLevelScalar(out float level)); return level; }
        finally { Marshal.ReleaseComObject(v); }
    }

    public static bool GetMute()
    {
        var v = Endpoint();
        try { Check(v.GetMute(out bool m)); return m; }
        finally { Marshal.ReleaseComObject(v); }
    }

    public static bool SetVolume(float level)
    {
        level = Math.Clamp(level, 0f, 1f);
        var v = Endpoint();
        try
        {
            var ctx = Guid.Empty;
            Check(v.SetMasterVolumeLevelScalar(level, ref ctx));
            if (level > 0f) Check(v.SetMute(false, ref ctx));
            return true;
        }
        finally { Marshal.ReleaseComObject(v); }
    }

    public static bool SetMute(bool mute)
    {
        var v = Endpoint();
        try { var ctx = Guid.Empty; Check(v.SetMute(mute, ref ctx)); return true; }
        finally { Marshal.ReleaseComObject(v); }
    }

    static void Check(int hr) { if (hr != 0) Marshal.ThrowExceptionForHR(hr); }

    static IAudioEndpointVolume Endpoint()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            Check(enumerator.GetDefaultAudioEndpoint(0 /* render */, 1 /* multimedia */, out IMMDevice dev));
            try
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                Check(dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object o));
                return (IAudioEndpointVolume)o;
            }
            finally { Marshal.ReleaseComObject(dev); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);   // slot order matters
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams,
                                   [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        // slots 0-12, in vtable order (unused ones are placeholders)
        [PreserveSig] int RegisterControlChangeNotify(IntPtr p);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr p);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float db, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
}
