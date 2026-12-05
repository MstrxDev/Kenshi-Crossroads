// Kenshi: Crossroads C11 assignment 5. GPL-3.0-or-later. Compiled into the unmodified MeitouClient game project at build time.
// The main menu's artwork and typeface, drawn by Meitou's own UI painter (docs/c11-main-menu.md):
//   - the owner-approved background (the provisional reconstruction without baked-in menu or branding), the transparent wordmark and the
//     brushstroke selection, from the client's crossroads/menu folder; decoded on a worker, then handed to the painter as images;
//   - the background covers the window without stretching: cropped to the window's shape (favouring the katana and the moon), resampled once per
//     window size on a worker (area average down, bilinear up), from the native-resolution image when the window is no taller than it, else from
//     the 4K upscale;
//   - the menu typeface, Cinzel (SIL Open Font License 1.1, assets/fonts/cinzel), through Meitou's own FreeType glyph cache: a caption whose
//     FontName is "Crossroads_Serif_<pixels>" is drawn with it at that size. Without the file the standard Meitou face is used (logged).
// The flattened reference image is never loaded: it stays a design reference outside the game.
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Meitou.Data.Textures;
using Meitou.Game.Rendering.Overlays;
using Meitou.Game.Rendering.Ui;

namespace Crossroads.Play;

static partial class ReplicaClient
{
    const string BackgroundTexture = "crossroads:menu:background", LogoTexture = "crossroads:menu:logo", SelectionTexture = "crossroads:menu:selection";
    const string MenuFontPrefix = "Crossroads_Serif_";
    /// <summary>The native image's height: windows up to this tall are drawn from it, taller ones from the 4K upscale.</summary>
    const int NativeHeight = 941;
    /// <summary>Where the cover crop keeps its centre within the spare width and height (0 left/top, 1 right/bottom): a little right, a little high.</summary>
    const float CropBiasX = 0.62f, CropBiasY = 0.40f;

    static string MenuAssetFolder => Path.Combine(AppContext.BaseDirectory, "crossroads");

    sealed class MenuArtState
    {
        public RgbaImage? Native, Large, Logo, Selection;
        public readonly List<string> Missing = [];
        public bool Loaded;
        public (int W, int H) Want, BakedFor;
        public RgbaImage? Baked;
        public bool Baking, BackgroundUp, LogoUp, SelectionUp;
        public UiPainter? Painter;
        public double DecodeMs, BakeMs;
    }

    static readonly MenuArtState Art = new();
    static int artStarted;

    /// <summary>Starts reading the artwork once (worker), and keeps the background baked for this window size. Game thread, every title frame.</summary>
    static void PrepareMenuArt(Meitou.Game.PlayerInterface p)
    {
        if (Interlocked.Exchange(ref artStarted, 1) == 0) ThreadPool.QueueUserWorkItem(_ => LoadMenuArt());
        var painter = p.UiPainter;
        lock (Art)
        {
            if (!ReferenceEquals(painter, Art.Painter)) { Art.Painter = painter; Art.BackgroundUp = Art.LogoUp = Art.SelectionUp = false; }
            if (!Art.Loaded || painter is null) return;
            // The images' bytes are drawn as they are (srgb false, as Meitou's own baked menu art): the interface is composed in display colours,
            // so an sRGB upload is darkened twice (observed on the first build: darker, more saturated art than the approved reference).
            if (!Art.LogoUp && Art.Logo is { } logo) { painter.SetImage(LogoTexture, logo, srgb: false); Art.LogoUp = true; }
            if (!Art.SelectionUp && Art.Selection is { } brush) { painter.SetImage(SelectionTexture, brush, srgb: false); Art.SelectionUp = true; }
            var want = (p.Width, p.Height);
            if (want.Width < 16 || want.Height < 16) return;
            if (Art.BakedFor == want && Art.Baked is { } baked && !Art.BackgroundUp)
            {
                painter.SetImage(BackgroundTexture, baked, srgb: false);
                Art.BackgroundUp = true;
                Log(new { k = "menu-art", background = Art.BakedFor.H <= NativeHeight ? "native" : "4k", width = want.Width, height = want.Height, decodeMs = Math.Round(Art.DecodeMs),
                    bakeMs = Math.Round(Art.BakeMs), missing = Art.Missing });
            }
            if (Art.BakedFor != want && !Art.Baking && (Art.Native ?? Art.Large) is not null)
            {
                Art.Baking = true; Art.Want = want;
                ThreadPool.QueueUserWorkItem(_ => BakeBackground(want));
            }
        }
    }

