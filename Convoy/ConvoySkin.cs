using System;
using System.Collections.Generic;
using UnityEngine;

namespace Convoy
{
    /// <summary>
    /// How big the UI is drawn for a given resolution. The layout is designed at 1920x1080.
    ///
    /// Scaling builds the skin at the target size (font sizes, padding, heights) instead of
    /// stretching the screen with GUI.matrix, which would rasterize text small and blur it.
    /// Height drives the scale so text is the same physical size on 16:9 and ultrawide screens
    /// of the same height; width takes over on narrower-than-16:9 screens so the window fits.
    /// </summary>
    public static class ScreenScale
    {
        public const float DesignWidth = 1920f;
        public const float DesignHeight = 1080f;
        public const float Min = 0.5f;
        public const float Max = 4f;

        public static float For(int width, int height)
        {
            if (width <= 0 || height <= 0) return 1f;
            var scale = Math.Min(height / DesignHeight, width / DesignWidth);
            return Math.Max(Min, Math.Min(Max, scale));
        }
    }

    /// <summary>
    /// The panel's look: palette, procedurally drawn textures and IMGUI styles, built once per
    /// screen scale. Rounded rectangles are drawn pixel by pixel with soft (coverage-sampled)
    /// edges and nine-sliced with a border of radius + 1, so corners stay intact at any size.
    ///
    /// Everything is created with HideAndDontSave because EFT unloads unused assets on scene
    /// changes; without it the skin would vanish after a raid load.
    /// </summary>
    public sealed class ConvoySkin : IDisposable
    {
        // ---------------------------------------------------------------- palette
        public Color OverlayColor = new Color(0f, 0f, 0f, 0.72f);
        public Color WindowBg, WindowOutline, CardBg, CardBorder, Divider, Hover, Selected, HoverOverlay;
        public Color TextColor, SoftText, MutedColor;
        public Color Accent, AccentText;
        public Color Green, GreenBg, Yellow, YellowBg, Red, RedBg;
        public Color ButtonBg, ButtonHover, ButtonActive, InputBg, InputBorder, ScrollThumb;

        // ---------------------------------------------------------------- shared textures
        public Texture2D OverlayTex = null!;
        public Texture2D CheckOnTex = null!;
        public Texture2D CheckOffTex = null!;
        public Texture2D CheckMarkTex = null!;
        public Texture2D WhiteTex = null!;

        // ---------------------------------------------------------------- styles
        public GUISkin GuiSkin = null!;
        public GUIStyle Window = null!, Shadow = null!, Title = null!, VersionText = null!, CloseButton = null!;
        public GUIStyle TabBar = null!, Tab = null!, TabActive = null!;
        public GUIStyle Card = null!, SectionHeader = null!, GroupHeader = null!, Label = null!, LabelWrap = null!, Muted = null!, Small = null!, Value = null!;
        public GUIStyle GreenText = null!, YellowText = null!, RedText = null!;
        public GUIStyle BadgeGreen = null!, BadgeYellow = null!, BadgeRed = null!, BadgeNeutral = null!;
        public GUIStyle Button = null!, ButtonAccent = null!, ButtonDanger = null!, Ghost = null!, Row = null!, Icon = null!;
        public GUIStyle ModalText = null!, TrackOff = null!, TrackOn = null!, Overlay = null!;

        public float Scale { get; private set; }

        /// <summary>Design pixels to real pixels.</summary>
        public float U(float v) => Mathf.Round(v * Scale);

        public static ConvoySkin Build(float scale)
        {
            return new ConvoySkin { Scale = scale }.BuildAll();
        }

        public bool NeedsRebuild(int width, int height) =>
            !Mathf.Approximately(Scale, ScreenScale.For(width, height));

        // ---------------------------------------------------------------- construction
        private readonly List<UnityEngine.Object> _owned = new List<UnityEngine.Object>();
        private Font? _font;

