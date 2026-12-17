using System.Runtime.InteropServices;

namespace DualAudio.Interop;

/// <summary>
/// Connects / disconnects paired Bluetooth audio devices the same way the Windows "Connect" button
/// does: by sending KSPROPERTY_ONESHOT_RECONNECT / _DISCONNECT (KSPROPSETID_BtAudio) to the
/// Bluetooth audio driver's kernel-streaming filter that sits behind each audio endpoint.
/// </summary>
internal static class BluetoothAudio
{
    private static readonly Guid KsPropSetIdBtAudio = new("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
    private const int KsPropertyOneshotReconnect = 0;
    private const int KsPropertyOneshotDisconnect = 1;
    private const int KsPropertyTypeGet = 0x00000001;
    private const int ClsCtxAll = 0x17;
    private static readonly Guid IidIKsControl = new("28F54685-06FD-11D2-B27A-00A0C9223196");

    /// <summary>True when a KS filter id belongs to the Bluetooth audio stack (bthenum / bthhfenum / bthleenum).</summary>
    public static bool IsBluetoothFilterId(string? ksFilterId) =>
        ksFilterId != null && ksFilterId.Contains(@"\bth", StringComparison.OrdinalIgnoreCase);

    public static bool IsHandsFreeFilterId(string? ksFilterId) =>
        ksFilterId != null && ksFilterId.Contains("bthhfenum", StringComparison.OrdinalIgnoreCase);

    public static void Connect(IEnumerable<string> ksFilterIds) => Send(ksFilterIds, KsPropertyOneshotReconnect);

    public static void Disconnect(IEnumerable<string> ksFilterIds) => Send(ksFilterIds, KsPropertyOneshotDisconnect);

    private static void Send(IEnumerable<string> ksFilterIds, int propertyId)
    {
        var ids = ksFilterIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (ids.Count == 0) throw new InvalidOperationException("This device has no Bluetooth audio connection point.");

        var enumerator = (IMMDeviceEnumeratorRaw)new MMDeviceEnumeratorCom();
        int successes = 0;
        Exception? lastError = null;
        try
        {
            foreach (var id in ids)
            {
                IMMDeviceRaw? device = null;
                object? control = null;
                try
                {
                    Marshal.ThrowExceptionForHR(enumerator.GetDevice(id, out device));
                    var iid = IidIKsControl;
                    Marshal.ThrowExceptionForHR(device.Activate(ref iid, ClsCtxAll, IntPtr.Zero, out control));
                    var property = new KsProperty { Set = KsPropSetIdBtAudio, Id = propertyId, Flags = KsPropertyTypeGet };
                    int hr = ((IKsControl)control).KsProperty(ref property, Marshal.SizeOf<KsProperty>(), IntPtr.Zero, 0, out _);
                    Marshal.ThrowExceptionForHR(hr);
                    successes++;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    Log.Write($"Bluetooth {(propertyId == KsPropertyOneshotReconnect ? "connect" : "disconnect")} via {id} failed: {ex.Message}");
                }
                finally
                {
                    if (control != null) Marshal.ReleaseComObject(control);
                    if (device != null) Marshal.ReleaseComObject(device);
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }

        if (successes == 0 && lastError != null) throw lastError;
    }
}
