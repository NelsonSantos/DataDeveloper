using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;

namespace DataDeveloper.Diagram;

/// <summary>
/// Draws a laid-out table diagram: table boxes with their columns and the foreign key lines between them.
/// The mouse wheel and the trackpad pinch zoom around the pointer, dragging the background pans, dragging a
/// table box moves it (its lines follow), and the primary modifier (Cmd on macOS, Ctrl elsewhere) with
/// + / - / 0 zooms in, zooms out and fits the diagram.
/// </summary>
public sealed class TableDiagramCanvas : Control
{
    public static readonly StyledProperty<TableDiagram?> DiagramProperty =
        AvaloniaProperty.Register<TableDiagramCanvas, TableDiagram?>(nameof(Diagram));

    public static readonly StyledProperty<DiagramLayoutResult?> LayoutProperty =
        AvaloniaProperty.Register<TableDiagramCanvas, DiagramLayoutResult?>(nameof(Layout));

    public static readonly StyledProperty<DiagramViewState?> SavedStateProperty =
        AvaloniaProperty.Register<TableDiagramCanvas, DiagramViewState?>(nameof(SavedState));

    private const double WheelZoomBase = 1.1;
    private const double KeyZoomFactor = 1.25;
    private const double DragThreshold = 3;
    private const double RouteHitTolerance = 6;

    /// <summary>
    /// Below this zoom the column rows are not drawn.
    /// </summary>
    private const double ColumnsMinZoom = 0.3;

    /// <summary>
    /// Below this zoom the boxes are drawn as plain rectangles.
    /// </summary>
    private const double DetailMinZoom = 0.12;

    private readonly Dictionary<(string Text, TextStyle Style), FormattedText> _textCache = [];
    private readonly Dictionary<DiagramRelationshipRoute, RouteVisual> _routeVisuals = [];

    private DiagramViewport _viewport = DiagramViewport.Identity;
    private DiagramPalette _palette = DiagramPalette.Dark;
    private bool _showSchema;
    private bool _fitPending;

    private Point _pressPoint;
    private Point _lastPoint;
    private bool _isPressed;
    private bool _isPanning;
    private bool _isDragging;
    private DiagramTable? _dragTable;
    private IPointer? _capturedPointer;

    private DiagramLayoutEditor? _editor;

    // Once the user changed the view, what is on screen wins over a saved state that arrives later.
    private bool _userChanged;

    // Saved positions of tables that are not in this layout, kept so they are not lost when saving again.
    private List<DiagramSavedPosition> _absentPositions = [];

    private DiagramRelationshipRoute? _hoverRoute;
    private DiagramTablePlacement? _hoverTable;
    private DiagramRelationshipRoute? _selectedRoute;
    private DiagramTablePlacement? _selectedTable;

    static TableDiagramCanvas()
    {
        AffectsRender<TableDiagramCanvas>(DiagramProperty, LayoutProperty);
    }

    public TableDiagramCanvas()
    {
        Focusable = true;
        ClipToBounds = true;
        AddHandler(PointerTouchPadGestureMagnifyEvent, OnTouchPadMagnify);
        ActualThemeVariantChanged += (_, _) => UseThemePalette();
    }

    public TableDiagram? Diagram
    {
        get => GetValue(DiagramProperty);
        set => SetValue(DiagramProperty, value);
    }

