using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;

namespace HumanMacro.Core
{
    // 极简色值（不依赖 UnityEngine）
    public struct KvColor
    {
        public float R, G, B, A;
        public KvColor(float r, float g, float b, float a) { R = r; G = g; B = b; A = a; }
        public static readonly KvColor White = new KvColor(1f, 1f, 1f, 1f);
        public static readonly KvColor Clear = new KvColor(0f, 0f, 0f, 0f);
    }

    // CheryTools KeyViewer 配置中的单个节点（按键 / KPS / TOTAL 等），所有继承值已解析为最终生效值
    public sealed class CtKvNode
    {
        public int NodeType;           // 0=按键 1=KPS 2=TOTAL 3/4=媒体
        public string Bind;
        public string Label;
        public int Vk = -1;            // 映射到的 Windows 虚拟键码
        public int Slot = -1;          // KvModel 中的槽位（仅输入键）
        public int RainRow = 1;        // 1..4
        public bool IsInput;

        // 几何（未乘 profile.Scale，单位同 CT 画布像素）
        public float PosX, PosY, Width, Height;
        public float CornerRadius, BorderThickness;
        public float LabelSize, CountSize;
        public float LabelOffsetX, LabelOffsetY, CountOffsetX, CountOffsetY;
        public int CountAlignment;     // 0 左 / 1 中 / 2 右

        public bool ShowLabel, ShowCount;
        public KvColor BgNormal, BgPressed, BorderNormal, BorderPressed, TextNormal, TextPressed;

        public bool RainEnabled;
        public float RainWidthRatio, RainYOffset, RainCornerRadius;
        public KvColor RainColor, RainEndColor, RainRightColor;
        public bool RainGradientEnabled, RainHeightGradient, RainHorizontalGradient;
        public int RainFadeMode;
        public float RainFadeHeight = 1f, RainFadePower = 1f, RainGradientHeight = 1f, RainGradientPower = 1f;

        public bool PressAnimationEnabled;
        public float PressAnimationScale = 1f, PressAnimationOffsetX, PressAnimationOffsetY;
    }

    public sealed class CtKvProfile
    {
        public string Name = "default";
        public float OffsetX, OffsetY, Scale = 1f;
        public float KeyWidth = 72f, KeyHeight = 72f, Gap, CornerRadius, BorderThickness, LabelSize, CountSize;
        public bool HideCount, RainEnabled;
        public float RainSpeed = 620f, RainMaxHeight = 420f;
        public float RainWidthRatio = 0.72f, RainWidthRatio2 = 0.55f, RainWidthRatio3 = 0.55f, RainWidthRatio4 = 0.55f;
        public float RainYOffset, RainYOffset2, RainYOffset3, RainYOffset4;
        public KvColor BgNormal = KvColor.White, BgPressed = KvColor.White, BorderNormal = KvColor.White, BorderPressed = KvColor.White;
        public KvColor TextNormal = KvColor.White, TextPressed = KvColor.White;
        public KvColor RainColor = KvColor.White, RainEndColor = KvColor.White, RainRightColor = KvColor.White;
        public KvColor RainColor2 = KvColor.White, RainEndColor2 = KvColor.White, RainRightColor2 = KvColor.White;
        public KvColor RainColor3 = KvColor.White, RainEndColor3 = KvColor.White, RainRightColor3 = KvColor.White;
        public KvColor RainColor4 = KvColor.White, RainEndColor4 = KvColor.White, RainRightColor4 = KvColor.White;
        public bool RainGradientEnabled; public int RainGradientMode; public float RainGradientHeight = 1f, RainGradientPower = 1f;
        public bool RainHorizontalGradientEnabled; public int RainFadeMode; public float RainFadeHeight = 1f, RainFadePower = 1f;
        public float KpsWindowSeconds = 1f;
        public bool PressAnimationEnabled; public float PressAnimationScale = 1f;
        public readonly List<CtKvNode> Nodes = new List<CtKvNode>();

        static readonly Dictionary<string, int> BindMap = BuildBindMap();

