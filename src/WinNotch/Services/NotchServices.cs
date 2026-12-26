using System;
using System.Threading.Tasks;
using WinNotch.Models;

namespace WinNotch.Services;

/// <summary>
/// Container for the system-level services shared by every notch window.
/// Exactly one instance exists per app run: with "island on all screens"
/// enabled, all windows bind to the same media session, audio capture,
/// volume endpoint, etc. instead of duplicating them.
/// Owned and disposed by <see cref="WinNotch.App"/>.
/// </summary>
public sealed class NotchServices : IDisposable
{
    public MediaService Media { get; } = new();
    public AudioCaptureService AudioCapture { get; } = new(bandCount: 12);
    public VolumeService Volume { get; } = new();
    private VolumeService Microphone { get; } = new(NAudio.CoreAudioApi.DataFlow.Capture);
    private VolumeService CommunicationsMicrophone { get; } =
        new(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Communications);

    internal event Action<bool>? MicrophoneMuteChanged;
    public BrightnessService Brightness { get; } = new();
    public BatteryService Battery { get; } = new();
    public CalendarService Calendar { get; } = new();
    public ShelfService Shelf { get; } = new();
    public FullscreenService Fullscreen { get; } = new();
    public CapsLockService CapsLock { get; } = new();
    public MediaFeedbackService MediaFeedback { get; } = new();
    public WebcamService Webcam { get; } = new();
    public LyricsService Lyrics { get; } = new();
    public BluetoothService Bluetooth { get; } = new();

    private Task? _initTask;

    /// <summary>
    /// One-time global initialization; safe to await from every window
    /// (the first caller runs it, later callers await the same task).
    /// </summary>
    public Task EnsureInitializedAsync(AppSettings settings)
    {
        return _initTask ??= InitializeAsync(settings);
    }

    private async Task InitializeAsync(AppSettings settings)
    {
        await Media.InitializeAsync();
        MediaFeedback.Initialize(Media.MediaInfo);
        Lyrics.Bind(Media.MediaInfo);
        ApplyFeedbackSettings(settings);
        Volume.EndpointChanged += AudioCapture.Reconnect;
        AudioCapture.Start();
        Volume.Initialize();
        Microphone.MuteChanged += muted => MicrophoneMuteChanged?.Invoke(muted);
        CommunicationsMicrophone.MuteChanged += muted =>
        {
            if (CommunicationsMicrophone.EndpointId != Microphone.EndpointId)
                MicrophoneMuteChanged?.Invoke(muted);
        };
        Microphone.Initialize();
        CommunicationsMicrophone.Initialize();
        Brightness.Initialize();
        Battery.Initialize();
        Webcam.SetTargetFps(settings.WebcamFps);
        Fullscreen.Start();
        Bluetooth.Start();
    }

    internal void ReconnectAudio()
    {
        // A failed endpoint must not prevent recovery of the other roles.
        foreach (var service in new[] { Volume, Microphone, CommunicationsMicrophone })
        {
            try { service.Reconnect(); }
            catch (System.Runtime.InteropServices.COMException) { }
        }
    }

    public void Dispose()
    {
        CapsLock.Dispose();
        MediaFeedback.Dispose();
        Volume.EndpointChanged -= AudioCapture.Reconnect;
        AudioCapture.Dispose();
        Media.Dispose();
        Volume.Dispose();
        Microphone.Dispose();
        CommunicationsMicrophone.Dispose();
        Brightness.Dispose();
        Battery.Dispose();
        Calendar.Dispose();
        Fullscreen.Dispose();
        Webcam.Dispose();
        Lyrics.Dispose();
        Bluetooth.Dispose();
    }

    public void ApplyFeedbackSettings(AppSettings settings)
    {
        Calendar.SetVisible(settings.ShowCalendar);
        if (settings.ShowCapsLockFeedback) CapsLock.Start(); else CapsLock.Stop();
        MediaFeedback.SetEnabled(settings.ShowMusicFeedback);
        Lyrics.SetEnabled(settings.ShowMusicControls && settings.ShowLyrics);
    }

}
