using System;
using System.Collections.Generic;
using System.Linq;
using Brush = System.Windows.Media.Brush;

namespace WinNotch.Services;

internal enum NoticeKind { None, Volume, Brightness, CapsLock, Music, Microphone, DeviceBattery, Bluetooth, Calendar, Generic, BatteryConnection, BatteryFull }

internal sealed record NotchNotice(string Key, NoticeKind Kind, string Icon, string Title, string Detail,
    float? Level = null, Brush? Accent = null, bool Critical = false, TimeSpan? Duration = null)
{
    public bool Compact => Kind is NoticeKind.Volume or NoticeKind.Brightness or NoticeKind.CapsLock or NoticeKind.Microphone;
    public int Priority => Kind switch
    {
        // Only critical battery outranks direct user feedback. Connection and
        // charge-complete notices have the same low priority as Bluetooth.
        NoticeKind.DeviceBattery when Critical => 120,
        NoticeKind.Volume or NoticeKind.Brightness or NoticeKind.CapsLock or NoticeKind.Microphone => 100,
        NoticeKind.Calendar => 90,
        NoticeKind.DeviceBattery => 70,
        NoticeKind.Music => 60,
        NoticeKind.Generic => 40,
        _ => 30
    };
    public TimeSpan DisplayTime => Duration ?? TimeSpan.FromMilliseconds(Compact ? 1500 : 3000);
    public TimeSpan MaxAge => TimeSpan.FromSeconds(Compact ? 3 : Kind == NoticeKind.Music ? 12 :
        Kind is NoticeKind.Bluetooth or NoticeKind.Generic or NoticeKind.BatteryConnection or NoticeKind.BatteryFull ? 10 : 60);
    public bool Resume => Kind is NoticeKind.Music or NoticeKind.DeviceBattery or NoticeKind.Calendar;
    public string? TargetCard => Kind switch
    {
        NoticeKind.Music => "music",
        NoticeKind.DeviceBattery or NoticeKind.Bluetooth or NoticeKind.BatteryConnection or NoticeKind.BatteryFull => "batterymanager",
        NoticeKind.Calendar => "calendar",
        _ => null
    };
}

/// <summary>
/// Shared HUD policy for every dock and monitor. Explicit time keeps scheduling
/// independent of animation clocks: coalesce by key, preempt by priority, resume
/// useful notices for their remaining duration, and discard stale work.
/// </summary>
internal sealed class NoticeQueue
{
    private sealed record Entry(NotchNotice Notice, TimeSpan Remaining, DateTimeOffset Expires, long Order);
    private readonly List<Entry> _waiting = new();
    private Entry? _current;
    private long _order;
    public NotchNotice? Current => _current?.Notice;
    public DateTimeOffset Deadline { get; private set; }
    public bool Contains(NoticeKind kind) => Current?.Kind == kind || _waiting.Any(e => e.Notice.Kind == kind);

    public void Submit(NotchNotice notice, DateTimeOffset now)
    {
        Advance(now);
        _waiting.RemoveAll(e => e.Notice.Key == notice.Key);
        var incoming = new Entry(notice, notice.DisplayTime, now + notice.MaxAge, ++_order);
        if (_current == null || _current.Notice.Key == notice.Key)
        {
            Present(incoming, now);
            return;
        }
        if (notice.Priority > _current.Notice.Priority || (notice.Compact && _current.Notice.Compact))
        {
            var remaining = Deadline - now;
            if (_current.Notice.Resume && remaining > TimeSpan.Zero)
                _waiting.Add(_current with { Remaining = remaining });
            Present(incoming, now);
        }
        else _waiting.Add(incoming);
        // A device burst cannot build an unbounded or increasingly stale queue.
        if (_waiting.Count > 12)
            _waiting.Remove(_waiting.OrderBy(e => e.Notice.Priority).ThenBy(e => e.Order).First());
    }

    public void Advance(DateTimeOffset now)
    {
        _waiting.RemoveAll(e => e.Expires <= now);
        if (_current != null && Deadline > now) return;
        _current = null;
        Next(now);
    }

    public void Remove(NoticeKind kind, DateTimeOffset now)
    {
        _waiting.RemoveAll(e => e.Notice.Kind == kind);
        if (_current?.Notice.Kind == kind) { _current = null; Next(now); }
    }

    public void Clear() { _current = null; _waiting.Clear(); }

    private void Next(DateTimeOffset now)
    {
        _waiting.RemoveAll(e => e.Expires <= now);
        var next = _waiting.OrderByDescending(e => e.Notice.Priority).ThenBy(e => e.Order).FirstOrDefault();
        if (next == null) return;
        _waiting.Remove(next);
        Present(next, now);
    }

    private void Present(Entry entry, DateTimeOffset now)
    {
        _current = entry;
        Deadline = now + entry.Remaining;
    }
}
