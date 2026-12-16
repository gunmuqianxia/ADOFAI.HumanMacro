using System;
using System.Collections.Generic;

namespace HumanMacro.Core
{
    public enum Hand { Left, Right }
    public enum TechniqueMode { Anchor, Alternate, Roll, ShortRoll, Chord }

    public sealed class KeyDef
    {
        public readonly string Name;
        public readonly byte Vk, Scan;
        public readonly Hand Hand;
        public readonly int Finger;
        public readonly bool Extended;
        public KeyDef(string name, byte vk, byte scan, Hand hand, int finger, bool extended = false)
        { Name = name; Vk = vk; Scan = scan; Hand = hand; Finger = finger; Extended = extended; }
    }

    public readonly struct Note
    {
        public readonly double Time, IncomingBeats, HoldEnd;
        public readonly int Floor;
        public Note(double time, int floor, double incomingBeats = double.NaN, double holdEnd = double.NaN)
        { Time = time; Floor = floor; IncomingBeats = incomingBeats; HoldEnd = holdEnd; }
    }

    public struct KeyEvent
    {
        public double Time;
        public KeyDef Key;
        public bool Down;
        public int NoteIndex;
    }

    public sealed class EngineOptions
    {
        public Hand MainHand = Hand.Right;
        public double OffsetMs, PressMs = 45, Pitch = 1;
        // 每根手指/键的按压速率上限（次/秒）：超过就升到更宽的轮（1→2→4→8→16K 下 12/16）
        public double MaxKeyCps = 6.5;
        // 事件间隔超过此值视为休止，休止后下一段从主手起手
        public double RestGapSec = 0.35;
        public int Seed = 20261215;
        public int KeyCount = 8; // 8K / 16K（16K = 上排 8 主键 + 下排 8 扩展键）
        public bool Stamina = false;
        public bool HumanTiming = false;
        public double TimingSigmaMs = 1.0, TimingBiasMs = 0.4;

        // 槽位（每手内 0=食指 … 3=小指，内→外）：
        // 0..3 右手上排 P = Backspace \\；4..7 左手上排 E 2 1 Tab
        // 8..11 右手下排 Comma Period Return H；12..15 左手下排 Space C LeftShift CapsLock
        public static readonly KeyDef[] Keys = {
            new KeyDef("P", 0x50, 0x19, Hand.Right, 0), new KeyDef("=", 0xBB, 0x0D, Hand.Right, 1),
            new KeyDef("Backspace", 0x08, 0x0E, Hand.Right, 2), new KeyDef("\\", 0xDC, 0x2B, Hand.Right, 3),
            new KeyDef("E", 0x45, 0x12, Hand.Left, 0), new KeyDef("2", 0x32, 0x03, Hand.Left, 1),
            new KeyDef("1", 0x31, 0x02, Hand.Left, 2), new KeyDef("Tab", 0x09, 0x0F, Hand.Left, 3),
            new KeyDef("Comma", 0xBC, 0x33, Hand.Right, 0), new KeyDef("Period", 0xBE, 0x34, Hand.Right, 1),
            new KeyDef("Return", 0x0D, 0x1C, Hand.Right, 2), new KeyDef("H", 0x48, 0x23, Hand.Right, 3),
            new KeyDef("Space", 0x20, 0x39, Hand.Left, 0), new KeyDef("C", 0x43, 0x2E, Hand.Left, 1),
            new KeyDef("LeftShift", 0xA0, 0x2A, Hand.Left, 2), new KeyDef("CapsLock", 0x14, 0x3A, Hand.Left, 3)
        };
        public KeyDef[] BuildKeys()
        {
            int count = KeyCount >= 16 ? 16 : 8;
            var arr = new KeyDef[count];
            Array.Copy(Keys, arr, count);
            return arr;
        }
    }

    public struct Chord { public int Start, Count; public double Time; }
    public sealed class EngineResult
    {
        public List<KeyEvent> Events;
        public List<Chord> Chords;
        public TechniqueMode[] NoteModes;
    }

    // 手法引擎（事件 + 押轮模型）：
    //  - 同时刻/极近的音归为一个事件（双押、三押…）；事件之间按「左右手交互 + 轮指」分配。
    //  - 轮宽由局部事件速率决定：1(主手单指) → 2(双指 P/E) → 4(=P 2E) → 8(上排8键) → 12(上排8键整体+下排内侧4键整体) → 16(16轮)。
    //  - 双手按「押轮块」轮流：块内手指外→内按下；块用完换手；休止/轮宽变化从主手起手。
    //  - 双押/多押：始终由同一只手的两根（或多根）手指按下；当前块放不下时用该手最内侧手指完成，并结束该手本轮。
    //  - 惯性内轮：同一手块的外层手指保持按住，最内层按完后由内向外依次抬起。
    public static class TechniqueEngine
    {
        const int RightSide = 0, LeftSide = 4;
        const double ChordBeatLimit = 0.115;
        const double ChordTimeLimit = 0.032;

