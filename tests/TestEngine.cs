using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Globalization;
using System.Collections.Generic;
using System.Diagnostics;
using HumanMacro.Core;

class TestEngine
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static Note[] Line(int count, double interval, double beats = double.NaN)
    {
        return Enumerable.Range(0, count).Select(i => new Note(i * interval, i + 1, beats)).ToArray();
    }
    static Note[] SameTime(int count)
    {
        return Enumerable.Range(0, count).Select(i => new Note(0, i + 1, double.NaN)).ToArray();
    }
    static Note[] FromTimes(double[] ms)
    {
        return ms.Select((t, i) => new Note(t / 1000.0, i + 1, double.NaN)).ToArray();
    }

    static EngineResult Verify(IList<Note> notes, EngineOptions opts = null)
    {
        opts = opts ?? new EngineOptions();
        var plan = TechniqueEngine.Build(notes, opts);
        var held = new Dictionary<int, int>();
        int next = 0;
        double last = double.NegativeInfinity;
        foreach (var ev in plan.Events)
        {
            Check(ev.Time >= last - 1e-12, "event order");
            last = ev.Time;
            if (ev.Down)
            {
                Check(ev.NoteIndex == next++, "missing/duplicate down");
                if (!opts.HumanTiming)
                    Check(Math.Abs(ev.Time - notes[ev.NoteIndex].Time - opts.Pitch * opts.OffsetMs / 1000) < 1e-10,
                        "note must be pressed at its own time, floor " + notes[ev.NoteIndex].Floor);
                Check(!held.ContainsKey(ev.Key.Vk), "key pressed while still held");
                held.Add(ev.Key.Vk, ev.NoteIndex);
            }
            else
            {
                Check(held.ContainsKey(ev.Key.Vk) && held[ev.Key.Vk] == ev.NoteIndex, "wrong release");
                Check(ev.Time > notes[ev.NoteIndex].Time + opts.Pitch * opts.OffsetMs / 1000 - 1e-12, "release before down");
                held.Remove(ev.Key.Vk);
            }
        }
        Check(held.Count == 0 && next == notes.Count && plan.Events.Count == notes.Count * 2, "missing event");
        if (opts.HumanTiming) return plan;
        foreach (var ev in plan.Events)
        {
            if (!ev.Down) continue;
            double holdEnd = notes[ev.NoteIndex].HoldEnd;
            if (double.IsNaN(holdEnd)) continue;
            var up = plan.Events.First(x => !x.Down && x.NoteIndex == ev.NoteIndex);
            Check(up.Time >= holdEnd - 1e-9, "hold released too early at floor " + notes[ev.NoteIndex].Floor);
        }
        return plan;
    }
    static string Keys(EngineResult r) => string.Join(" ", r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).Select(e => e.Key.Name));
    static void CheckKeys(Note[] notes, string expected, EngineOptions opts = null)
    {
        opts = opts ?? new EngineOptions();
        var keys = Keys(Verify(notes, opts));
        Check(keys == expected, "expected [" + expected + "], got [" + keys + "]");
    }

    static void Cases()
    {
        Verify(new Note[0]);
        int cases = 0;
        foreach (int bpm in new[] { 120, 166, 180, 200, 240, 300, 320, 432, 600, 1360 })
        foreach (int length in new[] { 2, 3, 4, 5, 6, 7, 8, 17, 128 })
        foreach (double pitch in new[] { 0.5, 1, 1.5, 2 })
        {
            var notes = Line(length, 7.5 / bpm, 0.125);
            Verify(notes, new EngineOptions { Pitch = pitch, OffsetMs = -2.5 });
            cases++;
        }
        Check(Verify(Line(32, 0.019)).Chords.Count == 32, "uniform fast tail");

        // 押轮：速率决定轮宽（1 单指 → 2 双指 → 4 → 8 → 12 → 16）
        CheckKeys(Line(8, 60.0 / 1360, 1.0), "= P 2 E = P 2 E");
        CheckKeys(Line(8, 60.0 / 1360, 1.0), "2 E = P 2 E = P", new EngineOptions { MainHand = Hand.Left });
        CheckKeys(Line(8, 60.0 / 2880, 1.0), "\\ Backspace = P Tab 1 2 E");
        CheckKeys(Line(8, 60.0 / 2880, 1.0), "Tab 1 2 E \\ Backspace = P", new EngineOptions { MainHand = Hand.Left });
        CheckKeys(Line(4, 60.0 / 328, 1.0), "P P P P");          // 单指：主手 P 连点
        CheckKeys(Line(4, 60.0 / 720, 1.0), "P E P E");          // 双指：交互
        CheckKeys(Line(4, 0.278, 1.0), "P P P P");
        // 12 轮：上排 8 键整体 → 下排内侧 4 键整体
        CheckKeys(Line(24, 60.0 / 4320, 1.0),
            "\\ Backspace = P Tab 1 2 E Period Comma C Space \\ Backspace = P Tab 1 2 E Period Comma C Space",
            new EngineOptions { KeyCount = 16 });
        // 16 轮：每手 8 键，每列先上后下
        CheckKeys(Line(16, 60.0 / 5760, 1.0),
            "\\ H Backspace Return = Period P Comma Tab CapsLock 1 LeftShift 2 C E Space",
            new EngineOptions { KeyCount = 16 });
        CheckKeys(Line(16, 60.0 / 2880, 1.0),
            "\\ Backspace = P Tab 1 2 E \\ Backspace = P Tab 1 2 E",
            new EngineOptions { KeyCount = 16 });
        CheckKeys(Line(16, 60.0 / 5760, 1.0),
            "\\ Backspace = P Tab 1 2 E \\ Backspace = P Tab 1 2 E"); // 8K 最高 8 轮
        // 单键速率上限：默认 6.5 → 50ms 直线是 4 轮；搬到 10 → 退为双指交互
        CheckKeys(Line(6, 0.05, 0.5), "= P 2 E = P");
        CheckKeys(Line(6, 0.05, 0.5), "P E P E P E", new EngineOptions { MaxKeyCps = 10.0 });

        // 混合慢速（8 分/4 分交替，局部中位数会误判成单指）：轮宽要稳定在双指 P/E，不能掉回单指连点
        {
            double[] pat = { 234, 117, 117, 117, 117, 234 };
            var ms = new List<double> { 0 };
            for (int i = 0; i < 30; i++) ms.Add(ms[ms.Count - 1] + pat[i % pat.Length]);
            var r = Verify(FromTimes(ms.ToArray()));
            var dk = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).Select(e => e.Key.Name).ToArray();
            int maxRun = 1, run = 1;
            for (int i = 4; i < dk.Length; i++) { if (dk[i] == dk[i - 1]) run++; else run = 1; if (run > maxRun) maxRun = run; }
            Check(maxRun <= 1 && dk.Distinct().Count() == 2, "mixed slow stream should stay 2-finger alternate, maxRun=" + maxRun + " keys=" + string.Join("", dk.Distinct()));
            Console.WriteLine("PASS mixed slow stream stays 2-finger");
        }
        // 高密度临界抖动（约 50 次/秒 ±1ms）：轮宽要稳定停在 8 轮，不能闪到 12 轮拍下排键
        {
            var ms = new List<double>();
            double t = 0;
            for (int i = 0; i < 40; i++)
            {
                ms.Add(t * 1000);
                t += 0.020 + (i % 3 == 0 ? 0.001 : i % 3 == 1 ? -0.001 : 0.0);
            }
            var r = Verify(FromTimes(ms.ToArray()));
            var dk = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).Select(e => e.Key.Name).ToArray();
            Check(dk.All(k => k == "\\" || k == "Backspace" || k == "=" || k == "P" || k == "Tab" || k == "1" || k == "2" || k == "E"),
                "50/s jitter must stay 8-wheel without lower-row flash: " + Keys(r));
            Console.WriteLine("PASS dense 50/s jitter stays 8-wheel (no 12-wheel flash)");
        }
        // 66+ 次/秒持续高速：升到 12 轮并完整循环（下排 4 键成组出现）
        CheckKeys(Line(24, 1.0 / 68.0, 1.0),
            "\\ Backspace = P Tab 1 2 E Period Comma C Space \\ Backspace = P Tab 1 2 E Period Comma C Space",
            new EngineOptions { KeyCount = 16 });
        // 从高速 8 轮回落到慢速：降轮回 2 轮（不再一直挂着 8 轮固定键盘）
        {
            var ms = new List<double>();
            for (int i = 0; i < 24; i++) ms.Add(i * 20.0);
            double start = 24 * 20.0;
            for (int i = 0; i < 40; i++) ms.Add(start + i * 80.0);
            var r = Verify(FromTimes(ms.ToArray()));
            var dk = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).Select(e => e.Key.Name).ToArray();
            bool tailOk = true;
            for (int i = dk.Length - 30; i < dk.Length; i++) { if (dk[i] != "P" && dk[i] != "E") tailOk = false; }
            Check(tailOk, "width should downgrade after speed drops: " + string.Join(" ", dk.Skip(dk.Length - 20)));
            Console.WriteLine("PASS wheel width downgrades on slower section");
        }

        // 双押：同一手两指；16 分直线 + 8 分双押 → 双押固定主手（事件交替下的自然结果）
        {
            var ms = new List<double>();
            for (int beat = 0; beat < 2; beat++)
            {
                double b = beat * 320.0;
                ms.Add(b); ms.Add(b);        // 双押
                ms.Add(b + 80.0);            // 单
                ms.Add(b + 160.0); ms.Add(b + 160.0); // 双押
                ms.Add(b + 240.0);           // 单
            }
            var notes = FromTimes(ms.ToArray());
            var r = Verify(notes);
            var down = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).ToArray();
            // 双押（0,1 / 3,4 / 6,7 / 9,10）都在右手（=,P），单音（2,5,8,11）都在左手（E）
            foreach (int i in new[] { 0, 3, 6, 9 })
            {
                Check(down[i].Key.Hand == Hand.Right && down[i + 1].Key.Hand == Hand.Right,
                    "8th double should be main-hand two fingers");
            }
            foreach (int i in new[] { 2, 5, 8, 11 })
                Check(down[i].Key.Hand == Hand.Left, "single between 8th doubles goes to sub hand");
            Console.WriteLine("PASS 16th line + 8th doubles on main hand");
        }
        // 双押：16 分直线 + 6 分双押 → 主副手轮流打双押（保持交互）
        {
            var ms = new List<double>();
            for (int cycle = 0; cycle < 3; cycle++)
            {
                double b = cycle * 240.0;
                ms.Add(b); ms.Add(b);   // 双押
                ms.Add(b + 80.0);       // 单
                ms.Add(b + 160.0);      // 单
            }
            var notes = FromTimes(ms.ToArray());
            var r = Verify(notes);
            var down = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).ToArray();
            // 双押在 0,1 / 4,5 / 8,9：手性应主、副、主交替
            Check(down[0].Key.Hand == Hand.Right && down[1].Key.Hand == Hand.Right, "first double main hand");
            Check(down[4].Key.Hand == Hand.Left && down[5].Key.Hand == Hand.Left, "second double sub hand");
            Check(down[8].Key.Hand == Hand.Right && down[9].Key.Hand == Hand.Right, "third double main hand");
            Console.WriteLine("PASS 16th line + 6th doubles alternate hands");
        }
        // 单音/双押按 8 分交替（如 8 分单音 + 8 分双押）：相位应对齐到双押落在主手，单音在副手
        {
            var ms = new List<double>();
            for (int i = 0; i < 4; i++)
            {
                ms.Add(i * 234.0 + 0.0); ms.Add(i * 234.0 + 0.0); // 双押（主）
                ms.Add(i * 234.0 + 117.0);                         // 单（副）
            }
            var notes = FromTimes(ms.ToArray());
            // 先让首事件是单音，再是双押：单 117ms 双 117ms 交替，验证相位翻转后双押仍归主手
            var ms2 = new List<double>();
            for (int i = 0; i < 4; i++)
            {
                ms2.Add(i * 234.0);                                // 单（副）
                ms2.Add(i * 234.0 + 117.0); ms2.Add(i * 234.0 + 117.0); // 双押（主）
            }
            var r2 = Verify(FromTimes(ms2.ToArray()));
            var d2 = r2.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).ToArray();
            Check(d2[0].Key.Hand == Hand.Left, "lead-in single goes to sub hand");
            Check(d2[1].Key.Hand == Hand.Right && d2[2].Key.Hand == Hand.Right, "double aligned to main hand");
            Check(d2[3].Key.Hand == Hand.Left, "next single on sub hand");
            Check(d2[4].Key.Hand == Hand.Right && d2[5].Key.Hand == Hand.Right, "second double on main hand");
            Console.WriteLine("PASS single/double alternation aligns doubles to main hand");
        }
        // 8 轮里塞伪多押：8k 轮为底（第一个音继续走 8 轮），叠音用下排键补（大拇指中间四键优先轮流）
        {
            var notes = new List<Note>();
            double t = 0;
            for (int i = 0; i < 12; i++)
            {
                notes.Add(new Note(t, 2 * i + 1, 0.8333));                // 底音（轮指）
                notes.Add(new Note(t + 0.0049, 2 * i + 2, 0.1667));       // 伪多押叠音（1/6 拍）
                t += 0.0244;
            }
            var r = Verify(notes, new EngineOptions { KeyCount = 16 });
            var down = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).ToArray();
            Check(r.Chords.Count(c => c.Count > 1) == 12, "expected 12 pseudo-chords, got " + r.Chords.Count(c => c.Count > 1));
            string baseKeys = string.Join(" ", Enumerable.Range(0, 12).Select(i => down[2 * i].Key.Name));
            string extraKeys = string.Join(" ", Enumerable.Range(0, 12).Select(i => down[2 * i + 1].Key.Name));
            Check(baseKeys == "\\ Backspace = P Tab 1 2 E \\ Backspace = P", "8-wheel base must keep rolling: " + baseKeys);
            Check(extraKeys == "Space Comma C Period Space Comma C Period Space Comma C Period",
                "pseudo-chord extras must use bottom thumb keys (middle four): " + extraKeys);
            Console.WriteLine("PASS 8-wheel base with pseudo-chords on bottom thumb keys");
        }
        // 8 轮 + 7 音伪多押（底音 + 6 叠音）：底音走 8 轮，6 个叠音先用下排中四键、再多出 2 个用下排外侧键
        {
            var notes = new List<Note>();
            double t = 0;
            for (int i = 0; i < 8; i++)
            {
                notes.Add(new Note(t, 7 * i + 1, 1.0));
                for (int q = 1; q <= 6; q++) notes.Add(new Note(t + q * 0.0013, 7 * i + q + 1, 0.0056));
                t += 0.0244;
            }
            var r = Verify(notes, new EngineOptions { KeyCount = 16 });
            var down = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).ToArray();
            Check(r.Chords.Count(c => c.Count > 1) == 8, "expected 8 flam chords");
            string baseKeys = string.Join(" ", Enumerable.Range(0, 8).Select(i => down[7 * i].Key.Name));
            string firstExtras = string.Join(" ", Enumerable.Range(1, 6).Select(q => down[q].Key.Name));
            Check(baseKeys == "\\ Backspace = P Tab 1 2 E", "7-note flam base must keep rolling: " + baseKeys);
            Check(firstExtras == "Space Comma C Period LeftShift Return", "flam extras thumb4 then outer: " + firstExtras);
            Console.WriteLine("PASS wheel pseudo-chord extras: thumb four first, outer keys overflow");
        }
        // 4 轮下 16 分直线 + 8 分双押：双押固定主手，单音在副手 2/E 轮转
        {
            var ms = new List<double>();
            for (int i = 0; i < 4; i++)
            {
                double b = i * 234.0;
                ms.Add(b); ms.Add(b);        // 双押
                ms.Add(b + 58.6);            // 单
                ms.Add(b + 117.2); ms.Add(b + 117.2);
                ms.Add(b + 175.8);
            }
            var notes = FromTimes(ms.ToArray());
            var r = Verify(notes);
            var down = r.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).ToArray();
            foreach (int i in new[] { 0, 3, 6, 9 })
                Check(down[i].Key.Hand == Hand.Right && down[i + 1].Key.Hand == Hand.Right, "4-wheel doubles on main hand");
            Console.WriteLine("PASS 4-wheel 16th line + 8th doubles on main hand");
        }
        // 休止后从主手重新起手（不会莫名变成左手）
        {
            var notes = new[] { new Note(0.0, 1, double.NaN), new Note(0.08, 2, double.NaN), new Note(1.08, 3, double.NaN), new Note(1.16, 4, double.NaN) };
            var keys = Keys(Verify(notes));
            Check(keys == "P E P E", "rest resets to main hand: " + keys);
        }

        // 同一时刻多押：同手外→内按下；超过本手键数时向副手借键
        CheckKeys(SameTime(4), "\\ Backspace = P");
        CheckKeys(SameTime(5), "\\ Backspace = P E");
        var six16 = Verify(SameTime(6), new EngineOptions { KeyCount = 16 });
        Check(six16.Events.Where(e => e.Down && e.Time == 0).Select(e => e.Key.Name).Distinct().Count() == 6, "16K 6-press chord");

        // Hold 长按：键保持到 Hold 结束之后，后续音符避开占用键
        var holdNote = Verify(new[] { new Note(0, 1, double.NaN, 0.5), new Note(0.5, 2, 1.0), new Note(1.0, 3, 1.0) });
        var holdDown = holdNote.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).Select(e => e.Key.Name).ToArray();
        var holdUp0 = holdNote.Events.Where(e => !e.Down && e.NoteIndex == 0).Select(e => e.Time).First();
        Check(holdUp0 >= 0.5 && holdDown[0] != holdDown[1], "hold key held through hold end, next note borrows other key: " + string.Join(",", holdDown));

        // 惯性内轮：外层按住不松，最内层按完后由内向外依次抬起
        var hold = Verify(Line(8, 60.0 / 2880, 1.0));
        var downMap = new Dictionary<int, double>(); var upMap = new Dictionary<int, double>();
        foreach (var ev in hold.Events) { if (ev.Down) downMap[ev.NoteIndex] = ev.Time; else upMap[ev.NoteIndex] = ev.Time; }
        var dseq = hold.Events.Where(e => e.Down).OrderBy(e => e.NoteIndex).Select(e => e.Key.Name).ToArray();
        Check(string.Join(" ", dseq).StartsWith("\\ Backspace = P Tab 1 2 E"), "8-wheel outward-to-inward order");
        for (int k = 0; k < 4; k++) Check(upMap[k] > downMap[3] - 1e-9, "right-hand outer held through innermost");
        Check(upMap[3] < upMap[2] && upMap[2] < upMap[1] && upMap[1] < upMap[0], "right-hand inner-to-outer release staircase");
        Check(upMap[0] - downMap[0] > 2 * (upMap[3] - downMap[3]), "outer finger held longer than inner");
        for (int k = 4; k < 8; k++) Check(upMap[k] > downMap[7] - 1e-9, "left-hand outer held through innermost");
        Check(upMap[7] < upMap[6] && upMap[6] < upMap[5] && upMap[5] < upMap[4], "left-hand inner-to-outer release staircase");

        // 高速密集谱 + 拟人时间：同键 5ms 级复用也不能被抖动打成倒序/重叠
        var human = new EngineOptions { KeyCount = 16, Stamina = true, HumanTiming = true, TimingSigmaMs = 1.0, TimingBiasMs = 0.4, Seed = 20261215 };
        Verify(Line(400, 0.005, 0.1), human);
        Verify(Line(400, 0.0025, 0.05), human);
        Console.WriteLine("PASS hand/tech cases=" + cases + ", wheels 1/2/4/8/12/16, doubles, rest reset, chords, holds, inertial staircase, human timing clamp");
    }
    static void Clock()
    {
        var events = Verify(Line(160, 1.0 / 48, 1)).Events;
        var errors = new List<double>();
        long start = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
        Func<double> elapsed = () => (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
        using (var clock = new BeatScheduler(e => { if (e.Down) errors.Add((elapsed() - e.Time) * 1000); }))
        {
            while (elapsed() < 3.5) { long t = Stopwatch.GetTimestamp(); clock.Sync(events, (t - start) / (double)Stopwatch.Frequency, 1, t); Thread.Sleep(8); }
            Check(clock.Failure == null, "worker failure");
        }
        errors.Sort();
        Console.WriteLine("Timing: {0}/160, min {1:F3} p50 {2:F3} p95 {3:F3} max {4:F3} ms", errors.Count, errors[0], errors[errors.Count / 2], errors[errors.Count * 95 / 100], errors.Last());
        Check(errors.Count == 160 && errors[0] >= 0, "dispatch count or early event");
        var sent = new List<KeyEvent>();
        using (var ready = new AutoResetEvent(false))
        using (var clock = new BeatScheduler(ev => { sent.Add(ev); ready.Set(); }))
        {
            clock.Sync(events, 1, 1, Stopwatch.GetTimestamp());
            Check(ready.WaitOne(200), "seek"); clock.Pause();
            Check(ready.WaitOne(200), "release");
        }
        Check(sent.Count == 2 && sent[0].NoteIndex == 48 && sent[0].Down && !sent[1].Down, "pause/seek");
        Console.WriteLine("PASS seek and pause");
    }
    static void Main(string[] files)
    {
        try { RunAll(files); }
        catch (Exception ex) { Console.WriteLine("FAILED: " + ex.GetType().Name + " " + ex.Message); Environment.ExitCode = 1; }
    }
    static void RunAll(string[] files)
    {
        Cases();
        foreach (string file in files)
        {
            var notes = File.ReadAllLines(file).Select(l => l.Split(new[] { ',' })).Select(f => new Note(double.Parse(f[0], CultureInfo.InvariantCulture), int.Parse(f[1]), double.Parse(f[2], CultureInfo.InvariantCulture))).ToArray();
            var result = Verify(notes);
            File.WriteAllLines(file + ".keys", result.Events.Where(e => e.Down).Select(e => notes[e.NoteIndex].Floor + "," + e.Key.Name));
            Console.WriteLine("PASS {0}: {1} notes, {2} groups", Path.GetFileName(file), notes.Length, result.Chords.Count);
        }
        var stress = Line(10000, 1.0 / 48, 1);
        var sw = Stopwatch.StartNew();
        for (int j = 0; j < 30; j++) TechniqueEngine.Build(stress, new EngineOptions());
        Console.WriteLine("Plan 10k: {0:F3} ms", sw.Elapsed.TotalMilliseconds / 30);
        Clock();
    }
}
