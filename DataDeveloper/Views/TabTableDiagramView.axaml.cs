using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DataDeveloper.ViewModels;

namespace DataDeveloper.Views;

public partial class TabTableDiagramView : UserControl
{
    public TabTableDiagramView()
    {
        InitializeComponent();

        DiagramCanvas.ViewStateChanged += (_, state) => (DataContext as TabTableDiagramViewModel)?.UpdateViewState(state);
        DiagramCanvas.LayoutReset += (_, _) => (DataContext as TabTableDiagramViewModel)?.ResetViewState();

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