        static Dictionary<string, int> BuildBindMap()
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            d["Tab"] = 0x09; d["Return"] = 0x0D; d["Space"] = 0x20; d["Backspace"] = 0x08;
            d["Escape"] = 0x1B; d["CapsLock"] = 0x14;
            d["LeftShift"] = 0xA0; d["RightShift"] = 0xA1; d["LeftControl"] = 0xA2; d["RightControl"] = 0xA3;
            d["LeftAlt"] = 0xA4; d["RightAlt"] = 0xA5;
            d["Equals"] = 0xBB; d["Comma"] = 0xBC; d["Minus"] = 0xBD; d["Period"] = 0xBE; d["Slash"] = 0xBF;
            d["Backslash"] = 0xDC; d["Semicolon"] = 0xBA; d["Quote"] = 0xDE; d["BackQuote"] = 0xC0;
            d["BracketLeft"] = 0xDB; d["BracketRight"] = 0xDD;
            d["UpArrow"] = 0x26; d["DownArrow"] = 0x28; d["LeftArrow"] = 0x25; d["RightArrow"] = 0x27;
            for (int i = 0; i < 26; i++) d[((char)('A' + i)).ToString()] = 0x41 + i;
            for (int i = 0; i < 10; i++) { d["Alpha" + i] = 0x30 + i; d["Keypad" + i] = 0x60 + i; }
            for (int i = 1; i <= 12; i++) d["F" + i] = 0x70 + (i - 1);
            d["KeypadPeriod"] = 0x6E; d["KeypadDivide"] = 0x6F; d["KeypadMultiply"] = 0x6A; d["KeypadMinus"] = 0x6D;
            d["KeypadPlus"] = 0x6B; d["KeypadEnter"] = 0x0D; d["KeypadEquals"] = 0xBB;
            d["Insert"] = 0x2D; d["Delete"] = 0x2E; d["Home"] = 0x24; d["End"] = 0x23; d["PageUp"] = 0x21; d["PageDown"] = 0x22;
            return d;
        }

        public static int BindToVk(string bind)
        {
            if (string.IsNullOrEmpty(bind)) return -1;
            int vk;
            return BindMap.TryGetValue(bind.Trim(), out vk) ? vk : -1;
        }

        public static CtKvProfile TryLoadFile(string xmlPath)
        {
            try
            {
                if (!File.Exists(xmlPath)) return null;
                var doc = new XmlDocument();
                doc.Load(xmlPath);
                var root = doc.DocumentElement;
                if (root == null) return null;
                float kpsWindow = Fl(root, "KpsWindowSeconds", 1f);
                var profiles = root.SelectNodes("Profiles/KvProfile");
                if (profiles == null) return null;
                foreach (XmlElement pe in profiles)
                {
                    if (!Bl(pe, "Enabled", false)) continue;
                    var p = ParseProfile(pe);
                    p.KpsWindowSeconds = kpsWindow > 0.1f ? kpsWindow : 1f;
                    return p;
                }
            }
            catch (Exception) { }
            return null;
        }

