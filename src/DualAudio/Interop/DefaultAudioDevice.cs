using System.Runtime.InteropServices;

namespace DualAudio.Interop;

/// <summary>Makes an endpoint the Windows default playback/recording device (all roles).</summary>
internal static class DefaultAudioDevice
{
    public static void Set(string endpointId)
    {
        var config = (IPolicyConfig)new PolicyConfigClientCom();
        try
        {
            for (int role = 0; role <= 2; role++) // console, multimedia, communications
                Marshal.ThrowExceptionForHR(config.SetDefaultEndpoint(endpointId, role));
        }
        finally
        {
            Marshal.ReleaseComObject(config);
        }
    }
}
