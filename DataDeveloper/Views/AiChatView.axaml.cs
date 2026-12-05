using DataDeveloper.Data.Ai;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DataDeveloper.Data.Models;
using DataDeveloper.Services;
using DataDeveloper.ViewModels;

namespace DataDeveloper.Views;

public partial class AiChatView : UserControl
{
    private AiChatViewModel? _viewModel;
    private Flyout? _chatListFlyout;

    public AiChatView()
    {
        InitializeComponent();

        // The TextBox handles Enter itself (new line) before a bubbling KeyDown reaches us, so listen while tunnelling.
        DraftBox.AddHandler(KeyDownEvent, OnDraftKeyDown, RoutingStrategies.Tunnel);

        BuildModelMenu();

        GotFocus += OnDescendantGotFocus;
    }

    // The window's Cut/Copy/Paste/Undo shortcuts act on the last SQL editor or results grid. When focus moves to a text
    // of the chat they have to let go, so that text handles its own clipboard. Buttons don't take them over: after
    // "Insert in editor", Cmd/Ctrl+Z still undoes the insertion.
    private void OnDescendantGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.Source is TextBox or SelectableTextBlock)
            (this.TryGetParentWindow()?.DataContext as MainWindowViewModel)?.ClearActiveClipboardFocus();
    }

    // Popups are outside this control's tree: neither their focus events nor their DataContext come from it.
    private void PreparePopup(Control content)
    {
        content.DataContext = _viewModel;
        content.RemoveHandler(GotFocusEvent, OnDescendantGotFocus);
        content.AddHandler(GotFocusEvent, OnDescendantGotFocus);
    }

    // A single-line box silently drops a paste that starts with a line break (and cuts the rest at the first one), as
    // text copied from the chat often has them: paste it as one line instead.
    private async void OnPasteIntoSingleLine(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox box || TopLevel.GetTopLevel(box)?.Clipboard is not { } clipboard)
            return;

        e.Handled = true;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrWhiteSpace(text))
            return;

        box.SelectedText = string.Join(" ", text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
    }

    protected override void OnDataContextChanged(System.EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_viewModel is not null)
            _viewModel.Messages.CollectionChanged -= OnMessagesChanged;

        _viewModel = DataContext as AiChatViewModel;
        if (_viewModel is not null)
        {
            _viewModel.Messages.CollectionChanged += OnMessagesChanged;
            Dispatcher.UIThread.Post(MessagesScroller.ScrollToEnd, DispatcherPriority.Background);
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add)
            Dispatcher.UIThread.Post(MessagesScroller.ScrollToEnd, DispatcherPriority.Background);
    }

    // Enter sends (Shift+Enter adds a line), or - when the user chose it - Cmd/Ctrl+Enter sends and Enter adds a line.
    private void OnDraftKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _viewModel is null)
            return;

        var sendModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var shouldSend = _viewModel.SendWithModifier
            ? e.KeyModifiers.HasFlag(sendModifier)
            : !e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        if (!shouldSend)
            return;

        e.Handled = true;
        ICommand send = _viewModel.SendCommand;
        if (send.CanExecute(null))
            send.Execute(null);
    }

    private void OnSendModeMenuOpened(object? sender, EventArgs e)
    {
        EnterModeItem.IsChecked = _viewModel?.SendWithModifier != true;
        ModifierModeItem.IsChecked = _viewModel?.SendWithModifier == true;
    }

    private void OnEnterModeClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.SendWithModifier = false;
    }

    private void OnModifierModeClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.SendWithModifier = true;
    }

    // Built once from AiChatViewModel.ModelOptions, so the list lives in a single place. Items must exist before the
    // menu opens: an empty MenuFlyout shows up as a thin empty line.
    private void BuildModelMenu()
    {
        if (ModelButton.Flyout is not MenuFlyout menu)
            return;

        menu.Items.Add(CreateModelItem("CLI default", string.Empty));
        menu.Items.Add(new Separator());

        foreach (var option in AiChatViewModel.ModelOptions)
            menu.Items.Add(CreateModelItem(option.Label, option.Id));

        menu.Items.Add(new Separator());
        var other = new MenuItem { Header = "Other model..." };
        other.Click += OnOtherModelClick;
        menu.Items.Add(other);
    }

    private MenuItem CreateModelItem(string header, string id)
    {
        var item = new MenuItem { Header = header, Tag = id, ToggleType = MenuItemToggleType.Radio, GroupName = "Model" };
        item.Click += OnModelItemClick;
        return item;
    }

    // The check mark follows the current model, including one typed by the user (which matches no item).
    private void OnModelMenuOpening(object? sender, EventArgs e)
    {
        if (_viewModel is null || sender is not MenuFlyout menu)
            return;

        var current = _viewModel.Model?.Trim() ?? string.Empty;
        foreach (var item in menu.Items.OfType<MenuItem>().Where(i => i.Tag is string))
            item.IsChecked = string.Equals((string)item.Tag!, current, StringComparison.OrdinalIgnoreCase);
    }

    private void OnModelItemClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { Tag: string id })
            _viewModel.Model = id;
    }

    private void OnOtherModelClick(object? sender, RoutedEventArgs e)
    {
        if (Resources["CustomModelFlyout"] is Flyout flyout)
            flyout.ShowAt(ModelButton);
    }

    private void OnCustomModelOpened(object? sender, EventArgs e)
    {
        if (sender is not Flyout { Content: Control content })
            return;

        PreparePopup(content);
        (content as StackPanel)?.Children.OfType<TextBox>().FirstOrDefault()?.Focus();
    }

    // Enter (or Tab, which just leaves the field) confirms the typed model and closes the popup.
    private void OnCustomModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;

        e.Handled = true;
        if (Resources["CustomModelFlyout"] is Flyout flyout)
            flyout.Hide();
    }

    private void OnCustomModelDone(object? sender, RoutedEventArgs e)
    {
        if (Resources["CustomModelFlyout"] is Flyout flyout)
            flyout.Hide();
    }

    private void OnUsageOpened(object? sender, EventArgs e)
    {
        if (sender is Flyout { Content: Control content })
            PreparePopup(content);
    }

    private async void OnOpenUsageClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { } topLevel)
            await topLevel.Launcher.LaunchUriAsync(ClaudeCodeAiProvider.ProviderCapabilities.UsagePage!);
    }

    private void OnChatListOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
            return;

        if (sender is Flyout { Content: Control content } flyout)
        {
            _chatListFlyout = flyout;
            PreparePopup(content);
        }

        _viewModel.RefreshChats();
    }

    // The inline rename box takes the keyboard as soon as it appears.
    private void OnChatRenameClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Visual button)
            return;

        var row = button.GetVisualAncestors().OfType<Control>().FirstOrDefault(c => c.Name == "ChatRow");
        var box = row?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(t => t.Name == "ChatRenameBox");
        if (box is null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Background);
    }

    private void OnChatFlyoutActionClick(object? sender, RoutedEventArgs e) => _chatListFlyout?.Hide();

    private void OnChatRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape) || (sender as Control)?.DataContext is not AiChatListItem item)
            return;

        e.Handled = true;
        Execute(e.Key == Key.Enter ? item.CommitRenameCommand : item.CancelRenameCommand);
    }

    private async void OnCopyCodeClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is AiMessageSegmentViewModel segment && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(segment.Text);
    }

    private async void OnAttachFileClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || TopLevel.GetTopLevel(this) is not { } topLevel)
            return;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Attach a text file",
            AllowMultiple = true,
            FileTypeFilter = [FilePickerFileTypes.All]
        });

        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is { } path)
                await _viewModel.AttachFileAsync(path);
        }
    }

    private void OnAttachWholeQueryClick(object? sender, RoutedEventArgs e) => Execute(_viewModel?.AttachWholeQueryCommand);

    private void OnAttachSelectionClick(object? sender, RoutedEventArgs e) => Execute(_viewModel?.AttachSelectionCommand);

    private static void Execute(ICommand? command)
    {
        if (command?.CanExecute(null) == true)
            command.Execute(null);
    }

    private void OnPickObjectsClick(object? sender, RoutedEventArgs e)
    {
        if (this.Resources["ObjectPickerFlyout"] is Flyout flyout)
            flyout.ShowAt(AddButton);
    }

    private async void OnObjectPickerOpened(object? sender, EventArgs e)
    {
        if (_viewModel is null)
            return;

        if (sender is Flyout { Content: Control content })
            PreparePopup(content);

        await _viewModel.LoadObjectChoicesAsync();
    }

    // Clicking a table adds it and keeps the popup open so several can be picked in a row.
    private void OnObjectSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox { SelectedItem: DbObjectRef selected } list || _viewModel is null)
            return;

        _viewModel.AttachObjects([selected]);
        list.SelectedItem = null;
    }
}