        // 槽位的外→内层级（用于惯性抬起的先后顺序；同手内数值越大越靠内）
        static readonly int[] RankBySlot = {
            6, 4, 2, 0,   // right top: P, =, Backspace, \\
            6, 4, 2, 0,   // left top: E, 2, 1, Tab
            7, 5, 3, 1,   // right bottom: Comma, Period, Return, H
            7, 5, 3, 1    // left bottom: Space, C, LeftShift, CapsLock
        };

        static int SlotOf(int side, int row, int finger) { return side + row * 8 + finger; }
        static int SideOfSlot(int slot) { int s = slot >= 8 ? slot - 8 : slot; return s >= 4 ? LeftSide : RightSide; }

        static bool ClosePair(Note prev, Note next)
        {
            double dt = next.Time - prev.Time;
            if (dt <= 1e-7) return true;
            double beats = next.IncomingBeats;
            // 不再要求 Floor 相邻：谱面里跳过中旋/自动砖、或微角度叠键（1° 一级）会让 Floor 不连续，
            // 但它们仍是同一时刻的多押（需要合并成事件，不能当成快速单音去轮 12 键）
            if (!double.IsNaN(beats)) return beats <= ChordBeatLimit || Math.Abs(beats - 1.0 / 6.0) < 0.001;
            return dt <= ChordTimeLimit;
        }

        // 把紧挨着的音聚合为「事件」：孤立的多押（双押/三押）为一组；连续 1/6 拍三连音流不合并。
        public static List<Chord> BuildChords(IList<Note> notes, int maxCount = 8)
        {
            int n = notes.Count;
            var groups = new List<Chord>(n);
            for (int i = 0; i < n; )
            {
                int end = i + 1;
                double widest = 0;
                while (end < n && ClosePair(notes[end - 1], notes[end]))
                {
                    widest = Math.Max(widest, notes[end].Time - notes[end - 1].Time);
                    end++;
                }
                double before = i == 0 ? double.PositiveInfinity : notes[i].Time - notes[i - 1].Time;
                double after = end == n ? double.PositiveInfinity : notes[end].Time - notes[end - 1].Time;
                bool cluster = end - i <= maxCount && (widest < 1e-7 || Math.Min(before, after) >= 2.1 * widest);
                if (cluster && end - i >= 3)
                {
                    bool allSixth = true;
                    for (int q = i + 1; q < end; q++)
                    {
                        double b = notes[q].IncomingBeats;
                        if (double.IsNaN(b) || Math.Abs(b - 1.0 / 6.0) >= 0.001) { allSixth = false; break; }
                    }
                    if (allSixth) cluster = false;
                }
                while (i < end)
                {
                    int count = cluster ? end - i : 1;
                    groups.Add(new Chord { Start = i, Count = count, Time = notes[i].Time });
                    i += count;
                }
            }
            return groups;
        }

        // ── 押轮（轮指键序）定义 ─────────────────────────────────────────────

        struct Block
        {
            public int Side;      // RightSide / LeftSide
            public int[] Keys;    // 该手本轮按外→内使用的键槽位
        }

        static int[] Top4Keys(int side)
        {
            return new[] { SlotOf(side, 0, 3), SlotOf(side, 0, 2), SlotOf(side, 0, 1), SlotOf(side, 0, 0) };
        }

        // 下排内侧两键（外→内）：右手 Period, Comma；左手 C, Space
        static int[] Inner2Bottom(int side)
        {
            return side == RightSide
                ? new[] { SlotOf(0, 1, 1), SlotOf(0, 1, 0) }
                : new[] { SlotOf(4, 1, 1), SlotOf(4, 1, 0) };
        }

        // 每手 8 键（16 轮顺序：每列先上后下、外→内）
        static int[] Column8(int side)
        {
            var a = new int[8]; int k = 0;
            for (int f = 3; f >= 0; f--)
            {
                a[k++] = SlotOf(side, 0, f);
                a[k++] = SlotOf(side, 1, f);
            }
            return a;
        }