        private int R(float designPixels) => Mathf.Max(1, Mathf.RoundToInt(designPixels * Scale));

        private ConvoySkin BuildAll()
        {
            _font = GUI.skin.font;
            ApplyPalette();

            GuiSkin = UnityEngine.Object.Instantiate(GUI.skin);
            GuiSkin.hideFlags = HideFlags.HideAndDontSave;
            _owned.Add(GuiSkin);
            if (_font != null) GuiSkin.font = _font;

            OverlayTex = Solid(OverlayColor);
            Overlay = Style(null, OverlayTex, 0);
            WhiteTex = Solid(Color.white);
            CheckOffTex = Rounded(InputBg, 4, InputBorder);
            CheckOnTex = Rounded(Accent, 4, null);
            CheckMarkTex = Checkmark(24);

            var hoverTex = Rounded(Hover, 6, null);
            var selectedTex = Rounded(Selected, 6, null);
            var shadowSpread = R(24);

            // ---------------------------------------------------------------- window
            Window = Style(null, Rounded(WindowBg, 10, WindowOutline), 10);
            Window.padding = Pad(0);
            Shadow = new GUIStyle { border = new RectOffset(shadowSpread, shadowSpread, shadowSpread, shadowSpread) };
            Shadow.normal.background = ShadowTex(shadowSpread);

            Title = Text(17, TextColor, FontStyle.Bold);
            Title.padding = Pad(2);
            VersionText = Text(12, MutedColor);
            VersionText.padding = Pad(2);
            CloseButton = Text(18, MutedColor);
            CloseButton.alignment = TextAnchor.MiddleCenter;
            CloseButton.padding = Pad(0);
            CloseButton.border = Border(6);
            CloseButton.hover.textColor = TextColor;
            CloseButton.hover.background = hoverTex;
            Icon = Text(14, MutedColor);
            Icon.alignment = TextAnchor.MiddleCenter;
            Icon.padding = Pad(0);
            Icon.border = Border(6);
            Icon.hover.textColor = TextColor;
            Icon.hover.background = hoverTex;

            // ---------------------------------------------------------------- tabs
            TabBar = Style(null, Rounded(InputBg, 8, InputBorder), 8);
            TabBar.padding = Pad(3);
            Tab = Text(13, SoftText);
            Tab.alignment = TextAnchor.MiddleCenter;
            Tab.normal.background = null;
            Tab.hover.background = hoverTex;
            Tab.active.background = hoverTex;
            Tab.padding = Pad(4);
            TabActive = Text(13, Color.white, FontStyle.Bold);
            TabActive.alignment = TextAnchor.MiddleCenter;
            TabActive.normal.background = selectedTex;
            TabActive.hover.background = selectedTex;
            TabActive.padding = Pad(4);

            // ---------------------------------------------------------------- surfaces & text
            Card = Style(null, Rounded(CardBg, 8, CardBorder), 8);
            Card.padding = Pad(12);
            SectionHeader = Text(11, MutedColor, FontStyle.Bold);
            SectionHeader.padding = Pad(4);
            SectionHeader.hover.textColor = Color.white;
            SectionHeader.hover.background = hoverTex;
            GroupHeader = Text(14, Accent, FontStyle.Bold);
            GroupHeader.padding = Pad(6);
            GroupHeader.border = Border(6);
            GroupHeader.hover.textColor = Color.white;
            GroupHeader.hover.background = hoverTex;
            Label = Text(13, TextColor);
            LabelWrap = Text(13, TextColor);
            LabelWrap.wordWrap = true;
            Label.padding = Pad(2);
            Muted = Text(13, MutedColor);
            Muted.padding = Pad(2);
            Small = Text(11, MutedColor);
            Small.padding = Pad(2);
            Value = Text(13, SoftText);
            Value.padding = Pad(2);
            GreenText = Text(13, Green);
            GreenText.padding = Pad(2);
            YellowText = Text(13, Yellow);
            YellowText.padding = Pad(2);
            RedText = Text(13, Red);
            RedText.padding = Pad(2);
            RedText.hover.textColor = Red;
            ModalText = Text(14, SoftText);
            ModalText.alignment = TextAnchor.MiddleCenter;
            ModalText.wordWrap = true;

            BadgeGreen = Badge(GreenBg, Green);
            BadgeYellow = Badge(YellowBg, Yellow);
            BadgeRed = Badge(RedBg, Red);
            BadgeNeutral = Badge(Selected, SoftText);

            // ---------------------------------------------------------------- controls
            Button = Text(13, TextColor);
            Button.normal.background = Rounded(ButtonBg, 6, null);
            Button.border = Border(6);
            Button.hover.background = Rounded(ButtonHover, 6, null);
            Button.hover.textColor = Color.white;
            Button.active.background = Rounded(ButtonActive, 6, null);
            Button.alignment = TextAnchor.MiddleCenter;
            Button.padding = Pad(8);

            ButtonAccent = Text(13, AccentText, FontStyle.Bold);
            ButtonAccent.normal.background = Rounded(Accent, 6, null);
            ButtonAccent.border = Border(6);
            ButtonAccent.hover.background = Rounded(Color.Lerp(Accent, Color.white, 0.18f), 6, null);
            ButtonAccent.hover.textColor = AccentText;
            ButtonAccent.active.background = Rounded(Color.Lerp(Accent, Color.black, 0.1f), 6, null);
            ButtonAccent.active.textColor = AccentText;
            ButtonAccent.alignment = TextAnchor.MiddleCenter;
            ButtonAccent.padding = Pad(8);

            ButtonDanger = Text(13, Color.white, FontStyle.Bold);
            ButtonDanger.normal.background = Rounded(Red, 6, null);
            ButtonDanger.border = Border(6);
            ButtonDanger.hover.background = Rounded(Color.Lerp(Red, Color.white, 0.15f), 6, null);
            ButtonDanger.alignment = TextAnchor.MiddleCenter;
            ButtonDanger.padding = Pad(8);

            Ghost = Text(13, SoftText);
            Ghost.border = Border(6);
            Ghost.hover.background = Rounded(ButtonBg, 6, null);
            Ghost.hover.textColor = Color.white;
            Ghost.alignment = TextAnchor.MiddleCenter;
            Ghost.padding = Pad(8);

            // A whole clickable row (toggle rows, collapsible headers): quiet until hovered.
            Row = Text(13, TextColor);
            Row.border = Border(6);
            Row.hover.background = Rounded(HoverOverlay, 6, null);
            Row.padding = Pad(4);

            TrackOff = Style(null, Rounded(Selected, 4, null), 4);
            TrackOn = Style(null, Rounded(Accent, 4, null), 4);

            // Scrollbars inside scroll views pick these up once GUI.skin is swapped.
            GuiSkin.verticalScrollbar = Style(null, null, 0);
            GuiSkin.verticalScrollbarThumb = Style(null, Rounded(ScrollThumb, 3, null), 3);
            GuiSkin.verticalScrollbarThumb.margin = Pad(1);
            GuiSkin.horizontalScrollbar = Style(null, null, 0);
            GuiSkin.horizontalScrollbarThumb = Style(null, Rounded(ScrollThumb, 3, null), 3);
            GuiSkin.horizontalScrollbarThumb.margin = Pad(1);

            return this;
        }