        static CtKvProfile ParseProfile(XmlElement pe)
        {
            var p = new CtKvProfile();
            p.Name = Str(pe, "Name", "default");
            p.OffsetX = Fl(pe, "OffsetX", 0f); p.OffsetY = Fl(pe, "OffsetY", 0f);
            p.Scale = Math.Max(0.01f, Fl(pe, "Scale", 1f));
            p.KeyWidth = Fl(pe, "KeyWidth", 72f); p.KeyHeight = Fl(pe, "KeyHeight", 72f);
            p.Gap = Fl(pe, "Gap", 0f);
            p.CornerRadius = Fl(pe, "CornerRadius", 0f); p.BorderThickness = Fl(pe, "BorderThickness", 0f);
            p.LabelSize = Fl(pe, "LabelSize", 12f); p.CountSize = Fl(pe, "CountSize", 12f);
            p.HideCount = Bl(pe, "HideCount", false);
            p.BgNormal = Col(pe, "BackgroundNormal", KvColor.White);
            p.BgPressed = Col(pe, "BackgroundPressed", KvColor.White);
            p.BorderNormal = Col(pe, "BorderNormal", KvColor.White);
            p.BorderPressed = Col(pe, "BorderPressed", KvColor.White);
            p.TextNormal = Col(pe, "TextNormal", KvColor.White);
            p.TextPressed = Col(pe, "TextPressed", KvColor.White);
            p.RainEnabled = Bl(pe, "RainEnabled", false);
            p.RainSpeed = Fl(pe, "RainSpeed", 620f); p.RainMaxHeight = Fl(pe, "RainMaxHeight", 420f);
            p.RainWidthRatio = Fl(pe, "RainWidthRatio", 0.72f); p.RainWidthRatio2 = Fl(pe, "RainWidthRatio2", 0.55f);
            p.RainWidthRatio3 = Fl(pe, "RainWidthRatio3", 0.55f); p.RainWidthRatio4 = Fl(pe, "RainWidthRatio4", 0.55f);
            p.RainYOffset = Fl(pe, "RainYOffset", 0f); p.RainYOffset2 = Fl(pe, "RainYOffset2", 0f);
            p.RainYOffset3 = Fl(pe, "RainYOffset3", 0f); p.RainYOffset4 = Fl(pe, "RainYOffset4", 0f);
            p.RainColor = Col(pe, "RainColor", KvColor.White); p.RainEndColor = Col(pe, "RainEndColor", KvColor.White); p.RainRightColor = Col(pe, "RainRightColor", KvColor.White);
            p.RainColor2 = Col(pe, "RainColor2", KvColor.White); p.RainEndColor2 = Col(pe, "RainEndColor2", KvColor.White); p.RainRightColor2 = Col(pe, "RainRightColor2", KvColor.White);
            p.RainColor3 = Col(pe, "RainColor3", KvColor.White); p.RainEndColor3 = Col(pe, "RainEndColor3", KvColor.White); p.RainRightColor3 = Col(pe, "RainRightColor3", KvColor.White);
            p.RainColor4 = Col(pe, "RainColor4", KvColor.White); p.RainEndColor4 = Col(pe, "RainEndColor4", KvColor.White); p.RainRightColor4 = Col(pe, "RainRightColor4", KvColor.White);
            p.RainGradientEnabled = Bl(pe, "RainGradientEnabled", false); p.RainGradientMode = (int)Fl(pe, "RainGradientMode", 0f);
            p.RainGradientHeight = Fl(pe, "RainGradientHeight", 1f); p.RainGradientPower = Fl(pe, "RainGradientPower", 1f);
            p.RainHorizontalGradientEnabled = Bl(pe, "RainHorizontalGradientEnabled", false);
            p.RainFadeMode = (int)Fl(pe, "RainFadeMode", 0f); p.RainFadeHeight = Fl(pe, "RainFadeHeight", 1f); p.RainFadePower = Fl(pe, "RainFadePower", 1f);
            p.PressAnimationEnabled = Bl(pe, "PressAnimationEnabled", false); p.PressAnimationScale = Fl(pe, "PressAnimationScale", 1f);

            var keys = pe.SelectNodes("Keys/KvKey");
            if (keys != null)
            {
                foreach (XmlElement ke in keys)
                {
                    var n = ParseNode(ke, p);
                    if (n != null) p.Nodes.Add(n);
                }
            }
            return p;
        }

