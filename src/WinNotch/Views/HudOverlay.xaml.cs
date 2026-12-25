using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WinNotch.Services;
using HudType = WinNotch.Services.NoticeKind;

namespace WinNotch.Views;

public partial class HudOverlay : UserControl
{
    private VolumeService? _volumeService;
    private BrightnessService? _brightnessService;
    private DispatcherTimer? _dismissTimer;
    private HudType _currentType;
    private float _lastFraction;
    private readonly NoticeQueue _notices = new();
    internal bool HasMusicNotice => _notices.Contains(HudType.Music);

    /// <summary>When false, Show() is a no-op (prevents dual-instance conflicts).</summary>
    private bool _isActive = true;
    public bool IsActive
    {
        get => _isActive;
        set { _isActive = value; if (!value) Dismiss(); }
    }
    public bool IsShowing => IsActive && Visibility == Visibility.Visible;
    internal string? TargetCardKey => IsShowing ? _currentType switch
    {
        HudType.Music => "music",
        HudType.DeviceBattery or HudType.Bluetooth or HudType.BatteryConnection or HudType.BatteryFull => "batterymanager",
        HudType.Calendar => "calendar",
        HudType.Generic => NoticeCardKey,
        _ => null
    } : null;

    /// <summary>Card a plugin notice (shown via ShowFeedback by reflection) opens on click. Cleared when the HUD collapses.</summary>
    internal string? NoticeCardKey;

    internal bool ShowsMusic => IsShowing && _currentType == HudType.Music;
    internal bool ShowsInFullscreen => IsShowing && _currentType is HudType.Volume or HudType.CapsLock or HudType.Music or HudType.Microphone;

    /// <summary>
    /// Size class of the HUD showing: compact pill (level / on-off states) or popup
    /// (icon tile + title + detail). The notch sizes itself from this.
    /// </summary>
    public bool IsCompact => IsCompactType(_currentType);
    private static bool IsCompactType(HudType type) =>
        type is HudType.Volume or HudType.Brightness or HudType.Microphone or HudType.CapsLock;

    // Content waits for the shape to start growing, then fades in; fades out with the shrink.
    private static readonly TimeSpan FadeInDelay = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(160);
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(90);
    private bool? _shownCompact;
    private bool _fadingOut;

    /// <summary>Reflects the ShowVolumeHud setting.</summary>
    private bool _volumeHudEnabled = true;
    public bool VolumeHudEnabled
    {
        get => _volumeHudEnabled;
        set { _volumeHudEnabled = value; if (!value) RemoveNotice(HudType.Volume); }
    }

    /// <summary>Reflects the ShowBrightnessHud setting.</summary>
    private bool _brightnessHudEnabled = true;
    public bool BrightnessHudEnabled
    {
        get => _brightnessHudEnabled;
        set { _brightnessHudEnabled = value; if (!value) RemoveNotice(HudType.Brightness); }
    }

    private bool _capsLockFeedbackEnabled = true;
    public bool CapsLockFeedbackEnabled
    {
        get => _capsLockFeedbackEnabled;
        set { _capsLockFeedbackEnabled = value; if (!value) RemoveNotice(HudType.CapsLock); }
    }
    private bool _musicFeedbackEnabled = true;
    public bool MusicFeedbackEnabled
    {
        get => _musicFeedbackEnabled;
        set { _musicFeedbackEnabled = value; if (!value) RemoveNotice(HudType.Music); }
    }

    public event Action? HudShown;
    public event Action? HudDismissed;

    public HudOverlay()
    {
        InitializeComponent();

        // The fill is proportional to the track width, which is 0 while the HUD
        // is collapsed — re-apply once layout produces a real width.
        if (SliderFill.Parent is Border track)
            track.SizeChanged += (_, _) => UpdateSliderFill(_lastFraction);
    }

