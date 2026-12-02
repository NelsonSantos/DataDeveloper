using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace DataDeveloper.Views;

public partial class TabTableDiagramView : UserControl
{
    public TabTableDiagramView()
    {
        InitializeComponent();

        var modifier = OperatingSystem.IsMacOS() ? "Cmd+" : "Ctrl+";
        ToolTip.SetTip(FitButton, $"Fit the diagram to the view ({modifier}0)");
        ToolTip.SetTip(ZoomInButton, $"Zoom in ({modifier}+)");
        ToolTip.SetTip(ZoomOutButton, $"Zoom out ({modifier}-)");
    }

    private void OnFitClick(object? sender, RoutedEventArgs e) => DiagramCanvas.FitToView();

    private void OnZoomInClick(object? sender, RoutedEventArgs e) => DiagramCanvas.ZoomIn();

    private void OnZoomOutClick(object? sender, RoutedEventArgs e) => DiagramCanvas.ZoomOut();

    private void OnResetLayoutClick(object? sender, RoutedEventArgs e) => DiagramCanvas.ResetPositions();
}
