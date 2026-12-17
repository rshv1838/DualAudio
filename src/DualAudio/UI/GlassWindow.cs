using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DualAudio.UI;

/// <summary>
/// The main window: a WebView2 page (Web/index.html, app.css, app.js — embedded in the exe) drawn
/// over Windows' acrylic "frosted glass" backdrop. All logic lives in <see cref="AppController"/>;
/// this class only hosts the page and passes JSON messages both ways.
/// </summary>
internal sealed class GlassWindow : Form
{
    private const int BaseWidth = 1240, BaseHeight = 800, MinWidth = 820, MinHeight = 580;

    private readonly WebView2 _web;
    private readonly bool _devTools;
    private string _effect = WindowEffects.Solid;
    private bool _light;
    private bool _ready;
    private bool _loadingPage;

    /// <summary>A message from the page (already parsed).</summary>
    public event Action<JsonElement>? MessageReceived;

    /// <summary>Raised (throttled by the caller) when the window moves, for the wallpaper effect.</summary>
    public event Action? Moved;

    public GlassWindow(Icon icon, AppSettings settings, bool devTools)
    {
        _devTools = devTools;
        Text = "DualAudio";
        Icon = icon;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = false;
        BackColor = Color.Black;
        PlaceWindow(settings);

        _web = new WebView2 { Dock = DockStyle.Fill, BackColor = Color.Black };
        Controls.Add(_web);

        Move += (_, _) => Moved?.Invoke();
        Resize += (_, _) => Moved?.Invoke();
        DpiChanged += (_, e) => MinimumSize = Scaled(MinWidth, MinHeight, e.DeviceDpiNew);
    }

    public bool IsReady => _ready && _web.CoreWebView2 != null;

    /// <summary>Applies the glass effect (acrylic/mica/solid) and light/dark colours.</summary>
    public void ApplyLook(string effect, bool light)
    {
        _effect = effect;
        _light = light;
        bool glass = effect == WindowEffects.Acrylic;
        var page = WindowEffects.PageColor(light);
        BackColor = glass ? Color.Black : page;
        _web.BackColor = BackColor;
        try
        {
            // Transparent: the page draws its own translucent layers over the acrylic backdrop.
            _web.DefaultBackgroundColor = glass ? Color.Transparent : page;
        }
        catch (Exception ex)
        {
            Log.Write("Setting the page background failed", ex);
        }
        if (IsHandleCreated) WindowEffects.Apply(Handle, effect, light);
    }

    /// <summary>Sends a message to the page (ignored until it has loaded).</summary>
    public void Post(string json)
    {
        if (!IsReady) return;
        try
        {
            _web.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            Log.Write("Posting to the page failed", ex);
        }
    }

    /// <summary>Window position inside its monitor, in physical pixels (for the CSS wallpaper blur).</summary>
    public (int X, int Y, int MonitorWidth, int MonitorHeight) GetPlacement()
    {
        var screen = Screen.FromHandle(Handle);
        var origin = _web.PointToScreen(Point.Empty);
        return (origin.X - screen.Bounds.X, origin.Y - screen.Bounds.Y, screen.Bounds.Width, screen.Bounds.Height);
    }

    /// <summary>Normal (non-maximised) bounds for next time.</summary>
    public void SaveBounds(AppSettings settings)
    {
        var bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        float k = DeviceDpi / 96f;
        settings.Window = new WindowPlacement
        {
            X = bounds.X,
            Y = bounds.Y,
            Width = (int)Math.Round(bounds.Width / k),
            Height = (int)Math.Round(bounds.Height / k),
            Maximized = WindowState == FormWindowState.Maximized,
        };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        WindowEffects.Apply(Handle, _effect, _light);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        await InitializeWebViewAsync();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            string dataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualAudio", "WebView2");
            var options = new CoreWebView2EnvironmentOptions { AreBrowserExtensionsEnabled = false };
            var environment = await CoreWebView2Environment.CreateAsync(null, dataFolder, options);
            await _web.EnsureCoreWebView2Async(environment);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            ShowRuntimeMissing();
            return;
        }
        catch (Exception ex)
        {
            Log.Write("Starting WebView2 failed", ex);
            ShowRuntimeMissing(ex.Message);
            return;
        }

        var core = _web.CoreWebView2;
        var s = core.Settings;
        s.AreDevToolsEnabled = _devTools;
        s.AreDefaultContextMenusEnabled = _devTools;
        s.AreBrowserAcceleratorKeysEnabled = _devTools;
        s.IsZoomControlEnabled = false;
        s.IsPinchZoomEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsSwipeNavigationEnabled = false;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsBuiltInErrorPageEnabled = false;

        core.NavigationStarting += (_, args) =>
        {
            // Only our own page may load inside the window; anything else opens in the browser.
            if (_loadingPage)
            {
                _loadingPage = false;
                return;
            }
            if (args.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ||
                args.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return;
            args.Cancel = true;
            OpenExternal(args.Uri);
        };
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            OpenExternal(args.Uri);
        };
        core.WebMessageReceived += (_, args) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(args.WebMessageAsJson);
                var message = doc.RootElement.Clone();
                if (message.TryGetProperty("type", out var type) && type.GetString() == "ready") _ready = true;
                MessageReceived?.Invoke(message);
            }
            catch (Exception ex)
            {
                Log.Write("Handling a page message failed", ex);
            }
        };
        core.ProcessFailed += (_, args) =>
        {
            Log.Write($"WebView2 process failed: {args.ProcessFailedKind} ({args.Reason})");
            if (args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                args.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
            {
                _ready = false;
                BeginInvoke(LoadPage);
            }
        };

        LoadPage();
    }

    private void LoadPage()
    {
        try
        {
            if (_web.CoreWebView2 == null) return;
            _loadingPage = true;
            _web.CoreWebView2.NavigateToString(BuildPage());
        }
        catch (Exception ex)
        {
            Log.Write("Loading the page failed", ex);
        }
    }

    /// <summary>index.html with app.css and app.js inlined (all three are embedded resources).</summary>
    private string BuildPage()
    {
        string html = ReadResource("index.html");
        string css = ReadResource("app.css");
        string js = ReadResource("app.js");
        html = html.Replace("<link rel=\"stylesheet\" href=\"app.css\">", "<style>\n" + css + "\n</style>");
        html = html.Replace("<script src=\"app.js\"></script>", "<script>\n" + js.Replace("</script", "<\\/script") + "\n</script>");
        // Start with the right colours so nothing flashes before the first state message arrives.
        html = html.Replace("data-theme=\"dark\" data-glass=\"acrylic\"",
            $"data-theme=\"{(_light ? "light" : "dark")}\" data-glass=\"{_effect}\"");
        return html;
    }

    private static string ReadResource(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("DualAudio.Web." + name)
                           ?? throw new FileNotFoundException("Missing embedded resource " + name);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private void ShowRuntimeMissing(string? detail = null)
    {
        _web.Visible = false;
        BackColor = WindowEffects.PageColor(_light);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(40) };
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        var text = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(Scaled(560, 0, DeviceDpi).Width, 0),
            ForeColor = _light ? Color.FromArgb(15, 23, 40) : Color.FromArgb(240, 243, 250),
            Font = new Font("Segoe UI", 11f),
            Text = "DualAudio needs the Microsoft Edge WebView2 Runtime to show its window.\n\n" +
                   "It is built into Windows 11 and most Windows 10 PCs. Click the link below to install it (free, from Microsoft), then open DualAudio again.\n\n" +
                   "Sharing sound keeps working from the notification-area icon in the meantime." +
                   (detail != null ? "\n\nDetails: " + detail : ""),
        };
        var link = new LinkLabel { AutoSize = true, Text = "Download the WebView2 Runtime", Font = new Font("Segoe UI", 11f, FontStyle.Bold), Margin = new Padding(0, 16, 0, 0) };
        link.LinkClicked += (_, _) => OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
        var stack = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, Anchor = AnchorStyles.None };
        stack.Controls.Add(text);
        stack.Controls.Add(link);
        panel.Controls.Add(stack, 0, 1);
        Controls.Add(panel);
        panel.BringToFront();
    }

    private void PlaceWindow(AppSettings settings)
    {
        int dpi = DeviceDpi;
        MinimumSize = Scaled(MinWidth, MinHeight, dpi);
        var saved = settings.Window;
        var size = Scaled(saved?.Width ?? BaseWidth, saved?.Height ?? BaseHeight, dpi);

        if (saved != null)
        {
            var rect = new Rectangle(saved.X, saved.Y, size.Width, size.Height);
            var screen = Screen.AllScreens.FirstOrDefault(s => s.WorkingArea.IntersectsWith(rect) &&
                                                              Rectangle.Intersect(s.WorkingArea, rect).Width > 200);
            if (screen != null)
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = rect;
                if (saved.Maximized) WindowState = FormWindowState.Maximized;
                return;
            }
        }

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1366, 728);
        Size = new Size(Math.Min(size.Width, (int)(area.Width * 0.92)), Math.Min(size.Height, (int)(area.Height * 0.92)));
        StartPosition = FormStartPosition.CenterScreen;
    }

    private static Size Scaled(int width, int height, int dpi) =>
        new((int)Math.Round(width * dpi / 96.0), (int)Math.Round(height * dpi / 96.0));

    internal static void OpenExternal(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write($"Opening {target} failed", ex);
        }
    }
}