        static CtKvNode ParseNode(XmlElement ke, CtKvProfile p)
        {
            var n = new CtKvNode();
            n.NodeType = (int)Fl(ke, "NodeType", 0f);
            n.Bind = Str(ke, "Bind", "");
            n.Label = Str(ke, "Label", "");
            n.Vk = BindToVk(n.Bind);
            n.IsInput = n.NodeType == 0 && n.Vk > 0;
            n.RainRow = (int)Fl(ke, "RainRow", 1f); if (n.RainRow <= 0) n.RainRow = 1;
            bool custom = Bl(ke, "UseCustomStyle", false);
            bool customRain = Bl(ke, "UseCustomRain", false);
            n.PosX = Fl(ke, "PositionX", 0f); n.PosY = Fl(ke, "PositionY", 0f);
            n.Width = Resolve(Fl(ke, "Width", -1f), p.KeyWidth);
            n.Height = Resolve(Fl(ke, "Height", -1f), p.KeyHeight);
            float radius = Resolve(Fl(ke, "CornerRadius", -1f), p.CornerRadius);
            float border = Resolve(Fl(ke, "BorderThickness", -1f), p.BorderThickness);
            n.CornerRadius = custom ? radius : p.CornerRadius;
            n.BorderThickness = custom ? border : p.BorderThickness;
            n.LabelSize = Resolve(Fl(ke, "LabelSize", -1f), p.LabelSize);
            n.CountSize = Resolve(Fl(ke, "CountSize", -1f), p.CountSize);
            n.LabelOffsetX = Fl(ke, "LabelOffsetX", 0f); n.LabelOffsetY = Fl(ke, "LabelOffsetY", 0f);
            n.CountOffsetX = Fl(ke, "CountOffsetX", 0f); n.CountOffsetY = Fl(ke, "CountOffsetY", 0f);
            n.CountAlignment = (int)Fl(ke, "CountAlignment", 1f);
            n.BgNormal = custom ? Col(ke, "BackgroundNormal", p.BgNormal) : p.BgNormal;
            n.BgPressed = custom ? Col(ke, "BackgroundPressed", p.BgPressed) : p.BgPressed;
            n.BorderNormal = custom ? Col(ke, "BorderNormal", p.BorderNormal) : p.BorderNormal;
            n.BorderPressed = custom ? Col(ke, "BorderPressed", p.BorderPressed) : p.BorderPressed;
            n.TextNormal = custom ? Col(ke, "TextNormal", p.TextNormal) : p.TextNormal;
            n.TextPressed = custom ? Col(ke, "TextPressed", p.TextPressed) : p.TextPressed;
            bool hide = Bl(ke, "HideCount", false);
            if (p.HideCount && n.NodeType != 1 && n.NodeType != 2) hide = true;
            n.ShowLabel = n.NodeType == 1 || n.NodeType == 2 || n.IsInput || !string.IsNullOrEmpty(n.Label);
            n.ShowCount = n.ShowLabel && !hide;
            if (string.IsNullOrEmpty(n.Label))
                n.Label = n.NodeType == 1 ? "KPS" : n.NodeType == 2 ? "TOTAL" : "";

            int row = n.RainRow;
            n.RainEnabled = (customRain ? Bl(ke, "RainEnabled", false) : p.RainEnabled) && n.RainRow != 0;
            n.RainWidthRatio = customRain ? Fl(ke, "RainWidthRatio", 0.72f)
                : (row == 2 ? p.RainWidthRatio2 : row == 3 ? p.RainWidthRatio3 : row == 4 ? p.RainWidthRatio4 : p.RainWidthRatio);
            n.RainYOffset = customRain ? Fl(ke, "RainYOffset", 0f)
                : (row == 2 ? p.RainYOffset2 : row == 3 ? p.RainYOffset3 : row == 4 ? p.RainYOffset4 : p.RainYOffset);
            n.RainCornerRadius = Fl(ke, "RainCornerRadius", 0f);
            n.RainColor = customRain ? Col(ke, "RainColor", KvColor.White)
                : (row == 2 ? p.RainColor2 : row == 3 ? p.RainColor3 : row == 4 ? p.RainColor4 : p.RainColor);
            n.RainEndColor = customRain ? Col(ke, "RainEndColor", KvColor.White)
                : (row == 2 ? p.RainEndColor2 : row == 3 ? p.RainEndColor3 : row == 4 ? p.RainEndColor4 : p.RainEndColor);
            n.RainRightColor = customRain ? Col(ke, "RainRightColor", KvColor.White)
                : (row == 2 ? p.RainRightColor2 : row == 3 ? p.RainRightColor3 : row == 4 ? p.RainRightColor4 : p.RainRightColor);
            n.RainGradientEnabled = customRain ? Bl(ke, "RainGradientEnabled", false) : p.RainGradientEnabled;
            n.RainHeightGradient = (customRain ? (int)Fl(ke, "RainGradientMode", 0f) : p.RainGradientMode) == 1;
            n.RainHorizontalGradient = customRain ? Bl(ke, "RainHorizontalGradientEnabled", false) : p.RainHorizontalGradientEnabled;
            n.RainFadeMode = customRain ? (int)Fl(ke, "RainFadeMode", 0f) : p.RainFadeMode;
            n.RainGradientHeight = customRain ? Fl(ke, "RainGradientHeight", 1f) : p.RainGradientHeight;
            n.RainGradientPower = customRain ? Fl(ke, "RainGradientPower", 1f) : p.RainGradientPower;
            n.RainFadeHeight = customRain ? Fl(ke, "RainFadeHeight", 1f) : p.RainFadeHeight;
            n.RainFadePower = customRain ? Fl(ke, "RainFadePower", 1f) : p.RainFadePower;
            n.PressAnimationEnabled = custom ? Bl(ke, "PressAnimationEnabled", false) : p.PressAnimationEnabled;
            n.PressAnimationScale = Fl(ke, "PressAnimationScale", 1f);
            return n;
        }