        private GUIStyle Badge(Color bg, Color fg)
        {
            var s = Text(11, fg, FontStyle.Bold);
            s.normal.background = Rounded(bg, 8, null);
            s.border = Border(8);
            s.alignment = TextAnchor.MiddleCenter;
            s.padding = new RectOffset(R(9), R(9), R(1), R(2));
            return s;
        }

        private GUIStyle Style(GUIStyle? from, Texture2D? background, int radius)
        {
            var s = from ?? new GUIStyle { font = _font };
            s.normal.background = background;
            if (radius > 0) s.border = Border(radius);
            return s;
        }

        private GUIStyle Text(int size, Color color, FontStyle style = FontStyle.Normal)
        {
            var s = new GUIStyle
            {
                font = _font,
                fontSize = Mathf.Max(8, Mathf.RoundToInt(size * Scale)),
                fontStyle = style,
                richText = false,
                alignment = TextAnchor.MiddleLeft,
                padding = Pad(2),
                margin = Pad(0),
            };
            s.normal.textColor = color;
            s.hover.textColor = color;
            s.active.textColor = color;
            s.focused.textColor = color;
            s.onNormal.textColor = color;
            s.onHover.textColor = color;
            return s;
        }

        private RectOffset Pad(float all)
        {
            var v = (int)U(all);
            return new RectOffset(v, v, v, v);
        }

