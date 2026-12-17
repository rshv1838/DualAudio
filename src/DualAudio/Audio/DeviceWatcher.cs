using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace DualAudio.Audio;

/// <summary>Raises <see cref="Changed"/> (on a background thread) when devices connect, disconnect or the default changes.</summary>
[ComVisible(true)]
public sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private bool _registered;

    public event Action? Changed;

    public DeviceWatcher()
    {
        _registered = _enumerator.RegisterEndpointNotificationCallback(this) == 0;
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState) => Changed?.Invoke();
    public void OnDeviceAdded(string pwstrDeviceId) => Changed?.Invoke();
    public void OnDeviceRemoved(string deviceId) => Changed?.Invoke();

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (role == Role.Multimedia) Changed?.Invoke();
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
        // Fires constantly for some drivers; not needed.
    }

    public void Dispose()
    {
        try
        {
            if (_registered) _enumerator.UnregisterEndpointNotificationCallback(this);
        }
        catch
        {
            // shutting down
        }
        _registered = false;
        _enumerator.Dispose();
    }
}