        // 轮宽 W → 押轮块序列（每块一只手，块间交替）：
        //  W=1  主手单指（P）
        //  W=2  双指交互 P | E
        //  W=4  = P | 2 E
        //  W=8  \\ Back = P | Tab 1 2 E
        //  W=12 上排8键整体（\\ Back = P | Tab 1 2 E）→ 下排内侧4键整体（Period Comma | C Space）
        //  W=16 每手 8 键（\\ H Back Return = Period P Comma | Tab CapsLock 1 LeftShift 2 C E Space）
        static List<Block> BuildBlocks(int width, int mainSide)
        {
            int sub = mainSide ^ 4;
            var list = new List<Block>(4);
            int idxMain = SlotOf(mainSide, 0, 0), idxSub = SlotOf(sub, 0, 0);
            switch (width)
            {
                case 1:
                    list.Add(new Block { Side = mainSide, Keys = new[] { idxMain } });
                    break;
                case 2:
                    list.Add(new Block { Side = mainSide, Keys = new[] { idxMain } });
                    list.Add(new Block { Side = sub, Keys = new[] { idxSub } });
                    break;
                case 4:
                    list.Add(new Block { Side = mainSide, Keys = new[] { SlotOf(mainSide, 0, 1), idxMain } });
                    list.Add(new Block { Side = sub, Keys = new[] { SlotOf(sub, 0, 1), idxSub } });
                    break;
                case 8:
                    list.Add(new Block { Side = mainSide, Keys = Top4Keys(mainSide) });
                    list.Add(new Block { Side = sub, Keys = Top4Keys(sub) });
                    break;
                case 12:
                    list.Add(new Block { Side = mainSide, Keys = Top4Keys(mainSide) });
                    list.Add(new Block { Side = sub, Keys = Top4Keys(sub) });
                    list.Add(new Block { Side = mainSide, Keys = Inner2Bottom(mainSide) });
                    list.Add(new Block { Side = sub, Keys = Inner2Bottom(sub) });
                    break;
                default:
                    list.Add(new Block { Side = mainSide, Keys = Column8(mainSide) });
                    list.Add(new Block { Side = sub, Keys = Column8(sub) });
                    break;
            }
            return list;
        }

        // 轮宽档位切换
        static int NextWidth(int w, bool allow16)
        {
            int[] a = allow16 ? new[] { 1, 2, 4, 8, 12, 16 } : new[] { 1, 2, 4, 8 };
            for (int i = 0; i < a.Length - 1; i++) if (a[i] == w) return a[i + 1];
            return a[a.Length - 1];
        }

        static int PrevWidth(int w)
        {
            int[] a = { 1, 2, 4, 8, 12, 16 };
            for (int i = 1; i < a.Length; i++) if (a[i] == w) return a[i - 1];
            return 1;
        }

