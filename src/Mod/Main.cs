using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using HarmonyLib;
using HumanMacro.Core;
using Newtonsoft.Json;
using UnityModManagerNet;
using UnityEngine;

namespace HumanMacro
{
    public sealed class MacroSettings
    {
        public bool Enabled = true;
        public bool MainHandLeft = false;          // false = 右手惯手
        public double OffsetMs = 0.0;
        public double PressMs = 45.0;
        public double MaxKeyCps = 6.5; // 单键速率上限（次/秒）：超过后自动升轮（1→2→4→8→12→16）
        public bool Use16K = true; // 16K CTKV 布局（上排8主键 + 下排8扩展键）
        public bool UseStamina = true;
        public bool HumanTiming = true;
        public double TimingSigmaMs = 1.0;
        public double TimingBiasMs = 0.4;
        public int Seed = 20261215;
        // 内置高性能 KV（键雨）
        public bool ShowKv = true;
        public float KvScale = 1.0f;
        public float KvOffsetX = 0f;
        public float KvOffsetY = 0f;

        [JsonIgnore]
        public string Dir;
        public static MacroSettings Load(string dir)
        {
            try
            {
                string path = Path.Combine(dir, "settings.json");
                if (File.Exists(path))
                {
                    var s = JsonConvert.DeserializeObject<MacroSettings>(File.ReadAllText(path));
                    if (s != null)
                    {
                        if (!(s.MaxKeyCps > 0)) s.MaxKeyCps = 6.5;
                        s.Dir = dir;
                        return s;
                    }
                }
            }
            catch (Exception) { }
            return new MacroSettings { Dir = dir };
        }
        public void Save()
        {
            try { File.WriteAllText(Path.Combine(Dir, "settings.json"), JsonConvert.SerializeObject(this, Formatting.Indented)); }
            catch (Exception) { }
        }
        public EngineOptions ToOptions()
        {
            return new EngineOptions
            {
                MainHand = MainHandLeft ? Hand.Left : Hand.Right,
                OffsetMs = OffsetMs,
                PressMs = PressMs,
                MaxKeyCps = MaxKeyCps,
                KeyCount = Use16K ? 16 : 8,
                Stamina = UseStamina,
                HumanTiming = HumanTiming,
                TimingSigmaMs = TimingSigmaMs,
                TimingBiasMs = TimingBiasMs,
                Seed = Seed
            };
        }
    }

    public static class Main
    {
        internal static UnityModManager.ModEntry Mod;
        internal static string ModDir;
        internal static MacroSettings Settings;
        internal static UnityModManager.ModEntry.ModLogger Logger;

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            Mod = modEntry;
            Logger = modEntry.Logger;
            ModDir = string.IsNullOrEmpty(modEntry.Path) ? Path.Combine(Environment.CurrentDirectory, "Mods", "ADOFAI.HumanMacro") : modEntry.Path;
            Settings = MacroSettings.Load(ModDir);
            modEntry.OnToggle = OnToggle;
            modEntry.OnGUI = OnGUI;
            modEntry.OnSaveGUI = OnSaveGUI;
            try
            {
                var harmony = new Harmony("ADOFAI.HumanMacro");
                harmony.PatchAll(typeof(Main).Assembly);
            }
            catch (Exception ex) { Log("Harmony patch failed: " + ex); }
            var go = new GameObject("HumanMacroHost");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<MacroHost>();
            go.AddComponent<KvHost>();
            Log($"loaded (ADOFAI {modEntry.Info?.GameVersion})");
            return true;
        }

        private static void Log(string s)
        {
            if (Logger != null) Logger.Log(s);
            else UnityEngine.Debug.Log("[HumanMacro] " + s);
        }

        internal static bool Running = true;
        private static bool OnToggle(UnityModManager.ModEntry entry, bool value)
        {
            Running = value;
            if (!value) MacroHost.Suspend();
            return true;
        }

