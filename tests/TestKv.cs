using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using HumanMacro.Core;

class TestKv
{
    static void Check(bool cond, string msg)
    {
        if (!cond) throw new Exception("FAIL: " + msg);
    }

    static void ModelBasics()
    {
        var m = new KvModel(16);
        m.MapKey(0, 0x50); // P
        m.MapKey(4, 0x45); // E
        m.MaxBarAge = 0.5;
        m.KpsWindow = 1.0;

        // 未映射的键忽略
        m.HandleEvent(0.0, 0x7A, true);
        Check(m.TotalHits == 0, "unmapped key ignored");

        m.HandleEvent(0.1, 0x50, true);
        Check(m.TotalHits == 1 && m.SlotHits(0) == 1 && m.IsHeld(0), "hit counted and held");
        Check(m.WriteAbs - m.ReadAbs == 1, "one bar");
        var b = m.GetBar(m.ReadAbs);
        Check(Math.Abs(b.Start - 0.1) < 1e-12 && b.End < 0 && b.Slot == 0, "bar fields");
        Check(m.Flash(0, 0.15, 0.1) > 0.4f && m.Flash(0, 0.2, 0.1) == 0f, "flash decay");

        m.HandleEvent(0.2, 0x50, false);
        Check(!m.IsHeld(0), "released");
        Check(Math.Abs(m.GetBar(m.ReadAbs).End - 0.2) < 1e-12, "end set");
        m.Advance(0.4);
        Check(m.WriteAbs - m.ReadAbs == 1 && m.Kps == 1, "bar alive before max age, kps 1");
        m.Advance(0.71);
        Check(m.WriteAbs - m.ReadAbs == 0 && m.Kps == 0, "expired after max age");

        // 松开丢失：再次按下时旧段被强制闭合
        m.HandleEvent(1.0, 0x50, true);
        m.HandleEvent(1.1, 0x50, true);
        Check(m.WriteAbs - m.ReadAbs == 2, "two bars");
        Check(Math.Abs(m.GetBar(m.WriteAbs - 2).End - 1.1) < 1e-12, "lost release closed old bar");
        Check(m.IsHeld(0), "new bar held");

        // KPS 窗口
        var m2 = new KvModel(16);
        m2.MapKey(0, 0x50);
        m2.MaxBarAge = 0.2;
        for (int i = 0; i < 10; i++)
        {
            m2.HandleEvent(10.0 + i * 0.01, 0x50, true);
            m2.HandleEvent(10.0 + i * 0.01 + 0.004, 0x50, false);
        }
        m2.Advance(10.1);
        Check(m2.TotalHits == 10 && m2.Kps == 10, "kps counts hits in window");
        m2.Advance(11.2);
        Check(m2.Kps == 0, "kps decays");
        Console.WriteLine("PASS model basics");
    }

    static void QueueTests()
    {
        // 溢出：丢最旧
        var q = new KvEventQueue(16);
        for (int i = 0; i < 100; i++) q.Enqueue(i, 1, (i & 1) == 0);
        Check(q.Dropped == 100 - 15, "ring drops oldest, got dropped=" + q.Dropped);
        var buf = new KvEventQueue.Raw[64];
        int n = q.Drain(buf);
        Check(n == 15 && buf[0].Time == 85 && buf[14].Time == 99, "drain keeps newest");

        // 线程安全：两个生产者并发写入，消费者排空
        var q2 = new KvEventQueue(1 << 16);
        var producers = new[] {
            new Thread(() => { for (int i = 0; i < 20000; i++) q2.Enqueue(i, 0x50, true); }),
            new Thread(() => { for (int i = 0; i < 20000; i++) q2.Enqueue(i, 0x45, false, 1); })
        };
        foreach (var t in producers) t.Start();
        var buf2 = new KvEventQueue.Raw[1024];
        int got = 0;
        var sw = Stopwatch.StartNew();
        while (got < 40000 && sw.Elapsed.TotalSeconds < 5)
        {
            int g = q2.Drain(buf2);
            got += g;
            if (g == 0) Thread.Sleep(1);
        }
        foreach (var t in producers) t.Join();
        got += q2.Drain(buf2);
        Check(got == 40000 && q2.Dropped == 0, "concurrent enqueue/drain lost events: got=" + got + " dropped=" + q2.Dropped);
        Console.WriteLine("PASS queue overflow/concurrency (" + sw.Elapsed.TotalMilliseconds.ToString("F1") + " ms)");
    }