    /// <summary>
    /// Where the tables and lines go. Setting a new layout fits the diagram into the view.
    /// </summary>
    public DiagramLayoutResult? Layout
    {
        get => GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    /// <summary>
    /// How the user left this diagram before. It is applied over each new layout: the tables go where they
    /// were put, and the zoom and pan replace fitting the diagram into the view.
    /// </summary>
    public DiagramViewState? SavedState
    {
        get => GetValue(SavedStateProperty);
        set => SetValue(SavedStateProperty, value);
    }

    /// <summary>Raised when the user moved a table or changed the zoom or pan.</summary>
    public event EventHandler<DiagramViewState>? ViewStateChanged;

    /// <summary>Raised when the user asked for the automatic layout again, so what was saved no longer applies.</summary>
    public event EventHandler? LayoutReset;

    public DiagramViewport Viewport
    {
        get => _viewport;
        set
        {
            SetViewport(value);
            InvalidateVisual();
        }
    }

    /// <summary>Raised when the zoom changes, whatever changed it.</summary>
    public event EventHandler? ZoomChanged;

    private void SetViewport(DiagramViewport value)
    {
        var zoomChanged = value.Zoom != _viewport.Zoom;
        _viewport = value;
        if (zoomChanged)
            ZoomChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The layout as it is now, with the tables the user moved. Null until a layout is set.
    /// </summary>
    public DiagramLayoutResult? CurrentLayout => _editor?.ToResult();

    /// <summary>
    /// Whether the user moved any table since the layout was set or last reset.
    /// </summary>
    public bool HasMovedTables => _editor?.IsModified ?? false;

    public DiagramTablePlacement? SelectedTable => _selectedTable;
    public DiagramRelationshipRoute? SelectedRelationship => _selectedRoute;

    public event EventHandler? SelectionChanged;

    /// <summary>
    /// Returns the function that measures the box of each table of the diagram, to pass to <see cref="IDiagramLayout"/>.
    /// </summary>
    public static Func<DiagramTable, DiagramSize> CreateMeasure(TableDiagram diagram)
    {
        var showSchema = DiagramStyle.ShowSchema(diagram);
        return table => TableBoxMetrics.Measure(table, DiagramStyle.HeaderText(table, showSchema), DiagramStyle.MeasureText);
    }

    public void FitToView()
    {
        Fit();
        if (!_fitPending && _editor is not null)
            NotifyUserChange();
    }

    private void Fit()
    {
        if (_editor is null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            _fitPending = _editor is not null;
            return;
        }

        _fitPending = false;
        Viewport = DiagramViewport.Fit(_editor.ContentBounds, Bounds.Size);
    }

    /// <summary>
    /// Puts the tables the user moved back where the layout placed them, and fits the diagram into the view.
    /// </summary>
    public void ResetPositions()
    {
        if (_editor is null)
            return;

        _editor.Reset();
        _routeVisuals.Clear();
        _hoverRoute = _selectedRoute = null;
        _hoverTable = _selectedTable = null;
        _absentPositions = [];
        _userChanged = true;
        Fit();
        InvalidateVisual();
        LayoutReset?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// How the diagram is now: the tables the user moved, and the zoom and pan.
    /// </summary>
    public DiagramViewState CaptureViewState()
    {
        var moved = _editor?.MovedTables
            .Select(placement => new DiagramSavedPosition(placement.Table.Schema, placement.Table.Name, placement.X, placement.Y))
            ?? [];

        return new DiagramViewState { Viewport = _viewport, Tables = [.. _absentPositions, .. moved] };
    }

    private void NotifyUserChange()
    {
        _userChanged = true;
        ViewStateChanged?.Invoke(this, CaptureViewState());
    }

    private void ApplySavedState()
    {
        if (_editor is null)
            return;

        _editor.Reset();
        _routeVisuals.Clear();
        _hoverRoute = _selectedRoute = null;
        _hoverTable = _selectedTable = null;
        _absentPositions = [];

        var saved = SavedState;
        var byKey = _editor.Tables.ToDictionary(placement => TableDiagram.KeyOf(placement.Table.Schema, placement.Table.Name), placement => placement.Table);

        foreach (var position in saved?.Tables ?? [])
        {
            if (byKey.TryGetValue(TableDiagram.KeyOf(position.Schema, position.Name), out var table))
                _editor.MoveTo(table, position.X, position.Y);
            else
                _absentPositions.Add(position);
        }

        if (saved?.Viewport is { Zoom: > 0 } viewport)
        {
            _fitPending = false;
            Viewport = viewport with { Zoom = Math.Clamp(viewport.Zoom, DiagramViewport.MinZoom, DiagramViewport.MaxZoom) };
        }
        else
        {
            _fitPending = true;
            Fit();
        }

        InvalidateVisual();
    }

    public void ZoomIn() => ZoomAroundCenter(KeyZoomFactor);

    public void ZoomOut() => ZoomAroundCenter(1 / KeyZoomFactor);

    /// <summary>
    /// Sets the zoom (within the limits) around the center of the visible area.
    /// </summary>
    public void SetZoom(double zoom) => ZoomAroundCenter(zoom / _viewport.Zoom);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == DiagramProperty)
        {
            _showSchema = Diagram is not null && DiagramStyle.ShowSchema(Diagram);
            _textCache.Clear();
        }
        else if (change.Property == LayoutProperty)
        {
            _editor = Layout is null ? null : new DiagramLayoutEditor(Layout);
            _isDragging = false;
            _dragTable = null;
            _userChanged = false;
            _routeVisuals.Clear();
            _hoverRoute = _selectedRoute = null;
            _hoverTable = _selectedTable = null;
            _fitPending = false;
            ApplySavedState();
            InvalidateArrange();
        }
        else if (change.Property == SavedStateProperty && !_userChanged)
        {
            ApplySavedState();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UseThemePalette();
    }

    private void UseThemePalette()
    {
        _palette = DiagramStyle.PaletteFor(ActualThemeVariant);
        _textCache.Clear();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        return new Size(
            double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (_fitPending && finalSize.Width > 0 && finalSize.Height > 0 && _editor is not null)
        {
            _fitPending = false;
            SetViewport(DiagramViewport.Fit(_editor.ContentBounds, finalSize));
        }

        return size;
    }

    // ---- Input ----

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.Delta.Y == 0)
            return;

        Viewport = _viewport.ZoomAt(Math.Pow(WheelZoomBase, e.Delta.Y), e.GetPosition(this));
        NotifyUserChange();
        e.Handled = true;
    }

    private void OnTouchPadMagnify(object? sender, PointerDeltaEventArgs e)
    {
        // The delta is how much the trackpad pinch grew (or shrank) since the previous event.
        var magnification = e.Delta.X != 0 ? e.Delta.X : e.Delta.Y;
        if (magnification == 0 || magnification <= -1)
            return;

        Viewport = _viewport.ZoomAt(1 + magnification, e.GetPosition(this));
        NotifyUserChange();
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();

        var properties = e.GetCurrentPoint(this).Properties;
        if (!properties.IsLeftButtonPressed && !properties.IsMiddleButtonPressed)
            return;

        _isPressed = true;
        _isPanning = properties.IsMiddleButtonPressed;
        _isDragging = false;
        _pressPoint = _lastPoint = e.GetPosition(this);

        // A left press on a box may become a drag of that box; anywhere else it pans (the middle button always pans).
        _dragTable = properties.IsLeftButtonPressed && _editor is not null
            ? DiagramHitTester.FindTable(_editor.Tables, _viewport.ScreenToWorld(_pressPoint))?.Table
            : null;

        _capturedPointer = e.Pointer;
        e.Pointer.Capture(this);
        UpdateCursor();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);

        if (_isPressed)
        {
            if (!_isPanning && !_isDragging && Distance(position, _pressPoint) > DragThreshold)
            {
                if (_dragTable is not null)
                    StartDraggingTable();
                else
                    _isPanning = true;

                UpdateCursor();
            }

            if (_isDragging)
            {
                MoveDraggedTable((position.X - _lastPoint.X) / _viewport.Zoom, (position.Y - _lastPoint.Y) / _viewport.Zoom);
                _lastPoint = position;
            }
            else if (_isPanning)
            {
                Viewport = _viewport.PanBy(position.X - _lastPoint.X, position.Y - _lastPoint.Y);
                _lastPoint = position;
                NotifyUserChange();
            }

            return;
        }

        UpdateHover(position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_isPressed)
            return;

        var wasMoving = _isPanning || _isDragging;
        EndPress();

        if (!wasMoving)
            Select(e.GetPosition(this));
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndPress();
    }