        private static void OnGUI(UnityModManager.ModEntry entry)
        {
            if (Settings == null) return;
            GUILayout.BeginVertical();
            GUILayout.Label("拟真宏 Human Macro — 全自动手法（8K / 16K）");
            Settings.Enabled = GUILayout.Toggle(Settings.Enabled, " 启用宏（F5 切换）");
            Settings.MainHandLeft = GUILayout.Toggle(Settings.MainHandLeft, " 左手主手（关闭=右手主手，F6 切换）");
            Settings.Use16K = GUILayout.Toggle(Settings.Use16K, " 16K 布局（CTKV 16+4：上排 Tab/1/2/E/P/=/Back/\\；下排 CapsLock/LShift/C/Spc/Comma/Period/Return/H）");
            GUILayout.Label("手法模拟（事件交互 + 押轮 + 密度定轮宽）:");
            GUILayout.Label("轮宽按局部事件速率平滑决定：1 单指(P) → 2 双指(P/E) → 4 (=P 2E) → 8 (上排8键) → 12 (上排8键+下排内4键) → 16 (16轮)");
            GUILayout.Label("1/2/4/8 随密度即时切换；12/16 需持续 0.35s；8轮+16K 伪多押：8k轮为底（首音走轮、只进1格），叠音用下排键（拇指中四键 Space/Comma/C/Period 轮流）；休止后从主手起手");
            GUILayout.Label("惯性内轮：同一手块外层手指按住，最内层按完后由内向外依次抬起。");
            GUILayout.BeginHorizontal();
            GUILayout.Label("单键上限 CPS", GUILayout.Width(100));
            Settings.MaxKeyCps = ParseFloat(GUILayout.TextField(Settings.MaxKeyCps.ToString("0.0"), GUILayout.Width(60)), Settings.MaxKeyCps);
            GUILayout.Label("（默认 6.5，超过升轮）", GUILayout.Width(220));
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            Settings.UseStamina = GUILayout.Toggle(Settings.UseStamina, " 拟人耐力", GUILayout.Width(110));
            Settings.HumanTiming = GUILayout.Toggle(Settings.HumanTiming, " 拟人时间控制", GUILayout.Width(130));
            GUILayout.Label("σ", GUILayout.Width(20));
            Settings.TimingSigmaMs = ParseFloat(GUILayout.TextField(Settings.TimingSigmaMs.ToString("0.0"), GUILayout.Width(45)), Settings.TimingSigmaMs);
            GUILayout.Label("偏置", GUILayout.Width(35));
            Settings.TimingBiasMs = ParseFloat(GUILayout.TextField(Settings.TimingBiasMs.ToString("0.0"), GUILayout.Width(45)), Settings.TimingBiasMs);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            GUILayout.Label("按压(ms)", GUILayout.Width(60));
            Settings.PressMs = ParseFloat(GUILayout.TextField(Settings.PressMs.ToString("0"), GUILayout.Width(60)), Settings.PressMs);
            GUILayout.Label("偏移(ms)", GUILayout.Width(50));
            Settings.OffsetMs = ParseFloat(GUILayout.TextField(Settings.OffsetMs.ToString("0.0"), GUILayout.Width(60)), Settings.OffsetMs);
            GUILayout.EndHorizontal();
            GUILayout.Space(4);
            Settings.ShowKv = GUILayout.Toggle(Settings.ShowKv, " 内置键雨 KV（F7 开关）");
            GUILayout.BeginHorizontal();
            GUILayout.Label("KV 缩放", GUILayout.Width(65));
            Settings.KvScale = ParseFloat(GUILayout.TextField(Settings.KvScale.ToString("0.00"), GUILayout.Width(55)), Settings.KvScale);
            GUILayout.Label("水平偏移", GUILayout.Width(65));
            Settings.KvOffsetX = ParseFloat(GUILayout.TextField(Settings.KvOffsetX.ToString("0"), GUILayout.Width(55)), Settings.KvOffsetX);
            GUILayout.Label("垂直偏移", GUILayout.Width(65));
            Settings.KvOffsetY = ParseFloat(GUILayout.TextField(Settings.KvOffsetY.ToString("0"), GUILayout.Width(55)), Settings.KvOffsetY);
            GUILayout.EndHorizontal();
            if (GUILayout.Button("清空 KV 统计", GUILayout.Width(130))) KvHost.ResetStats();
            if (GUILayout.Button("保存设置")) { Settings.Save(); MacroHost.RequestRebuild(); }
            GUILayout.Label("游戏内：F5 开关宏 | F6 左右主手 | F7 开关 KV");
            GUILayout.EndVertical();
        }

        private static float ParseFloat(string text, double fallback)
        {
            double v;
            if (double.TryParse(text, out v) && !double.IsNaN(v) && Math.Abs(v) <= 1000) return (float)v;
            return (float)fallback;
        }

