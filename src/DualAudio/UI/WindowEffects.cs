using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DualAudio.UI;

/// <summary>
/// The "frosted glass" plumbing: Windows 11's acrylic system backdrop (DWM), dark/light title
/// bars, the system theme, and the desktop wallpaper used by the CSS "Mica" look.
/// </summary>
internal static class WindowEffects
{
    public const string Acrylic = "acrylic";
    public const string Mica = "mica";
    public const string Solid = "solid";
    public const string Auto = "auto";

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_TRANSIENTWINDOW = 3; // acrylic
    private const uint DWMWA_COLOR_DEFAULT = 0xFFFFFFFF;

    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private static int Build => Environment.OSVersion.Version.Build;

    /// <summary>Windows 11 22H2 (build 22621) and later can draw an acrylic backdrop behind a normal window.</summary>
    public static bool AcrylicSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);

    /// <summary>Settings › Personalization › Colors › Transparency effects.</summary>
    public static bool TransparencyEnabled => ReadPersonalize("EnableTransparency", 1) != 0;

    /// <summary>Settings › Personalization › Colors › "Choose your app mode".</summary>
    public static bool AppsUseLightTheme => ReadPersonalize("AppsUseLightTheme", 1) != 0;

    /// <summary>Turns the user's choice (auto/acrylic/mica/solid) into what this PC can show.</summary>
    public static string Resolve(string? setting)
    {
        bool transparency = TransparencyEnabled;
        switch (setting)
        {
            case Acrylic: return AcrylicSupported ? Acrylic : Mica;
            case Mica: return Mica;
            case Solid: return Solid;
            default:
                if (!transparency) return Solid;
                return AcrylicSupported ? Acrylic : Mica;
        }
    }

    /// <summary>Applies the backdrop and title-bar colours to a window.</summary>
    public static void Apply(IntPtr hwnd, string effective, bool light)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = light ? 0 : 1;
            if (Build >= 18985) DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            else if (Build >= 17763) DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, ref dark, sizeof(int));

            bool acrylic = effective == Acrylic && AcrylicSupported;
            if (AcrylicSupported)
            {
                int type = acrylic ? DWMSBT_TRANSIENTWINDOW : DWMSBT_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
            }

            // With acrylic the whole client area becomes "glass": black pixels show the backdrop.
            var margins = acrylic ? new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 } : default;
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            {
                // Without acrylic, tint the title bar like the page so the window reads as one surface.
                int caption = acrylic ? unchecked((int)DWMWA_COLOR_DEFAULT) : ColorRef(PageColor(light));
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
            }
        }
        catch (Exception ex)
        {
            Log.Write("Applying window effects failed", ex);
        }
    }

    /// <summary>The page's own background colour (used before the page has loaded and for the title bar).</summary>
    public static Color PageColor(bool light) => light ? Color.FromArgb(0xEE, 0xF2, 0xFB) : Color.FromArgb(0x15, 0x18, 0x26);

    /// <summary>The current desktop wallpaper, shrunk to a small JPEG data URL (it is blurred anyway).</summary>
    public static string? LoadWallpaperDataUrl()
    {
        try
        {
            var path = new StringBuilder(1024);
            if (!SystemParametersInfo(SPI_GETDESKWALLPAPER, path.Capacity, path, 0)) return null;
            string file = path.ToString();
            if (string.IsNullOrWhiteSpace(file) || !File.Exists(file)) return null;

            using var source = Image.FromFile(file);
            const int maxWidth = 640;
            double k = Math.Min(1.0, maxWidth / (double)source.Width);
            int w = Math.Max(1, (int)(source.Width * k)), h = Math.Max(1, (int)(source.Height * k));
            using var small = new Bitmap(w, h);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(source, 0, 0, w, h);
            }

            var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 80L);
            using var stream = new MemoryStream();
            small.Save(stream, jpeg, parameters);
            return "data:image/jpeg;base64," + Convert.ToBase64String(stream.ToArray());
        }
        catch (Exception ex)
        {
            Log.Write("Reading the wallpaper failed", ex);
            return null;
        }
    }

    private static int ReadPersonalize(string name, int fallback)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            return key?.GetValue(name) is int value ? value : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    private const int SPI_GETDESKWALLPAPER = 0x0073;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(int action, int param, StringBuilder value, int winIni);
}