    private void EndPress()
    {
        _isPressed = _isPanning = _isDragging = false;
        _dragTable = null;
        _capturedPointer?.Capture(null);
        _capturedPointer = null;
        UpdateCursor();
    }

    private void StartDraggingTable()
    {
        _isDragging = true;

        // Dragging a box selects it, like clicking it would. A box that is already selected keeps its selection,
        // including the relationship that was selected through one of its columns.
        var placement = _editor?.Find(_dragTable!);
        if (placement is null || _selectedTable is not null && ReferenceEquals(_selectedTable.Table, placement.Table))
            return;

        _selectedTable = placement;
        _selectedRoute = null;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void MoveDraggedTable(double deltaX, double deltaY)
    {
        var result = _editor?.Move(_dragTable!, deltaX, deltaY);
        if (result is null)
            return;

        foreach (var (old, replacement) in result.ReplacedRoutes)
        {
            _routeVisuals.Remove(old);
            if (ReferenceEquals(_selectedRoute, old))
                _selectedRoute = replacement;
            if (ReferenceEquals(_hoverRoute, old))
                _hoverRoute = replacement;
        }

        if (_selectedTable is not null && ReferenceEquals(_selectedTable.Table, result.Placement.Table))
            _selectedTable = result.Placement;
        if (_hoverTable is not null && ReferenceEquals(_hoverTable.Table, result.Placement.Table))
            _hoverTable = result.Placement;

        InvalidateVisual();
        NotifyUserChange();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverRoute is null && _hoverTable is null)
            return;

        _hoverRoute = null;
        _hoverTable = null;
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (!e.KeyModifiers.HasFlag(primary))
            return;

        switch (e.Key)
        {
            case Key.OemPlus or Key.Add:
                ZoomIn();
                break;
            case Key.OemMinus or Key.Subtract:
                ZoomOut();
                break;
            case Key.D0 or Key.NumPad0:
                FitToView();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void UpdateCursor()
    {
        Cursor = _isPanning || _isDragging ? new Cursor(StandardCursorType.SizeAll) : null;
    }

    private void ZoomAroundCenter(double factor)
    {
        Viewport = _viewport.ZoomAt(factor, new Point(Bounds.Width / 2, Bounds.Height / 2));
        NotifyUserChange();
    }

    private static double Distance(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private (DiagramTablePlacement? Table, DiagramRelationshipRoute? Route) HitTest(Point screenPoint)
    {
        if (_editor is null)
            return (null, null);

        var world = _viewport.ScreenToWorld(screenPoint);
        var table = DiagramHitTester.FindTable(_editor.Tables, world);

        // A column of a foreign key stands for its relationship, so hovering the column highlights the line.
        if (table is not null)
        {
            var column = DiagramHitTester.FindColumn(table, world);
            var route = column is null ? null : DiagramHitTester.FindRouteOfColumn(_editor.Routes, table.Table, column);
            return (table, route);
        }

        return (null, DiagramHitTester.FindRoute(_editor.Routes, world, RouteHitTolerance / _viewport.Zoom));
    }

    private void UpdateHover(Point position)
    {
        var (table, route) = HitTest(position);
        if (Equals(table, _hoverTable) && ReferenceEquals(route, _hoverRoute))
            return;

        _hoverTable = table;
        _hoverRoute = route;
        InvalidateVisual();
    }

    private void Select(Point position)
    {
        var (table, route) = HitTest(position);
        if (Equals(table, _selectedTable) && ReferenceEquals(route, _selectedRoute))
            return;

        _selectedTable = table;
        _selectedRoute = route;
        InvalidateVisual();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---- Drawing ----

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        // Transparent fill so the empty area takes pointer input too.
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));

        if (_editor is null)
            return;

        var zoom = _viewport.Zoom;
        var visible = _viewport.VisibleWorldRect(Bounds.Size).Inflate(40);
        var active = _selectedRoute ?? _hoverRoute;
        var hairline = 1 / zoom;

        using var _ = context.PushTransform(Matrix.CreateScale(zoom, zoom) * Matrix.CreateTranslation(_viewport.OffsetX, _viewport.OffsetY));

        var linePen = new Pen(_palette.Line, hairline * 1.2, lineJoin: PenLineJoin.Round);
        foreach (var route in _editor.Routes)
        {
            var visual = GetRouteVisual(route);
            if (visual.Bounds.Intersects(visible))
                DrawRoute(context, visual, linePen, _palette.Line);
        }

        foreach (var placement in _editor.Tables)
        {
            if (new Rect(placement.X, placement.Y, placement.Width, placement.Height).Intersects(visible))
                DrawTable(context, placement, active, zoom);
        }

        if (active is not null)
        {
            var accentPen = new Pen(_palette.Accent, hairline * 2.2, lineJoin: PenLineJoin.Round);
            DrawRoute(context, GetRouteVisual(active), accentPen, _palette.Accent);
        }
    }

    private static void DrawRoute(DrawingContext context, RouteVisual visual, Pen pen, IBrush arrowBrush)
    {
        context.DrawGeometry(null, pen, visual.Line);
        context.DrawGeometry(arrowBrush, null, visual.Arrow);
    }

    private void DrawTable(DrawingContext context, DiagramTablePlacement placement, DiagramRelationshipRoute? active, double zoom)
    {
        var table = placement.Table;
        var box = new Rect(placement.X, placement.Y, placement.Width, placement.Height);
        var isFocused = Equals(placement, _selectedTable) || Equals(placement, _hoverTable);
        var hairline = 1 / zoom;
        var borderPen = new Pen(isFocused ? _palette.Accent : _palette.Border, hairline * (isFocused ? 2 : 1));

        if (zoom < DetailMinZoom)
        {
            context.DrawRectangle(_palette.Header, borderPen, box);
            return;
        }

        context.DrawRectangle(_palette.Box, borderPen, box, 5, 5);
        context.DrawRectangle(_palette.Header, null, new RoundedRect(new Rect(box.X, box.Y, box.Width, TableBoxMetrics.HeaderHeight), new CornerRadius(5, 5, 0, 0)));

        var header = GetText(DiagramStyle.HeaderText(table, _showSchema), TextStyle.Header);
        context.DrawText(header, new Point(box.X + TableBoxMetrics.Padding, box.Y + (TableBoxMetrics.HeaderHeight - header.Height) / 2));

        if (zoom < ColumnsMinZoom)
            return;

        var visibleColumns = Math.Min(table.Columns.Count, TableBoxMetrics.MaxVisibleColumns);
        for (var index = 0; index < visibleColumns; index++)
            DrawColumn(context, placement, table.Columns[index], index, active);

        if (table.Columns.Count > TableBoxMetrics.MaxVisibleColumns)
        {
            var more = GetText(TableBoxMetrics.MoreColumnsText(table), TextStyle.Type);
            var top = box.Y + TableBoxMetrics.RowTop(visibleColumns);
            context.DrawText(more, new Point(box.X + TableBoxMetrics.Padding, top + (TableBoxMetrics.RowHeight - more.Height) / 2));
        }
        else if (table.Columns.Count == 0)
        {
            var empty = GetText("(no columns)", TextStyle.Type);
            context.DrawText(empty, new Point(box.X + TableBoxMetrics.Padding, box.Y + TableBoxMetrics.RowTop(0) + (TableBoxMetrics.RowHeight - empty.Height) / 2));
        }
    }

    private void DrawColumn(DrawingContext context, DiagramTablePlacement placement, DiagramColumn column, int index, DiagramRelationshipRoute? active)
    {
        var left = placement.X;
        var top = placement.Y + TableBoxMetrics.RowTop(index);

        if (active is not null && DiagramHitTester.ColumnTakesPart(active.Relationship, placement.Table, column))
            context.DrawRectangle(_palette.AccentTint, null, new Rect(left + 1, top, placement.Width - 2, TableBoxMetrics.RowHeight));

        if (column.IsPrimaryKey || column.IsForeignKey)
        {
            var icon = GetText(column.IsPrimaryKey ? DiagramStyle.PrimaryKeyGlyph : DiagramStyle.ForeignKeyGlyph, column.IsPrimaryKey ? TextStyle.PrimaryKeyIcon : TextStyle.ForeignKeyIcon);
            context.DrawText(icon, new Point(left + TableBoxMetrics.Padding, top + (TableBoxMetrics.RowHeight - icon.Height) / 2));
        }

        var type = GetText(column.DataType, TextStyle.Type);
        var typeLeft = left + placement.Width - TableBoxMetrics.Padding - TableBoxMetrics.NullableMarkerWidth - type.Width;
        context.DrawText(type, new Point(typeLeft, top + (TableBoxMetrics.RowHeight - type.Height) / 2));

        if (column.IsNullable)
        {
            var marker = GetText("?", TextStyle.Type);
            context.DrawText(marker, new Point(left + placement.Width - TableBoxMetrics.Padding - marker.Width, top + (TableBoxMetrics.RowHeight - marker.Height) / 2));
        }

        var name = GetText(column.Name, TextStyle.Column);
        var nameLeft = left + TableBoxMetrics.Padding + TableBoxMetrics.IconWidth;
        var nameWidth = typeLeft - TableBoxMetrics.ColumnGap / 2 - nameLeft;
        var namePoint = new Point(nameLeft, top + (TableBoxMetrics.RowHeight - name.Height) / 2);

        if (name.Width <= nameWidth)
        {
            context.DrawText(name, namePoint);
            return;
        }

        using (context.PushClip(new Rect(nameLeft, top, Math.Max(0, nameWidth), TableBoxMetrics.RowHeight)))
            context.DrawText(name, namePoint);
    }

    private RouteVisual GetRouteVisual(DiagramRelationshipRoute route)
    {
        if (_routeVisuals.TryGetValue(route, out var visual))
            return visual;

        visual = RouteVisual.Create(route);
        _routeVisuals[route] = visual;
        return visual;
    }

    private FormattedText GetText(string text, TextStyle style)
    {
        if (_textCache.TryGetValue((text, style), out var cached))
            return cached;

        var (typeface, size, brush) = style switch
        {
            TextStyle.Header => (DiagramStyle.Bold, DiagramStyle.FontSize, _palette.Text),
            TextStyle.Column => (DiagramStyle.Regular, DiagramStyle.FontSize, _palette.Text),
            TextStyle.Type => (DiagramStyle.Regular, DiagramStyle.FontSize - 1, _palette.DimText),
            TextStyle.PrimaryKeyIcon => (DiagramStyle.Icons, DiagramStyle.IconSize, _palette.PrimaryKey),
            _ => (DiagramStyle.Icons, DiagramStyle.IconSize, _palette.ForeignKey)
        };

        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, brush);
        _textCache[(text, style)] = formatted;
        return formatted;
    }

