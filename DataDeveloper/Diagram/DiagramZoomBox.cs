using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace DataDeveloper.Diagram;

/// <summary>
/// Editable list that shows the zoom of a <see cref="TableDiagramCanvas"/> and sets it. Choosing an entry applies
/// it at once; a typed value is applied on Enter or when the box loses the focus. Escape, or text that is not a
/// zoom, brings the current value back.
/// </summary>
public sealed class DiagramZoomBox : ComboBox
{
    public static readonly StyledProperty<TableDiagramCanvas?> CanvasProperty =
        AvaloniaProperty.Register<DiagramZoomBox, TableDiagramCanvas?>(nameof(Canvas));

    // Set while the box itself changes its text or selection, so that is not taken as a choice of the user.
    private bool _isSyncing;

    public DiagramZoomBox()
    {
        IsEditable = true;
        ItemsSource = DiagramZoomText.Presets;
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        SelectionChanged += OnZoomSelected;
    }

    protected override Type StyleKeyOverride => typeof(ComboBox);

    public TableDiagramCanvas? Canvas
    {
        get => GetValue(CanvasProperty);
        set => SetValue(CanvasProperty, value);
    }

    /// <summary>
    /// Applies what is written in the box to the canvas, then shows the zoom the canvas ended up with.
    /// </summary>
    public void Commit() => Apply(Text);

    /// <summary>
    /// Shows the zoom of the canvas, discarding what was typed.
    /// </summary>
    public void Restore()
    {
        if (Canvas is null)
            return;

        var text = DiagramZoomText.Format(Canvas.Viewport.Zoom);

        _isSyncing = true;
        try
        {
            SelectedItem = DiagramZoomText.Presets.Contains(text) ? text : null;
            Text = text;
        }
        finally
        {
            _isSyncing = false;
        }
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        // The theme's editable text keeps the text at the top left; show it in the middle of the box.
        if (e.NameScope.Find<TextBox>("PART_EditableTextBox") is { } input)
        {
            input.Padding = new Thickness(8, 0, 0, 0);
            input.VerticalContentAlignment = VerticalAlignment.Center;
            input.TextAlignment = TextAlignment.Center;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == CanvasProperty)
        {
            if (change.OldValue is TableDiagramCanvas previous)
                previous.ZoomChanged -= OnZoomChanged;
            if (change.NewValue is TableDiagramCanvas current)
                current.ZoomChanged += OnZoomChanged;

            Restore();
        }
        else if (change.Property == IsKeyboardFocusWithinProperty && !change.GetNewValue<bool>() && !IsDropDownOpen)
        {
            Commit();
        }
    }

    private void OnZoomChanged(object? sender, EventArgs e) => Restore();

    private void OnZoomSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_isSyncing || SelectedItem is not string choice)
            return;

        Apply(choice);

        // The base class may still write the chosen entry into the text after this handler.
        Dispatcher.UIThread.Post(Restore);
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        // With the list open, Enter and Escape belong to the list.
        if (IsDropDownOpen)
            return;

        if (e.Key == Key.Enter)
            Commit();
        else if (e.Key == Key.Escape)
            Restore();
        else
            return;

        e.Handled = true;
    }

    private void Apply(string? text)
    {
        if (Canvas is null)
            return;

        if (DiagramZoomText.IsFit(text))
            Canvas.FitToView();
        // The shown value is rounded: applying it unchanged must not nudge the zoom.
        else if (text?.Trim() != DiagramZoomText.Format(Canvas.Viewport.Zoom) && DiagramZoomText.TryParse(text, out var zoom))
            Canvas.SetZoom(zoom);

        Restore();
    }
}
