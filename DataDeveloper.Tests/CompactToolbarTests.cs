using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using DataDeveloper.Controls;
using Xunit;

namespace DataDeveloper.Tests;

public class CompactToolbarTests
{
    [Theory]
    [InlineData(300, 400, false)]
    [InlineData(300, 300, false)]
    [InlineData(300, 299, true)]
    [InlineData(300, double.PositiveInfinity, false)]
    public void ShouldCompact_OnlyWhenExpandedLayoutDoesNotFit(double expanded, double available, bool expected)
    {
        Assert.Equal(expected, CompactToolbar.ShouldCompact(expanded, available));
    }

    [AvaloniaFact]
    public void Toolbar_DropsLabelsWhenNarrowAndRestoresThemWhenWide()
    {
        var toolbar = new CompactToolbar();
        toolbar.Children.Add(Button("Refresh"));
        toolbar.Children.Add(Button("New table"));
        var host = new Border { Child = toolbar, Width = 400 };
        var window = new Window { Content = host, Width = 800, Height = 200 };
        window.Show();

        window.UpdateLayout();
        Assert.False(toolbar.IsCompact);

        host.Width = 40;
        window.UpdateLayout();
        Assert.True(toolbar.IsCompact);

        host.Width = 400;
        window.UpdateLayout();
        Assert.False(toolbar.IsCompact);

        window.Close();

        static Button Button(string text) => new()
        {
            Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Children = { new TextBlock { Text = "I" }, new TextBlock { Text = text, Classes = { "toolbar-label" } } }
            }
        };
    }
}