    private enum TextStyle
    {
        Header,
        Column,
        Type,
        PrimaryKeyIcon,
        ForeignKeyIcon
    }

    private sealed class RouteVisual
    {
        private const double ArrowLength = 10;
        private const double ArrowHalfWidth = 4.5;

        public required StreamGeometry Line { get; init; }
        public required StreamGeometry Arrow { get; init; }
        public required Rect Bounds { get; init; }

        public static RouteVisual Create(DiagramRelationshipRoute route)
        {
            var points = route.Points;

            var line = new StreamGeometry();
            using (var geometry = line.Open())
            {
                if (points.Count > 0)
                {
                    geometry.BeginFigure(new Point(points[0].X, points[0].Y), false);
                    for (var index = 1; index < points.Count; index++)
                        geometry.LineTo(new Point(points[index].X, points[index].Y));
                    geometry.EndFigure(false);
                }
            }

            var arrow = new StreamGeometry();
            using (var geometry = arrow.Open())
            {
                if (points.Count >= 2)
                {
                    var tip = new Point(points[^1].X, points[^1].Y);
                    var from = ArrowBase(points, tip);
                    var dx = tip.X - from.X;
                    var dy = tip.Y - from.Y;
                    var length = Math.Sqrt(dx * dx + dy * dy);

                    if (length > 0)
                    {
                        var ux = dx / length;
                        var uy = dy / length;
                        var back = new Point(tip.X - ux * ArrowLength, tip.Y - uy * ArrowLength);
                        geometry.BeginFigure(tip, true);
                        geometry.LineTo(new Point(back.X - uy * ArrowHalfWidth, back.Y + ux * ArrowHalfWidth));
                        geometry.LineTo(new Point(back.X + uy * ArrowHalfWidth, back.Y - ux * ArrowHalfWidth));
                        geometry.EndFigure(true);
                    }
                }
            }

            var bounds = points.Count == 0
                ? default
                : new Rect(
                    new Point(points.Min(point => point.X), points.Min(point => point.Y)),
                    new Point(points.Max(point => point.X), points.Max(point => point.Y)));

            return new RouteVisual { Line = line, Arrow = arrow, Bounds = bounds.Inflate(ArrowLength) };
        }

        /// <summary>
        /// A point far enough back along the route to give the arrow a stable direction.
        /// </summary>
        private static Point ArrowBase(IReadOnlyList<DiagramPoint> points, Point tip)
        {
            for (var index = points.Count - 2; index >= 0; index--)
            {
                var candidate = new Point(points[index].X, points[index].Y);
                if (Distance(candidate, tip) >= ArrowLength)
                    return candidate;
            }

            return new Point(points[0].X, points[0].Y);
        }
    }
}