        private static void OnSaveGUI(UnityModManager.ModEntry entry) { if (Settings != null) { Settings.Save(); MacroHost.RequestRebuild(); } }
    }

    [HarmonyPatch(typeof(scrController), "Restart")]
    public static class RestartPatch
    {
        [HarmonyPostfix]
        public static void Postfix() { MacroHost.RequestRebuild(); }
    }

    [HarmonyPatch(typeof(scrController), "Awake_Rewind")]
    public static class RewindPatch
    {
        [HarmonyPostfix]
        public static void Postfix() { MacroHost.RequestRebuild(); }
    }

    [HarmonyPatch(typeof(scnEditor), "Play")]
    public static class PlayPatch
    {
        [HarmonyPostfix]
        public static void Postfix() { MacroHost.RequestRebuild(); }
    }

    [DefaultExecutionOrder(31000)]
    public sealed class MacroHost : MonoBehaviour
    {
        private static MacroHost instance;
        private BeatScheduler scheduler;
        private bool dirty = true;
        private List<KeyEvent> plan;
        private List<scrFloor> floors;
        private int floorCount;
        private double pitch;
        private bool left;
        private GUIStyle _titleStyle, _subStyle;
        private Font _font;
        private Texture2D _bg;

        internal static void RequestRebuild()
        {
            if (instance == null) return;
            instance.dirty = true;
            Suspend();
        }
        internal static void Suspend() { if (instance != null) instance.scheduler?.Pause(); }

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
        private static void SendEvent(KeyEvent ev)
        {
            double ts = KvBus.Timestamp();
            uint flags = ev.Down ? 0u : 2u;
            if (ev.Key.Extended) flags |= 1u; // KEYEVENTF_EXTENDEDKEY
            keybd_event(ev.Key.Vk, ev.Key.Scan, flags, UIntPtr.Zero);
            // 逐事件投递给内置 KV：几千下/秒也按精确时间戳进入环形队列，不依赖帧率采样
            KvBus.Enqueue(ts, ev.Key.Vk, ev.Down, 0);
        }

        private void Awake()
        {
            instance = this;
            CaptureSettingsStamp();
            scheduler = new BeatScheduler(SendEvent);
        }
        private string _lastError;
        private float _retryAt;
        private DateTime _settingsWrite = DateTime.MinValue;
        private long _settingsLength = -1;
        private void CaptureSettingsStamp()
        {
            try
            {
                var fi = new FileInfo(Path.Combine(Main.ModDir, "settings.json"));
                if (fi.Exists) { _settingsWrite = fi.LastWriteTimeUtc; _settingsLength = fi.Length; }
            }
            catch (Exception) { }
        }
        private void CheckSettingsHotReload()
        {
            try
            {
                string path = Path.Combine(Main.ModDir, "settings.json");
                if (!File.Exists(path)) return;
                var fi = new FileInfo(path);
                if (fi.LastWriteTimeUtc == _settingsWrite && fi.Length == _settingsLength) return;
                _settingsWrite = fi.LastWriteTimeUtc;
                _settingsLength = fi.Length;
                Main.Settings = MacroSettings.Load(Main.ModDir);
                dirty = true;
                scheduler?.Pause();
                UnityEngine.Debug.Log("[HumanMacro] settings hot-reloaded");
            }
            catch (Exception ex) { UnityEngine.Debug.LogWarning("[HumanMacro] hot reload failed: " + ex.Message); }
        }

        private void OnApplicationFocus(bool focused) { if (!focused) scheduler?.Pause(); }
        private void OnDisable() { scheduler?.Pause(); }
        private void OnDestroy()
        {
            if (instance == this) instance = null;
            scheduler?.Dispose();
        }

        private void Update()
        {
            CheckSettingsHotReload();
            var settings = Main.Settings;
            if (!Main.Running || settings == null) { scheduler.Pause(); return; }
            if (Input.GetKeyDown(KeyCode.F5))
            {
                settings.Enabled = !settings.Enabled;
                if (!settings.Enabled) scheduler.Pause();
                settings.Save(); CaptureSettingsStamp();
            }
            if (Input.GetKeyDown(KeyCode.F6)) { settings.MainHandLeft = !settings.MainHandLeft; settings.Save(); CaptureSettingsStamp(); dirty = true; }
            if (Input.GetKeyDown(KeyCode.F7)) { settings.ShowKv = !settings.ShowKv; settings.Save(); CaptureSettingsStamp(); }
            if (!settings.Enabled || !Application.isFocused) { scheduler.Pause(); return; }
            try
            {
                if (Time.realtimeSinceStartup < _retryAt) return;
                if (scheduler.Failure != null) throw scheduler.Failure;
                var ctrl = ADOBase.controller;
                var cond = ADOBase.conductor;
                var lm = ADOBase.lm;
                if (ctrl == null || !ctrl.gameworld || ctrl.paused || cond == null || cond.song == null ||
                    !cond.song.isPlaying || !(cond.song.pitch > 0) || lm == null || lm.listFloors == null || lm.listFloors.Count < 2)
                {
                    scheduler.Pause();
                    return;
                }
                double rate = cond.song.pitch;
                long stamp = Stopwatch.GetTimestamp();
                double pos = cond.songposition_minusi;
                if (dirty || floors != lm.listFloors || floorCount != lm.listFloors.Count || left != settings.MainHandLeft || pitch != rate)
                {
                    scheduler.Pause();
                    var notes = new List<Note>(lm.listFloors.Count);
                    for (int i = 1; i < lm.listFloors.Count; i++)
                    {
                        var f = lm.listFloors[i];
                        if (f == null || f.midSpin || f.shouldBeAutoPlayed || f.isFake) continue;
                        var prev = lm.listFloors[i-1];
                        double beats = (f.entryTime-prev.entryTime)*cond.bpm*prev.speed/60.0;
                        double holdEnd = (f.holdLength > -1 && f.nextfloor != null) ? f.nextfloor.entryTime : double.NaN;
                        notes.Add(new Note(f.entryTime, f.seqID, beats, holdEnd));
                    }
                    var opts = settings.ToOptions();
                    opts.Pitch = rate;
                    plan = TechniqueEngine.Build(notes, opts).Events;
                    floors = lm.listFloors;
                    floorCount = floors.Count;
                    left = settings.MainHandLeft;
                    pitch = rate;
                    dirty = false;
                    _lastError = null;
                }
                scheduler.Sync(plan, pos, rate, stamp);
            }
            catch (Exception ex)
            {
                scheduler.Pause();
                // 单次排程失败不再自动关宏：记录一次日志，1 秒后重试（下一帧起不再重复刷屏）
                if (_lastError != ex.Message)
                {
                    _lastError = ex.Message;
                    UnityEngine.Debug.LogError("[HumanMacro] 排程失败，稍后重试：" + ex);
                }
                _retryAt = Time.realtimeSinceStartup + 1.0f;
            }
        }

        private void OnGUI()
        {
            if (!Main.Running || Main.Settings == null || !Main.Settings.Enabled) return;
            try
            {
                if (_font == null)
                    _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "Microsoft YaHei UI", "SimHei", "Arial" }, 32);
                if (_bg == null)
                {
                    _bg = new Texture2D(1, 1);
                    _bg.SetPixel(0, 0, new Color(0.78f, 0.06f, 0.06f, 0.86f));
                    _bg.Apply();
                }
                float scale = Mathf.Max(1f, Screen.height / 1080f);
                if (_titleStyle == null || _titleStyle.fontSize != Mathf.RoundToInt(34 * scale))
                {
                    _titleStyle = new GUIStyle(GUI.skin.label)
                    {
                        fontSize = Mathf.RoundToInt(34 * scale),
                        fontStyle = FontStyle.Bold,
                        alignment = TextAnchor.MiddleCenter,
                        font = _font,
                        normal = { textColor = Color.white }
                    };
                    _subStyle = new GUIStyle(GUI.skin.label)
                    {
                        fontSize = Mathf.RoundToInt(19 * scale),
                        alignment = TextAnchor.MiddleCenter,
                        font = _font,
                        normal = { textColor = new Color(1f, 0.93f, 0.72f) }
                    };
                }
                string modeName = "自动";
                string handName = Main.Settings.MainHandLeft ? "左手主手" : "右手主手";
                float w = Mathf.Min(Screen.width * 0.92f, 720f * scale);
                float h = 98f * scale;
                float x = (Screen.width - w) * 0.5f;
                float y = 18f * scale;
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(x, y, w, h), _bg);
                GUI.Label(new Rect(x, y + 4 * scale, w, 52 * scale), "【宏已开启】", _titleStyle);
                GUI.Label(new Rect(x, y + 56 * scale, w, 36 * scale), $"{modeName} · {handName} · F5 开关 · F6 主手 · F7 键雨", _subStyle);
            }
            catch (Exception) { }
        }
    }
}
