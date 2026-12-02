using Avalonia;
using Avalonia.Controls;

namespace DataDeveloper.Controls;

/// <summary>
/// Horizontal toolbar that collapses its button labels to icon-only when the full
/// (icon + label) layout does not fit the available width.
/// Mark label elements with the <c>toolbar-label</c> class and buttons with <c>toolbar-button</c>;
/// the shared styles in <c>App.axaml</c> hide the labels while the <c>:compact</c> pseudo-class is set.
/// </summary>
public class CompactToolbar : StackPanel
{
    private bool _isCompact;
    private double _expandedWidth;

    public CompactToolbar()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal;
    }

    public bool IsCompact => _isCompact;

    /// <summary>
    /// Decides whether the toolbar must drop its labels, given the width needed to show them
    /// and the width available.
    /// </summary>
    public static bool ShouldCompact(double expandedWidth, double availableWidth) =>
        !double.IsInfinity(availableWidth) && expandedWidth > availableWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        if (!_isCompact)
            _expandedWidth = size.Width;

        // The expanded width is remembered while compact, so the decision depends only on the
        // available width and never oscillates around the threshold.
        var shouldCompact = ShouldCompact(_expandedWidth, availableSize.Width);
        if (shouldCompact == _isCompact)
            return size;

        _isCompact = shouldCompact;
        PseudoClasses.Set(":compact", shouldCompact);
        size = base.MeasureOverride(availableSize);
        if (!_isCompact)
            _expandedWidth = size.Width;
        return size;
    }
}
