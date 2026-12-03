using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using DataDeveloper.Diagram;
using DataDeveloper.Views;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class TabTableDiagramViewTests
{
    [AvaloniaFact]
    public void TheZoomBox_IsConnectedToTheCanvas()
    {
        var view = new TabTableDiagramView();
        var window = new Window { Width = 800, Height = 600, Content = view };

        window.Show();

        var box = view.FindControl<DiagramZoomBox>("ZoomBox")!;
        Assert.Same(view.FindControl<TableDiagramCanvas>("DiagramCanvas"), box.Canvas);
        Assert.Equal("100%", box.Text);
    }
}