        private RectOffset Border(int radius)
        {
            var b = R(radius) + 1;
            return new RectOffset(b, b, b, b);
        }

        private void ApplyPalette()
        {
            // A dark, slightly blue-grey palette with EFT's tan as the accent.
            WindowBg = Hex(0x16181C, 0.97f);
            WindowOutline = Hex(0x2E333A);
            CardBg = Hex(0x1D2025);
            CardBorder = Hex(0x272B31);
            Divider = Hex(0x262A30);
            Hover = Hex(0x252930);
            Selected = Hex(0x2A2F37);
            HoverOverlay = new Color(1f, 1f, 1f, 0.05f);
            InputBg = Hex(0x111316);
            InputBorder = Hex(0x2C3138);
            ButtonBg = Hex(0x262A30);
            ButtonHover = Hex(0x30353C);
            ButtonActive = Hex(0x3A4048);
            TextColor = Hex(0xECE8DF);
            SoftText = Hex(0xC2C5C9);
            MutedColor = Hex(0x8E949B);
            ScrollThumb = Hex(0x3A4047);

            Accent = Hex(0xC8A160);
            AccentText = Hex(0x17140C);
            Green = Hex(0x7CC97C);
            GreenBg = Hex(0x1E2B1E);
            Yellow = Hex(0xE0C060);
            YellowBg = Hex(0x2B2718);
            Red = Hex(0xE06858);
            RedBg = Hex(0x2E1C19);
        }

        // ---------------------------------------------------------------- texture drawing
        private Texture2D NewTexture(int w, int h)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            _owned.Add(t);
            return t;
        }

        private Texture2D Solid(Color color)
        {
            var t = NewTexture(1, 1);
            t.SetPixel(0, 0, color);
            t.Apply();
            return t;
        }

