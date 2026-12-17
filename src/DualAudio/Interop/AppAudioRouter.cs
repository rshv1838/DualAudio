using System.Runtime.InteropServices;

namespace DualAudio.Interop;

/// <summary>
/// Per-app output device selection — the same mechanism as Windows Settings ›
/// Sound › Volume mixer ("App volume and device preferences"), available since
/// Windows 10 version 1803. Windows remembers the choice per app (by executable).
/// <para>
/// Uses the internal WinRT factory <c>Windows.Media.Internal.AudioPolicyConfig</c>. Its interface
/// id changed in Windows 10 21H2 but the method layout did not, so both ids are tried.
/// </para>
/// </summary>
internal sealed unsafe class AppAudioRouter : IDisposable
{
    private const string ClassName = "Windows.Media.Internal.AudioPolicyConfig";
    private const string MmDevApiToken = @"\\?\SWD#MMDEVAPI#";
    private const string RenderInterfaceSuffix = "#{e6327cad-dcec-4949-ae8a-991e976a79d2}";

    private static readonly Guid[] FactoryIids =
    [
        new("ab3d4648-e242-459f-b02f-541c70306324"), // Windows 10 21H2 and later, Windows 11
        new("2a59116d-6c4f-45e0-a74f-707e3fef9258"), // Windows 10 1803 – 21H1
    ];

    // vtable slots: IUnknown (3) + IInspectable (3) + 19 methods we don't use.
    private const int SlotSetPersistedDefaultAudioEndpoint = 25;
    private const int SlotGetPersistedDefaultAudioEndpoint = 26;
    private const int SlotClearAllPersistedApplicationDefaultEndpoints = 27;

    private const int ERender = 0;
    private const int ERoleConsole = 0;
    private const int ERoleMultimedia = 1;

    private IntPtr _factory;

    private AppAudioRouter(IntPtr factory) => _factory = factory;

    public static AppAudioRouter? TryCreate(out string? error)
    {
        error = null;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17134))
        {
            error = "Per-app output needs Windows 10 version 1803 or newer.";
            return null;
        }

        int lastHr = 0;
        IntPtr className = IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(NativeMethods.WindowsCreateString(ClassName, ClassName.Length, out className));
            foreach (var candidate in FactoryIids)
            {
                var iid = candidate;
                lastHr = NativeMethods.RoGetActivationFactory(className, ref iid, out IntPtr factory);
                if (lastHr >= 0 && factory != IntPtr.Zero) return new AppAudioRouter(factory);
            }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
        finally
        {
            if (className != IntPtr.Zero) NativeMethods.WindowsDeleteString(className);
        }

        error = $"Windows refused per-app audio routing (0x{lastHr:X8}).";
        return null;
    }

    /// <summary>Returns the endpoint id the app is pinned to, or null when it follows the Windows default.</summary>
    public string? GetAppOutput(int processId)
    {
        var vtbl = *(IntPtr**)EnsureFactory();
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr*, int>)vtbl[SlotGetPersistedDefaultAudioEndpoint];
        IntPtr hstring = IntPtr.Zero;
        int hr = fn(_factory, (uint)processId, ERender, ERoleMultimedia, &hstring);
        try
        {
            if (hr < 0) return null;
            return UnpackDeviceId(NativeMethods.HStringToString(hstring));
        }
        finally
        {
            if (hstring != IntPtr.Zero) NativeMethods.WindowsDeleteString(hstring);
        }
    }

    /// <summary>Pins an app to an output endpoint; null resets it to the Windows default.</summary>
    public void SetAppOutput(int processId, string? endpointId)
    {
        var vtbl = *(IntPtr**)EnsureFactory();
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, uint, int, int, IntPtr, int>)vtbl[SlotSetPersistedDefaultAudioEndpoint];

        IntPtr hstring = IntPtr.Zero;
        try
        {
            if (!string.IsNullOrEmpty(endpointId))
            {
                string full = MmDevApiToken + endpointId + RenderInterfaceSuffix;
                Marshal.ThrowExceptionForHR(NativeMethods.WindowsCreateString(full, full.Length, out hstring));
            }

            Marshal.ThrowExceptionForHR(fn(_factory, (uint)processId, ERender, ERoleMultimedia, hstring));
            Marshal.ThrowExceptionForHR(fn(_factory, (uint)processId, ERender, ERoleConsole, hstring));
        }
        finally
        {
            if (hstring != IntPtr.Zero) NativeMethods.WindowsDeleteString(hstring);
        }
    }

    /// <summary>Resets every app to the Windows default output (and input) device.</summary>
    public void ResetAll()
    {
        var vtbl = *(IntPtr**)EnsureFactory();
        var fn = (delegate* unmanaged[Stdcall]<IntPtr, int>)vtbl[SlotClearAllPersistedApplicationDefaultEndpoints];
        Marshal.ThrowExceptionForHR(fn(_factory));
    }

    private static string? UnpackDeviceId(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        if (id.StartsWith(MmDevApiToken, StringComparison.OrdinalIgnoreCase)) id = id[MmDevApiToken.Length..];
        int hash = id.IndexOf("#{", StringComparison.Ordinal);
        if (hash >= 0) id = id[..hash];
        return id;
    }

    private IntPtr EnsureFactory()
    {
        if (_factory == IntPtr.Zero) throw new ObjectDisposedException(nameof(AppAudioRouter));
        return _factory;
    }

    public void Dispose()
    {
        if (_factory != IntPtr.Zero)
        {
            Marshal.Release(_factory);
            _factory = IntPtr.Zero;
        }
    }
}
