using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CapturaRapida;

/// <summary>
/// Panel de métricas arriba a la izquierda: siempre encima, sin foco y los clics lo atraviesan.
/// </summary>
internal sealed class MetricsOverlayForm : Form
{
    private const int UpdateIntervalMs = 1000;
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExTopmost = 0x00000008;

    private static readonly Color LabelColor = Color.FromArgb(196, 210, 224);
    private static readonly Color FpsLabelColor = Color.FromArgb(125, 211, 252);
    private static readonly Color ValueColor = Color.FromArgb(255, 255, 255);
    private static readonly Color UnitColor = Color.FromArgb(196, 208, 222);
    private static readonly Color MutedColor = Color.FromArgb(172, 184, 198);
    private static readonly Color TempWarmColor = Color.FromArgb(252, 211, 77);
    private static readonly Color TempHotColor = Color.FromArgb(248, 113, 113);

    private readonly MetricsSampler _sampler = new();
    private readonly PresentMonReader _presentMon = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = UpdateIntervalMs };
    private readonly int _ownPid = Environment.ProcessId;
    private List<MetricRow>? _lastRows;
    private int _lastDpi;

    // Recursos GDI+ cacheados por DPI para costo mínimo en cada tick (500 ms).
    private int _cachedDpi;
    private Font? _labelFont;
    private Font? _valueFont;
    private Font? _unitFont;
    private float _digitAdvance;
    private readonly float[] _digitWidths = new float[10];
    private SolidBrush? _labelBrush;
    private SolidBrush? _fpsLabelBrush;
    private SolidBrush? _valueBrush;
    private SolidBrush? _unitBrush;
    private SolidBrush? _mutedBrush;
    private SolidBrush? _tempWarmBrush;
    private SolidBrush? _tempHotBrush;
    private StringFormat? _textFormat;
    private Bitmap? _fgBitmap;
    private byte[] _fgBytes = Array.Empty<byte>();
    private byte[] _alphaBytes = Array.Empty<byte>();
    private byte[] _outBytes = Array.Empty<byte>();
    private (int Dx, int Dy, float Weight)[] _outlineKernel = Array.Empty<(int, int, float)>();
    private int _shadowOffsetY = 1;

    public MetricsOverlayForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopMost = true;
        _timer.Tick += (_, _) =>
        {
            EnsureAboveForeground();
            RefreshOverlay();
        };
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExTopmost;
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _presentMon.Start();
        RefreshOverlay();
        KeepOnTop();
        // Juegos como Witcher 3 marcan su ventana como TOPMOST: al volver al juego queda encima
        // del panel. Se re-afirma al cambiar la ventana en primer plano (y en cada tick por si acaso),
        // solo si esa ventana quedó por encima.
        _foregroundProc = (_, _, _, _, _, _, _) => EnsureAboveForeground();
        _foregroundHook = SetWinEventHook(EventSystemForeground, EventSystemForeground, IntPtr.Zero,
            _foregroundProc, 0, 0, WinEventOutOfContext);
        _timer.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        _timer.Stop();
        _presentMon.Stop();
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        const int WmMouseActivate = 0x0021;
        const int MaNoActivate = 3;
        if (m.Msg == WmMouseActivate)
        {
            m.Result = (IntPtr)MaNoActivate;
            return;
        }
        base.WndProc(ref m);
    }

    private readonly record struct MetricRow(
        string Label,
        string Primary,
        string PrimaryUnit,
        bool PrimaryMuted,
        string? Secondary = null,
        string? SecondaryUnit = null,
        double? TempC = null,
        bool AccentLabel = false,
        bool CompactPrimary = false);

    private void RefreshOverlay()
    {
        MetricsSnapshot s = _sampler.Sample();

        int fgPid = GetForegroundPid();
        (double? fps, double? input) = fgPid != 0 && fgPid != _ownPid ? _presentMon.GetStats(fgPid) : (null, null);

        // Si PresentMon se cayó (p. ej. sin permisos), reintentar cada tanto.
        _presentMon.RestartIfDue();

        bool fpsStatusMessage = !_presentMon.IsAvailable || (_presentMon.LastError != null && !_presentMon.IsRunning);
        string fpsText = !_presentMon.IsAvailable ? "sin PresentMon"
            : _presentMon.LastError != null && !_presentMon.IsRunning ? "sin permiso"
            : Fmt(fps, "0");

        var rows = new List<MetricRow>(5)
        {
            // El delay de input va a la derecha de los FPS, sin título; si no hay dato, no se muestra.
            new("FPS", fpsText, "", fpsStatusMessage || fps is null,
                Secondary: !fpsStatusMessage && input is not null ? Fmt(input, "0") : null,
                SecondaryUnit: " ms", AccentLabel: true, CompactPrimary: fpsStatusMessage),
            new("CPU", Fmt(s.CpuUsage, "0"), s.CpuUsage is not null ? "%" : "", s.CpuUsage is null,
                Fmt(s.CpuTemp, "0"), s.CpuTemp is not null ? "°C" : "", s.CpuTemp),
            new("GPU", Fmt(s.GpuUsage, "0"), s.GpuUsage is not null ? "%" : "", s.GpuUsage is null,
                Fmt(s.GpuTemp, "0"), s.GpuTemp is not null ? "°C" : "", s.GpuTemp),
            MakeMemoryRow("VRAM", s.VramUsedGb, s.VramTotalGb),
            MakeMemoryRow("RAM", s.RamUsedGb, s.RamTotalGb)
        };

        // Si nada cambió, no redibujar ni subir un bitmap nuevo a DWM.
        if (_lastRows != null && _lastDpi == DeviceDpi && rows.SequenceEqual(_lastRows))
        {
            return;
        }
        _lastRows = rows;
        _lastDpi = DeviceDpi;
        Render(rows);
    }

    private static MetricRow MakeMemoryRow(string label, double? used, double? total)
    {
        if (used is double u && total is double t)
        {
            return new MetricRow(
                label,
                u.ToString("0.0", CultureInfo.InvariantCulture),
                $"/{t.ToString("0", CultureInfo.InvariantCulture)} GB",
                PrimaryMuted: false);
        }
        return new MetricRow(label, "--", "", PrimaryMuted: true);
    }

    private void EnsureResources(int dpi)
    {
        if (_cachedDpi == dpi && _labelFont != null)
        {
            return;
        }

        DisposeCachedDrawResources();
        _cachedDpi = dpi;
        float scale = dpi / 96f;

        _labelFont = CreateFont(10f * scale, FontStyle.Regular, "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI");
        _valueFont = CreateFont(12.5f * scale, FontStyle.Regular, "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI");
        _unitFont = CreateFont(10.5f * scale, FontStyle.Regular, "Segoe UI Variable Text Semibold", "Segoe UI Semibold", "Segoe UI");

        _labelBrush = new SolidBrush(LabelColor);
        _fpsLabelBrush = new SolidBrush(FpsLabelColor);
        _valueBrush = new SolidBrush(ValueColor);
        _unitBrush = new SolidBrush(UnitColor);
        _mutedBrush = new SolidBrush(MutedColor);
        _tempWarmBrush = new SolidBrush(TempWarmColor);
        _tempHotBrush = new SolidBrush(TempHotColor);

        _textFormat = new StringFormat(StringFormat.GenericTypographic)
        {
            FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces
        };

        using (var tmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb))
        using (Graphics g = Graphics.FromImage(tmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TextContrast = 0;
            float maxW = 0f;
            for (int d = 0; d <= 9; d++)
            {
                float w = g.MeasureString(d.ToString(CultureInfo.InvariantCulture), _valueFont, PointF.Empty, _textFormat).Width;
                _digitWidths[d] = w;
                if (w > maxW)
                {
                    maxW = w;
                }
            }
            _digitAdvance = maxW;
        }

        BuildOutlineKernel(scale);
    }

    private void BuildOutlineKernel(float scale)
    {
        float innerR = Math.Max(0.8f, 0.85f * scale);
        float outerR = Math.Max(1.45f, 1.55f * scale);
        int radius = (int)Math.Ceiling(outerR);
        var kernel = new List<(int Dx, int Dy, float Weight)>();

        for (int dy = -radius; dy <= radius; dy++)
        {
            for (int dx = -radius; dx <= radius; dx++)
            {
                float d = MathF.Sqrt(dx * dx + dy * dy);
                if (d > outerR)
                {
                    continue;
                }
                float w;
                if (d <= innerR)
                {
                    w = 1f;
                }
                else
                {
                    float t = Math.Clamp((outerR - d) / (outerR - innerR), 0f, 1f);
                    w = t * t * (3f - 2f * t);
                }
                if (w > 0.04f)
                {
                    kernel.Add((dx, dy, w));
                }
            }
        }

        _outlineKernel = kernel.ToArray();
        _shadowOffsetY = Math.Max(1, (int)MathF.Round(1.0f * scale));
    }

    private static Font CreateFont(float sizePx, FontStyle style, params string[] candidates)
    {
        foreach (string name in candidates)
        {
            var font = new Font(name, sizePx, style, GraphicsUnit.Pixel);
            if (font.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return font;
            }
            font.Dispose();
        }
        return new Font(FontFamily.GenericSansSerif, sizePx, style, GraphicsUnit.Pixel);
    }

    private static float GetAscentPx(Font font)
    {
        int em = font.FontFamily.GetEmHeight(font.Style);
        int ascent = font.FontFamily.GetCellAscent(font.Style);
        return em > 0 ? font.Size * ascent / em : font.Size * 0.8f;
    }

    private float MeasureTabular(Graphics g, string text, Font font, StringFormat sf)
    {
        float x = 0f;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is >= '0' and <= '9')
            {
                x += _digitAdvance;
            }
            else
            {
                x += g.MeasureString(c.ToString(), font, PointF.Empty, sf).Width;
            }
        }
        return x;
    }

    private float DrawTabular(Graphics g, string text, Font font, Brush brush, float startX, float topY, StringFormat sf)
    {
        float x = startX;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            string s = c.ToString();
            if (c is >= '0' and <= '9')
            {
                float w = _digitWidths[c - '0'];
                float align = c == '1' ? 0.65f : 0.5f;
                float drawX = MathF.Round(x + (_digitAdvance - w) * align);
                g.DrawString(s, font, brush, new PointF(drawX, topY), sf);
                x += _digitAdvance;
            }
            else
            {
                g.DrawString(s, font, brush, new PointF(MathF.Round(x), topY), sf);
                x += g.MeasureString(s, font, PointF.Empty, sf).Width;
            }
        }
        return x - startX;
    }

    private float MeasureUnit(Graphics g, string unit, Font unitFont, StringFormat sf, float scale)
    {
        int spaceIdx = unit.IndexOf(' ');
        if (spaceIdx < 0)
        {
            return g.MeasureString(unit, unitFont, PointF.Empty, sf).Width;
        }
        float leftW = spaceIdx > 0 ? g.MeasureString(unit[..spaceIdx], unitFont, PointF.Empty, sf).Width : 0f;
        float rightW = g.MeasureString(unit[(spaceIdx + 1)..], unitFont, PointF.Empty, sf).Width;
        return leftW + 2.5f * scale + rightW;
    }

    private void DrawUnit(Graphics g, string unit, Font unitFont, Brush brush, float x, float topY, StringFormat sf, float scale)
    {
        int spaceIdx = unit.IndexOf(' ');
        if (spaceIdx < 0)
        {
            g.DrawString(unit, unitFont, brush, new PointF(MathF.Round(x), topY), sf);
            return;
        }
        float curX = x;
        if (spaceIdx > 0)
        {
            string leftPart = unit[..spaceIdx];
            g.DrawString(leftPart, unitFont, brush, new PointF(MathF.Round(curX), topY), sf);
            curX += g.MeasureString(leftPart, unitFont, PointF.Empty, sf).Width;
        }
        curX += 2.5f * scale;
        g.DrawString(unit[(spaceIdx + 1)..], unitFont, brush, new PointF(MathF.Round(curX), topY), sf);
    }

    private void Render(List<MetricRow> rows)
    {
        int dpi = DeviceDpi;
        EnsureResources(dpi);
        float scale = dpi / 96f;

        int pad = Math.Max(3, (int)MathF.Ceiling(3f * scale));
        int rowH = (int)MathF.Round(16f * scale);
        int labelColW = (int)MathF.Round(31f * scale);
        int labelGap = (int)MathF.Round(6f * scale);
        int usageColW = (int)MathF.Round(34f * scale);
        int valueX = pad + labelColW + labelGap;
        int tempX = valueX + usageColW;

        // Ancho mínimo compacto; se expande solo si hace falta (p. ej. "sin PresentMon").
        int minWidth = valueX + (int)MathF.Round(68f * scale) + pad;
        int width = minWidth;
        int height = pad * 2 + rowH * rows.Count + _shadowOffsetY;

        Font labelFont = _labelFont!;
        Font valueFont = _valueFont!;
        Font unitFont = _unitFont!;
        StringFormat sf = _textFormat!;

        EnsureSurface(Math.Max(width, _fgBitmap?.Width ?? 0), height);
        using (Graphics measureG = Graphics.FromImage(_fgBitmap!))
        {
            measureG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            measureG.TextContrast = 0;

            float maxRight = minWidth - pad;
            foreach (MetricRow row in rows)
            {
                float pw = row.CompactPrimary
                    ? measureG.MeasureString(row.Primary, unitFont, PointF.Empty, sf).Width
                    : MeasureTabular(measureG, row.Primary, valueFont, sf);
                float unitGap = row.PrimaryUnit.StartsWith('/') ? 1f * scale : 0.5f * scale;
                float uw = row.PrimaryUnit.Length > 0
                    ? unitGap + MeasureUnit(measureG, row.PrimaryUnit, unitFont, sf, scale)
                    : 0f;
                float rowRight = valueX + pw + uw;

                if (row.Secondary != null)
                {
                    float sw = MeasureTabular(measureG, row.Secondary, valueFont, sf);
                    float suw = !string.IsNullOrEmpty(row.SecondaryUnit)
                        ? 0.5f * scale + MeasureUnit(measureG, row.SecondaryUnit, unitFont, sf, scale)
                        : 0f;
                    rowRight = MathF.Max(rowRight, tempX + sw + suw);
                }

                if (rowRight > maxRight)
                {
                    maxRight = rowRight;
                }
            }
            width = (int)MathF.Ceiling(maxRight) + pad + 1;
        }

        EnsureSurface(width, height);

        float labelAscent = GetAscentPx(labelFont);
        float valueAscent = GetAscentPx(valueFont);
        float unitAscent = GetAscentPx(unitFont);
        float baselineOffset = (rowH + valueAscent) * 0.5f - 1f * scale;

        using (Graphics g = Graphics.FromImage(_fgBitmap!))
        {
            g.Clear(Color.Transparent);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.TextContrast = 0;

            for (int i = 0; i < rows.Count; i++)
            {
                MetricRow row = rows[i];
                float baselineY = MathF.Round(pad + i * rowH + baselineOffset);

                Brush lblBrush = row.AccentLabel ? _fpsLabelBrush! : _labelBrush!;
                g.DrawString(row.Label, labelFont, lblBrush, new PointF(pad, MathF.Round(baselineY - labelAscent)), sf);

                Brush primaryBrush = row.PrimaryMuted ? _mutedBrush! : _valueBrush!;
                float pw;
                if (row.CompactPrimary)
                {
                    g.DrawString(row.Primary, unitFont, primaryBrush, new PointF(valueX, MathF.Round(baselineY - unitAscent)), sf);
                    pw = g.MeasureString(row.Primary, unitFont, PointF.Empty, sf).Width;
                }
                else
                {
                    pw = DrawTabular(g, row.Primary, valueFont, primaryBrush, valueX, MathF.Round(baselineY - valueAscent), sf);
                }

                if (row.PrimaryUnit.Length > 0)
                {
                    float unitGap = row.PrimaryUnit.StartsWith('/') ? 1f * scale : 0.5f * scale;
                    DrawUnit(g, row.PrimaryUnit, unitFont, _unitBrush!, valueX + pw + unitGap, MathF.Round(baselineY - unitAscent), sf, scale);
                }

                if (row.Secondary != null)
                {
                    Brush secBrush = row.TempC is null && row.Secondary != "--"
                        ? _valueBrush!
                        : GetTempBrush(row.TempC, row.Secondary == "--");
                    float sw = DrawTabular(g, row.Secondary, valueFont, secBrush, tempX, MathF.Round(baselineY - valueAscent), sf);

                    if (!string.IsNullOrEmpty(row.SecondaryUnit))
                    {
                        Brush secUnitBrush = row.TempC >= 70.0 ? secBrush : _unitBrush!;
                        DrawUnit(g, row.SecondaryUnit, unitFont, secUnitBrush, tempX + sw + 0.5f * scale, MathF.Round(baselineY - unitAscent), sf, scale);
                    }
                }
            }
        }

        ComposeOutlinedPbgra(width, height);

        Rectangle screen = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        var pos = new Point(screen.Left + (int)MathF.Round(10 * scale), screen.Top + (int)MathF.Round(8 * scale));
        UpdateLayered(_outBytes, width, height, pos);
    }

    private Brush GetTempBrush(double? tempC, bool muted)
    {
        if (muted || tempC is null)
        {
            return _mutedBrush!;
        }
        if (tempC >= 83.0)
        {
            return _tempHotBrush!;
        }
        if (tempC >= 70.0)
        {
            return _tempWarmBrush!;
        }
        return _valueBrush!;
    }

    private void EnsureSurface(int width, int height)
    {
        if (_fgBitmap != null && _fgBitmap.Width == width && _fgBitmap.Height == height)
        {
            return;
        }
        _fgBitmap?.Dispose();
        _fgBitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        int pixelCount = width * height;
        _fgBytes = new byte[pixelCount * 4];
        _alphaBytes = new byte[pixelCount];
        _outBytes = new byte[pixelCount * 4];
    }

    private void ComposeOutlinedPbgra(int width, int height)
    {
        var rect = new Rectangle(0, 0, width, height);
        BitmapData data = _fgBitmap!.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int stride = data.Stride;
            int rowBytes = width * 4;
            if (stride == rowBytes)
            {
                Marshal.Copy(data.Scan0, _fgBytes, 0, rowBytes * height);
            }
            else
            {
                for (int y = 0; y < height; y++)
                {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * stride), _fgBytes, y * rowBytes, rowBytes);
                }
            }
        }
        finally
        {
            _fgBitmap.UnlockBits(data);
        }

        int total = width * height;
        for (int i = 0; i < total; i++)
        {
            _alphaBytes[i] = _fgBytes[i * 4 + 3];
        }

        const float outlineStrength = 0.84f;
        const float shadowStrength = 0.45f;
        const float backR = 6f;
        const float backG = 8f;
        const float backB = 12f;

        var kernel = _outlineKernel;
        int shDy = _shadowOffsetY;

        for (int y = 0; y < height; y++)
        {
            int rowIdx = y * width;
            for (int x = 0; x < width; x++)
            {
                int idx = rowIdx + x;
                int p = idx * 4;

                float maxOutline = 0f;
                for (int k = 0; k < kernel.Length; k++)
                {
                    int nx = x + kernel[k].Dx;
                    int ny = y + kernel[k].Dy;
                    if ((uint)nx < (uint)width && (uint)ny < (uint)height)
                    {
                        float a = _alphaBytes[ny * width + nx] * kernel[k].Weight;
                        if (a > maxOutline)
                        {
                            maxOutline = a;
                        }
                    }
                }

                // Sombra suave desplazada hacia abajo para profundidad y lectura sobre fondos claros.
                int sy = y - shDy;
                float shadowSum = 0f;
                if ((uint)sy < (uint)height)
                {
                    int sRow = sy * width;
                    shadowSum += _alphaBytes[sRow + x] * 4f;
                    if (x > 0) shadowSum += _alphaBytes[sRow + x - 1] * 2f;
                    if (x + 1 < width) shadowSum += _alphaBytes[sRow + x + 1] * 2f;
                    if (sy > 0)
                    {
                        int sPrev = (sy - 1) * width;
                        shadowSum += _alphaBytes[sPrev + x] * 2f;
                        if (x > 0) shadowSum += _alphaBytes[sPrev + x - 1];
                        if (x + 1 < width) shadowSum += _alphaBytes[sPrev + x + 1];
                    }
                    if (sy + 1 < height)
                    {
                        int sNext = (sy + 1) * width;
                        shadowSum += _alphaBytes[sNext + x] * 2f;
                        if (x > 0) shadowSum += _alphaBytes[sNext + x - 1];
                        if (x + 1 < width) shadowSum += _alphaBytes[sNext + x + 1];
                    }
                }

                float fgA = _alphaBytes[idx] / 255f;
                float oA = (maxOutline / 255f) * outlineStrength;
                float sA = (shadowSum / (16f * 255f)) * shadowStrength;
                float backA = oA + sA * (1f - oA);

                if (fgA <= 0f && backA <= 0.002f)
                {
                    _outBytes[p] = 0;
                    _outBytes[p + 1] = 0;
                    _outBytes[p + 2] = 0;
                    _outBytes[p + 3] = 0;
                    continue;
                }

                float invFgA = 1f - fgA;
                float outA = fgA + backA * invFgA;
                float backFactor = backA * invFgA;

                float outB = _fgBytes[p] + backB * backFactor;
                float outG = _fgBytes[p + 1] + backG * backFactor;
                float outR = _fgBytes[p + 2] + backR * backFactor;

                _outBytes[p] = (byte)Math.Clamp((int)MathF.Round(outB), 0, 255);
                _outBytes[p + 1] = (byte)Math.Clamp((int)MathF.Round(outG), 0, 255);
                _outBytes[p + 2] = (byte)Math.Clamp((int)MathF.Round(outR), 0, 255);
                _outBytes[p + 3] = (byte)Math.Clamp((int)MathF.Round(outA * 255f), 0, 255);
            }
        }
    }

    private void UpdateLayered(byte[] pbgra, int width, int height, Point pos)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);

        var bmi = new BITMAPINFO
        {
            biSize = Marshal.SizeOf<BITMAPINFO>(),
            biWidth = width,
            biHeight = -height, // Top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0 // BI_RGB
        };

        IntPtr hBitmap = CreateDIBSection(screenDc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
            return;
        }

        Marshal.Copy(pbgra, 0, bits, width * height * 4);
        IntPtr oldBitmap = SelectObject(memDc, hBitmap);
        try
        {
            var size = new SIZE { cx = width, cy = height };
            var src = new POINT { x = 0, y = 0 };
            var dst = new POINT { x = pos.X, y = pos.Y };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            SelectObject(memDc, oldBitmap);
            DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void KeepOnTop()
    {
        const uint SwpNoMove = 0x0002, SwpNoSize = 0x0001, SwpNoActivate = 0x0010;
        NativeMethods.SetWindowPos(Handle, NativeMethods.HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    /// <summary>
    /// Si la ventana en primer plano quedó por encima del panel, lo vuelve a subir.
    /// No hace nada si el primer plano es de esta app (p. ej. el selector de capturas).
    /// </summary>
    private void EnsureAboveForeground()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Handle)
        {
            return;
        }
        GetWindowThreadProcessId(fg, out uint fgPid);
        if (fgPid == (uint)_ownPid)
        {
            return;
        }

        const uint GwHwndPrev = 3;
        IntPtr h = Handle;
        for (int i = 0; i < 4096; i++)
        {
            h = GetWindow(h, GwHwndPrev);
            if (h == IntPtr.Zero)
            {
                return; // el primer plano está por debajo: nada que hacer
            }
            if (h == fg)
            {
                KeepOnTop();
                return;
            }
        }
    }

    private static int GetForegroundPid()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return 0;
        }
        GetWindowThreadProcessId(hwnd, out uint pid);
        return (int)pid;
    }

    private static string Fmt(double? v, string format) =>
        v is double d ? d.ToString(format, CultureInfo.InvariantCulture) : "--";

    private void DisposeCachedDrawResources()
    {
        _labelFont?.Dispose();
        _valueFont?.Dispose();
        _unitFont?.Dispose();
        _labelBrush?.Dispose();
        _fpsLabelBrush?.Dispose();
        _valueBrush?.Dispose();
        _unitBrush?.Dispose();
        _mutedBrush?.Dispose();
        _tempWarmBrush?.Dispose();
        _tempHotBrush?.Dispose();
        _textFormat?.Dispose();
        _fgBitmap?.Dispose();

        _labelFont = null;
        _valueFont = null;
        _unitFont = null;
        _labelBrush = null;
        _fpsLabelBrush = null;
        _valueBrush = null;
        _unitBrush = null;
        _mutedBrush = null;
        _tempWarmBrush = null;
        _tempHotBrush = null;
        _textFormat = null;
        _fgBitmap = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _presentMon.Dispose();
            _sampler.Dispose();
            DisposeCachedDrawResources();
        }
        base.Dispose(disposing);
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
    private WinEventProc? _foregroundProc; // referencia viva para el GC
    private IntPtr _foregroundHook;

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmod, WinEventProc proc,
        uint idProcess, uint idThread, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hDc);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hDc, IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage,
        out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
}