    static void RingOverflow()
    {
        var m = new KvModel(16);
        m.MapKey(0, 0x50);
        m.MaxBarAge = 100.0; // 不让过期
        for (int i = 0; i < KvModel.Capacity + 5000; i++)
        {
            m.HandleEvent(i * 1e-4, 0x50, true);
            m.HandleEvent(i * 1e-4 + 2e-5, 0x50, false);
        }
        long alive = m.WriteAbs - m.ReadAbs;
        Check(alive == KvModel.Capacity, "ring bounded at capacity, alive=" + alive);
        Check(m.TotalHits == KvModel.Capacity + 5000, "total hits not lost");
        m.Advance(1e9);
        Check(m.WriteAbs - m.ReadAbs == 0, "all expired");
        Console.WriteLine("PASS ring overflow bounded");
    }

    // 模拟渲染线程每帧做的事：排空事件 → 更新模型 → 快照活动雨段 → 逐段计算颜色（近似网格构建的数据准备）
    static void Stress(int pressesPerSecond, double seconds, int keys)
    {
        var m = new KvModel(16);
        var vks = new int[keys];
        for (int k = 0; k < keys; k++)
        {
            vks[k] = 0x30 + k;
            m.MapKey(k, vks[k]);
        }
        m.MaxBarAge = 0.535; // 300px / 560px/s
        var scratch = new KvEventQueue.Raw[4096];
        double pressPeriod = 1.0 / pressesPerSecond;
        double hold = 0.012; // 12ms 按压时长
        long total = (long)(pressesPerSecond * seconds);
        int frames = (int)(seconds * 60);
        double frameDt = 1.0 / 60.0;

        long produced = 0;
        int keyCursor = 0;
        double nextPress = 0.0;
        int maxActive = 0;
        long colorSink = 0;
        var sw = Stopwatch.StartNew();
        var frameTimes = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            double now = (f + 1) * frameDt;
            long t0 = Stopwatch.GetTimestamp();
            // 生成这一帧内发生的按键事件（直接进模型，等价于已排空的队列）
            while (nextPress < now && produced < total)
            {
                double pt = nextPress;
                int vk = vks[keyCursor % keys];
                m.HandleEvent(pt, vk, true);
                m.HandleEvent(pt + hold, vk, false);
                nextPress += pressPeriod;
                produced++;
                keyCursor++;
            }
            m.Advance(now);
            // 快照 + 颜色计算（与 PopulateLayer 的每段工作同阶）
            int active = 0;
            long rd = m.ReadAbs, wr = m.WriteAbs;
            for (long a = rd; a < wr; a++)
            {
                var b = m.GetBar(a);
                double topD = (now - b.Start) * 560.0;
                if (topD > 300.0) topD = 300.0;
                double botD = b.End >= 0 ? (now - b.End) * 560.0 : 0.0;
                if (topD <= botD) continue;
                active++;
                float t0f = (float)(botD / 300.0), t1f = (float)(topD / 300.0);
                colorSink += (long)((1f - t0f) * 255f) + (long)((1f - t1f) * 255f);
            }
            if (active > maxActive) maxActive = active;
            frameTimes[f] = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        }
        sw.Stop();
        Array.Sort(frameTimes);
        Console.WriteLine("Stress {0}/s x {1:F1}s: events={2} maxActive={3} avgFrame={4:F3}ms p95={5:F3}ms max={6:F3}ms total={7:F1}ms dropped={8}",
            pressesPerSecond, seconds, produced, maxActive, sw.Elapsed.TotalMilliseconds / frames,
            frameTimes[(int)(frames * 0.95)], frameTimes[frames - 1], sw.Elapsed.TotalMilliseconds, KvBus.Queue.Dropped);
        Check(produced == total, "all presses produced");
        Check(maxActive > 0, "bars active");
        Check(sw.Elapsed.TotalMilliseconds / frames < 4.0, "frame work too slow: " + (sw.Elapsed.TotalMilliseconds / frames).ToString("F2") + "ms");
    }

    static void Main()
    {
        ModelBasics();
        QueueTests();
        RingOverflow();
        Stress(1500, 3.0, 16);
        Stress(3000, 3.0, 16);
        Stress(5000, 3.0, 16);
        Stress(10000, 3.0, 16);
        Console.WriteLine("PASS all KV tests");
    }
}