        static float Resolve(float value, float fallback)
        {
            return value >= 0f && !float.IsNaN(value) && !float.IsInfinity(value) ? value : fallback;
        }

        static string Str(XmlElement e, string name, string def)
        {
            var c = e[name];
            return c != null ? c.InnerText.Trim() : def;
        }

        static float Fl(XmlElement e, string name, float def)
        {
            var c = e[name];
            if (c == null) return def;
            float v;
            return float.TryParse(c.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
        }

        static bool Bl(XmlElement e, string name, bool def)
        {
            var c = e[name];
            if (c == null) return def;
            string t = c.InnerText.Trim();
            if (t.Equals("true", StringComparison.OrdinalIgnoreCase) || t == "1") return true;
            if (t.Equals("false", StringComparison.OrdinalIgnoreCase) || t == "0") return false;
            return def;
        }

        static KvColor Col(XmlElement e, string name, KvColor def)
        {
            var c = e[name];
            if (c == null) return def;
            float[] v = new float[4];
            int k = 0;
            foreach (XmlNode ch in c.ChildNodes)
            {
                if (k >= 4) break;
                float f;
                if (float.TryParse(ch.InnerText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out f)) v[k++] = f;
            }
            if (k < 4) return def;
            return new KvColor(v[0], v[1], v[2], v[3]);
        }

        // 找不到 CT 配置文件时使用的内置备份（与「16 + 4 Jipper」配置一致）
        public static CtKvProfile BuiltinFallback()
        {
            var p = new CtKvProfile();
            p.Name = "16 + 4 Jipper (builtin)";
            p.OffsetX = 0f; p.OffsetY = -176f; p.Scale = 1.308f;
            p.KeyWidth = 38.4f; p.KeyHeight = 38.4f; p.Gap = 4.266667f;
            p.CornerRadius = 3.2f; p.BorderThickness = 1.066667f; p.LabelSize = 11.7333f; p.CountSize = 8f;
            p.BgNormal = new KvColor(0.5137f, 0.1098f, 0.8667f, 0.3059f);
            p.BgPressed = new KvColor(1f, 1f, 1f, 1f);
            p.BorderNormal = new KvColor(0.5137f, 0.1098f, 0.8667f, 1f);
            p.BorderPressed = new KvColor(0.5137f, 0.1098f, 0.8667f, 1f);
            p.TextNormal = new KvColor(1f, 1f, 1f, 1f);
            p.TextPressed = new KvColor(0f, 0f, 0f, 1f);
            p.RainEnabled = true; p.RainSpeed = 169f; p.RainMaxHeight = 845f;
            p.RainWidthRatio = 0.998f; p.RainWidthRatio2 = 0.702f;
            p.RainYOffset = 3.0165f; p.RainYOffset2 = 40.308f;
            p.RainColor = new KvColor(0.5137f, 0.1098f, 0.8667f, 1f);
            p.RainEndColor = new KvColor(1f, 0.25f, 0.8f, 0.8f); p.RainRightColor = new KvColor(0.45f, 0.75f, 1f, 0.8f);
            p.RainColor2 = KvColor.White; p.RainEndColor2 = new KvColor(0.25f, 1f, 0.8f, 0.8f); p.RainRightColor2 = new KvColor(1f, 0.65f, 0.35f, 0.8f);
            p.RainFadeMode = 0; p.RainGradientEnabled = false;

            string[] topBinds = { "Tab", "Alpha1", "Alpha2", "E", "P", "Equals", "Backspace", "Backslash" };
            string[] topLabels = { "Tab", "1", "2", "E", "P", "=", "Back", "\\" };
            string[] botBinds = { "CapsLock", "LeftShift", "C", "Space", "Comma", "Period", "Return", "H" };
            string[] botLabels = { "CapsLock", "LS", "C", "Spc", ",", ".", "Ent", "H" };
            float[] xs = { -508.831451f, -480.017334f, -451.203278f, -422.3892f, -393.575134f, -364.761078f, -335.947021f, -307.132935f };
            for (int i = 0; i < 8; i++)
            {
                p.Nodes.Add(MakeKeyNode(topBinds[i], topLabels[i], xs[i], 0.325449139f, 1));
                p.Nodes.Add(MakeKeyNode(botBinds[i], botLabels[i], xs[i], -28.4745464f, 2));
            }
            for (int i = 0; i < 4; i++)
                p.Nodes.Add(MakeKeyNode("F" + (i + 1), "F" + (i + 1), -285.789185f + i * 18.455f, -285.578f, 1, 16f, 8f));
            p.Nodes.Add(MakeStatNode(1, "KPS", -465.610352f, -51.9412079f, -40.5531273f));
            p.Nodes.Add(MakeStatNode(2, "TOTAL", -350.354034f, -51.9412079f, -36.2843781f));
            return p;
        }

        static CtKvNode MakeKeyNode(string bind, string label, float x, float y, int row, float size = 26.6666679f, float labelSize = 9.066668f)
        {
            var n = new CtKvNode();
            n.NodeType = 0; n.Bind = bind; n.Label = label; n.Vk = BindToVk(bind); n.IsInput = n.Vk > 0;
            n.PosX = x; n.PosY = y; n.Width = size; n.Height = size; n.RainRow = row;
            n.CornerRadius = 3.2f; n.BorderThickness = 1.066667f; n.LabelSize = labelSize; n.CountSize = 8f;
            n.ShowLabel = true; n.ShowCount = false;
            n.BgNormal = new KvColor(0.5137f, 0.1098f, 0.8667f, 0.3059f);
            n.BgPressed = new KvColor(1f, 1f, 1f, 1f);
            n.BorderNormal = new KvColor(0.5137f, 0.1098f, 0.8667f, 1f);
            n.BorderPressed = new KvColor(0.5137f, 0.1098f, 0.8667f, 1f);
            n.TextNormal = new KvColor(1f, 1f, 1f, 1f); n.TextPressed = new KvColor(0f, 0f, 0f, 1f);
            n.RainEnabled = true; n.RainWidthRatio = row == 2 ? 0.702f : 0.998f; n.RainYOffset = row == 2 ? 40.308f : 3.0165f;
            n.RainColor = row == 2 ? KvColor.White : new KvColor(0.5137f, 0.1098f, 0.8667f, 1f);
            n.RainFadeMode = 0;
            return n;
        }

        static CtKvNode MakeStatNode(int type, string label, float x, float y, float labelOffX)
        {
            var n = MakeKeyNode("None", label, x, y, 2, 1f, 10.666667f);
            n.NodeType = type; n.IsInput = false; n.Vk = -1;
            n.Width = 113.066673f; n.Height = 16f; n.ShowLabel = true; n.ShowCount = true;
            n.LabelOffsetX = labelOffX; n.LabelOffsetY = 0.533333f;
            n.CountOffsetX = -5.86953163f; n.CountOffsetY = -2.133333f; n.CountAlignment = 2;
            n.RainEnabled = false;
            return n;
        }
    }
}
