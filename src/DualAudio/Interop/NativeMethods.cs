using System.Runtime.InteropServices;

namespace DualAudio.Interop;

internal static partial class NativeMethods
{
    // ---- WinRT strings / activation (combase.dll) ----
    [DllImport("combase.dll", ExactSpelling = true)]
    public static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    public static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    public static extern IntPtr WindowsGetStringRawBuffer(IntPtr hstring, out uint length);

    [DllImport("combase.dll", ExactSpelling = true)]
    public static extern int RoGetActivationFactory(IntPtr activatableClassId, ref Guid iid, out IntPtr factory);

    // ---- Timer resolution (winmm.dll): makes WASAPI polling threads wake on time ----
    [DllImport("winmm.dll", ExactSpelling = true)]
    public static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll", ExactSpelling = true)]
    public static extern uint timeEndPeriod(uint period);

    // ---- Window activation ----
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    public static string? HStringToString(IntPtr hstring)
    {
        if (hstring == IntPtr.Zero) return null;
        IntPtr raw = WindowsGetStringRawBuffer(hstring, out uint length);
        return raw == IntPtr.Zero ? null : Marshal.PtrToStringUni(raw, (int)length);
    }
}
