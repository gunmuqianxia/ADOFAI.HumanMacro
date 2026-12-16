using System;
using System.IO;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.UI;
using HumanMacro.Core;

namespace HumanMacro
{
    // 单层批量网格绘制：整个 Canvas 层里所有雨段/键帽合并到一张 Mesh。
    public sealed class KvLayerGraphic : MaskableGraphic
    {
        internal KvHost Host;
        internal int LayerIndex;

        public override Texture mainTexture
        {
            get
            {
                if (Host != null && Host.RoundTexture != null) return Host.RoundTexture;
                return Texture2D.whiteTexture;
            }
        }

        protected override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            if (Host != null) Host.PopulateLayer(vh, LayerIndex, GetPixelAdjustedRect());
        }
    }

    // 内置高性能键雨 KV：同步 CheryTools KeyViewer 当前启用的配置（布局/尺寸/颜色/键雨参数/统计条），
    // 用单网格批量绘制（每层最多 15000 个四边形，可叠加多层）+ 事件环形队列（几千下/秒不卡）。
    [DefaultExecutionOrder(31010)]
    public sealed class KvHost : MonoBehaviour
    {
        private const int MaxQuadsPerLayer = 15000;
        private const int MaxLayers = 8;
        private const int MaxNodes = 32;
        private const int ScratchEvents = 16384;
        private const float TexRadiusFrac = 9f / 32f; // 32px 半张掩码内圆角 9px

        private static readonly Vector2 FlatUv = new Vector2(0.25f, 0.5f); // 填充掩码中心（全不透明）

        private static KvHost _instance;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private CtKvProfile _profile;
        private KvModel _model;
        private CtKvNode[] _nodes;
        private int _nodeCount;
        private readonly KvEventQueue.Raw[] _scratch = new KvEventQueue.Raw[ScratchEvents];
        private readonly bool[] _pollPrev = new bool[MaxNodes];
        private bool _initDone;

        internal Texture2D RoundTexture;
        private Canvas _canvas;
        private readonly KvLayerGraphic[] _layers = new KvLayerGraphic[MaxLayers];
        private int _layerCountUsed;
        private bool _hadDynamic;
        private bool _forceRedraw = true;

        // 布局（像素，原点屏幕左下角）
        private bool _layoutValid;
        private int _lastW = -1, _lastH = -1;
        private float _lastUi = -1f, _lastOffX, _lastOffY;
        private float _ui = 1f;
        private readonly float[] _cx = new float[MaxNodes], _cy = new float[MaxNodes];
        private readonly float[] _nw = new float[MaxNodes], _nh = new float[MaxNodes];
        private readonly float[] _labelPx = new float[MaxNodes], _countPx = new float[MaxNodes];

        // 每帧渲染快照
        private double _now;
        private readonly int[] _activeIdx = new int[KvModel.Capacity];
        private int _activeCount;
        private readonly int[] _layerBarStart = new int[MaxLayers];
        private readonly int[] _layerBarEnd = new int[MaxLayers];
        private float _meshOx, _meshOy;

        // 文本缓存
        private Font _font;
        private bool _stylesDirty = true;
        private GUIStyle[] _labelStyle, _countStyle;
        private readonly GUIContent[] _labelContent = new GUIContent[MaxNodes];
        private readonly GUIContent[] _countContent = new GUIContent[MaxNodes];
        private readonly long[] _shownCount = new long[MaxNodes];

        private void Awake()
        {
            _instance = this;
            KvHook.Start();
            InitOnce();
        }

        private void OnDestroy()
        {
            if (_instance == this) _instance = null;
            KvHook.Stop();
            if (_canvas != null) Destroy(_canvas.gameObject);
            _canvas = null;
            if (RoundTexture != null) Destroy(RoundTexture);
            RoundTexture = null;
        }

        public static void ResetStats()
        {
            if (_instance == null || _instance._model == null) return;
            _instance._model.ResetCounts();
            _instance._model.ClearBars();
        }

        private static string ResolveCtConfigPath()
        {
            try
            {
                string mods = Path.GetDirectoryName(Main.ModDir);
                if (!string.IsNullOrEmpty(mods))
                {
                    string p = Path.Combine(mods, "CheryTools", "Modules", "CheryTools.KeyViewer.Preview.xml");
                    if (File.Exists(p)) return p;
                }
            }
            catch (Exception) { }
            return null;
        }

        private void InitOnce()
        {
            if (_initDone) return;
            _initDone = true;
            string path = ResolveCtConfigPath();
            _profile = (path != null ? CtKvProfile.TryLoadFile(path) : null) ?? CtKvProfile.BuiltinFallback();
            _nodes = _profile.Nodes.ToArray();
            _nodeCount = Math.Min(_nodes.Length, MaxNodes);
            _model = new KvModel(KvModel.MaxSlots);
            _model.KpsWindow = _profile.KpsWindowSeconds > 0.1f ? _profile.KpsWindowSeconds : 1.0;
            _model.MaxBarAge = _profile.RainMaxHeight / Mathf.Max(1f, _profile.RainSpeed);
            int slot = 0;
            for (int i = 0; i < _nodeCount; i++)
            {
                var n = _nodes[i];
                _labelContent[i] = new GUIContent(n.Label ?? "");
                _countContent[i] = new GUIContent("0");
                _shownCount[i] = -1;
                if (n.IsInput && slot < KvModel.MaxSlots)
                {
                    n.Slot = slot;
                    _model.MapKey(slot, n.Vk);
                    slot++;
                }
                else n.Slot = -1;
            }
            RoundTexture = BuildAtlasTexture();
            CreateCanvas();
        }

        // 64x32 图集：左半=圆角矩形填充掩码，右半=圆角矩形边框环掩码（圆角 9px / 边宽 3px），带 4x4 超采样抗锯齿
        private static Texture2D BuildAtlasTexture()
        {
            const int T = 32;
            const float R = 9f;
            const float Border = 3f;
            const int SS = 4;
            var tex = new Texture2D(T * 2, T, TextureFormat.RGBA32, false);
            tex.name = "HumanMacroKvAtlas";
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            var px = new Color[T * 2 * T];
            for (int y = 0; y < T; y++)
            {
                for (int x = 0; x < T; x++)
                {
                    int inOuter = 0, inInner = 0;
                    for (int sy = 0; sy < SS; sy++)
                    {
                        for (int sx = 0; sx < SS; sx++)
                        {
                            float fx = x + (sx + 0.5f) / SS;
                            float fy = y + (sy + 0.5f) / SS;
                            if (InRoundRect(fx, fy, 0f, 0f, T, T, R)) inOuter++;
                            if (InRoundRect(fx, fy, Border, Border, T - 2 * Border, T - 2 * Border, R - Border)) inInner++;
                        }
                    }
                    float aFill = inOuter / (float)(SS * SS);
                    float aBorder = Math.Max(0, inOuter - inInner) / (float)(SS * SS);
                    px[y * (T * 2) + x] = new Color(1f, 1f, 1f, aFill);
                    px[y * (T * 2) + T + x] = new Color(1f, 1f, 1f, aBorder);
                }
            }
            tex.SetPixels(px);
            tex.Apply(false, true);
            return tex;
        }

        private static bool InRoundRect(float x, float y, float x0, float y0, float w, float h, float r)
        {
            float qx = x < x0 + r ? x0 + r : (x > x0 + w - r ? x0 + w - r : x);
            float qy = y < y0 + r ? y0 + r : (y > y0 + h - r ? y0 + h - r : y);
            float dx = x - qx, dy = y - qy;
            return dx * dx + dy * dy <= r * r;
        }

        private void CreateCanvas()
        {
            var go = new GameObject("HumanMacroKvCanvas", typeof(RectTransform));
            DontDestroyOnLoad(go);
            _canvas = go.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 30000;
            _canvas.scaleFactor = 1f;
        }

        private KvLayerGraphic EnsureLayer(int index)
        {
            if (_layers[index] != null) return _layers[index];
            var go = new GameObject("KvLayer" + index, typeof(RectTransform), typeof(CanvasRenderer));
            go.transform.SetParent(_canvas.transform, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            var g = go.AddComponent<KvLayerGraphic>();
            g.Host = this;
            g.LayerIndex = index;
            g.raycastTarget = false;
            g.color = Color.white;
            _layers[index] = g;
            return g;
        }

        private void LateUpdate()
        {
            var s = Main.Settings;
            bool show = Main.Running && s != null && s.ShowKv;
            if (!_initDone) InitOnce();
            if (_canvas != null && _canvas.gameObject.activeSelf != show)
                _canvas.gameObject.SetActive(show);
            if (_model == null) return;

            _now = KvBus.Timestamp();
            if (show) EnsureLayout();
            if (show) _model.MaxBarAge = _profile.RainMaxHeight / Mathf.Max(1f, _profile.RainSpeed);
            DrainEvents();
            _model.Advance(_now);
            if (!show) return;
            BuildFrame();
        }

        private void DrainEvents()
        {
            bool focused = Application.isFocused;
            while (true)
            {
                int got = KvBus.Queue.Drain(_scratch);
                if (got <= 0) break;
                for (int i = 0; i < got; i++)
                {
                    var raw = _scratch[i];
                    if (raw.Source == 1 && !focused) continue;
                    _model.HandleEvent(raw.Time, raw.Vk, raw.Down != 0);
                }
                if (got < _scratch.Length) break;
            }
            // 钩子不可用时的降级：轮询（只针对布局中的输入键）
            if (KvHook.Failed && !KvHook.Active && _layoutValid)
            {
                for (int i = 0; i < _nodeCount; i++)
                {
                    var n = _nodes[i];
                    if (!n.IsInput) continue;
                    bool down = (GetAsyncKeyState(n.Vk) & 0x8000) != 0;
                    if (down != _pollPrev[i])
                    {
                        _pollPrev[i] = down;
                        _model.HandleEvent(_now, n.Vk, down);
                    }
                }
            }
        }

        private void EnsureLayout()
        {
            var s = Main.Settings;
            if (s == null) return;
            float ui = s.KvScale > 0f ? Mathf.Clamp(s.KvScale, 0.4f, 2.5f) : 1f;
            float offX = float.IsNaN(s.KvOffsetX) || float.IsInfinity(s.KvOffsetX) ? 0f : s.KvOffsetX;
            float offY = float.IsNaN(s.KvOffsetY) || float.IsInfinity(s.KvOffsetY) ? 0f : s.KvOffsetY;
            if (_layoutValid && _lastW == Screen.width && _lastH == Screen.height
                && Mathf.Approximately(_lastUi, ui) && Mathf.Approximately(_lastOffX, offX) && Mathf.Approximately(_lastOffY, offY))
                return;

            _layoutValid = true;
            _lastW = Screen.width; _lastH = Screen.height;
            _lastUi = ui; _lastOffX = offX; _lastOffY = offY;
            _ui = ui;
            _stylesDirty = true;
            _forceRedraw = true;

            float scale = _profile.Scale;
            // CT 画布坐标：屏幕中心 + profile 偏移（不经屏幕缩放，1:1 像素）
            float rootX = Screen.width * 0.5f + _profile.OffsetX * ui + offX;
            float rootY = Screen.height * 0.5f + _profile.OffsetY * ui + offY;
            for (int i = 0; i < _nodeCount; i++)
            {
                var n = _nodes[i];
                _cx[i] = rootX + n.PosX * scale * ui;
                _cy[i] = rootY + n.PosY * scale * ui;
                _nw[i] = n.Width * scale * ui;
                _nh[i] = n.Height * scale * ui;
                _labelPx[i] = n.LabelSize * scale * ui;
                _countPx[i] = n.CountSize * scale * ui;
            }
        }

        private void BuildFrame()
        {
            int count = 0;
            long rd = _model.ReadAbs, wr = _model.WriteAbs;
            double now = _now;
            float speed = _profile.RainSpeed * _ui;
            float maxH = _profile.RainMaxHeight * _ui;
            if (!(speed > 0.01f)) speed = 1f;
            float screenTop = Screen.height;
            for (long a = rd; a < wr; a++)
            {
                var b = _model.GetBar(a);
                int slot = b.Slot;
                if (slot < 0 || slot >= KvModel.MaxSlots) continue;
                // 找到对应节点（输入键且启用键雨）
                int ni = FindNodeBySlot(slot);
                if (ni < 0) continue;
                var node = _nodes[ni];
                if (!node.RainEnabled) continue;
                double topD = (now - b.Start) * speed;
                if (topD > maxH) topD = maxH;
                double botD = b.End >= 0 ? (now - b.End) * speed : 0.0;
                if (topD <= botD) continue;
                double yBase = _cy[ni] + _nh[ni] * 0.5f + node.RainYOffset * _ui;
                if (yBase + botD > screenTop + 2f) continue; // 已经升出屏幕
                _activeIdx[count++] = _model.BarIndex(a);
            }
            _activeCount = count;

            int nodeQuads = _nodeCount * 18; // 每个节点：填充 9 宫格 + 边框 9 宫格
            int layers = 1;
            while (layers < MaxLayers)
            {
                int cap = (layers - 1) * MaxQuadsPerLayer + (MaxQuadsPerLayer - nodeQuads);
                if (_activeCount <= cap) break;
                layers++;
            }
            int remaining = _activeCount, pos = 0;
            for (int l = 0; l < layers; l++)
            {
                int cap = MaxQuadsPerLayer;
                if (l == layers - 1) cap -= nodeQuads;
                if (cap < 1) cap = 1;
                int n = remaining < cap ? remaining : cap;
                _layerBarStart[l] = pos;
                _layerBarEnd[l] = pos + n;
                pos += n;
                remaining -= n;
            }
            _layerCountUsed = layers;
            for (int l = 0; l < layers; l++) EnsureLayer(l);
            for (int l = 0; l < MaxLayers; l++)
            {
                if (_layers[l] == null) continue;
                bool active = l < layers;
                if (_layers[l].gameObject.activeSelf != active) _layers[l].gameObject.SetActive(active);
            }

            bool dynamicContent = count > 0;
            if (!dynamicContent)
            {
                for (int i = 0; i < _nodeCount; i++)
                {
                    var n = _nodes[i];
                    if (n.Slot >= 0 && _model.IsHeld(n.Slot)) { dynamicContent = true; break; }
                }
            }
            if (dynamicContent || _hadDynamic || _forceRedraw)
            {
                _forceRedraw = false;
                for (int l = 0; l < layers; l++) _layers[l].SetVerticesDirty();
            }
            _hadDynamic = dynamicContent;
        }

        private int FindNodeBySlot(int slot)
        {
            for (int i = 0; i < _nodeCount; i++) if (_nodes[i].Slot == slot) return i;
            return -1;
        }

        // ── 网格生成（由 KvLayerGraphic.OnPopulateMesh 调用）──────────────────────

        internal void PopulateLayer(VertexHelper vh, int layer, Rect localRect)
        {
            if (!_layoutValid || _model == null || layer < 0 || layer >= _layerCountUsed) return;
            _meshOx = localRect.xMin;
            _meshOy = localRect.yMin;

            int start = _layerBarStart[layer], end = _layerBarEnd[layer];
            for (int i = start; i < end && i < _activeCount; i++) AddBar(vh, _activeIdx[i]);

            if (layer == _layerCountUsed - 1)
            {
                double now = _now;
                for (int i = 0; i < _nodeCount; i++)
                {
                    var n = _nodes[i];
                    bool pressed = n.Slot >= 0 && _model.IsHeld(n.Slot);
                    KvColor bg = pressed ? n.BgPressed : n.BgNormal;
                    KvColor bd = pressed ? n.BorderPressed : n.BorderNormal;
                    float radius = n.CornerRadius * _profile.Scale * _ui;
                    float border = n.BorderThickness * _profile.Scale * _ui;
                    AddRounded(vh, _cx[i] - _nw[i] * 0.5f, _cy[i] - _nh[i] * 0.5f, _nw[i], _nh[i], radius,
                        Color32Of(bg), Color32Of(bd), border);
                }
            }
        }

        private static Color32 Color32Of(KvColor c)
        {
            return new Color32((byte)(Mathf.Clamp01(c.R) * 255f), (byte)(Mathf.Clamp01(c.G) * 255f),
                (byte)(Mathf.Clamp01(c.B) * 255f), (byte)(Mathf.Clamp01(c.A) * 255f));
        }

        private void AddBar(VertexHelper vh, int barIndex)
        {
            var b = _model.GetBarByIndex(barIndex);
            int ni = FindNodeBySlot(b.Slot);
            if (ni < 0) return;
            var node = _nodes[ni];
            float speed = _profile.RainSpeed * _ui;
            float maxH = _profile.RainMaxHeight * _ui;
            if (!(speed > 0.01f)) speed = 1f;
            double topD = (_now - b.Start) * speed;
            if (topD > maxH) topD = maxH;
            double botD = b.End >= 0 ? (_now - b.End) * speed : 0.0;
            if (topD <= botD) return;
            float w = _nw[ni] * node.RainWidthRatio;
            float rcx = _cx[ni];
            float yBase = _cy[ni] + _nh[ni] * 0.5f + node.RainYOffset * _ui;
            float x0 = rcx - w * 0.5f, x1 = rcx + w * 0.5f;
            float y0 = yBase + (float)botD, y1 = yBase + (float)topD;
            Color32 c0 = RainColorAt(node, botD, maxH), c1 = RainColorAt(node, topD, maxH);
            AddQuad(vh, x0, y0, x1, y1, c0, c0, c1, c1, FlatUv, FlatUv);
        }

        private static Color32 RainColorAt(CtKvNode node, double dist, float maxH)
        {
            KvColor near = node.RainColor, far = node.RainEndColor;
            float d = (float)dist, mh = Mathf.Max(1f, maxH);
            float r = near.R, g = near.G, b = near.B, a = near.A;
            if (node.RainGradientEnabled)
            {
                float gt;
                if (node.RainHeightGradient)
                {
                    float gh = Mathf.Max(1f, mh * Mathf.Clamp(node.RainGradientHeight, 0.05f, 3f));
                    gt = Mathf.Pow(Mathf.Clamp01(d / gh), Mathf.Clamp(node.RainGradientPower, 0.1f, 5f));
                }
                else gt = Mathf.Clamp01(d / mh);
                r = Mathf.Lerp(near.R, far.R, gt);
                g = Mathf.Lerp(near.G, far.G, gt);
                b = Mathf.Lerp(near.B, far.B, gt);
            }
            if (node.RainFadeMode == 1)
            {
                float fd = Mathf.Max(1f, mh * Mathf.Clamp(node.RainFadeHeight, 0.05f, 3f));
                a *= Mathf.Pow(1f - Mathf.Clamp01(d / fd), Mathf.Clamp(node.RainFadePower, 0.1f, 5f));
            }
            return new Color32((byte)(Mathf.Clamp01(r) * 255f), (byte)(Mathf.Clamp01(g) * 255f),
                (byte)(Mathf.Clamp01(b) * 255f), (byte)(Mathf.Clamp01(a) * 255f));
        }

        private static float At(int i, float a, float b, float c, float d)
        {
            return i == 0 ? a : i == 1 ? b : i == 2 ? c : d;
        }

        // 9 宫格圆角矩形：先画填充掩码（图集左半），再画边框环掩码（图集右半）
        private void AddRounded(VertexHelper vh, float x, float y, float w, float h, float radius, Color32 fill, Color32 border, float borderPx)
        {
            if (w <= 0.01f || h <= 0.01f) return;
            float rx = Mathf.Min(radius, w * 0.5f);
            float ry = Mathf.Min(radius, h * 0.5f);
            if (rx < 0.5f || ry < 0.5f)
            {
                AddQuad(vh, x, y, x + w, y + h, fill, fill, fill, fill, FlatUv, FlatUv);
                return;
            }
            float x1 = x + rx, x2 = x + w - rx;
            float y1 = y + ry, y2 = y + h - ry;
            float f1 = TexRadiusFrac, f2 = 1f - TexRadiusFrac;
            // 填充
            AddRounded9(vh, x, x1, x2, x + w, y, y1, y2, y + h, f1, f2, fill, 0f);
            if (borderPx > 0.05f && border.a > 1)
                AddRounded9(vh, x, x1, x2, x + w, y, y1, y2, y + h, f1, f2, border, 0.5f);
        }

        private void AddRounded9(VertexHelper vh, float x0, float x1, float x2, float x3,
            float y0, float y1, float y2, float y3, float f1, float f2, Color32 color, float uOffset)
        {
            for (int iy = 0; iy < 3; iy++)
            {
                float ya = At(iy, y0, y1, y2, y3);
                float yb = At(iy + 1, y0, y1, y2, y3);
                if (yb - ya <= 0.001f) continue;
                float va = At(iy, 0f, f1, f2, 1f);
                float vb = At(iy + 1, 0f, f1, f2, 1f);
                for (int ix = 0; ix < 3; ix++)
                {
                    float xa = At(ix, x0, x1, x2, x3);
                    float xb = At(ix + 1, x0, x1, x2, x3);
                    if (xb - xa <= 0.001f) continue;
                    float ua = uOffset + 0.5f * At(ix, 0f, f1, f2, 1f);
                    float ub = uOffset + 0.5f * At(ix + 1, 0f, f1, f2, 1f);
                    AddQuad(vh, xa, ya, xb, yb, color, color, color, color,
                        new Vector2(ua, va), new Vector2(ub, vb));
                }
            }
        }

        private void AddQuad(VertexHelper vh, float x0, float y0, float x1, float y1,
            Color32 bl, Color32 br, Color32 tl, Color32 tr, Vector2 uv0, Vector2 uv1)
        {
            int i = vh.currentVertCount;
            x0 += _meshOx; x1 += _meshOx; y0 += _meshOy; y1 += _meshOy;
            vh.AddVert(new Vector3(x0, y0, 0f), bl, new Vector2(uv0.x, uv0.y));
            vh.AddVert(new Vector3(x1, y0, 0f), br, new Vector2(uv1.x, uv0.y));
            vh.AddVert(new Vector3(x1, y1, 0f), tr, new Vector2(uv1.x, uv1.y));
            vh.AddVert(new Vector3(x0, y1, 0f), tl, new Vector2(uv0.x, uv1.y));
            vh.AddTriangle(i, i + 1, i + 2);
            vh.AddTriangle(i, i + 2, i + 3);
        }

        // ── 文本（IMGUI）──────────────────────────────────────────────────────────

        private void OnGUI()
        {
            var s = Main.Settings;
            if (s == null || !Main.Running || !s.ShowKv || !_layoutValid || _model == null) return;
            if (Event.current == null || Event.current.type != EventType.Repaint) return;
            if (_stylesDirty || _labelStyle == null || _labelStyle[0] == null) BuildStyles();
            if (_font == null) return;
            float scale = _profile.Scale * _ui;

            for (int i = 0; i < _nodeCount; i++)
            {
                var n = _nodes[i];
                bool pressed = n.Slot >= 0 && _model.IsHeld(n.Slot);
                KvColor tc = pressed ? n.TextPressed : n.TextNormal;
                Color col = new Color(Mathf.Clamp01(tc.R), Mathf.Clamp01(tc.G), Mathf.Clamp01(tc.B), Mathf.Clamp01(tc.A));
                _labelStyle[i].normal.textColor = col;
                _countStyle[i].normal.textColor = col;

                float w = _nw[i], h = _nh[i], cx = _cx[i], cy = _cy[i];
                float labelH = _labelPx[i] * 1.25f;
                float countH = _countPx[i] * 1.25f;
                if (n.ShowLabel && !string.IsNullOrEmpty(n.Label))
                {
                    float lcx, lcy;
                    if (!n.ShowCount)
                    {
                        lcx = cx + n.LabelOffsetX * scale;
                        lcy = cy + n.LabelOffsetY * scale;
                    }
                    else
                    {
                        lcx = cx + n.LabelOffsetX * scale;
                        float top = cy + h * 0.5f + (-5f + n.LabelOffsetY) * scale;
                        lcy = top - labelH * 0.5f;
                    }
                    GUI.Label(ToGui(lcx, lcy, w, labelH), _labelContent[i], _labelStyle[i]);
                }
                if (n.ShowCount)
                {
                    long val;
                    if (n.NodeType == 1) val = _model.Kps;
                    else if (n.NodeType == 2) val = _model.TotalHits;
                    else val = n.Slot >= 0 ? _model.SlotHits(n.Slot) : 0;
                    if (_shownCount[i] != val)
                    {
                        _shownCount[i] = val;
                        _countContent[i].text = val.ToString();
                    }
                    float ccx = cx + n.CountOffsetX * scale;
                    float bottom = cy - h * 0.5f + (5f + n.CountOffsetY) * scale;
                    float ccy = bottom + countH * 0.5f;
                    GUI.Label(ToGui(ccx, ccy, w, countH), _countContent[i], _countStyle[i]);
                }
            }
        }

        private static Rect ToGui(float cx, float cy, float w, float h)
        {
            // cx/cy: 像素坐标（左下角原点）；转 IMGUI 左上角原点
            return new Rect(cx - w * 0.5f, Screen.height - (cy + h * 0.5f), w, h);
        }

        private void BuildStyles()
        {
            _stylesDirty = false;
            if (_font == null)
                _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "Microsoft YaHei UI", "Segoe UI", "Arial" }, 24);
            if (_font == null) return;
            if (_labelStyle == null)
            {
                _labelStyle = new GUIStyle[MaxNodes];
                _countStyle = new GUIStyle[MaxNodes];
            }
            float scale = _profile.Scale * _ui;
            for (int i = 0; i < _nodeCount; i++)
            {
                var n = _nodes[i];
                var ls = _labelStyle[i];
                if (ls == null) { ls = new GUIStyle(); _labelStyle[i] = ls; }
                ls.font = _font;
                ls.alignment = TextAnchor.MiddleCenter;
                ls.fontStyle = FontStyle.Bold;
                ls.wordWrap = false;
                ls.clipping = TextClipping.Overflow;
                ls.normal.textColor = Color.white;
                ls.fontSize = Mathf.Max(8, Mathf.RoundToInt((n.LabelSize * scale * 1.22f)));
                // 长标签自动缩小
                if (_labelContent[i] == null) _labelContent[i] = new GUIContent(n.Label ?? "");
                float maxW = Mathf.Max(8f, _nw[i] - 4f * _ui);
                int fs = ls.fontSize;
                while (fs > 7 && ls.CalcSize(_labelContent[i]).x > maxW) { fs--; ls.fontSize = fs; }

                var cs = _countStyle[i];
                if (cs == null) { cs = new GUIStyle(); _countStyle[i] = cs; }
                cs.font = _font;
                cs.fontStyle = FontStyle.Bold;
                cs.wordWrap = false;
                cs.clipping = TextClipping.Overflow;
                cs.normal.textColor = Color.white;
                cs.fontSize = Mathf.Max(8, Mathf.RoundToInt(n.CountSize * scale * 1.22f));
                cs.alignment = n.CountAlignment == 0 ? TextAnchor.MiddleLeft
                    : n.CountAlignment == 2 ? TextAnchor.MiddleRight : TextAnchor.MiddleCenter;
            }
        }
    }
}
