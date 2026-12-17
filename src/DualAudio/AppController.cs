using System.Reflection;
using System.Text.Json;
using DualAudio.Audio;
using DualAudio.Interop;
using DualAudio.UI;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace DualAudio;

/// <summary>
/// The app itself: owns settings, the mirroring engine, device lists, per-app routing and the
/// notification-area icon. The window (<see cref="GlassWindow"/>) is created only while it is shown
/// and talks to this class with small JSON messages (see Web/app.js for the other side).
/// Everything here runs on the UI thread.
/// </summary>
internal sealed class AppController : ApplicationContext
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly AppSettings _settings;
    private readonly MirrorEngine _engine = new();
    private readonly DeviceWatcher? _watcher;
    private readonly Control _ui = new();
    private readonly Icon _icon;
    private readonly bool _devTools;
    private readonly string _version;

    private readonly NotifyIcon _tray;
    private readonly ToolStripMenuItem _trayToggle;
    private readonly System.Windows.Forms.Timer _statusTimer = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _refreshDebounce = new() { Interval = 600 };
    private readonly System.Windows.Forms.Timer _saveDebounce = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _geometryDebounce = new() { Interval = 30 };

    private AppAudioRouter? _router;
    private string? _routerError;
    private GlassWindow? _window;
    private string? _pendingPage;
    private readonly List<(string Text, string Kind)> _pendingToasts = [];

    private List<AudioEndpoint> _render = [];
    private List<AudioEndpoint> _capture = [];
    private List<BluetoothAudioDevice> _bluetooth = [];
    private readonly HashSet<string> _btBusy = [];
    private bool _mirrorBusy;
    private bool _exiting;
    private bool _showAllApps;

    private string _effect = WindowEffects.Solid;
    private bool _light;
    private string? _wallpaperUrl;
    private bool _wallpaperLoaded;

    private MMDevice? _meterDevice;
    private string? _meterDeviceId;
    private readonly Dictionary<string, string?> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    public AppController(bool startHidden, EventWaitHandle showSignal, bool devTools)
    {
        _devTools = devTools;
        _settings = AppSettings.Load();
        _icon = LoadAppIcon();
        _version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "";
        _ = _ui.Handle; // a hidden window, so BeginInvoke works before any form exists

        _trayToggle = new ToolStripMenuItem("Start sharing", null, async (_, _) => await ToggleMirroringAsync());
        var menu = new ContextMenuStrip();
        menu.Items.Add(new ToolStripMenuItem("Open DualAudio", null, (_, _) => ShowWindow()) { Font = new Font(menu.Font, FontStyle.Bold) });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_trayToggle);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(new ToolStripMenuItem("Exit", null, (_, _) => ExitApplication()));
        _tray = new NotifyIcon { Icon = _icon, Text = "DualAudio", Visible = true, ContextMenuStrip = menu };
        _tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowWindow(); };

        try
        {
            _watcher = new DeviceWatcher();
            _watcher.Changed += () => Post(() => { _refreshDebounce.Stop(); _refreshDebounce.Start(); });
        }
        catch (Exception ex)
        {
            Log.Write("Device notifications unavailable", ex);
        }

        _refreshDebounce.Tick += (_, _) => { _refreshDebounce.Stop(); RefreshDevices(); };
        _saveDebounce.Tick += (_, _) => { _saveDebounce.Stop(); _settings.Save(); };
        _geometryDebounce.Tick += (_, _) => { _geometryDebounce.Stop(); SendGeometry(); };
        _statusTimer.Tick += (_, _) => SendStatus();
        _statusTimer.Start();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Application.ApplicationExit += (_, _) => Shutdown();

        ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => Post(() => ShowWindow()), null, Timeout.Infinite, false);
        StartupRegistration.Refresh();

        Post(() => Initialize(startHidden));
    }

    private void Initialize(bool startHidden)
    {
        _router = AppAudioRouter.TryCreate(out _routerError);
        if (_router == null) Log.Write("Per-app routing unavailable: " + _routerError);
        RefreshDevices();
        UpdateTray();

        if (_settings.AutoStartMirroring && EnabledOutputs().Any())
            _ = StartMirroringAsync(showProblems: !startHidden);

        if (!startHidden) ShowWindow();
    }

    // =====================================================================================
    // Window
    // =====================================================================================

    private void ShowWindow(string? page = null)
    {
        if (_exiting) return;
        if (page != null) _pendingPage = page;

        if (_window == null || _window.IsDisposed)
        {
            UpdateLook();
            var window = new GlassWindow(_icon, _settings, _devTools);
            window.ApplyLook(_effect, _light);
            window.MessageReceived += OnMessage;
            window.Moved += () =>
            {
                if (_effect != WindowEffects.Mica) return;
                _geometryDebounce.Stop();
                _geometryDebounce.Start();
            };
            window.FormClosing += OnWindowClosing;
            window.FormClosed += (sender, _) =>
            {
                if (ReferenceEquals(sender, _window)) _window = null;
                _statusTimer.Interval = 1000;
            };
            _window = window;
            _statusTimer.Interval = 100;
            window.Show();
        }
        else
        {
            if (_window.WindowState == FormWindowState.Minimized) _window.WindowState = FormWindowState.Normal;
            _window.Show();
            _window.Activate();
            if (page != null && _window.IsReady) SendPage();
        }
        NativeMethods.SetForegroundWindow(_window.Handle);
    }

    private void OnWindowClosing(object? sender, FormClosingEventArgs e)
    {
        if (sender is not GlassWindow window) return;
        window.SaveBounds(_settings);
        ScheduleSave();
        if (_exiting) return;

        if (e.CloseReason == CloseReason.UserClosing && _settings.CloseToTray)
        {
            // The window closes completely (freeing the browser engine); the app keeps running in the tray.
            if (!_settings.TrayHintShown)
            {
                _settings.TrayHintShown = true;
                _tray.ShowBalloonTip(4000, "DualAudio is still running",
                    "It keeps sharing sound in the background. Right-click the icon here to exit.", ToolTipIcon.Info);
            }
            return;
        }

        Post(ExitApplication);
    }

    private void OnPageReady()
    {
        _statusTimer.Interval = 100;
        PushState();
        SendWallpaper();
        SendPage();
        foreach (var (text, kind) in _pendingToasts) Toast(text, kind);
        _pendingToasts.Clear();
        SendStatus();
    }

    private void SendPage()
    {
        string page = _pendingPage ?? _settings.LastPage ??
                      (_bluetooth.Count(d => d.IsConnected) >= 2 || EnabledOutputs().Any() ? "share" : "devices");
        _pendingPage = null;
        Send(new { type = "page", page });
    }

    private void UpdateLook()
    {
        _light = WindowEffects.AppsUseLightTheme;
        _effect = WindowEffects.Resolve(_settings.GlassMode);
    }

    private void ApplyLookChange()
    {
        string effect = _effect;
        bool light = _light;
        UpdateLook();
        if (_window == null || _window.IsDisposed) return;
        if (effect != _effect || light != _light) _window.ApplyLook(_effect, _light);
        PushState();
        SendWallpaper();
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        Post(() =>
        {
            if (e.Category == UserPreferenceCategory.Desktop) _wallpaperLoaded = false;
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color
                or UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Desktop)
                ApplyLookChange();
        });
    }

    private void SendWallpaper()
    {
        if (_window is not { IsReady: true } || _effect != WindowEffects.Mica) return;
        if (!_wallpaperLoaded)
        {
            _wallpaperUrl = WindowEffects.LoadWallpaperDataUrl();
            _wallpaperLoaded = true;
        }
        var p = _window.GetPlacement();
        Send(new { type = "wallpaper", url = _wallpaperUrl, monitor = new { w = p.MonitorWidth, h = p.MonitorHeight }, x = p.X, y = p.Y });
    }

    private void SendGeometry()
    {
        if (_window is not { IsReady: true } || _effect != WindowEffects.Mica) return;
        var p = _window.GetPlacement();
        Send(new { type = "geometry", monitor = new { w = p.MonitorWidth, h = p.MonitorHeight }, x = p.X, y = p.Y });
    }

    // =====================================================================================
    // Messages from the page
    // =====================================================================================

    private void OnMessage(JsonElement m)
    {
        string type = Str(m, "type") ?? "";
        try
        {
            switch (type)
            {
                case "ready": OnPageReady(); break;
                case "refresh": RefreshDevices(); break;
                case "page":
                    string? page = Str(m, "page");
                    if (page is "devices" or "share" or "apps" or "settings") _settings.LastPage = page;
                    break;
                case "bt": _ = ConnectBluetoothAsync(Str(m, "key") ?? "", Bool(m, "connect")); break;
                case "mirror.toggle": _ = ToggleMirroringAsync(); break;
                case "source": SetSource(Str(m, "id"), Bool(m, "loopback")); break;
                case "makeDefault": MakeSourceDefault(); break;
                case "output": UpdateOutput(m); break;
                case "buffer": SetBuffer(Int(m, "ms")); break;
                case "apps.refresh": _showAllApps = Bool(m, "showAll"); SendApps(); break;
                case "apps.set": SetAppOutput(Int(m, "pid"), Str(m, "deviceId")); break;
                case "apps.reset": ResetApps(); break;
                case "option": SetOption(Str(m, "name"), Bool(m, "value")); break;
                case "glass":
                    _settings.GlassMode = Str(m, "mode") is "acrylic" or "mica" or "solid" ? Str(m, "mode")! : WindowEffects.Auto;
                    ScheduleSave();
                    ApplyLookChange();
                    break;
                case "open": Open(Str(m, "target")); break;
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Handling '{type}' failed", ex);
            Toast("Something went wrong: " + ex.Message, "bad");
        }
    }

    private static string? Str(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static int Int(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d) ? (int)Math.Round(d) : 0;

    // =====================================================================================
    // State sent to the page
    // =====================================================================================

    private void PushState()
    {
        if (_window is not { IsReady: true }) return;
        EnsureSource();
        bool showHandsFree = _settings.ShowHandsFreeEndpoints;

        var sources = SourceCandidates().Select(x =>
        {
            var (title, sub) = Display(x.Endpoint);
            return new
            {
                id = x.Endpoint.Id, title, sub, loopback = x.Loopback, isDefault = x.Endpoint.IsDefault,
                isBluetooth = x.Endpoint.IsBluetooth, connected = x.Endpoint.IsActive,
            };
        }).ToList();

        var outputs = WantedOutputs().Select(e =>
        {
            var (title, sub) = Display(e);
            var setting = _settings.GetOutput(e.Id);
            return new
            {
                id = e.Id, title, sub, isBluetooth = e.IsBluetooth, isDefault = e.IsDefault, connected = e.IsActive,
                enabled = setting.Enabled, volume = setting.VolumePercent, delay = setting.DelayMs, isSource = IsSource(e.Id),
            };
        }).ToList();

        Send(new
        {
            type = "state",
            theme = _light ? "light" : "dark",
            glass = _effect,
            glassSetting = _settings.GlassMode ?? WindowEffects.Auto,
            acrylicSupported = WindowEffects.AcrylicSupported,
            transparency = WindowEffects.TransparencyEnabled,
            bluetooth = _bluetooth.Select(d => new
            {
                key = d.Key, name = d.Name, connected = d.IsConnected, profiles = d.Profiles, canControl = d.KsFilterIds.Count > 0,
            }),
            sources,
            source = _settings.SourceDeviceId == null ? null : new { id = _settings.SourceDeviceId, loopback = _settings.SourceIsLoopback },
            outputs,
            mirror = new { running = _engine.IsRunning, bufferMs = _settings.BufferMs },
            options = new
            {
                closeToTray = _settings.CloseToTray,
                startWithWindows = SafeStartupEnabled(),
                autoStart = _settings.AutoStartMirroring,
                showHandsFree,
            },
            apps = new { available = _router != null, error = _routerError },
            version = _version,
        });
    }

    private void SendStatus()
    {
        bool visible = _window is { IsReady: true, Visible: true } && _window.WindowState != FormWindowState.Minimized;
        if (!visible)
        {
            if (_engine.IsRunning) _engine.GetStatus(); // keeps the peak value fresh
            return;
        }

        if (_engine.IsRunning)
        {
            var st = _engine.GetStatus();
            Send(new
            {
                type = "status",
                running = true,
                peak = st.Peak,
                source = new { active = st.SourceActive, silent = st.SourceSilent, message = st.SourceActive ? null : st.SourceMessage },
                outputs = st.Outputs.Select(o => new
                {
                    id = o.DeviceId, state = o.State.ToString(), message = o.Message,
                    bufferedMs = Math.Round(o.BufferedMs, 1), buffering = o.IsBuffering,
                }),
            });
        }
        else
        {
            Send(new
            {
                type = "status",
                running = false,
                peak = ReadSourcePeak(),
                source = new { active = true, silent = false, message = (string?)null },
                outputs = Array.Empty<object>(),
            });
        }
    }

    private float ReadSourcePeak()
    {
        string? id = _settings.SourceDeviceId;
        if (id != _meterDeviceId)
        {
            _meterDevice?.Dispose();
            _meterDevice = null;
            _meterDeviceId = id;
            if (id != null)
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    _meterDevice = enumerator.GetDevice(id);
                }
                catch
                {
                    _meterDevice = null;
                }
            }
        }

        try
        {
            return _meterDevice?.AudioMeterInformation.MasterPeakValue ?? 0;
        }
        catch
        {
            _meterDevice?.Dispose();
            _meterDevice = null; // disconnected; reopened after the next device refresh
            return 0;
        }
    }

    private void Toast(string text, string kind = "info")
    {
        if (_window is { IsReady: true }) Send(new { type = "toast", text, kind });
        else if (_window != null) _pendingToasts.Add((text, kind));
    }

    private void Send(object message)
    {
        if (_window is not { IsReady: true }) return;
        _window.Post(JsonSerializer.Serialize(message, JsonOptions));
    }

    // =====================================================================================
    // Devices
    // =====================================================================================

    private void RefreshDevices(bool push = true)
    {
        _meterDeviceId = null; // reopen the level-meter device (it may have reconnected)
        try
        {
            _render = DeviceCatalog.GetEndpoints(DataFlow.Render, includeDisconnectedBluetooth: true);
            _capture = DeviceCatalog.GetEndpoints(DataFlow.Capture, includeDisconnectedBluetooth: false);
            _bluetooth = DeviceCatalog.GroupBluetoothDevices(_render);
        }
        catch (Exception ex)
        {
            Log.Write("Enumerating devices failed", ex);
            Toast("Couldn't list audio devices: " + ex.Message, "bad");
            return;
        }

        SyncEngineOutputs();
        if (push) PushState();
    }

    /// <summary>While sharing, makes the engine follow devices that appear or disappear.</summary>
    private void SyncEngineOutputs()
    {
        if (!_engine.IsRunning) return;
        var status = _engine.GetStatus();
        var wanted = EnabledOutputs().ToList();
        foreach (var config in wanted)
        {
            if (!status.Outputs.Any(o => Same(o.DeviceId, config.DeviceId)))
                _ = Task.Run(() => _engine.AddOrUpdateOutput(config));
        }
        foreach (var output in status.Outputs)
        {
            if (!wanted.Any(c => Same(c.DeviceId, output.DeviceId)))
            {
                string id = output.DeviceId;
                _ = Task.Run(() => _engine.RemoveOutput(id));
            }
        }
    }

    private IEnumerable<AudioEndpoint> WantedOutputs() =>
        _render.Where(e => (e.IsActive || e.IsBluetooth) && (!e.IsHandsFree || _settings.ShowHandsFreeEndpoints));

    private IEnumerable<OutputConfig> EnabledOutputs() =>
        WantedOutputs()
            .Where(e => _settings.GetOutput(e.Id).Enabled && !IsSource(e.Id))
            .Select(e =>
            {
                var s = _settings.GetOutput(e.Id);
                return new OutputConfig(e.Id, e.Name, s.VolumePercent / 100f, s.DelayMs);
            });

    private bool IsSource(string id) => _settings.SourceIsLoopback && Same(id, _settings.SourceDeviceId);

    private IEnumerable<(AudioEndpoint Endpoint, bool Loopback)> SourceCandidates()
    {
        foreach (var e in _render.Where(e => !e.IsHandsFree || _settings.ShowHandsFreeEndpoints || Same(e.Id, _settings.SourceDeviceId)))
            yield return (e, true);
        foreach (var e in _capture)
            yield return (e, false);
    }

    /// <summary>Keeps the chosen source valid: falls back to the Windows default when it vanished.</summary>
    private void EnsureSource()
    {
        var candidates = SourceCandidates().ToList();
        if (candidates.Any(c => Same(c.Endpoint.Id, _settings.SourceDeviceId) && c.Loopback == _settings.SourceIsLoopback)) return;
        var pick = candidates.FirstOrDefault(c => c.Loopback && c.Endpoint.IsDefault);
        if (pick.Endpoint == null) pick = candidates.FirstOrDefault();
        if (pick.Endpoint == null) return;
        _settings.SourceDeviceId = pick.Endpoint.Id;
        _settings.SourceIsLoopback = pick.Loopback;
        ScheduleSave();
    }

    /// <summary>"Headphones (WH-1000XM5)" → title "WH-1000XM5", sub "Headphones"; "Speakers (Realtek Audio)" → the other way round.</summary>
    private static (string Title, string Sub) Display(AudioEndpoint e)
    {
        string name = e.Name;
        string prefix = name, inner = "";
        int open = name.IndexOf(" (", StringComparison.Ordinal);
        if (open > 0 && name.EndsWith(')'))
        {
            prefix = name[..open];
            inner = name[(open + 2)..^1];
        }

        if (e.IsBluetooth)
        {
            string title = DeviceCatalog.CleanBluetoothName(e);
            string sub = prefix == name || prefix == title ? "" : prefix;
            if (e.IsHandsFree) sub = sub.Length == 0 ? "Hands-free (calls)" : sub + " · hands-free";
            return (title, sub);
        }
        if (inner.Length > 0) return (prefix, inner);
        return (name, e.DeviceName != name ? e.DeviceName : "");
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // =====================================================================================
    // Bluetooth
    // =====================================================================================

    private async Task ConnectBluetoothAsync(string key, bool connect)
    {
        var device = _bluetooth.FirstOrDefault(d => d.Key == key);
        if (device == null || _btBusy.Contains(key))
        {
            Send(new { type = "btResult", key, ok = false });
            return;
        }
        if (device.KsFilterIds.Count == 0)
        {
            Send(new { type = "btResult", key, ok = false });
            Toast($"{device.Name} can't be controlled from here — use Windows Bluetooth settings.", "warn");
            return;
        }

        _btBusy.Add(key);
        bool ok = false;
        try
        {
            var ids = device.KsFilterIds;
            await Task.Run(() =>
            {
                if (connect) BluetoothAudio.Connect(ids);
                else BluetoothAudio.Disconnect(ids);
            });

            // Windows needs a moment; device notifications refresh the list, but poll as a fallback.
            for (int i = 0; i < 20 && !_exiting; i++)
            {
                await Task.Delay(500);
                RefreshDevices();
                var now = _bluetooth.FirstOrDefault(d => d.Key == key);
                if (now != null && now.IsConnected == connect) { ok = true; break; }
            }

            if (ok)
                Toast($"{device.Name} {(connect ? "connected" : "disconnected")}.", "good");
            else
                Toast(connect
                    ? $"Windows hasn't connected {device.Name} yet. Make sure it's switched on, nearby and not connected to a phone, then try again."
                    : $"{device.Name} is still connected. Try again, or switch it off.", "warn");
        }
        catch (Exception ex)
        {
            Log.Write("Bluetooth connect/disconnect failed", ex);
            Toast($"Couldn't {(connect ? "connect" : "disconnect")} {device.Name}: {ex.Message}", "bad");
        }
        finally
        {
            _btBusy.Remove(key);
            Send(new { type = "btResult", key, ok });
            PushState();
        }
    }

    // =====================================================================================
    // Listen together (mirroring)
    // =====================================================================================

    private async Task ToggleMirroringAsync()
    {
        if (_mirrorBusy) return;
        if (!_engine.IsRunning)
        {
            await StartMirroringAsync(showProblems: true);
            return;
        }

        _mirrorBusy = true;
        try
        {
            await Task.Run(_engine.Stop);
            _settings.WasMirroring = false;
            ScheduleSave();
        }
        finally
        {
            _mirrorBusy = false;
            UpdateTray();
            PushState();
        }
    }

    private async Task StartMirroringAsync(bool showProblems)
    {
        if (_mirrorBusy) return;
        EnsureSource();
        string? sourceId = _settings.SourceDeviceId;
        var outputs = EnabledOutputs().ToList();
        string? problem = sourceId == null ? "Choose which device's sound to copy first."
            : outputs.Count == 0 ? "Switch on at least one device under “Play it on”." : null;
        if (problem != null)
        {
            if (showProblems)
            {
                ShowWindow("share");
                Toast(problem, "warn");
            }
            PushState();
            return;
        }

        _mirrorBusy = true;
        bool loopback = _settings.SourceIsLoopback;
        int buffer = _settings.BufferMs;
        try
        {
            await Task.Run(() => _engine.Start(sourceId!, loopback, outputs, buffer));
            _settings.WasMirroring = true;
            ScheduleSave();
        }
        catch (Exception ex)
        {
            Log.Write("Starting failed", ex);
            Toast("Couldn't start sharing: " + ex.Message, "bad");
        }
        finally
        {
            _mirrorBusy = false;
            UpdateTray();
            PushState();
        }
    }

    private void SetSource(string? id, bool loopback)
    {
        if (id == null || !SourceCandidates().Any(c => Same(c.Endpoint.Id, id) && c.Loopback == loopback)) return;
        bool changed = !Same(id, _settings.SourceDeviceId) || loopback != _settings.SourceIsLoopback;
        _settings.SourceDeviceId = id;
        _settings.SourceIsLoopback = loopback;
        ScheduleSave();
        PushState();
        if (changed && _engine.IsRunning) _ = StartMirroringAsync(showProblems: true);
    }

    private void MakeSourceDefault()
    {
        string? id = _settings.SourceDeviceId;
        if (id == null || !_settings.SourceIsLoopback) return;
        try
        {
            DefaultAudioDevice.Set(id);
            var endpoint = _render.FirstOrDefault(e => Same(e.Id, id));
            Toast($"Windows now plays to {(endpoint != null ? Display(endpoint).Title : "this device")}. Apps using the default device are heard on every device you switched on.", "good");
            RefreshDevices();
        }
        catch (Exception ex)
        {
            Log.Write("Changing the default device failed", ex);
            Toast("Couldn't change the Windows default device: " + ex.Message, "bad");
        }
    }

    private void UpdateOutput(JsonElement m)
    {
        string? id = Str(m, "id");
        if (id == null) return;
        var setting = _settings.GetOutput(id);

        if (m.TryGetProperty("enabled", out _))
        {
            setting.Enabled = Bool(m, "enabled");
            if (_engine.IsRunning)
            {
                var endpoint = _render.FirstOrDefault(e => Same(e.Id, id));
                if (setting.Enabled && endpoint != null)
                {
                    var config = new OutputConfig(id, endpoint.Name, setting.VolumePercent / 100f, setting.DelayMs);
                    _ = Task.Run(() => _engine.AddOrUpdateOutput(config));
                }
                else
                {
                    _ = Task.Run(() => _engine.RemoveOutput(id));
                }
            }
            PushState();
        }
        if (m.TryGetProperty("volume", out _))
        {
            setting.VolumePercent = Math.Clamp(Int(m, "volume"), 0, 150);
            _engine.SetVolume(id, setting.VolumePercent / 100f);
        }
        if (m.TryGetProperty("delay", out _))
        {
            setting.DelayMs = Math.Clamp(Int(m, "delay"), 0, 1500);
            _engine.SetDelay(id, setting.DelayMs);
        }
        ScheduleSave();
    }

    private void SetBuffer(int ms)
    {
        _settings.BufferMs = Math.Clamp(ms, 20, 500);
        _engine.SetBufferMs(_settings.BufferMs);
        ScheduleSave();
    }

    private void UpdateTray()
    {
        bool running = _engine.IsRunning;
        _trayToggle.Text = running ? "Stop sharing" : "Start sharing";
        _tray.Text = running ? "DualAudio — sharing sound" : "DualAudio";
    }

    // =====================================================================================
    // App routing
    // =====================================================================================

    private void SendApps()
    {
        List<AudioApp> apps;
        try
        {
            apps = AudioSessionScanner.Scan(_showAllApps);
        }
        catch (Exception ex)
        {
            Log.Write("Listing apps failed", ex);
            Toast("Couldn't list apps: " + ex.Message, "bad");
            apps = [];
        }

        var items = apps.Select(a => new
        {
            pid = a.ProcessId,
            name = a.DisplayName,
            exe = a.ExePath != null ? Path.GetFileName(a.ExePath) : a.ProcessName + ".exe",
            playing = a.IsPlaying,
            deviceId = KnownId(SafeGetAppOutput(a.ProcessId)),
            icon = GetIconDataUrl(a.ExePath),
        }).ToList();

        var choices = _render
            .Where(e => e.IsActive && (!e.IsHandsFree || _settings.ShowHandsFreeEndpoints))
            .Select(e =>
            {
                var (title, sub) = Display(e);
                return new { id = e.Id, title, sub, isBluetooth = e.IsBluetooth };
            }).ToList();
        foreach (var id in items.Select(i => i.deviceId).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (choices.Any(c => Same(c.id, id))) continue;
            var known = _render.FirstOrDefault(e => Same(e.Id, id));
            choices.Add(new
            {
                id,
                title = known != null ? Display(known).Title : "Unknown device",
                sub = "Not connected",
                isBluetooth = known?.IsBluetooth ?? false,
            });
        }

        Send(new { type = "apps", items, choices });
    }

    private string? KnownId(string? id) => id == null ? null : _render.FirstOrDefault(e => Same(e.Id, id))?.Id ?? id;

    private string? SafeGetAppOutput(int processId)
    {
        try { return _router?.GetAppOutput(processId); }
        catch { return null; }
    }

    private void SetAppOutput(int pid, string? deviceId)
    {
        if (_router == null) return;
        string name = "The app";
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            name = process.ProcessName;
        }
        catch
        {
            // closed
        }

        try
        {
            _router.SetAppOutput(pid, string.IsNullOrEmpty(deviceId) ? null : deviceId);
            var endpoint = deviceId == null ? null : _render.FirstOrDefault(e => Same(e.Id, deviceId));
            Toast(deviceId == null ? $"{name} follows the Windows default again."
                : $"{name} now plays on {(endpoint != null ? Display(endpoint).Title : "the chosen device")}.", "good");
        }
        catch (Exception ex)
        {
            Log.Write($"Routing {name} failed", ex);
            Toast($"Couldn't change {name}: {ex.Message}. Has it closed?", "bad");
        }
        SendApps();
    }

    private void ResetApps()
    {
        if (_router == null) return;
        try
        {
            _router.ResetAll();
            Toast("All apps follow the Windows default device again.", "good");
        }
        catch (Exception ex)
        {
            Log.Write("Resetting apps failed", ex);
            Toast("Couldn't reset apps: " + ex.Message, "bad");
        }
        SendApps();
    }

    private string? GetIconDataUrl(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        if (_iconCache.TryGetValue(exePath, out var cached)) return cached;
        string? url = null;
        try
        {
            using var icon = Icon.ExtractAssociatedIcon(exePath);
            if (icon != null)
            {
                using var bitmap = icon.ToBitmap();
                using var stream = new MemoryStream();
                bitmap.Save(stream, System.Drawing.Imaging.ImageFormat.Png);
                url = "data:image/png;base64," + Convert.ToBase64String(stream.ToArray());
            }
        }
        catch
        {
            // no icon
        }
        _iconCache[exePath] = url;
        return url;
    }

    // =====================================================================================
    // Settings & links
    // =====================================================================================

    private void SetOption(string? name, bool value)
    {
        switch (name)
        {
            case "closeToTray": _settings.CloseToTray = value; break;
            case "autoStart": _settings.AutoStartMirroring = value; break;
            case "showHandsFree":
                _settings.ShowHandsFreeEndpoints = value;
                ScheduleSave();
                RefreshDevices();
                return;
            case "startWithWindows":
                try
                {
                    StartupRegistration.SetEnabled(value);
                }
                catch (Exception ex)
                {
                    Log.Write("Changing the startup setting failed", ex);
                    Toast("Couldn't change the startup setting: " + ex.Message, "bad");
                }
                break;
        }
        ScheduleSave();
        PushState();
    }

    private static bool SafeStartupEnabled()
    {
        try { return StartupRegistration.IsEnabled; }
        catch { return false; }
    }

    private static void Open(string? target)
    {
        switch (target)
        {
            case "bluetooth": GlassWindow.OpenExternal("ms-settings:bluetooth"); break;
            case "sound": GlassWindow.OpenExternal("ms-settings:sound"); break;
            case "appVolume": GlassWindow.OpenExternal("ms-settings:apps-volume"); break;
            case "soundPanel":
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("control.exe", "mmsys.cpl") { UseShellExecute = true }); }
                catch (Exception ex) { Log.Write("Opening the Sound control panel failed", ex); }
                break;
            case "logs":
                Directory.CreateDirectory(AppSettings.Folder);
                GlassWindow.OpenExternal(AppSettings.Folder);
                break;
            case "vbcable": GlassWindow.OpenExternal("https://vb-audio.com/Cable/"); break;
        }
    }

    // =====================================================================================
    // Lifetime
    // =====================================================================================

    private void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        if (_window is { IsDisposed: false } window)
        {
            window.SaveBounds(_settings);
            window.Close();
        }
        Shutdown();
        ExitThread();
    }

    private bool _shutDown;

    private void Shutdown()
    {
        if (_shutDown) return;
        _shutDown = true;
        _exiting = true;
        _statusTimer.Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _settings.WasMirroring = _engine.IsRunning;
        _settings.Save();
        _tray.Visible = false;
        _engine.Dispose();
        _watcher?.Dispose();
        _router?.Dispose();
        _meterDevice?.Dispose();
        _tray.Dispose();
    }

    private void ScheduleSave()
    {
        _saveDebounce.Stop();
        _saveDebounce.Start();
    }

    private void Post(Action action)
    {
        try
        {
            if (!_ui.IsDisposed) _ui.BeginInvoke(action);
        }
        catch
        {
            // shutting down
        }
    }

    private static Icon LoadAppIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DualAudio.app.ico");
            if (stream != null) return new Icon(stream);
        }
        catch
        {
            // fall back
        }
        return SystemIcons.Application;
    }
}
