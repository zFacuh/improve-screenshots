using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;

namespace CapturaRapida;

internal enum AnnotationTool
{
    Adjust,
    Pen,
    Highlighter,
    Arrow,
    Rectangle
}

internal enum DragMode
{
    None,
    CreatingSelection,
    MovingSelection,
    ResizingTopLeft,
    ResizingTop,
    ResizingTopRight,
    ResizingRight,
    ResizingBottomRight,
    ResizingBottom,
    ResizingBottomLeft,
    ResizingLeft,
    DrawingAnnotation
}

internal sealed class AnnotationItem
{
    public AnnotationTool Tool { get; init; }
    public Color Color { get; init; }
    public float StrokeWidth { get; init; }
    public List<Point> Points { get; } = new();
    public Point Start { get; set; }
    public Point End { get; set; }
}

internal sealed class OverlayForm : Form
{
    private const int HandleVisualSize = 8;
    private const int HandleHitSize = 14;
    private const int ToolbarHeight = 38;
    private const int ToolbarPadding = 8;

    private readonly Bitmap _screenBitmap;
    private readonly Rectangle _virtualBounds;
    private readonly List<AnnotationItem> _annotations = new();
    private readonly List<(Rectangle Bounds, string Id, string Label, string Tooltip, bool IsPrimary)> _toolbarButtons = new();
    private readonly ToolTip _toolTip = new();

    private Rectangle _selection = Rectangle.Empty;
    private DragMode _dragMode = DragMode.None;
    private AnnotationTool _currentTool = AnnotationTool.Adjust;
    private Point _dragStart;
    private Rectangle _initialSelectionOnDrag;
    private AnnotationItem? _activeAnnotation;
    private string? _hoveredButtonId;
    private string? _lastTooltipId;
    private Rectangle _toolbarRect = Rectangle.Empty;

    public OverlayForm(Bitmap screenBitmap, Rectangle virtualBounds)
    {
        _screenBitmap = screenBitmap;
        _virtualBounds = virtualBounds;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Bounds = virtualBounds;
        DoubleBuffered = true;
        KeyPreview = true;
        Cursor = Cursors.Cross;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer,
            true);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        NativeMethods.SetWindowPos(
            Handle,
            NativeMethods.HwndTopmost,
            _virtualBounds.X,
            _virtualBounds.Y,
            _virtualBounds.Width,
            _virtualBounds.Height,
            NativeMethods.SwpShowWindow);
        Activate();
        Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.DrawImageUnscaled(_screenBitmap, 0, 0);

        // Dim background
        using (var dimBrush = new SolidBrush(Color.FromArgb(125, 0, 0, 0)))
        {
            if (_selection.Width > 0 && _selection.Height > 0)
            {
                using var region = new Region(new Rectangle(0, 0, ClientSize.Width, ClientSize.Height));
                region.Exclude(_selection);
                g.FillRegion(dimBrush, region);
            }
            else
            {
                g.FillRectangle(dimBrush, ClientRectangle);
            }
        }

        // Draw annotations clipped to selection if selection exists (or anywhere while drawing)
        g.SmoothingMode = SmoothingMode.AntiAlias;
        foreach (AnnotationItem item in _annotations)
        {
            DrawAnnotation(g, item, Point.Empty);
        }
        if (_activeAnnotation != null)
        {
            DrawAnnotation(g, _activeAnnotation, Point.Empty);
        }

