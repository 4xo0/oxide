using System;
using System.Collections.Generic;
using System.Threading;
using Oxide.Detours;

namespace Oxide.Diagnostics;

public static class DetourWatchdog
{
    private static readonly object Sync = new();
    private static readonly List<WeakReference<OxideDetour>> Tracked = new();
    private static Timer? timer;
    private static int intervalMs = 15;
    private static bool enabled = true;

    public static bool Enabled
    {
        get { lock (Sync) return enabled; }
        set
        {
            lock (Sync)
            {
                enabled = value;
                if (!enabled)
                {
                    timer?.Dispose();
                    timer = null;
                }
                else if (Tracked.Count > 0 && timer is null)
                {
                    StartTimerNoLock();
                }
            }
        }
    }

    public static int IntervalMs
    {
        get { lock (Sync) return intervalMs; }
        set
        {
            int clamped = Math.Max(2, value);
            lock (Sync)
            {
                intervalMs = clamped;
                timer?.Change(clamped, clamped);
            }
        }
    }

    internal static void Register(OxideDetour detour)
    {
        lock (Sync)
        {
            Tracked.Add(new WeakReference<OxideDetour>(detour));
            if (enabled && timer is null)
                StartTimerNoLock();
        }
    }

    internal static void Unregister(OxideDetour detour)
    {
        lock (Sync)
        {
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (!Tracked[i].TryGetTarget(out var d) || ReferenceEquals(d, detour))
                    Tracked.RemoveAt(i);
            }

            if (Tracked.Count == 0 && timer is not null)
            {
                timer.Dispose();
                timer = null;
            }
        }
    }

    public static void SweepNow()
    {
        List<OxideDetour>? snapshot = null;
        lock (Sync)
        {
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (Tracked[i].TryGetTarget(out var d))
                {
                    snapshot ??= new List<OxideDetour>(Tracked.Count);
                    snapshot.Add(d);
                }
                else
                {
                    Tracked.RemoveAt(i);
                }
            }

            if (Tracked.Count == 0 && timer is not null)
            {
                timer.Dispose();
                timer = null;
            }
        }

        if (snapshot is null)
            return;

        for (int i = 0; i < snapshot.Count; i++)
        {
            try { snapshot[i].EnsureApplied(); }
            catch { }
        }
    }

    private static void StartTimerNoLock() =>
        timer = new Timer(_ => SweepNow(), null, intervalMs, intervalMs);
}