    /// <summary>Whether each piece is on the painter this frame.</summary>
    static (bool Background, bool Logo, bool Selection) MenuArtReady(Meitou.Game.PlayerInterface p)
    {
        lock (Art) return (Art.BackgroundUp && Art.BakedFor == (p.Width, p.Height), Art.LogoUp, Art.SelectionUp);
    }

    /// <summary>Frees the background on the GPU while the game is not on the main menu (the baked image is kept to put it back).</summary>
    static void ReleaseMenuArt(Meitou.Game.PlayerInterface p)
    {
        lock (Art)
        {
            if (!Art.BackgroundUp || p.UiPainter is not { } painter) return;
            if (painter.HasTexture(BackgroundTexture)) painter.Forget(BackgroundTexture);
            Art.BackgroundUp = false;
        }
    }

    static void LoadMenuArt()
    {
        var watch = Stopwatch.StartNew();
        RgbaImage? Read(string file)
        {
            string path = Path.Combine(MenuAssetFolder, "menu", file);
            try { return TextureLoader.LoadImage(File.ReadAllBytes(path)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
            {
                lock (Art) Art.Missing.Add(file);
                Log(new { k = "menu-art-missing", file, error = e.Message });
                return null;
            }
        }
        var native = Read("crossroads-background-native.png"); var large = Read("crossroads-background.png");
        var logo = Read("crossroads-logo.png"); var selection = Read("crossroads-selection.png");
        lock (Art) { Art.Native = native; Art.Large = large; Art.Logo = logo; Art.Selection = selection; Art.Loaded = true; Art.DecodeMs = watch.Elapsed.TotalMilliseconds; }
    }

    static void BakeBackground((int W, int H) want)
    {
        var watch = Stopwatch.StartNew();
        RgbaImage? source;
        lock (Art) source = want.H <= NativeHeight ? Art.Native ?? Art.Large : Art.Large ?? Art.Native;
        RgbaImage? baked = null;
        try { if (source is not null) baked = Cover(source, want.W, want.H); }
        catch (Exception e) when (e is not OutOfMemoryException) { Log(new { k = "menu-art-bake-failed", error = e.Message }); }
        lock (Art)
        {
            Art.Baking = false;
            if (baked is null) return;
            Art.Baked = baked; Art.BakedFor = want; Art.BackgroundUp = false; Art.BakeMs = watch.Elapsed.TotalMilliseconds;
        }
    }

    /// <summary>
    /// The source cropped to the target's shape (never stretched) and resampled to exactly its size: an area average when shrinking, bilinear when
    /// growing. The crop keeps its centre at <see cref="CropBiasX"/>, <see cref="CropBiasY"/> of the spare room (the katana and the moon stay in).
    /// </summary>
    internal static RgbaImage Cover(RgbaImage source, int width, int height)
    {
        double sourceAspect = (double)source.Width / source.Height, aspect = (double)width / height;
        double cw = source.Width, ch = source.Height;
        if (aspect > sourceAspect) ch = source.Width / aspect; else cw = source.Height * aspect;
        double cx = (source.Width - cw) * CropBiasX, cy = (source.Height - ch) * CropBiasY;
        var result = new RgbaImage(width, height);
        byte[] src = source.Pixels, dst = result.Pixels;
        double sx = cw / width, sy = ch / height;
        if (sx >= 1 && sy >= 1)
        {
            // Area average: every source pixel the target pixel covers, weighted by how much of it.
            Parallel.For(0, height, y =>
            {
                double y0 = cy + y * sy, y1 = y0 + sy;
                Span<double> acc = stackalloc double[4];
                for (int x = 0; x < width; x++)
                {
                    double x0 = cx + x * sx, x1 = x0 + sx, total = 0;
                    acc.Clear();
                    for (int yy = (int)y0; yy < Math.Min(source.Height, (int)Math.Ceiling(y1)); yy++)
                    {
                        double wy = Math.Min(y1, yy + 1) - Math.Max(y0, yy);
                        if (wy <= 0) continue;
                        int row = yy * source.Width;
                        for (int xx = (int)x0; xx < Math.Min(source.Width, (int)Math.Ceiling(x1)); xx++)
                        {
                            double w = (Math.Min(x1, xx + 1) - Math.Max(x0, xx)) * wy;
                            if (w <= 0) continue;
                            int i = (row + xx) * 4;
                            acc[0] += src[i] * w; acc[1] += src[i + 1] * w; acc[2] += src[i + 2] * w; acc[3] += src[i + 3] * w;
                            total += w;
                        }
                    }
                    int o = (y * width + x) * 4;
                    for (int c = 0; c < 4; c++) dst[o + c] = (byte)Math.Clamp(Math.Round(acc[c] / total), 0, 255);
                }
            });
        }
        else
        {
            Parallel.For(0, height, y =>
            {
                double fy = Math.Clamp(cy + (y + 0.5) * sy - 0.5, 0, source.Height - 1);
                int y0 = (int)fy, y1 = Math.Min(y0 + 1, source.Height - 1); double ty = fy - y0;
                for (int x = 0; x < width; x++)
                {
                    double fx = Math.Clamp(cx + (x + 0.5) * sx - 0.5, 0, source.Width - 1);
                    int x0 = (int)fx, x1 = Math.Min(x0 + 1, source.Width - 1); double tx = fx - x0;
                    int a = (y0 * source.Width + x0) * 4, b = (y0 * source.Width + x1) * 4, c = (y1 * source.Width + x0) * 4, d = (y1 * source.Width + x1) * 4, o = (y * width + x) * 4;
                    for (int k = 0; k < 4; k++)
                        dst[o + k] = (byte)Math.Clamp(Math.Round((src[a + k] * (1 - tx) + src[b + k] * tx) * (1 - ty) + (src[c + k] * (1 - tx) + src[d + k] * tx) * ty), 0, 255);
                }
            });
        }
        return result;
    }

    #region Typeface

    static readonly ConditionalWeakTable<UiPainter, Dictionary<int, DebugOverlay>> MenuFonts = [];
    static readonly AccessTools.FieldRef<UiPainter, DebugOverlay> PainterOverlay = AccessTools.FieldRefAccess<UiPainter, DebugOverlay>("_overlay");
    static string? menuFontFile;
    static bool menuFontMissingLogged;

    static void PatchMenuFont(Harmony harmony)
    {
        var caption = AccessTools.Method(typeof(UiPainter), "CaptionFont") ?? throw new InvalidOperationException("UiPainter.CaptionFont not found at this pin");
        harmony.Patch(caption, postfix: new HarmonyMethod(typeof(ReplicaClient), nameof(AfterCaptionFont)));
        menuFontFile = Path.Combine(MenuAssetFolder, "fonts", "Cinzel-VariableFont_wght.ttf");
    }

    /// <summary>A caption whose font name is <c>Crossroads_Serif_&lt;pixels&gt;</c> is drawn in the menu typeface at that size.</summary>
    static void AfterCaptionFont(UiPainter __instance, string fontName, ref DebugOverlay __result)
    {
        if (!fontName.StartsWith(MenuFontPrefix, StringComparison.Ordinal) || !int.TryParse(fontName.AsSpan(MenuFontPrefix.Length), out int pixels)) return;
        if (MenuFont(__instance, pixels) is { } font) __result = font;
    }

    /// <summary>The menu typeface at a pixel size, made once per painter and size (render thread); null without the font file.</summary>
    static DebugOverlay? MenuFont(UiPainter painter, int pixels)
    {
        pixels = Math.Clamp(pixels, 8, 160);
        var sizes = MenuFonts.GetValue(painter, _ => []);
        lock (sizes)
        {
            if (sizes.TryGetValue(pixels, out var made)) return made;
            if (menuFontFile is null || !File.Exists(menuFontFile))
            {
                if (!menuFontMissingLogged) { menuFontMissingLogged = true; Log(new { k = "menu-font-missing", file = menuFontFile }); }
                return null;
            }
            try
            {
                var gpu = PainterOverlay(painter).Gpu;
                var font = DebugOverlay.FromUiFont(gpu, new UiFont(gpu, new UiFontOptions(menuFontFile, pixels * 64L, 72, false, false, null)));
                sizes[pixels] = font;
                if (sizes.Count == 1) Log(new { k = "menu-font", file = Path.GetFileName(menuFontFile), pixels });
                return font;
            }
            catch (Exception e) when (e is DllNotFoundException or FileLoadException or BadImageFormatException or EntryPointNotFoundException or InvalidOperationException
                or InvalidDataException or IOException)
            {
                if (!menuFontMissingLogged) { menuFontMissingLogged = true; Log(new { k = "menu-font-failed", error = e.Message }); }
                menuFontFile = null;
                return null;
            }
        }
    }

    /// <summary>The width of <paramref name="text"/> in the menu typeface at <paramref name="pixels"/> (the standard face's without the file).</summary>
    static float MeasureMenu(Meitou.Game.PlayerInterface p, string text, int pixels)
    {
        if (p.UiPainter is not { } painter) return text.Length * pixels * 0.6f;
        if (MenuFont(painter, pixels) is { } font) return font.MeasureText(text, 1);
        return MeasureMenuStandard(p, text, pixels);
    }

    #endregion
}