        if (_selection.Width > 0 && _selection.Height > 0)
        {
            DrawSelectionFrame(g);
            DrawDimensionBadge(g);
            if (_dragMode != DragMode.CreatingSelection)
            {
                UpdateToolbarLayout();
                DrawToolbar(g);
            }
        }
        else
        {
            DrawInitialHint(g);
        }
    }

    private void DrawInitialHint(Graphics g)
    {
        Screen primary = Screen.PrimaryScreen ?? Screen.AllScreens[0];
        int localX = primary.Bounds.X - _virtualBounds.X + primary.Bounds.Width / 2;
        int localY = primary.Bounds.Y - _virtualBounds.Y + 28;

        const string hint = "Arrastra para seleccionar  •  Luego mueve, ajusta o anota  •  ESC para cancelar";
        using var font = new Font("Segoe UI", 10f, FontStyle.Regular);
        SizeF textSize = g.MeasureString(hint, font);
        var box = new Rectangle(
            (int)(localX - textSize.Width / 2 - 16),
            localY,
            (int)(textSize.Width + 32),
            34);

        using var bg = new SolidBrush(Color.FromArgb(220, 20, 22, 30));
        using var border = new Pen(Color.FromArgb(90, 255, 255, 255), 1f);
        g.FillRoundedRectangle(bg, box, 8);
        g.DrawRoundedRectangle(border, box, 8);

        using var textBrush = new SolidBrush(Color.FromArgb(240, 245, 250));
        g.DrawString(hint, font, textBrush, box.X + 16, box.Y + 8);
    }

    private void DrawSelectionFrame(Graphics g)
    {
        using var outerPen = new Pen(Color.FromArgb(180, 0, 0, 0), 3f);
        g.DrawRectangle(outerPen, _selection);

        using var borderPen = new Pen(Color.FromArgb(56, 189, 248), 2f);
        g.DrawRectangle(borderPen, _selection);

        // Draw 8 resize handles when not actively creating
        if (_dragMode == DragMode.CreatingSelection)
        {
            return;
        }

        foreach (Rectangle handle in GetResizeHandleVisualRects())
        {
            using var fill = new SolidBrush(Color.White);
            using var outline = new Pen(Color.FromArgb(14, 165, 233), 1.5f);
            g.FillRectangle(fill, handle);
            g.DrawRectangle(outline, handle);
        }
    }

    private void DrawDimensionBadge(Graphics g)
    {
        string label = $"{_selection.Width} × {_selection.Height} px";
        using var font = new Font("Segoe UI", 9f, FontStyle.Bold);
        SizeF size = g.MeasureString(label, font);
        int badgeW = (int)size.Width + 14;
        int badgeH = 24;

        int x = _selection.Left;
        int y = _selection.Top - badgeH - 6;
        if (y < 4)
        {
            y = _selection.Top + 6;
            x = _selection.Left + 6;
        }

        var rect = new Rectangle(x, y, badgeW, badgeH);
        using var bg = new SolidBrush(Color.FromArgb(225, 17, 24, 39));
        using var border = new Pen(Color.FromArgb(56, 189, 248), 1f);
        g.FillRoundedRectangle(bg, rect, 5);
        g.DrawRoundedRectangle(border, rect, 5);

        using var textBrush = new SolidBrush(Color.White);
        g.DrawString(label, font, textBrush, rect.X + 7, rect.Y + 4);
    }

    private void UpdateToolbarLayout()
    {
        _toolbarButtons.Clear();

        var defs = new (string Id, string Label, string Tooltip, int Width, bool IsPrimary)[]
        {
            ("tool:Adjust", "Ajustar", "Mover o redimensionar el área seleccionada", 66, false),
            ("tool:Pen", "Lápiz", "Dibujo libre", 54, false),
            ("tool:Highlighter", "Resaltar", "Resaltador amarillo", 68, false),
            ("tool:Arrow", "Flecha", "Dibujar flecha", 60, false),
            ("tool:Rectangle", "Marco", "Dibujar rectángulo", 58, false),
            ("action:Undo", "Deshacer", "Deshacer última anotación (Ctrl+Z)", 74, false),
            ("action:Copy", "Copiar", "Copiar al portapapeles (Ctrl+C o Enter)", 68, true),
            ("action:Save", "Guardar", "Guardar imagen en archivo (Ctrl+S)", 74, false),
            ("action:Cancel", "✕", "Cancelar (Esc)", 32, false)
        };

        int totalWidth = ToolbarPadding * 2;
        for (int i = 0; i < defs.Length; i++)
        {
            totalWidth += defs[i].Width;
            if (i < defs.Length - 1)
            {
                totalWidth += 4;
            }
            if (defs[i].Id == "action:Undo")
            {
                totalWidth += 8; // separator gap
            }
        }

        // Find the screen that contains the bottom-right (or center) of selection so toolbar stays on one monitor cleanly
        Point centerScreen = new(_selection.Left + _selection.Width / 2 + _virtualBounds.X, _selection.Top + _selection.Height / 2 + _virtualBounds.Y);
        Screen targetScreen = Screen.FromPoint(centerScreen);
        Rectangle screenLocal = new(
            targetScreen.Bounds.X - _virtualBounds.X,
            targetScreen.Bounds.Y - _virtualBounds.Y,
            targetScreen.Bounds.Width,
            targetScreen.Bounds.Height);

        int tx = _selection.Right - totalWidth;
        if (tx < screenLocal.Left + 8)
        {
            tx = Math.Max(screenLocal.Left + 8, _selection.Left);
        }
        if (tx + totalWidth > screenLocal.Right - 8)
        {
            tx = screenLocal.Right - totalWidth - 8;
        }

        int ty = _selection.Bottom + 8;
        if (ty + ToolbarHeight > screenLocal.Bottom - 8)
        {
            ty = _selection.Top - ToolbarHeight - 8;
        }
        if (ty < screenLocal.Top + 8)
        {
            ty = Math.Min(screenLocal.Bottom - ToolbarHeight - 8, _selection.Bottom - ToolbarHeight - 8);
        }

        _toolbarRect = new Rectangle(tx, ty, totalWidth, ToolbarHeight);

        int bx = tx + ToolbarPadding;
        int by = ty + 5;
        int bh = ToolbarHeight - 10;

        foreach (var def in defs)
        {
            _toolbarButtons.Add((new Rectangle(bx, by, def.Width, bh), def.Id, def.Label, def.Tooltip, def.IsPrimary));
            bx += def.Width + 4;
            if (def.Id == "action:Undo")
            {
                bx += 8;
            }
        }
    }

    private void DrawToolbar(Graphics g)
    {
        using var bg = new SolidBrush(Color.FromArgb(240, 20, 24, 34));
        using var border = new Pen(Color.FromArgb(80, 148, 163, 184), 1f);
        g.FillRoundedRectangle(bg, _toolbarRect, 8);
        g.DrawRoundedRectangle(border, _toolbarRect, 8);

        using var font = new Font("Segoe UI", 8.75f, FontStyle.Regular);
        using var boldFont = new Font("Segoe UI", 8.75f, FontStyle.Bold);

        foreach (var btn in _toolbarButtons)
        {
            bool isSelectedTool = btn.Id == $"tool:{_currentTool}";
            bool isHovered = btn.Id == _hoveredButtonId;
            bool isDisabled = btn.Id == "action:Undo" && _annotations.Count == 0;

            Color fillColor = btn.IsPrimary
                ? (isHovered ? Color.FromArgb(14, 165, 233) : Color.FromArgb(2, 132, 199))
                : isSelectedTool
                    ? Color.FromArgb(51, 65, 85)
                    : isHovered && !isDisabled
                        ? Color.FromArgb(38, 46, 62)
                        : Color.Transparent;

            if (fillColor != Color.Transparent)
            {
                using var btnBrush = new SolidBrush(fillColor);
                g.FillRoundedRectangle(btnBrush, btn.Bounds, 5);
            }

            if (isSelectedTool)
            {
                using var activeBorder = new Pen(Color.FromArgb(56, 189, 248), 1.2f);
                g.DrawRoundedRectangle(activeBorder, btn.Bounds, 5);
            }

            if (btn.Id == "action:Undo")
            {
                int sepX = btn.Bounds.Right + 5;
                using var sepPen = new Pen(Color.FromArgb(70, 148, 163, 184), 1f);
                g.DrawLine(sepPen, sepX, _toolbarRect.Top + 7, sepX, _toolbarRect.Bottom - 7);
            }

            Color textColor = isDisabled
                ? Color.FromArgb(100, 148, 163, 184)
                : btn.Id == "action:Cancel" && isHovered
                    ? Color.FromArgb(248, 113, 113)
                    : Color.White;

            using var textBrush = new SolidBrush(textColor);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(btn.Label, btn.IsPrimary || isSelectedTool ? boldFont : font, textBrush, btn.Bounds, sf);
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);

        if (e.Button == MouseButtons.Right)
        {
            if (_selection.Width > 0 && _selection.Height > 0 && _currentTool != AnnotationTool.Adjust)
            {
                _currentTool = AnnotationTool.Adjust;
                Invalidate();
                return;
            }
            Close();
            return;
        }

        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        // 1. Check toolbar button clicks first
        if (_selection.Width > 0 && _selection.Height > 0 && _toolbarRect.Contains(e.Location))
        {
            foreach (var btn in _toolbarButtons)
            {
                if (btn.Bounds.Contains(e.Location))
                {
                    HandleToolbarClick(btn.Id);
                    return;
                }
            }
            return;
        }

        // 2. If an annotation tool is active and inside selection, draw annotation
        if (_selection.Width > 0 && _selection.Height > 0 && _currentTool != AnnotationTool.Adjust && _selection.Contains(e.Location))
        {
            _dragMode = DragMode.DrawingAnnotation;
            _activeAnnotation = new AnnotationItem
            {
                Tool = _currentTool,
                Color = _currentTool == AnnotationTool.Highlighter
                    ? Color.FromArgb(115, 250, 204, 21)
                    : Color.FromArgb(239, 68, 68),
                StrokeWidth = _currentTool == AnnotationTool.Highlighter ? 18f : 3f,
                Start = e.Location,
                End = e.Location
            };
            _activeAnnotation.Points.Add(e.Location);
            return;
        }

        // 3. Check resize handles
        if (_selection.Width > 0 && _selection.Height > 0)
        {
            DragMode resizeMode = HitTestResizeHandle(e.Location);
            if (resizeMode != DragMode.None)
            {
                _dragMode = resizeMode;
                _dragStart = e.Location;
                _initialSelectionOnDrag = _selection;
                return;
            }

            // 4. Inside selection -> move selection
            if (_selection.Contains(e.Location))
            {
                _dragMode = DragMode.MovingSelection;
                _dragStart = e.Location;
                _initialSelectionOnDrag = _selection;
                return;
            }
        }

        // 5. Outside selection (or no selection yet) -> start a new selection
        _annotations.Clear();
        _currentTool = AnnotationTool.Adjust;
        _dragMode = DragMode.CreatingSelection;
        _dragStart = e.Location;
        _selection = new Rectangle(e.X, e.Y, 0, 0);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_dragMode == DragMode.None)
        {
            UpdateHoverState(e.Location);
            return;
        }

        if (_dragMode == DragMode.CreatingSelection)
        {
            _selection = NormalizeRect(_dragStart, ClampToClient(e.Location));
            Invalidate();
            return;
        }

        if (_dragMode == DragMode.MovingSelection)
        {
            int dx = e.X - _dragStart.X;
            int dy = e.Y - _dragStart.Y;
            int newX = Math.Clamp(_initialSelectionOnDrag.X + dx, 0, ClientSize.Width - _initialSelectionOnDrag.Width);
            int newY = Math.Clamp(_initialSelectionOnDrag.Y + dy, 0, ClientSize.Height - _initialSelectionOnDrag.Height);
            _selection = new Rectangle(newX, newY, _initialSelectionOnDrag.Width, _initialSelectionOnDrag.Height);
            Invalidate();
            return;
        }

        if (_dragMode == DragMode.DrawingAnnotation && _activeAnnotation != null)
        {
            Point clamped = new(
                Math.Clamp(e.X, _selection.Left, _selection.Right),
                Math.Clamp(e.Y, _selection.Top, _selection.Bottom));

            if (_activeAnnotation.Tool == AnnotationTool.Pen || _activeAnnotation.Tool == AnnotationTool.Highlighter)
            {
                _activeAnnotation.Points.Add(clamped);
            }
            _activeAnnotation.End = clamped;
            Invalidate();
            return;
        }

        // Resizing
        _selection = ResizeFromDrag(_initialSelectionOnDrag, _dragMode, e.X - _dragStart.X, e.Y - _dragStart.Y);
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);

        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        if (_dragMode == DragMode.CreatingSelection)
        {
            if (_selection.Width < 6 || _selection.Height < 6)
            {
                _selection = Rectangle.Empty;
            }
        }
        else if (_dragMode == DragMode.DrawingAnnotation && _activeAnnotation != null)
        {
            _annotations.Add(_activeAnnotation);
            _activeAnnotation = null;
        }

        _dragMode = DragMode.None;
        UpdateHoverState(e.Location);
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.KeyCode == Keys.Escape)
        {
            Close();
            return;
        }

        if (e.Control && e.KeyCode == Keys.Z && _annotations.Count > 0)
        {
            _annotations.RemoveAt(_annotations.Count - 1);
            Invalidate();
            return;
        }

        if (_selection.Width <= 0 || _selection.Height <= 0)
        {
            return;
        }

        if ((e.Control && e.KeyCode == Keys.C) || e.KeyCode == Keys.Enter)
        {
            CopySelectionToClipboard();
            return;
        }

        if (e.Control && e.KeyCode == Keys.S)
        {
            SaveSelectionToFile();
            return;
        }

        int step = e.Shift ? 10 : 1;
        switch (e.KeyCode)
        {
            case Keys.Left:
                _selection.X = Math.Max(0, _selection.X - step);
                Invalidate();
                break;
            case Keys.Right:
                _selection.X = Math.Min(ClientSize.Width - _selection.Width, _selection.X + step);
                Invalidate();
                break;
            case Keys.Up:
                _selection.Y = Math.Max(0, _selection.Y - step);
                Invalidate();
                break;
            case Keys.Down:
                _selection.Y = Math.Min(ClientSize.Height - _selection.Height, _selection.Y + step);
                Invalidate();
                break;
        }
    }

    private void UpdateHoverState(Point loc)
    {
        string? newHovered = null;
        string? newTooltip = null;

        if (_selection.Width > 0 && _selection.Height > 0 && _toolbarRect.Contains(loc))
        {
            Cursor = Cursors.Hand;
            foreach (var btn in _toolbarButtons)
            {
                if (btn.Bounds.Contains(loc))
                {
                    newHovered = btn.Id;
                    newTooltip = btn.Tooltip;
                    break;
                }
            }
        }
        else if (_selection.Width > 0 && _selection.Height > 0)
        {
            DragMode hit = HitTestResizeHandle(loc);
            if (hit != DragMode.None)
            {
                Cursor = hit switch
                {
                    DragMode.ResizingTopLeft or DragMode.ResizingBottomRight => Cursors.SizeNWSE,
                    DragMode.ResizingTopRight or DragMode.ResizingBottomLeft => Cursors.SizeNESW,
                    DragMode.ResizingTop or DragMode.ResizingBottom => Cursors.SizeNS,
                    DragMode.ResizingLeft or DragMode.ResizingRight => Cursors.SizeWE,
                    _ => Cursors.Default
                };
            }
            else if (_selection.Contains(loc))
            {
                Cursor = _currentTool == AnnotationTool.Adjust ? Cursors.SizeAll : Cursors.Cross;
            }
            else
            {
                Cursor = Cursors.Cross;
            }
        }
        else
        {
            Cursor = Cursors.Cross;
        }

        if (newHovered != _hoveredButtonId)
        {
            _hoveredButtonId = newHovered;
            Invalidate(_toolbarRect);
        }

        if (newHovered != _lastTooltipId)
        {
            _lastTooltipId = newHovered;
            if (!string.IsNullOrEmpty(newTooltip))
            {
                _toolTip.Show(newTooltip, this, loc.X + 12, loc.Y + 20, 2200);
            }
            else
            {
                _toolTip.Hide(this);
            }
        }
    }

    private void HandleToolbarClick(string id)
    {
        switch (id)
        {
            case "tool:Adjust":
                _currentTool = AnnotationTool.Adjust;
                Invalidate();
                break;
            case "tool:Pen":
                _currentTool = AnnotationTool.Pen;
                Invalidate();
                break;
            case "tool:Highlighter":
                _currentTool = AnnotationTool.Highlighter;
                Invalidate();
                break;
            case "tool:Arrow":
                _currentTool = AnnotationTool.Arrow;
                Invalidate();
                break;
            case "tool:Rectangle":
                _currentTool = AnnotationTool.Rectangle;
                Invalidate();
                break;
            case "action:Undo":
                if (_annotations.Count > 0)
                {
                    _annotations.RemoveAt(_annotations.Count - 1);
                    Invalidate();
                }
                break;
            case "action:Copy":
                CopySelectionToClipboard();
                break;
            case "action:Save":
                SaveSelectionToFile();
                break;
            case "action:Cancel":
                Close();
                break;
        }
    }

    private Bitmap RenderCroppedBitmap()
    {
        var result = new Bitmap(_selection.Width, _selection.Height, PixelFormat.Format32bppArgb);
        using Graphics g = Graphics.FromImage(result);
        g.DrawImage(
            _screenBitmap,
            new Rectangle(0, 0, _selection.Width, _selection.Height),
            _selection,
            GraphicsUnit.Pixel);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        var offset = new Point(-_selection.X, -_selection.Y);
        foreach (AnnotationItem item in _annotations)
        {
            DrawAnnotation(g, item, offset);
        }

        return result;
    }

    private void CopySelectionToClipboard()
    {
        using Bitmap cropped = RenderCroppedBitmap();
        Clipboard.SetImage(cropped);
        Close();
    }

    private void SaveSelectionToFile()
    {
        using Bitmap cropped = RenderCroppedBitmap();

        TopMost = false;
        Visible = false;

        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        string defaultDir = Path.Combine(pictures, "Capturas");
        Directory.CreateDirectory(defaultDir);

        using var dialog = new SaveFileDialog
        {
            Title = "Guardar captura de pantalla",
            InitialDirectory = defaultDir,
            FileName = $"Captura_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.png",
            Filter = "Imagen PNG (*.png)|*.png|Imagen JPEG (*.jpg;*.jpeg)|*.jpg;*.jpeg",
            DefaultExt = "png",
            AddExtension = true
        };

        if (dialog.ShowDialog() == DialogResult.OK)
        {
            ImageFormat fmt = dialog.FileName.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                              dialog.FileName.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                ? ImageFormat.Jpeg
                : ImageFormat.Png;

            cropped.Save(dialog.FileName, fmt);
        }

        Close();
    }

    private static void DrawAnnotation(Graphics g, AnnotationItem item, Point offset)
    {
        switch (item.Tool)
        {
            case AnnotationTool.Pen:
            case AnnotationTool.Highlighter:
                if (item.Points.Count < 2)
                {
                    return;
                }
                using (var pen = new Pen(item.Color, item.StrokeWidth)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round
                })
                {
                    Point[] shifted = new Point[item.Points.Count];
                    for (int i = 0; i < item.Points.Count; i++)
                    {
                        shifted[i] = new Point(item.Points[i].X + offset.X, item.Points[i].Y + offset.Y);
                    }
                    g.DrawLines(pen, shifted);
                }
                break;

            case AnnotationTool.Arrow:
                Point p1 = new(item.Start.X + offset.X, item.Start.Y + offset.Y);
                Point p2 = new(item.End.X + offset.X, item.End.Y + offset.Y);
                if (p1 == p2)
                {
                    return;
                }
                using (var pen = new Pen(item.Color, item.StrokeWidth)
                {
                    StartCap = LineCap.Round,
                    CustomEndCap = new AdjustableArrowCap(5f, 5f, true)
                })
                {
                    g.DrawLine(pen, p1, p2);
                }
                break;

            case AnnotationTool.Rectangle:
                Rectangle r = NormalizeRect(
                    new Point(item.Start.X + offset.X, item.Start.Y + offset.Y),
                    new Point(item.End.X + offset.X, item.End.Y + offset.Y));
                if (r.Width > 0 && r.Height > 0)
                {
                    using var pen = new Pen(item.Color, item.StrokeWidth);
                    g.DrawRectangle(pen, r);
                }
                break;
        }
    }

    private IEnumerable<(DragMode Mode, Point Center)> GetHandlePoints()
    {
        int l = _selection.Left;
        int r = _selection.Right;
        int t = _selection.Top;
        int b = _selection.Bottom;
        int mx = l + _selection.Width / 2;
        int my = t + _selection.Height / 2;

        yield return (DragMode.ResizingTopLeft, new Point(l, t));
        yield return (DragMode.ResizingTop, new Point(mx, t));
        yield return (DragMode.ResizingTopRight, new Point(r, t));
        yield return (DragMode.ResizingRight, new Point(r, my));
        yield return (DragMode.ResizingBottomRight, new Point(r, b));
        yield return (DragMode.ResizingBottom, new Point(mx, b));
        yield return (DragMode.ResizingBottomLeft, new Point(l, b));
        yield return (DragMode.ResizingLeft, new Point(l, my));
    }

    private IEnumerable<Rectangle> GetResizeHandleVisualRects()
    {
        int half = HandleVisualSize / 2;
        foreach (var (_, c) in GetHandlePoints())
        {
            yield return new Rectangle(c.X - half, c.Y - half, HandleVisualSize, HandleVisualSize);
        }
    }

    private DragMode HitTestResizeHandle(Point p)
    {
        int half = HandleHitSize / 2;
        foreach (var (mode, c) in GetHandlePoints())
        {
            var hitRect = new Rectangle(c.X - half, c.Y - half, HandleHitSize, HandleHitSize);
            if (hitRect.Contains(p))
            {
                return mode;
            }
        }
        return DragMode.None;
    }

    private Rectangle ResizeFromDrag(Rectangle orig, DragMode mode, int dx, int dy)
    {
        int l = orig.Left;
        int t = orig.Top;
        int r = orig.Right;
        int b = orig.Bottom;
        const int minSize = 10;

        switch (mode)
        {
            case DragMode.ResizingTopLeft:
                l = Math.Clamp(orig.Left + dx, 0, r - minSize);
                t = Math.Clamp(orig.Top + dy, 0, b - minSize);
                break;
            case DragMode.ResizingTop:
                t = Math.Clamp(orig.Top + dy, 0, b - minSize);
                break;
            case DragMode.ResizingTopRight:
                r = Math.Clamp(orig.Right + dx, l + minSize, ClientSize.Width);
                t = Math.Clamp(orig.Top + dy, 0, b - minSize);
                break;
            case DragMode.ResizingRight:
                r = Math.Clamp(orig.Right + dx, l + minSize, ClientSize.Width);
                break;
            case DragMode.ResizingBottomRight:
                r = Math.Clamp(orig.Right + dx, l + minSize, ClientSize.Width);
                b = Math.Clamp(orig.Bottom + dy, t + minSize, ClientSize.Height);
                break;
            case DragMode.ResizingBottom:
                b = Math.Clamp(orig.Bottom + dy, t + minSize, ClientSize.Height);
                break;
            case DragMode.ResizingBottomLeft:
                l = Math.Clamp(orig.Left + dx, 0, r - minSize);
                b = Math.Clamp(orig.Bottom + dy, t + minSize, ClientSize.Height);
                break;
            case DragMode.ResizingLeft:
                l = Math.Clamp(orig.Left + dx, 0, r - minSize);
                break;
        }

        return new Rectangle(l, t, r - l, b - t);
    }

    private Point ClampToClient(Point p) => new(
        Math.Clamp(p.X, 0, ClientSize.Width),
        Math.Clamp(p.Y, 0, ClientSize.Height));

    private static Rectangle NormalizeRect(Point p1, Point p2)
    {
        int x = Math.Min(p1.X, p2.X);
        int y = Math.Min(p1.Y, p2.Y);
        int w = Math.Abs(p1.X - p2.X);
        int h = Math.Abs(p1.Y - p2.Y);
        return new Rectangle(x, y, w, h);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _screenBitmap.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics g, Brush brush, Rectangle rect, int radius)
    {
        using GraphicsPath path = CreateRoundedRectPath(rect, radius);
        g.FillPath(brush, path);
    }

    public static void DrawRoundedRectangle(this Graphics g, Pen pen, Rectangle rect, int radius)
    {
        using GraphicsPath path = CreateRoundedRectPath(rect, radius);
        g.DrawPath(pen, path);
    }

    private static GraphicsPath CreateRoundedRectPath(Rectangle rect, int radius)
    {
        int d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
