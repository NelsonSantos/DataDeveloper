using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DataDeveloper.Data.Ai;

namespace DataDeveloper.Views;

/// <summary>The explanation of what the assistant can and can't do, opened from Preferences and from the chat.</summary>
public partial class AiAssistantLimitsDialog : Window
{
    public AiAssistantLimitsDialog()
    {
        InitializeComponent();
    }

    /// <summary>Shows the explanation over the window the control is in.</summary>
    public static Task ShowAsync(Control source, AiAssistantLimitsText limits) =>
        TopLevel.GetTopLevel(source) is Window owner
            ? new AiAssistantLimitsDialog { DataContext = limits }.ShowDialog(owner)
            : Task.CompletedTask;

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