        static int FindFreeSlot(int preferred, double time, double[] busyUntil, int keyCount, int usedMask)
        {
            int hand = SideOfSlot(preferred);
            int other = hand ^ 4;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int h = 0; h < 2; h++)
                {
                    int side = h == 0 ? hand : other;
                    for (int f = 0; f < 4; f++)
                    {
                        int s = SlotOf(side, 0, f);
                        if (s >= keyCount) continue;
                        if (pass == 0 && (usedMask & (1 << s)) != 0) continue;
                        if (time + 1e-5 < busyUntil[s]) continue;
                        return s;
                    }
                    if (keyCount >= 16)
                    {
                        for (int f = 0; f < 4; f++)
                        {
                            int s = SlotOf(side, 1, f);
                            if (pass == 0 && (usedMask & (1 << s)) != 0) continue;
                            if (time + 1e-5 < busyUntil[s]) continue;
                            return s;
                        }
                    }
                }
            }
            return preferred;
        }

        public static EngineResult Build(IList<Note> notes, EngineOptions opt)
        {
            int n = notes.Count;
            if (!(opt.Pitch > 0) || double.IsInfinity(opt.Pitch)) throw new ArgumentException("Invalid pitch");
            if (opt.KeyCount != 8 && opt.KeyCount != 16) throw new ArgumentException("KeyCount must be 8 or 16");
            for (int i = 0; i < n; i++)
                if (double.IsNaN(notes[i].Time) || double.IsInfinity(notes[i].Time) || (i > 0 && notes[i].Time < notes[i - 1].Time))
                    throw new ArgumentException("Invalid floor time at " + notes[i].Floor);

            var result = new EngineResult
            {
                Events = new List<KeyEvent>(2 * n),
                Chords = BuildChords(notes),
                NoteModes = new TechniqueMode[n]
            };
            if (n == 0) return result;

            double scale = opt.Pitch / 1000.0;
            int mainSide = opt.MainHand == Hand.Right ? RightSide : LeftSide;
            int keyCount = opt.KeyCount;
            bool allow16 = keyCount >= 16;
            double maxCps = opt.MaxKeyCps > 0 ? opt.MaxKeyCps : 6.5;

            var groups = result.Chords;
            int m = groups.Count;
            double[] evTime = new double[m];
            for (int k = 0; k < m; k++) evTime[k] = notes[groups[k].Start].Time;

            // 1) 划分乐句（休止分隔）
            bool[] runStart = new bool[m];
            runStart[0] = true;
            double restGap = opt.RestGapSec > 0 ? opt.RestGapSec : 0.35;
            for (int k = 1; k < m; k++)
                if (evTime[k] - evTime[k - 1] > restGap) runStart[k] = true;

            // 2) 每个事件的局部音符密度（相邻事件间隔速率，按多押根数计，三角窗平滑）→ 轮宽（带迟滞，避免临界抖动）
            int[] width = new int[m];
            {
                int maxW = allow16 ? 16 : 8;
                const double SmoothWindow = 0.20;
                double[] gapRate = new double[m];
                int runS = 0;
                while (runS < m)
                {
                    int runE = runS;
                    while (runE + 1 < m && !runStart[runE + 1]) runE++;
                    for (int k = runS + 1; k <= runE; k++)
                    {
                        double gap = evTime[k] - evTime[k - 1];
                        gapRate[k] = gap > 1e-6 ? 1.0 / gap : 0.0;
                    }
                    int curW = 1;
                    int candW = -1;
                    double candSince = 0;
                    const double DwellSec = 0.35; // 轮宽变化需持续这么久才真正切换，避免短促爆发/临界抖动导致拍一下下排键
                    for (int k = runS; k <= runE; k++)
                    {
                        double sum = 0, wsum = 0;
                        int lo = Math.Max(runS + 1, k - 8), hi = Math.Min(runE, k + 8);
                        for (int g = lo; g <= hi; g++)
                        {
                            double mid = 0.5 * (evTime[g - 1] + evTime[g]);
                            double d = Math.Abs(mid - evTime[k]);
                            if (d >= SmoothWindow) continue;
                            double wt = (1.0 - d / SmoothWindow) * (evTime[g] - evTime[g - 1]);
                            sum += wt * gapRate[g];
                            wsum += wt;
                        }
                        double rate = wsum > 1e-12 ? sum / wsum : 0.0;
                        if (k == runS)
                        {
                            // 段首直接按当前密度定轮宽
                            curW = 1;
                            while (curW < maxW && rate > maxCps * curW) curW = NextWidth(curW, allow16);
                            candW = curW;
                            candSince = evTime[k];
                        }
                        else
                        {
                            // 目标轮宽：升轮超过当前轮单键容量（含小余量），降轮明显低于下一档容量
                            int sw = curW;
                            while (sw < maxW && rate > maxCps * sw * 1.05) sw = NextWidth(sw, allow16);
                            while (sw > 1)
                            {
                                int pw = PrevWidth(sw);
                                double factor = pw == 1 ? 0.60 : 0.98;
                                if (rate < maxCps * pw * factor) sw = pw; else break;
                            }
                            if (sw != candW) { candW = sw; candSince = evTime[k]; }
                            // 1/2/4/8 档随密度即时切换；进/出 12/16 轮需持续 0.35s，避免短促爆发拍一下下排键
                            bool needDwell = curW > 8 || candW > 8;
                            if (candW != curW && (!needDwell || evTime[k] - candSince >= DwellSec))
                            {
                                curW = candW;
                                candSince = evTime[k];
                            }
                        }
                        width[k] = curW;
                    }
                    runS = runE + 1;
                }
            }

            // 3) 事件 → 手/手指分配（按段落：休止或轮宽变化处分段；每段试算两种起始手，选「多押落在主手更多」的起始手）
            var st = new AllocState
            {
                Fingers = new int[n], PressAnchor = new int[n], HoldGroup = new int[n], HoldOrder = new int[n],
                Modes = result.NoteModes, BusyUntil = new double[16], HoldGroupCount = 0,
                MainSide = mainSide, KeyCount = keyCount, Scale = scale, OffsetMs = opt.OffsetMs
            };
            for (int i = 0; i < n; i++) { st.Fingers[i] = -1; st.PressAnchor[i] = i; st.HoldGroup[i] = -1; st.HoldOrder[i] = -1; }
            for (int k = 0; k < 16; k++) st.BusyUntil[k] = double.NegativeInfinity;

            int segS = 0;
            while (segS < m)
            {
                int segE = segS + 1;
                while (segE < m && !runStart[segE] && width[segE] == width[segS]) segE++;
                int segW = width[segS];
                int alt = mainSide ^ 4;
                int penMain = AllocSegment(st, notes, groups, segS, segE, segW, mainSide, false);
                int penAlt = AllocSegment(st, notes, groups, segS, segE, segW, alt, false);
                int chosen = penAlt < penMain ? alt : mainSide;
                AllocSegment(st, notes, groups, segS, segE, segW, chosen, true);
                segS = segE;
            }

            var humanAdjust = new double[n];
            ComputeHuman(notes, st.Fingers, opt, humanAdjust);
            ClampHumanAdjust(notes, st.Fingers, humanAdjust);
            Schedule(notes, st.Fingers, opt, result.Events, st.PressAnchor, st.HoldGroup, st.HoldOrder, st.HoldGroupCount, humanAdjust);
            return result;
        }

        private sealed class AllocState
        {
            public int[] Fingers, PressAnchor, HoldGroup, HoldOrder;
            public TechniqueMode[] Modes;
            public double[] BusyUntil;
            public int HoldGroupCount;
            public int MainSide, KeyCount;
            public int ThumbRot; // 下排大拇指中四键轮转游标
            public int OuterRot; // 下排外侧四键轮转游标
            public double Scale, OffsetMs;
        }

        // 下排大拇指优先的中间 4 键（Space / Comma / C / Period），以及外侧 4 键（LeftShift / Return / CapsLock / H）
        static readonly int[] ThumbKeys = { 12, 8, 13, 9 };
        static readonly int[] OuterKeys = { 14, 10, 15, 11 };

        // 为一个伪多押的叠音挑下排键：大拇指中四键优先轮流，叠音超过 4 个才用外侧键
        static int PickBottomKey(AllocState st, int thumbIndex, int outerIndex, int baseSlot, int usedMask, int keyCount)
        {
            for (int n = 0; n < ThumbKeys.Length; n++)
            {
                int slot = ThumbKeys[(thumbIndex + n) % ThumbKeys.Length];
                if (slot >= keyCount || slot == baseSlot || (usedMask & (1 << slot)) != 0) continue;
                return slot;
            }
            for (int n = 0; n < OuterKeys.Length; n++)
            {
                int slot = OuterKeys[(outerIndex + n) % OuterKeys.Length];
                if (slot >= keyCount || slot == baseSlot || (usedMask & (1 << slot)) != 0) continue;
                return slot;
            }
            int fallback = ThumbKeys[thumbIndex % ThumbKeys.Length];
            return fallback < keyCount ? fallback : 0;
        }

        static void WriteNote(AllocState st, IList<Note> notes, double scale, double offsetMs, int idx, int slot, int group, TechniqueMode mode)
        {
            st.Fingers[idx] = slot;
            st.HoldGroup[idx] = group;
            st.HoldOrder[idx] = RankBySlot[slot];
            if (!double.IsNaN(notes[idx].HoldEnd))
                st.BusyUntil[slot] = Math.Max(st.BusyUntil[slot], notes[idx].HoldEnd + offsetMs * scale + 8 * scale);
            st.Modes[idx] = mode;
        }

        // 在一个段落（同轮宽、无休止）内按押轮块分配手/手指。
        // commit=false 只试算，返回「落在非主手的多押音符数」作为评分；commit=true 写入结果。
        static int AllocSegment(AllocState st, IList<Note> notes, List<Chord> groups, int segStart, int segEnd,
            int width, int startSide, bool commit)
        {
            var blocks = BuildBlocks(width, startSide);
            int mainSide = st.MainSide, keyCount = st.KeyCount;
            double scale = st.Scale, offset = st.OffsetMs;
            int bIdx = 0, j = 0, curGroup = -1, usedMask = 0;
            bool hasSaved = false;
            int savedBIdx = 0, savedJ = 0, savedGroup = -1, savedUsed = 0;
            int nextGroup = st.HoldGroupCount;
            int penalty = 0;

            for (int k = segStart; k < segEnd; k++)
            {
                var grp = groups[k];
                int c = grp.Count;
                if (curGroup < 0) { curGroup = nextGroup++; usedMask = 0; }
                Block blk = blocks[bIdx];
                int L = blk.Keys.Length;
                int rem = L - j;
                if (width >= 8 && keyCount >= 16 && c >= 2)
                {
                    // 轮指（8 轮及以上）里塞的伪多押（ADOFAI 只能把多押做成极近连音）：
                    // 8k 轮为底——第一个音照常走当前轮的下一键、整轮只前进 1 格；
                    // 其余叠音用下排 8 键补，大拇指优先（中间 4 键 Space/Comma/C/Period 轮流，再轮到外侧 4 键）
                    if (blk.Side != mainSide) penalty += 1;
                    int baseSlot = blk.Keys[j];
                    double t0 = notes[grp.Start].Time;
                    if (t0 + 1e-5 < st.BusyUntil[baseSlot]) baseSlot = FindFreeSlot(baseSlot, t0, st.BusyUntil, keyCount, usedMask);
                    usedMask |= 1 << baseSlot;
                    if (commit)
                    {
                        WriteNote(st, notes, scale, offset, grp.Start, baseSlot, curGroup, TechniqueMode.Chord);
                        int cg = nextGroup++;
                        int extras = c - 1;
                        int chordMask = 1 << baseSlot;
                        for (int q = 1; q < c; q++)
                        {
                            int e = q - 1;
                            int eslot = PickBottomKey(st, st.ThumbRot + e, st.OuterRot + Math.Max(0, e - 4), baseSlot, chordMask, keyCount);
                            chordMask |= 1 << eslot;
                            WriteNote(st, notes, scale, offset, grp.Start + q, eslot, cg, TechniqueMode.Chord);
                        }
                        int thumbUsed = Math.Min(extras, 4);
                        st.ThumbRot = (st.ThumbRot + thumbUsed) % ThumbKeys.Length;
                        if (extras > 4) st.OuterRot = (st.OuterRot + (extras - 4)) % OuterKeys.Length;
                    }
                    j += 1;
                    if (j >= L)
                    {
                        bIdx = (bIdx + 1) % blocks.Count; j = 0; curGroup = -1; usedMask = 0;
                        if (hasSaved) { bIdx = savedBIdx; j = savedJ; curGroup = savedGroup; usedMask = savedUsed; hasSaved = false; }
                    }
                }
                else if (c <= rem)
                {
                    if (c > 1 && blk.Side != mainSide) penalty += c;
                    if (commit)
                    {
                        for (int q = 0; q < c; q++)
                        {
                            int idx = grp.Start + q;
                            int slot = blk.Keys[j + q];
                            double t = notes[idx].Time;
                            if (t + 1e-5 < st.BusyUntil[slot]) slot = FindFreeSlot(slot, t, st.BusyUntil, keyCount, usedMask);
                            usedMask |= 1 << slot;
                            WriteNote(st, notes, scale, offset, idx, slot, curGroup,
                                c > 1 ? TechniqueMode.Chord : (width >= 4 ? TechniqueMode.Roll : (blk.Side == mainSide ? TechniqueMode.Anchor : TechniqueMode.Alternate)));
                        }
                    }
                    j += c;
                    if (j >= L)
                    {
                        bIdx = (bIdx + 1) % blocks.Count; j = 0; curGroup = -1; usedMask = 0;
                        if (hasSaved) { bIdx = savedBIdx; j = savedJ; curGroup = savedGroup; usedMask = savedUsed; hasSaved = false; }
                    }
                }
                else
                {
                    int nbIdx = (bIdx + 1) % blocks.Count;
                    Block nb = blocks[nbIdx];
                    if (nb.Side != blk.Side && !hasSaved && c <= nb.Keys.Length)
                    {
                        // 当前手本轮剩余手指放不下这个多押：把多押交给另一只手（从它下一块的起始键开始），
                        // 被打断的手稍后从原位置继续，避免原地重复按同一个键（叠键）
                        if (c > 1 && nb.Side != mainSide) penalty += c;
                        int cg = nextGroup++;
                        if (commit)
                        {
                            for (int q = 0; q < c; q++)
                            {
                                int idx = grp.Start + q;
                                WriteNote(st, notes, scale, offset, idx, nb.Keys[q], cg, TechniqueMode.Chord);
                            }
                        }
                        if (c >= nb.Keys.Length)
                        {
                            // 下一块整块被这个多押用完：游标保持在被打断的块（bIdx/j/curGroup/usedMask 不动）
                        }
                        else
                        {
                            // 下一块还剩手指：多押后从该块剩余处继续；被打断的块记下来待恢复
                            hasSaved = true; savedBIdx = bIdx; savedJ = j; savedGroup = curGroup; savedUsed = usedMask;
                            bIdx = nbIdx; j = c; curGroup = -1;
                            usedMask = 0;
                            for (int q = 0; q < c; q++) usedMask |= 1 << nb.Keys[q];
                        }
                    }
                    else
                    {
                        int handSide = blk.Side;
                        var keys = PickChordKeys(blk, j, handSide, c, keyCount, usedMask);
                        if (c > 1 && handSide != mainSide) penalty += c;
                        int cg = nextGroup++;
                        if (commit)
                        {
                            for (int q = 0; q < c; q++)
                            {
                                int idx = grp.Start + q;
                                WriteNote(st, notes, scale, offset, idx, keys[q], cg, TechniqueMode.Chord);
                            }
                        }
                        if (hasSaved)
                        {
                            bIdx = savedBIdx; j = savedJ; curGroup = savedGroup; usedMask = savedUsed; hasSaved = false;
                        }
                        else
                        {
                            bIdx = (bIdx + 1) % blocks.Count; j = 0; curGroup = -1; usedMask = 0;
                        }
                    }
                }
            }
            if (commit) st.HoldGroupCount = nextGroup;
            return penalty;
        }

        // 一个多押所需的手指：优先当前手本轮剩余键，不够时按内→外补齐本手手指（16K 再补下排），仍不够才借另一只手。
        // 结果按「本手外→内，再副手外→内」排序，保证按下时序与手指层级一致。
        static int[] PickChordKeys(Block blk, int j, int handSide, int c, int keyCount, int usedMask)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                int skipMask = pass == 0 ? usedMask : 0;
                var keys = new List<int>(c);
                for (int q = j; q < blk.Keys.Length && keys.Count < c; q++)
                {
                    int s = blk.Keys[q];
                    if ((skipMask & (1 << s)) != 0) continue;
                    if (!keys.Contains(s)) keys.Add(s);
                }
                int other = handSide ^ 4;
                for (int f = 0; f < 4 && keys.Count < c; f++)
                {
                    int s = SlotOf(handSide, 0, f);
                    if ((skipMask & (1 << s)) != 0) continue;
                    if (!keys.Contains(s)) keys.Add(s);
                }
                for (int f = 0; f < 4 && keys.Count < c; f++)
                {
                    int s = SlotOf(other, 0, f);
                    if ((skipMask & (1 << s)) != 0) continue;
                    if (!keys.Contains(s)) keys.Add(s);
                }
                if (keyCount >= 16)
                    for (int f = 0; f < 4 && keys.Count < c; f++)
                    {
                        int s = SlotOf(handSide, 1, f);
                        if ((skipMask & (1 << s)) != 0) continue;
                        if (!keys.Contains(s)) keys.Add(s);
                    }
                if (keyCount >= 16)
                    for (int f = 0; f < 4 && keys.Count < c; f++)
                    {
                        int s = SlotOf(other, 1, f);
                        if ((skipMask & (1 << s)) != 0) continue;
                        if (!keys.Contains(s)) keys.Add(s);
                    }
                if (keys.Count < c) continue;
                keys.Sort((a, b) =>
                {
                    int ha = SideOfSlot(a) == handSide ? 0 : 1, hb = SideOfSlot(b) == handSide ? 0 : 1;
                    if (ha != hb) return ha - hb;
                    return RankBySlot[a].CompareTo(RankBySlot[b]);
                });
                return keys.ToArray();
            }
            throw new ArgumentException("Not enough keys for " + c + " simultaneous notes");
        }

        // 拟人耐力和时间控制
        static void ComputeHuman(IList<Note> notes, int[] fingers, EngineOptions opt, double[] adjust)
        {
            if (!opt.HumanTiming && !opt.Stamina) return;
            double[] stamina = { 1.0, 1.0 };
            double prev = notes.Count > 0 ? notes[0].Time : 0;
            var rng = new Random(opt.Seed ^ 0x51ed);
            double scale = opt.Pitch / 1000.0;
            for (int i = 0; i < notes.Count; i++)
            {
                double dt = notes[i].Time - prev;
                if (dt > 0)
                {
                    double recover = dt * 0.08;
                    for (int h = 0; h < 2; h++) stamina[h] = Math.Min(1.0, stamina[h] + recover);
                }
                int hIdx = SideOfSlot(fingers[i]) == RightSide ? 0 : 1;
                double fatigue = 1.0 - stamina[hIdx];
                if (opt.HumanTiming)
                {
                    double u1 = Math.Max(1e-9, rng.NextDouble()), u2 = rng.NextDouble();
                    double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
                    double sigma = opt.TimingSigmaMs * (1.0 + 1.2 * fatigue);
                    double bias = opt.TimingBiasMs * (1.0 + 0.6 * fatigue);
                    double v = bias + sigma * z;
                    double lim = 3.0 * sigma;
                    if (v > lim) v = lim; else if (v < -lim) v = -lim;
                    adjust[i] = v * scale;
                }
                stamina[hIdx] = Math.Max(0.0, stamina[hIdx] - 0.006);
                prev = notes[i].Time;
            }
        }

        // 拟人抖动不能破坏物理约束：同键相邻两次按下不倒序、相邻音符按下顺序不乱
        static void ClampHumanAdjust(IList<Note> notes, int[] fingers, double[] adjust)
        {
            int n = notes.Count;
            if (n == 0) return;
            const double MinSameKeyGap = 0.0008;
            var prevSame = new int[n];
            var nextSame = new int[n];
            var lastOfSlot = new int[16];
            for (int k = 0; k < 16; k++) lastOfSlot[k] = -1;
            for (int i = 0; i < n; i++)
            {
                int slot = fingers[i];
                prevSame[i] = (slot >= 0 && slot < 16) ? lastOfSlot[slot] : -1;
                if (slot >= 0 && slot < 16) lastOfSlot[slot] = i;
            }
            for (int k = 0; k < 16; k++) lastOfSlot[k] = -1;
            for (int i = n - 1; i >= 0; i--)
            {
                int slot = fingers[i];
                nextSame[i] = (slot >= 0 && slot < 16) ? lastOfSlot[slot] : -1;
                if (slot >= 0 && slot < 16) lastOfSlot[slot] = i;
            }
            for (int i = 0; i < n; i++)
            {
                double bound = double.PositiveInfinity;
                if (prevSame[i] >= 0)
                {
                    double gap = notes[i].Time - notes[prevSame[i]].Time;
                    bound = Math.Min(bound, Math.Max(0.0, (gap - MinSameKeyGap) * 0.5));
                }
                if (nextSame[i] >= 0)
                {
                    double gap = notes[nextSame[i]].Time - notes[i].Time;
                    bound = Math.Min(bound, Math.Max(0.0, (gap - MinSameKeyGap) * 0.5));
                }
                if (i > 0) bound = Math.Min(bound, Math.Max(0.0, (notes[i].Time - notes[i - 1].Time) * 0.5));
                if (i + 1 < n) bound = Math.Min(bound, Math.Max(0.0, (notes[i + 1].Time - notes[i].Time) * 0.5));
                if (double.IsPositiveInfinity(bound)) continue;
                if (adjust[i] > bound) adjust[i] = bound;
                else if (adjust[i] < -bound) adjust[i] = -bound;
            }
        }

        static void Schedule(IList<Note> notes, int[] fingers, EngineOptions opt, List<KeyEvent> output,
            int[] pressAnchor, int[] holdGroup, int[] holdOrder, int holdGroupCount, double[] humanAdjust)
        {
            int n = notes.Count, keyTotal = EngineOptions.Keys.Length;
            double scale = opt.Pitch / 1000.0;
            double[] down = new double[n];
            for (int i = 0; i < n; i++) down[i] = notes[pressAnchor[i]].Time + opt.OffsetMs * scale + humanAdjust[pressAnchor[i]];
            double[] nextDown = new double[n];
            int[] lastNoteOfKey = new int[keyTotal];
            for (int k = 0; k < keyTotal; k++) lastNoteOfKey[k] = -1;
            for (int i = n - 1; i >= 0; i--)
            {
                int slot = fingers[i];
                if (slot < 0 || slot >= keyTotal) throw new ArgumentException("Invalid finger at note " + i);
                nextDown[i] = lastNoteOfKey[slot] >= 0 ? down[lastNoteOfKey[slot]] : double.PositiveInfinity;
                lastNoteOfKey[slot] = i;
                if (nextDown[i] - down[i] <= 1e-7) throw new ArgumentException("Duplicate key at floor " + notes[i].Floor);
            }
            double[] up = new double[n];
            var rng = new Random(opt.Seed);
            for (int i = n - 1; i >= 0; i--)
            {
                double gap = nextDown[i] - down[i]; if (double.IsPositiveInfinity(gap)) gap = 1e9;
                double duration = Math.Max(5, opt.PressMs + 5 * (rng.NextDouble() - 0.5) + EngineOptions.Keys[fingers[i]].Finger * 2);
                double cap = gap - Math.Min(8 * scale, gap * 0.35);
                up[i] = down[i] + Math.Min(duration * scale, Math.Max(0.001 * scale, cap));
            }
            // Hold 长按
            for (int i = 0; i < n; i++)
            {
                double holdEnd = notes[i].HoldEnd;
                if (double.IsNaN(holdEnd)) continue;
                double holdUp = holdEnd + opt.OffsetMs * scale + 6 * scale;
                double safe = double.IsPositiveInfinity(nextDown[i]) ? double.PositiveInfinity
                    : nextDown[i] - Math.Min(8 * scale, (nextDown[i] - down[i]) * 0.35);
                if (holdUp > safe) holdUp = Math.Max(down[i] + 4 * scale, safe);
                if (holdUp > up[i]) up[i] = holdUp;
            }
            // 惯性内轮：同一手块的外层手指按住，最内层按完后由内向外依次抬起
            if (holdGroupCount > 0)
            {
                const double ReleaseDelayMs = 25.0, ReleaseStaggerMs = 15.0;
                int i = 0;
                while (i < n)
                {
                    int g = holdGroup[i]; if (g < 0) { i++; continue; }
                    int j = i + 1; while (j < n && holdGroup[j] == g) j++;
                    int len = j - i;
                    if (len >= 2)
                    {
                        double lastDown = down[i];
                        for (int k = i + 1; k < j; k++) if (down[k] > lastDown) lastDown = down[k];
                        double proposedSpan = (ReleaseDelayMs + ReleaseStaggerMs * (len - 1)) * scale;
                        double maxSpan = double.PositiveInfinity;
                        for (int k = i; k < j; k++)
                        {
                            double safe = double.IsPositiveInfinity(nextDown[k]) ? double.PositiveInfinity
                                : nextDown[k] - Math.Min(8 * scale, (nextDown[k] - down[k]) * 0.35);
                            double avail = safe - lastDown; if (avail < maxSpan) maxSpan = avail;
                        }
                        double factor = 1.0;
                        if (proposedSpan > 0 && !double.IsInfinity(maxSpan) && maxSpan < proposedSpan)
                            factor = Math.Max(0, maxSpan) / proposedSpan;
                        for (int k = i; k < j; k++)
                        {
                            int rank = holdOrder[k];
                            int p = 0;
                            for (int q = i; q < j; q++) if (holdOrder[q] < rank) p++;
                            int relOrder = len - 1 - p; // 0 = 最内层（最先抬起）
                            double rel = (ReleaseDelayMs + ReleaseStaggerMs * relOrder) * scale * factor;
                            double release = lastDown + rel;
                            double minRel = down[k] + 5 * scale; if (release < minRel) release = minRel;
                            double safe2 = double.IsPositiveInfinity(nextDown[k]) ? double.PositiveInfinity
                                : nextDown[k] - Math.Min(8 * scale, (nextDown[k] - down[k]) * 0.35);
                            if (release > safe2) release = Math.Max(down[k] + 0.001 * scale, safe2);
                            if (!double.IsNaN(notes[k].HoldEnd) && release < up[k]) release = up[k];
                            up[k] = release;
                        }
                    }
                    i = j;
                }
            }
            var releases = new KeyEvent[keyTotal]; int mask = 0;
            for (int i = 0; i <= n; i++)
            {
                double time = i == n ? double.PositiveInfinity : down[i];
                while (mask != 0)
                {
                    int first = -1;
                    for (int k = 0; k < keyTotal; k++)
                        if ((mask & (1 << k)) != 0 && (first < 0 || releases[k].Time < releases[first].Time)) first = k;
                    if (releases[first].Time > time) break;
                    output.Add(releases[first]); mask &= ~(1 << first);
                }
                if (i == n) break;
                int slot = fingers[i];
                var e = new KeyEvent { Key = EngineOptions.Keys[slot], NoteIndex = i, Time = time, Down = true };
                output.Add(e); e.Time = up[i]; e.Down = false; releases[slot] = e; mask |= 1 << slot;
            }
        }
    }
}