        /// <summary>
        /// A rounded rectangle with soft edges, sized radius*2+4 so nine-slicing with a border
        /// of radius + 1 keeps the corners intact at any drawn size. The optional outline is
        /// drawn inside the edge by blending fill toward outline by the outside coverage.
        /// </summary>
        private Texture2D Rounded(Color fill, int radius, Color? outline)
        {
            var r = R(radius);
            var size = r * 2 + 4;
            var t = NewTexture(size, size);
            var pixels = new Color[size * size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var d = CornerDistance(x + 0.5f, y + 0.5f, size, r);
                    var coverage = Mathf.Clamp01(r - d + 0.5f);
                    var c = fill;
                    if (outline.HasValue)
                    {
                        var inner = Mathf.Clamp01(r - 1f - d + 0.5f);
                        c = Color.Lerp(fill, outline.Value, 1f - inner);
                    }
                    c.a *= coverage;
                    pixels[y * size + x] = c;
                }
            }
            t.SetPixels(pixels);
            t.Apply();
            return t;
        }

        /// <summary>A soft drop shadow fading out over <paramref name="spread"/> pixels; nine-slice it.</summary>
        private Texture2D ShadowTex(int spread)
        {
            var size = spread * 2 + 4;
            var t = NewTexture(size, size);
            var pixels = new Color[size * size];
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var d = CornerDistance(x + 0.5f, y + 0.5f, size, spread);
                    var f = Mathf.Clamp01(1f - d / spread);
                    pixels[y * size + x] = new Color(0f, 0f, 0f, 0.55f * f * f);
                }
            }
            t.SetPixels(pixels);
            t.Apply();
            return t;
        }

        /// <summary>A white check mark drawn from two soft line segments; tint it when drawing.</summary>
        private Texture2D Checkmark(int size)
        {
            size = R(size);
            var t = NewTexture(size, size);
            var pixels = new Color[size * size];
            var a = new Vector2(size * 0.22f, size * 0.52f);
            var b = new Vector2(size * 0.42f, size * 0.30f);
            var c = new Vector2(size * 0.80f, size * 0.74f);
            var thickness = size * 0.10f;
            for (var y = 0; y < size; y++)
            {
                for (var x = 0; x < size; x++)
                {
                    var p = new Vector2(x + 0.5f, y + 0.5f);
                    var d = Mathf.Min(DistanceToSegment(p, a, b), DistanceToSegment(p, b, c));
                    pixels[y * size + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(thickness - d + 0.5f));
                }
            }
            t.SetPixels(pixels);
            t.Apply();
            return t;
        }

        /// <summary>Distance from the rectangle inset by the radius: 0 inside it, the radius on the outer edge.</summary>
        private static float CornerDistance(float x, float y, int size, float radius)
        {
            var cx = Mathf.Clamp(x, radius, size - radius);
            var cy = Mathf.Clamp(y, radius, size - radius);
            var dx = x - cx;
            var dy = y - cy;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
        {
            var ab = b - a;
            var k = Mathf.Clamp01(Vector2.Dot(p - a, ab) / ab.sqrMagnitude);
            return (p - (a + ab * k)).magnitude;
        }

        private static Color Hex(int rgb, float alpha = 1f) =>
            new Color(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, alpha);

        // ---------------------------------------------------------------- shared widgets
        /// <summary>
        /// A clickable row with a checkbox and a label: the button underneath gives the hover
        /// highlight and the click, the checkbox and label are drawn on top (labels never steal
        /// clicks). Returns true on the frame the row was toggled.
        /// </summary>
        public bool ToggleRow(Rect row, bool on, string label, bool enabled = true, GUIStyle? textStyle = null, float indent = 0f)
        {
            var r = new Rect(row.x + indent, row.y, row.width - indent, row.height);
            var clicked = enabled && GUI.Button(r, "", Row);

            var box = U(18);
            var boxRect = new Rect(r.x + U(6), r.y + (r.height - box) / 2f, box, box);
            GUI.DrawTexture(boxRect, on ? CheckOnTex : CheckOffTex);
            if (on)
            {
                var mark = box * 0.7f;
                GUI.DrawTexture(new Rect(
                    boxRect.x + (box - mark) / 2f, boxRect.y + (box - mark) / 2f, mark, mark),
                    CheckMarkTex);
            }
            var text = new Rect(boxRect.xMax + U(8), r.y, r.xMax - boxRect.xMax - U(8), r.height);
            GUI.Label(text, label, enabled ? textStyle ?? Label : Muted);
            return clicked;
        }

        /// <summary>A progress bar: quiet track, accent fill.</summary>
        public void ProgressBar(Rect rect, float fraction)
        {
            fraction = Mathf.Clamp01(fraction);
            GUI.Box(rect, "", TrackOff);
            if (fraction > 0.001f)
                GUI.Box(new Rect(rect.x, rect.y, Mathf.Max(rect.height, rect.width * fraction), rect.height), "", TrackOn);
        }

        public void Dispose()
        {
            foreach (var o in _owned)
            {
                if (o != null) UnityEngine.Object.Destroy(o);
            }
            _owned.Clear();
        }
    }
}
