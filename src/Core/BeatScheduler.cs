using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Runtime.InteropServices;

namespace HumanMacro.Core
{
    // 只有调度线程持有按键状态。换谱、暂停、跳转时在下一轮发键前释放。
    public sealed class BeatScheduler : IDisposable
    {
        private readonly object gate = new object();
        private readonly Thread thread;
        private readonly Action<KeyEvent> send;
        private readonly KeyEvent[] held = new KeyEvent[256];
        private List<KeyEvent> plan;
        private bool active, stopped, release;
        private double position, pitch;
        private long stamp;
        private int cursor;
        private const double MaxAge = 0.100;
        private static double Seconds(long ticks) => ticks / (double)Stopwatch.Frequency;

        public BeatScheduler(Action<KeyEvent> output)
        {
            send = output;
            thread = new Thread(Run) { IsBackground = true, Name = "HumanMacro.Clock" };
            try { thread.Priority = ThreadPriority.AboveNormal; } catch (Exception) { }
            thread.Start();
        }

        public static int Locate(List<KeyEvent> events, double target)
        {
            int lo = 0, hi = events.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (events[mid].Time < target) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        public void Sync(List<KeyEvent> events, double song, double rate, long sample)
        {
            lock (gate)
            {
                double elapsed = Seconds(sample - stamp);
                double drift = song - (position + elapsed * pitch);
                if (!active || plan != events || elapsed > MaxAge || Math.Abs(drift) > .055 * rate)
                {
                    release = true;
                    cursor = Locate(events, song);
                    Monitor.Pulse(gate);
                }
                else if (rate != pitch || Math.Abs(drift) > .001 * rate) Monitor.Pulse(gate);
                plan = events;
                position = song;
                pitch = rate;
                stamp = sample;
                active = true;
            }
        }

        public void Pause()
        {
            lock (gate)
            {
                if (!active) return;
                active = false;
                release = true;
                Monitor.Pulse(gate);
            }
        }

        private void ReleaseAll()
        {
            for (int k = 0; k < held.Length; k++)
            {
                if (!held[k].Down) continue;
                held[k].Down = false;
                send(held[k]);
            }
        }

        // Windows 10 1803+ 支持高分辨率等待，不改系统定时器精度。
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CreateWaitableTimerExW(IntPtr attributes, string name, uint flags, uint access);
        [DllImport("kernel32.dll")]
        private static extern bool SetWaitableTimer(IntPtr timer, ref long due, int period, IntPtr callback, IntPtr arg, bool resume);
        [DllImport("kernel32.dll")]
        private static extern uint WaitForSingleObject(IntPtr handle, uint timeoutMs);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private void Run()
        {
            IntPtr timer = IntPtr.Zero;
            try
            {
                if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                {
                    const uint HighResolution = 2, ModifyAndWait = 0x100002;
                    timer = CreateWaitableTimerExW(IntPtr.Zero, null, HighResolution, ModifyAndWait);
                }
                while (true)
                {
                    double wait;
                    lock (gate)
                    {
                        if (release) { ReleaseAll(); release = false; }
                        if (stopped) return;
                        if (!active || cursor == plan.Count) { Monitor.Wait(gate); continue; }
                        double age = Seconds(Stopwatch.GetTimestamp() - stamp);
                        if (age > MaxAge) { active = false; ReleaseAll(); continue; }
                        var ev = plan[cursor];
                        wait = (ev.Time - position) / pitch - age;
                        if (wait <= 0)
                        {
                            cursor++;
                            int k = ev.Key.Vk;
                            if (ev.Down != held[k].Down)
                            {
                                send(ev);
                                held[k] = ev;
                            }
                            continue;
                        }
                        if (wait > .025)
                        {
                            Monitor.Wait(gate, Math.Min(40, (int)(wait * 1000) - 20));
                            continue;
                        }
                    }
                    // 等待期间不持有时钟锁。每次醒来重新检查暂停、换谱与音频时钟。
                    if (wait > .00085 && timer != IntPtr.Zero)
                    {
                        long due = -(long)(Math.Min(wait - .00065, .006) * 10000000);
                        if (SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false) &&
                            WaitForSingleObject(timer, 12) == 0) continue;
                        CloseHandle(timer);
                        timer = IntPtr.Zero;
                    }
                    if (wait > .001) Thread.Yield();
                    else Thread.SpinWait(32);
                }
            }
            catch (Exception error) { Failure = error; }
            finally
            {
                if (timer != IntPtr.Zero) CloseHandle(timer);
                ReleaseAll();
            }
        }

        public volatile Exception Failure;
        public void Dispose()
        {
            lock (gate) { stopped = true; Monitor.Pulse(gate); }
            thread.Join();
        }
    }
}