    public void Bind(VolumeService volumeService, BrightnessService brightnessService)
    {
        _volumeService = volumeService;
        _brightnessService = brightnessService;

        // Callbacks arrive on non-UI threads (CoreAudio/WMI) — never block them.
        volumeService.VolumeChanged += (volume, muted) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (VolumeHudEnabled)
                    ShowVolume(volume, muted);
            });
        };

        if (brightnessService.IsSupported)
        {
            brightnessService.BrightnessChanged += brightness =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (BrightnessHudEnabled)
                        ShowBrightness(brightness);
                });
            };
        }
    }

    private void ShowVolume(float volume, bool muted)
    {
        if (!IsActive || !VolumeHudEnabled) return;
        string icon = muted ? "\uE74F" : volume switch
        {
            < 0.01f => "\uE74F", < 0.33f => "\uE992", < 0.66f => "\uE993", _ => "\uE767"
        };
        Submit(new("volume", HudType.Volume, icon, "Volumen",
            muted ? "Mute" : $"{(int)(volume * 100)}%", muted ? 0 : volume));
    }

    private void ShowBrightness(int brightness)
    {
        if (!IsActive || !BrightnessHudEnabled) return;
        Submit(new("brightness", HudType.Brightness, "\uE706", "Brillo", $"{brightness}%", brightness / 100f));
    }

    private void UpdateSliderFill(float fraction)
    {
        _lastFraction = fraction;
        if (SliderFill.Parent is Border parent && parent.ActualWidth > 0)
        {
            SliderFill.Width = Math.Max(0, fraction * parent.ActualWidth);
        }
    }

    public void BindFeedback(CapsLockService capsLock, MediaFeedbackService music, NotchServices services)
    {
        capsLock.Changed += enabled => Dispatcher.BeginInvoke(() =>
        {
            if (!IsActive || !CapsLockFeedbackEnabled) return;
            ShowState(HudType.CapsLock, "\uE8D2", "Mayúsculas", enabled ? "Activadas" : "Desactivadas");
        });
        services.MicrophoneMuteChanged += muted => Dispatcher.BeginInvoke(() =>
        {
            if (!IsActive) return;
            ShowState(HudType.Microphone, muted ? "\uEC54" : "\uE720", "Micrófono", muted ? "Silenciado" : "Activo");
        });
        music.Changed += (icon, title, detail) => Dispatcher.Invoke(() =>
        {
            if (!IsActive || !MusicFeedbackEnabled) return;
            Submit(new("music", HudType.Music, icon, title, detail));
        });
    }

    internal void ShowBluetooth(string name, int? battery) =>
        Submit(new("bluetooth:" + name, HudType.Bluetooth, "\uE702", name,
            battery is int level ? $"Conectado · {level}%" : "Conectado"));

    internal void ShowDeviceBattery(string name, int level, bool critical, string status) =>
        Submit(new("battery:" + name, critical ? HudType.DeviceBattery : status switch
            { "Conectado" => HudType.BatteryConnection, "Carga completa" => HudType.BatteryFull, _ => HudType.DeviceBattery }, "\uEBAA", name,
            critical ? $"Batería crítica · {level}%" : $"{status} · {level}%",
            Accent: critical ? System.Windows.Media.Brushes.IndianRed :
                status == "Batería baja" ? System.Windows.Media.Brushes.Goldenrod : null,
            Critical: critical));

    public void ShowCalendarNotice(string icon, string title, string detail, TimeSpan duration) =>
        Submit(new("calendar:" + title + detail, HudType.Calendar, icon, title, detail, Duration: duration));

    private void ShowLevelLayout(bool withTrack)
    {
        LevelContent.Visibility = Visibility.Visible;
        FeedbackContent.Visibility = Visibility.Collapsed;
        HudTrack.Visibility = withTrack ? Visibility.Visible : Visibility.Collapsed;
        HudLabel.Visibility = withTrack ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowState(HudType type, string icon, string label, string state) =>
        Submit(new(type.ToString(), type, icon, label, state));

    // Compatibility for plugins which still discover this method by reflection.
    private void ShowFeedback(string icon, string title, string detail, System.Windows.Media.Brush? accent = null) =>
        Submit(new("generic:" + title, HudType.Generic, icon, title, detail, Accent: accent));

    private void Submit(NotchNotice notice)
    {
        if (!IsActive) return;
        var previous = _notices.Current;
        bool musicPending = HasMusicNotice;
        _notices.Submit(notice, DateTimeOffset.UtcNow);
        if (!ReferenceEquals(previous, _notices.Current)) RenderCurrent();
        else if (musicPending != HasMusicNotice) HudShown?.Invoke();
    }

    private void RemoveNotice(HudType kind)
    {
        _notices.Remove(kind, DateTimeOffset.UtcNow);
        RenderCurrent();
    }

    private void RenderCurrent()
    {
        if (_notices.Current is not { } notice) { Dismiss(animate: true); return; }
        _currentType = notice.Kind;
        if (notice.Compact)
        {
            ShowLevelLayout(notice.Level.HasValue);
            HudIcon.Text = notice.Icon;
            HudLabel.Text = notice.Title;
            HudPercent.Text = notice.Detail;
            if (notice.Level is float level) UpdateSliderFill(level);
        }
        else
        {
            LevelContent.Visibility = Visibility.Collapsed;
            FeedbackContent.Visibility = Visibility.Visible;
            FeedbackIcon.Text = notice.Icon switch
                { "⇪" => "\uE8D2", "♫" => "\uE8D6", "▶" => "\uE768", "⏸" => "\uE769", _ => notice.Icon };
            if (notice.Accent == null) FeedbackIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            else FeedbackIcon.Foreground = notice.Accent;
            FeedbackTitle.Text = notice.Title;
            FeedbackDetail.Text = notice.Detail;
            FeedbackDetail.Visibility = string.IsNullOrWhiteSpace(notice.Detail) ? Visibility.Collapsed : Visibility.Visible;
        }
        Show();
    }

    private void Show()
    {
        if (!IsActive) return;

        bool compact = IsCompact;
        bool wasShowing = Visibility == Visibility.Visible && !_fadingOut;
        // Same size class already on screen: the value updates in place, no re-fade.
        if (!wasShowing || _shownCompact != compact)
        {
            _fadingOut = false;
            // Base value 0 so it stays hidden during the delay (before the clock starts).
            Opacity = 0;
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, FadeIn) { BeginTime = FadeInDelay });
        }
        _shownCompact = compact;

        Visibility = Visibility.Visible;
        HudShown?.Invoke();

        if (_dismissTimer == null)
        {
            _dismissTimer = new DispatcherTimer();
            _dismissTimer.Tick += (_, _) =>
            {
                _dismissTimer!.Stop();
                _notices.Advance(DateTimeOffset.UtcNow);
                RenderCurrent();
            };
        }
        _dismissTimer.Stop();
        _dismissTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(1,
            (_notices.Deadline - DateTimeOffset.UtcNow).TotalMilliseconds));
        _dismissTimer.Start();
    }

    public void Dismiss() => Dismiss(animate: false);

    /// <summary>
    /// Hides the HUD. Animated: the content fades out first, then the notch shrinks back.
    /// </summary>
    public void Dismiss(bool animate)
    {
        _notices.Clear();
        _dismissTimer?.Stop();
        if (Visibility != Visibility.Visible) return;
        if (!animate)
        {
            Collapse();
            return;
        }
        if (_fadingOut) return;
        _fadingOut = true;
        var fade = new DoubleAnimation(0, FadeOut);
        fade.Completed += (_, _) => { if (_fadingOut) Collapse(); };
        BeginAnimation(OpacityProperty, fade);
    }

    private void Collapse()
    {
        _fadingOut = false;
        BeginAnimation(OpacityProperty, null);
        Opacity = 1;
        Visibility = Visibility.Collapsed;
        _currentType = HudType.None;
        NoticeCardKey = null;
        _shownCompact = null;
        HudDismissed?.Invoke();
    }

    private void OnSliderClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border bar || bar.ActualWidth <= 0) return;
        var pos = e.GetPosition(bar);
        float fraction = (float)Math.Clamp(pos.X / bar.ActualWidth, 0, 1);

        switch (_currentType)
        {
            case HudType.Volume:
                _volumeService?.SetVolume(fraction);
                break;
            case HudType.Brightness:
                _brightnessService?.SetBrightness((int)(fraction * 100));
                break;
        }

        if (_notices.Current is { } current)
            Submit(current);
    }
}


