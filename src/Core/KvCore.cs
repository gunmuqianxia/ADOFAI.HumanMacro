using System;
using System.Diagnostics;

namespace HumanMacro.Core
{
    // 线程安全事件环形队列：调度线程（宏发键）和键盘钩子线程（真实按键）写入，主线程每帧排空。
    // 写入只做一次拷贝，溢出时丢弃最旧事件并计数，绝不阻塞发键线程。
    public sealed class KvEventQueue
    {
        public struct Raw
        {
            public double Time;
            public int Vk;
            public byte Down;
            public byte Source; // 0 = 宏发键，1 = 真实键盘（钩子）
        }

        private readonly Raw[] _buf;
        private readonly int _mask;
        private readonly object _gate = new object();
        private int _head; // 下一个写入位置
        private int _tail; // 最旧可读位置
        public long Dropped;

        public KvEventQueue(int capacity = 1 << 16)
        {
            int cap = 1;
            while (cap < capacity) cap <<= 1;
            if (cap < 4) cap = 4;
            _buf = new Raw[cap];
            _mask = cap - 1;
        }

        public void Enqueue(double time, int vk, bool down, byte source = 0)
        {
            lock (_gate)
            {
                int next = (_head + 1) & _mask;
                if (next == _tail)
                {
                    _tail = (_tail + 1) & _mask;
                    Dropped++;
                }
                _buf[_head].Time = time;
                _buf[_head].Vk = vk;
                _buf[_head].Down = (byte)(down ? 1 : 0);
                _buf[_head].Source = source;
                _head = next;
            }
        }

        // 排空最多 dest.Length 条，返回实际条数。
        public int Drain(Raw[] dest)
        {
            lock (_gate)
            {
                int count = 0;
                while (_tail != _head && count < dest.Length)
                {
                    dest[count++] = _buf[_tail];
                    _tail = (_tail + 1) & _mask;
                }
                return count;
            }
        }
    }

    // 全局事件总线 + 单调时钟（与调度线程、钩子线程共用同一时间基准）。
    public static class KvBus
    {
        public const int QueueCapacity = 1 << 16;
        public static readonly KvEventQueue Queue = new KvEventQueue(QueueCapacity);
        private static readonly double TickToSeconds = 1.0 / Stopwatch.Frequency;
        private static readonly long Origin = Stopwatch.GetTimestamp();

        public static double Timestamp()
        {
            return (Stopwatch.GetTimestamp() - Origin) * TickToSeconds;
        }

        public static void Enqueue(double time, int vk, bool down, byte source = 0)
        {
            Queue.Enqueue(time, vk, down, source);
        }
    }

    // KV 数据模型：按键命中 → 雨段（开始/结束时刻）环形缓冲，按槽位统计次数、KPS、闪光。
    // 仅主线程访问（渲染线程排空队列后调用），无强制 GC。
    public sealed class KvModel
    {
        public struct Bar
        {
            public double Start;
            public double End; // < 0 表示仍按住
            public int Slot;
        }

        public const int MaxSlots = 24;
        public const int Capacity = 1 << 16; // 65536 段雨，足够几千下/秒同时存活
        private const int BarMask = Capacity - 1;

        private readonly Bar[] _bars = new Bar[Capacity];
        private readonly int[] _vkToSlot = new int[256];
        private readonly long[] _openAbs = new long[MaxSlots];
        private readonly int[] _slotHits = new int[MaxSlots];
        private readonly double[] _lastDown = new double[MaxSlots];
        private readonly int _slotCount;
        private long _readAbs, _writeAbs;

        public double MaxBarAge = 0.6; // 松开后雨段完全消失所需秒数（maxHeight / speed）
        public double KpsWindow = 1.0;
        public long TotalHits;
        public int Kps;

        public KvModel(int slotCount)
        {
            _slotCount = Math.Max(1, Math.Min(MaxSlots, slotCount));
            for (int i = 0; i < 256; i++) _vkToSlot[i] = -1;
            for (int i = 0; i < MaxSlots; i++)
            {
                _openAbs[i] = -1;
                _lastDown[i] = -10.0;
            }
        }

        public int SlotCount { get { return _slotCount; } }
        public long ReadAbs { get { return _readAbs; } }
        public long WriteAbs { get { return _writeAbs; } }

        public void MapKey(int slot, int vk)
        {
            if (slot < 0 || slot >= _slotCount || vk <= 0 || vk > 255) return;
            _vkToSlot[vk] = slot;
        }

        public void HandleEvent(double time, int vk, bool down)
        {
            if ((uint)vk > 255) return;
            int slot = _vkToSlot[vk];
            if (slot < 0) return;
            long open = _openAbs[slot];
            if (down)
            {
                if (open >= _readAbs && open < _writeAbs)
                {
                    // 上一次松开丢失：强制闭合旧段
                    int oi = (int)(open & BarMask);
                    if (_bars[oi].End < 0) _bars[oi].End = time;
                }
                if (_writeAbs - _readAbs >= Capacity) _readAbs++;
                int idx = (int)(_writeAbs & BarMask);
                _bars[idx].Start = time;
                _bars[idx].End = -1;
                _bars[idx].Slot = slot;
                _openAbs[slot] = _writeAbs;
                _writeAbs++;
                _slotHits[slot]++;
                TotalHits++;
                _lastDown[slot] = time;
            }
            else
            {
                if (open >= _readAbs && open < _writeAbs)
                {
                    int oi = (int)(open & BarMask);
                    if (_bars[oi].End < 0) _bars[oi].End = time;
                    _openAbs[slot] = -1;
                }
            }
        }

        public void Advance(double now)
        {
            // 回收队首已完全消失的雨段（松开后经过 MaxBarAge 秒）
            while (_readAbs < _writeAbs)
            {
                int idx = (int)(_readAbs & BarMask);
                double end = _bars[idx].End;
                if (end >= 0 && now - end >= MaxBarAge) _readAbs++;
                else break;
            }
            // 近 KpsWindow 秒内的按下数（按下集中在最近端，倒序扫描找到起点即停）
            double from = now - KpsWindow;
            int kps = 0;
            for (long a = _writeAbs - 1; a >= _readAbs; a--)
            {
                if (_bars[(int)(a & BarMask)].Start < from) break;
                kps++;
            }
            Kps = kps;
        }

        public Bar GetBar(long abs) { return _bars[(int)(abs & BarMask)]; }
        public Bar GetBarByIndex(int idx) { return _bars[idx]; }
        public int BarIndex(long abs) { return (int)(abs & BarMask); }
        public int SlotHits(int slot) { return _slotHits[slot]; }

        public bool IsHeld(int slot)
        {
            long open = _openAbs[slot];
            return open >= _readAbs && open < _writeAbs;
        }

        public float Flash(int slot, double now, double duration)
        {
            double t = now - _lastDown[slot];
            if (t < 0) t = 0;
            if (t >= duration) return 0f;
            return (float)(1.0 - t / duration);
        }

        public void ResetCounts()
        {
            for (int i = 0; i < MaxSlots; i++) _slotHits[i] = 0;
            TotalHits = 0;
            Kps = 0;
        }

        public void ClearBars()
        {
            _readAbs = _writeAbs;
            for (int i = 0; i < MaxSlots; i++) _openAbs[i] = -1;
            Kps = 0;
        }
    }
}
