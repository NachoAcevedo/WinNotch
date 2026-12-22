using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using WinNotch.Models;

namespace WinNotch.Services;

/// <summary>
/// Provides calendar events. Currently reads from Outlook COM if available,
/// otherwise returns an empty list. Can be extended for Microsoft Graph, .ics files, etc.
/// </summary>
public class CalendarService : IDisposable
{
    public event Action? EventsUpdated;

    public List<CalendarEvent> TodayEvents { get; private set; } = new();

    /// <summary>False when classic Outlook couldn't be reached or started (the view then offers to start it).</summary>
    public static bool OutlookAvailable { get; private set; } = true;

    private System.Windows.Threading.DispatcherTimer? _refreshTimer;
    private int _refreshing;

    public void Initialize()
    {
        RefreshEvents();

        // Refresh every 5 minutes
        _refreshTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMinutes(5)
        };
        _refreshTimer.Tick += (_, _) => RefreshEvents();
        _refreshTimer.Start();
    }

    public void RefreshEvents()
    {
        // COM interop can take seconds — never block the UI thread, never overlap.
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;

        // Outlook COM prefers an STA apartment; thread-pool threads are MTA.
        var thread = new Thread(() =>
        {
            try
            {
                var events = FetchOutlookEvents();
                TodayEvents = events;
                EventsUpdated?.Invoke();
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        })
        {
            IsBackground = true,
            Name = "WinNotch.CalendarRefresh"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public const int MaxEvents = 5;

    // Join links of the common meeting providers, as they appear in the invite body/location.
    private static readonly Regex JoinUrlRegex = new(
        @"https://(?:teams\.microsoft\.com/(?:l/meetup-join|meet)/|teams\.live\.com/meet/|[\w.-]*zoom\.us/(?:j|my|w)/|meet\.google\.com/|[\w.-]*webex\.com/(?:meet|join|[\w.-]+/j\.php))[^\s<>""')\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static List<CalendarEvent> FetchOutlookEvents()
    {
        object? outlook = null;
        object? ns = null;
        object? stores = null;

        try
        {
            // Attach to Outlook; if classic isn't running, start it (headless is fine,
            // that's how WinNotch always got the events).
            outlook = GetOrStartOutlook();
            OutlookAvailable = outlook != null;
            if (outlook == null) return new List<CalendarEvent>();

            dynamic ol = outlook;
            ns = ol.GetNamespace("MAPI");
            dynamic dns = ns!;
            stores = dns.Stores;

            var events = new List<CalendarEvent>();
            // Every account configured in Outlook, not just the default one.
            foreach (dynamic store in (dynamic)stores!)
            {
                try { events.AddRange(FetchStoreEvents(store)); }
                catch { }
                finally { ReleaseCom(store); }
            }

            return events
                .OrderBy(e => e.Start)
                .Take(MaxEvents)
                .ToList();
        }
        catch
        {
            return new List<CalendarEvent>();
        }
        finally
        {
            ReleaseCom(stores);
            ReleaseCom(ns);
            ReleaseCom(outlook);
        }
    }

    private static List<CalendarEvent> FetchStoreEvents(dynamic store)
    {
        object? calFolder = null;
        object? items = null;
        object? restricted = null;
        var events = new List<CalendarEvent>();

        try
        {
            // olFolderCalendar = 9 (throws for stores without a calendar, e.g. archives)
            calFolder = store.GetDefaultFolder(9);
            dynamic dcal = calFolder!;
            items = dcal.Items;
            dynamic ditems = items!;
            ditems.Sort("[Start]");
            ditems.IncludeRecurrences = true;

            var now = DateTime.Now;
            var endOfDay = now.Date.AddDays(1).AddSeconds(-1);

            // Today's events that haven't ended yet: a meeting stays listed
            // (and joinable) until its end time. Outlook expects locale-formatted dates.
            string filter = $"[End] > '{now:g}' AND [Start] <= '{endOfDay:g}'";
            restricted = ditems.Restrict(filter);

            foreach (dynamic item in (dynamic)restricted!)
            {
                try
                {
                    events.Add(new CalendarEvent
                    {
                        Title = item.Subject ?? "Untitled",
                        Start = item.Start,
                        End = item.End,
                        IsAllDay = item.AllDayEvent,
                        CalendarColor = "#4A90D9",
                        JoinUrl = ExtractJoinUrl(item)
                    });
                }
                catch { }
                finally { ReleaseCom(item); }
                if (events.Count >= MaxEvents) break; // sorted by start: the rest come later
            }
        }
        finally
        {
            ReleaseCom(restricted);
            ReleaseCom(items);
            ReleaseCom(calFolder);
        }
        return events;
    }

    /// <summary>
    /// Events overlapping [from, to) across every Outlook store, for browsing other days
    /// in the expanded calendar. Runs on its own STA thread; empty if Outlook isn't open.
    /// </summary>
    public Task<List<CalendarEvent>> FetchRangeAsync(DateTime from, DateTime to)
    {
        var tcs = new TaskCompletionSource<List<CalendarEvent>>();
        var thread = new Thread(() =>
        {
            try { tcs.SetResult(FetchOutlookRange(from, to)); }
            catch { tcs.SetResult(new List<CalendarEvent>()); }
        })
        {
            IsBackground = true,
            Name = "WinNotch.CalendarRange"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private const int MaxRangeEventsPerStore = 400;

    private static List<CalendarEvent> FetchOutlookRange(DateTime from, DateTime to)
    {
        object? outlook = GetOrStartOutlook();
        OutlookAvailable = outlook != null;
        if (outlook == null) return new List<CalendarEvent>();

        object? ns = null;
        object? stores = null;
        var events = new List<CalendarEvent>();
        try
        {
            ns = ((dynamic)outlook).GetNamespace("MAPI");
            stores = ((dynamic)ns!).Stores;
            string filter = $"[Start] < '{to:g}' AND [End] > '{from:g}'";

            foreach (dynamic store in (dynamic)stores!)
            {
                object? calFolder = null, items = null, restricted = null;
                try
                {
                    calFolder = store.GetDefaultFolder(9);
                    items = ((dynamic)calFolder!).Items;
                    dynamic ditems = items!;
                    ditems.Sort("[Start]");
                    ditems.IncludeRecurrences = true;
                    restricted = ditems.Restrict(filter);

                    int count = 0;
                    foreach (dynamic item in (dynamic)restricted!)
                    {
                        try
                        {
                            events.Add(new CalendarEvent
                            {
                                Title = item.Subject ?? "Untitled",
                                Start = item.Start,
                                End = item.End,
                                IsAllDay = item.AllDayEvent,
                                CalendarColor = "",   // empty: the view falls back to the theme accent
                                JoinUrl = ExtractJoinUrl(item)
                            });
                        }
                        catch { }
                        finally { ReleaseCom(item); }
                        if (++count >= MaxRangeEventsPerStore) break;
                    }
                }
                catch { } // stores without a calendar (archives, public folders)
                finally
                {
                    ReleaseCom(restricted);
                    ReleaseCom(items);
                    ReleaseCom(calFolder);
                    ReleaseCom(store);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(stores);
            ReleaseCom(ns);
            ReleaseCom(outlook);
        }

        // The same meeting can live in more than one account.
        return events
            .GroupBy(e => (e.Title, e.Start))
            .Select(g => g.First())
            .OrderBy(e => e.Start)
            .ToList();
    }

    /// <summary>
    /// Running classic Outlook, or starts it through COM (no window, like automation does)
    /// and returns it. Null if classic Outlook can't be started (e.g. only new Outlook installed).
    /// </summary>
    private static object? GetOrStartOutlook()
    {
        var active = GetActiveOutlook();
        if (active != null) return active;
        try
        {
            var type = Type.GetTypeFromProgID("Outlook.Application");
            if (type == null) return null;
            var app = Activator.CreateInstance(type);
            EnsureKeepAlive();
            // A fresh instance needs a moment before the MAPI session answers.
            if (app != null)
            {
                for (int i = 0; i < 10; i++)
                {
                    try { var ns = ((dynamic)app).GetNamespace("MAPI"); ReleaseCom(ns); break; }
                    catch { Thread.Sleep(1000); }
                }
            }
            return app;
        }
        catch
        {
            return null;
        }
    }

    private static int _keepAliveStarted;

    /// <summary>
    /// A headless (automation) Outlook quits as soon as the last COM client lets go. Hold one
    /// reference on a dedicated STA thread for as long as WinNotch runs, so Outlook stays up.
    /// </summary>
    private static void EnsureKeepAlive()
    {
        if (Interlocked.Exchange(ref _keepAliveStarted, 1) != 0) return;
        var t = new Thread(() =>
        {
            object? held = null;
            try
            {
                var type = Type.GetTypeFromProgID("Outlook.Application");
                if (type != null) held = Activator.CreateInstance(type);
                Thread.Sleep(Timeout.Infinite);
            }
            catch { Interlocked.Exchange(ref _keepAliveStarted, 0); }
            finally { GC.KeepAlive(held); }
        })
        { IsBackground = true, Name = "WinNotch.OutlookKeepAlive" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    /// <summary>Start Outlook now (user clicked the prompt) and reload.</summary>
    public void StartOutlookAndRefresh()
    {
        OutlookAvailable = true;
        RefreshEvents();
    }

    private static string? ExtractJoinUrl(dynamic item)
    {
        string location = "", body = "";
        try { location = item.Location ?? ""; } catch { }
        try { body = item.Body ?? ""; } catch { }

        var match = JoinUrlRegex.Match(location);
        if (!match.Success) match = JoinUrlRegex.Match(body);
        return match.Success ? match.Value.TrimEnd('.', ',', ';', '>') : null;
    }

    private static void ReleaseCom(object? com)
    {
        try
        {
            if (com != null && Marshal.IsComObject(com))
                Marshal.ReleaseComObject(com);
        }
        catch { }
    }

    /// <summary>
    /// Equivalent of Marshal.GetActiveObject (removed in .NET Core+):
    /// returns the running Outlook.Application or null if Outlook isn't open.
    /// </summary>
    private static object? GetActiveOutlook()
    {
        try
        {
            if (CLSIDFromProgID("Outlook.Application", out var clsid) != 0)
                return null;

            return GetActiveObject(ref clsid, IntPtr.Zero, out var obj) == 0 ? obj : null;
        }
        catch
        {
            return null;
        }
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int CLSIDFromProgID(string lpszProgID, out Guid pclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

    public void Dispose()
    {
        _refreshTimer?.Stop();
    }
}
