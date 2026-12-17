using DualAudio.Interop;
using NAudio.CoreAudioApi;

namespace DualAudio.Audio;

/// <summary>One Windows audio endpoint (a playback or recording "device" as the Sound panel shows it).</summary>
internal sealed record AudioEndpoint(
    string Id,
    string Name,
    string DeviceName,
    bool IsRender,
    DeviceState State,
    bool IsBluetooth,
    bool IsHandsFree,
    string? KsFilterId,
    Guid ContainerId,
    bool IsDefault)
{
    public bool IsActive => State == DeviceState.Active;
}

/// <summary>A physical Bluetooth audio device (headphones, speaker…), which can own several endpoints.</summary>
internal sealed record BluetoothAudioDevice(string Key, string Name, bool IsConnected, IReadOnlyList<AudioEndpoint> Endpoints)
{
    public IReadOnlyList<string> KsFilterIds =>
        Endpoints.Select(e => e.KsFilterId).Where(BluetoothAudio.IsBluetoothFilterId).Select(id => id!).Distinct().ToList();

    public string Profiles
    {
        get
        {
            var parts = new List<string>();
            if (Endpoints.Any(e => !e.IsHandsFree)) parts.Add("Stereo audio");
            if (Endpoints.Any(e => e.IsHandsFree)) parts.Add("Hands-free (calls)");
            return string.Join(" + ", parts);
        }
    }
}

internal static class DeviceCatalog
{
    private static readonly PropertyKey ContainerIdKey = new(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);

    /// <summary>
    /// Active endpoints of the given direction, plus (for Bluetooth) paired devices that are
    /// currently disconnected, so they can be connected from the app.
    /// </summary>
    public static List<AudioEndpoint> GetEndpoints(DataFlow flow, bool includeDisconnectedBluetooth)
    {
        var result = new List<AudioEndpoint>();
        using var enumerator = new MMDeviceEnumerator();

        string? defaultId = null;
        try
        {
            if (enumerator.HasDefaultAudioEndpoint(flow, Role.Multimedia))
                defaultId = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia).ID;
        }
        catch (Exception ex)
        {
            Log.Write("Reading default device failed", ex);
        }

        var mask = DeviceState.Active | (includeDisconnectedBluetooth ? DeviceState.Unplugged : 0);
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, mask))
        {
            try
            {
                var endpoint = Describe(device, flow == DataFlow.Render, defaultId);
                if (endpoint.IsActive || endpoint.IsBluetooth) result.Add(endpoint);
            }
            catch (Exception ex)
            {
                Log.Write("Reading an audio device failed", ex);
            }
            finally
            {
                device.Dispose();
            }
        }

        return result
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefault)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public static List<BluetoothAudioDevice> GroupBluetoothDevices(IEnumerable<AudioEndpoint> renderEndpoints)
    {
        return renderEndpoints
            .Where(e => e.IsBluetooth)
            .GroupBy(e => e.ContainerId != Guid.Empty ? e.ContainerId.ToString() : e.KsFilterId ?? e.Id)
            .Select(g =>
            {
                var endpoints = g.ToList();
                var main = endpoints.FirstOrDefault(e => !e.IsHandsFree) ?? endpoints[0];
                return new BluetoothAudioDevice(g.Key, CleanBluetoothName(main), endpoints.Any(e => e.IsActive), endpoints);
            })
            .OrderByDescending(d => d.IsConnected)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static AudioEndpoint Describe(MMDevice device, bool isRender, string? defaultId)
    {
        string id = device.ID;
        string name = SafeGet(() => device.FriendlyName) ?? "Unknown device";
        string deviceName = SafeGet(() => device.DeviceFriendlyName) ?? name;
        var state = device.State;

        var filterIds = GetConnectedFilterIds(device);
        string? ksFilterId = filterIds.FirstOrDefault(BluetoothAudio.IsBluetoothFilterId) ?? filterIds.FirstOrDefault();

        bool isBluetooth = BluetoothAudio.IsBluetoothFilterId(ksFilterId);
        bool isHandsFree = BluetoothAudio.IsHandsFreeFilterId(ksFilterId);
        if (!isBluetooth)
        {
            // Fallback: Bluetooth endpoints carry the bus enumerator name in their properties.
            var hint = FindBluetoothHint(device);
            isBluetooth = hint != null;
            isHandsFree = hint?.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase) == true;
        }

        Guid containerId = Guid.Empty;
        try
        {
            if (device.Properties.Contains(ContainerIdKey) && device.Properties[ContainerIdKey].Value is Guid g)
                containerId = g;
        }
        catch
        {
            // optional
        }

        return new AudioEndpoint(id, name, deviceName, isRender, state, isBluetooth, isHandsFree, ksFilterId, containerId,
            string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Device ids of the kernel-streaming filters wired to this endpoint.</summary>
    private static List<string> GetConnectedFilterIds(MMDevice device)
    {
        var ids = new List<string>();
        try
        {
            var topology = device.DeviceTopology;
            for (uint i = 0; i < topology.ConnectorCount; i++)
            {
                try
                {
                    var connectedTo = topology.GetConnector(i).ConnectedToDeviceId;
                    if (!string.IsNullOrEmpty(connectedTo)) ids.Add(connectedTo);
                }
                catch
                {
                    // unconnected connector
                }
            }
        }
        catch
        {
            // Some drivers expose no topology.
        }
        return ids;
    }

    private static string? FindBluetoothHint(MMDevice device)
    {
        try
        {
            var store = device.Properties;
            for (int i = 0; i < store.Count; i++)
            {
                try
                {
                    if (store[i].Value is string s &&
                        (s.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) ||
                         s.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase) ||
                         s.Contains("BTHLEENUM", StringComparison.OrdinalIgnoreCase)))
                        return s;
                }
                catch
                {
                    // property types NAudio can't convert
                }
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    internal static string CleanBluetoothName(AudioEndpoint endpoint)
    {
        string name = string.IsNullOrWhiteSpace(endpoint.DeviceName) ? endpoint.Name : endpoint.DeviceName;
        foreach (var suffix in new[] { " Hands-Free AG Audio", " Hands-Free AG", " Hands-Free", " Stereo" })
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                name = name[..^suffix.Length];
        }
        return name.Trim();
    }

    private static T? SafeGet<T>(Func<T> getter) where T : class
    {
        try { return getter(); }
        catch { return null; }
    }
}
