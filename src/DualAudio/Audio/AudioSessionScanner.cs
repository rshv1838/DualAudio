using System.Diagnostics;
using NAudio.CoreAudioApi;

namespace DualAudio.Audio;

/// <summary>An application that can be routed to a specific output.</summary>
internal sealed record AudioApp(int ProcessId, string DisplayName, string ProcessName, string? ExePath, bool IsPlaying, bool HasAudioSession);

internal static class AudioSessionScanner
{
    /// <summary>
    /// Lists apps that have an audio session on any active playback device (plus, optionally,
    /// every app with a visible window). One row per executable, because Windows stores the
    /// per-app output choice per executable.
    /// </summary>
    public static List<AudioApp> Scan(bool includeWindowedApps)
    {
        int ownPid = Environment.ProcessId;
        var sessionPids = new Dictionary<int, bool>(); // pid -> currently playing

        using (var enumerator = new MMDeviceEnumerator())
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var manager = device.AudioSessionManager;
                    manager.RefreshSessions();
                    var sessions = manager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.IsSystemSoundsSession) continue;
                        int pid = (int)session.GetProcessID;
                        if (pid == 0 || pid == ownPid) continue;
                        var state = session.State;
                        if (state == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                        bool playing = state == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                        sessionPids[pid] = sessionPids.TryGetValue(pid, out var p) ? p || playing : playing;
                    }
                }
                catch (Exception ex)
                {
                    Log.Write("Listing audio sessions failed", ex);
                }
                finally
                {
                    device.Dispose();
                }
            }
        }

        var candidates = new Dictionary<int, (bool playing, bool session)>();
        foreach (var (pid, playing) in sessionPids) candidates[pid] = (playing, true);

        if (includeWindowedApps)
        {
            int ownSession;
            using (var self = Process.GetCurrentProcess()) ownSession = self.SessionId;
            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    if (process.Id != ownPid && process.SessionId == ownSession &&
                        process.MainWindowHandle != IntPtr.Zero && !candidates.ContainsKey(process.Id))
                        candidates[process.Id] = (false, false);
                }
                catch
                {
                    // access denied / exited
                }
                finally
                {
                    process.Dispose();
                }
            }
        }

        var apps = new List<AudioApp>();
        foreach (var (pid, info) in candidates)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                string processName = process.ProcessName;
                string? exePath = null;
                string? description = null;
                try
                {
                    exePath = process.MainModule?.FileName;
                    if (exePath != null)
                        description = FileVersionInfo.GetVersionInfo(exePath).FileDescription;
                }
                catch
                {
                    // Elevated/protected processes can't be inspected; the name is enough.
                }

                string display = !string.IsNullOrWhiteSpace(description) ? description!.Trim()
                    : !string.IsNullOrWhiteSpace(process.MainWindowTitle) ? process.MainWindowTitle
                    : processName;
                apps.Add(new AudioApp(pid, display, processName, exePath, info.playing, info.session));
            }
            catch
            {
                // exited meanwhile
            }
        }

        // One row per executable: prefer the process that is playing / has a session.
        return apps
            .GroupBy(a => (a.ExePath ?? a.ProcessName).ToLowerInvariant())
            .Select(g => g.OrderByDescending(a => a.IsPlaying).ThenByDescending(a => a.HasAudioSession).First() with
            {
                IsPlaying = g.Any(a => a.IsPlaying),
                HasAudioSession = g.Any(a => a.HasAudioSession),
            })
            .OrderByDescending(a => a.IsPlaying)
            .ThenByDescending(a => a.HasAudioSession)
            .ThenBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }
}
