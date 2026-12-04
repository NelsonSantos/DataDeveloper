using DataDeveloper.Diagram;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class DiagramZoomTextTests
{
    [Fact]
    public void Presets_AreTheOfferedLevelsAndFit()
    {
        Assert.Equal(["25%", "50%", "75%", "100%", "150%", "200%", "Fit"], DiagramZoomText.Presets);
    }

    [Theory]
    [InlineData(1, "100%")]
    [InlineData(0.333333, "33%")]
    [InlineData(0.05, "5%")]
    [InlineData(4, "400%")]
    public void Format_WritesARoundedPercentage(double zoom, string expected)
    {
        Assert.Equal(expected, DiagramZoomText.Format(zoom));
    }

    [Theory]
    [InlineData("75", 0.75)]
    [InlineData(" 75% ", 0.75)]
    [InlineData("12.5%", 0.125)]
    [InlineData("1000%", DiagramViewport.MaxZoom)]
    [InlineData("2", DiagramViewport.MinZoom)]
    public void TryParse_ReadsPercentagesWithinTheLimits(string text, double expected)
    {
        Assert.True(DiagramZoomText.TryParse(text, out var zoom));
        Assert.Equal(expected, zoom, 9);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("%")]
    [InlineData("abc")]
    [InlineData("-10")]
    [InlineData("0%")]
    [InlineData("50%%")]
    [InlineData("Fit")]
    public void TryParse_RejectsWhatIsNotAZoom(string? text)
    {
        Assert.False(DiagramZoomText.TryParse(text, out _));
    }

    [Theory]
    [InlineData("Fit", true)]
    [InlineData(" fit ", true)]
    [InlineData("100%", false)]
    [InlineData(null, false)]
    public void IsFit_RecognizesTheFitEntry(string? text, bool expected)
    {
        Assert.Equal(expected, DiagramZoomText.IsFit(text));
    }
}
