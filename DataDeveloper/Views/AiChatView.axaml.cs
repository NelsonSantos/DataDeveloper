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
using Avalonia.Media;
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
        {
            _viewModel.Messages.CollectionChanged -= OnMessagesChanged;
            _viewModel.ModelListsChanged -= BuildModelMenu;
        }

        _viewModel = DataContext as AiChatViewModel;
        if (_viewModel is not null)
        {
            BuildModelMenu();
            _viewModel.Messages.CollectionChanged += OnMessagesChanged;
            _viewModel.ModelListsChanged += BuildModelMenu;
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

    private sealed record ModelChoice(AiProviderType ProviderType, string ModelId);

    // Built from the providers' capabilities whenever the chat or its provider changes. Items must exist before the menu
    // opens: an empty MenuFlyout shows up as a thin empty line. With several providers each one is an item whose
    // submenu holds its models; with one, its models are listed directly.
    private void BuildModelMenu()
    {
        if (ModelButton.Flyout is not MenuFlyout menu || _viewModel is null)
            return;

        menu.Items.Clear();
        var providers = _viewModel.Providers;
        if (providers.Count == 1)
        {
            AddModelItems(menu.Items, providers[0], otherHeader: "Other model...");
            CheckCurrentModel(menu.Items);
            return;
        }

        foreach (var provider in providers)
        {
            // Why it can't be used, or what choosing one of its models does.
            var unavailable = _viewModel.DescribeUnavailable(provider);
            var note = unavailable ?? (_viewModel.StartsNewChat(provider.ProviderType) ? "starts a new chat" : null);
            var item = new MenuItem
            {
                Header = note is null ? provider.DisplayName : $"{provider.DisplayName} ({note})",
                Tag = provider.ProviderType,
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "Provider",
                IsChecked = provider.ProviderType == _viewModel.ProviderType,
                IsEnabled = unavailable is null
            };

            if (unavailable is null)
            {
                AddModelItems(item.Items, provider, otherHeader: $"Other {provider.DisplayName} model...");
                CheckCurrentModel(item.Items);
            }

            menu.Items.Add(item);
        }
    }

    private void AddModelItems(ItemCollection items, AiProviderInfo provider, string otherHeader)
    {
        var models = _viewModel!.ModelsOf(provider.ProviderType);
        items.Add(CreateModelItem("CLI default", provider.ProviderType, string.Empty));
        if (models.Count > 0)
            items.Add(new Separator());

        foreach (var option in models)
            items.Add(CreateModelItem(option.Label, provider.ProviderType, option.Id, option.Description));

        // A model the CLI no longer lists (or one typed by the user) stays the chat's model, shown with its provider.
        var current = _viewModel.Model?.Trim();
        if (provider.ProviderType == _viewModel.ProviderType && !string.IsNullOrEmpty(current) &&
            !models.Any(option => string.Equals(option.Id, current, StringComparison.OrdinalIgnoreCase)))
            items.Add(CreateModelItem(current, provider.ProviderType, current));

        items.Add(new Separator());
        var other = new MenuItem { Header = otherHeader, Tag = new OtherModel(provider.ProviderType) };
        other.Click += OnOtherModelClick;
        items.Add(other);
    }

    private sealed record OtherModel(AiProviderType ProviderType);

    private MenuItem CreateModelItem(string header, AiProviderType providerType, string id, string? description = null)
    {
        var item = new MenuItem
        {
            Header = header,
            Tag = new ModelChoice(providerType, id),
            ToggleType = MenuItemToggleType.Radio,
            GroupName = $"Model-{providerType}"
        };
        if (!string.IsNullOrWhiteSpace(description))
            ToolTip.SetTip(item, description);
        item.Click += OnModelItemClick;
        return item;
    }

    // Rebuilt on opening so availability and "starts a new chat" are current. Lists of models older than the catalog's
    // limit are read again, and the menu is rebuilt when they arrive.
    private void OnModelMenuOpening(object? sender, EventArgs e)
    {
        BuildModelMenu();
        _viewModel?.RefreshModels();
    }

    // The check mark follows the chat's model, including one typed by the user (which matches no item).
    private void CheckCurrentModel(ItemCollection items)
    {
        var current = _viewModel?.Model?.Trim() ?? string.Empty;
        foreach (var item in items.OfType<MenuItem>())
        {
            if (item.Tag is ModelChoice choice)
                item.IsChecked = choice.ProviderType == _viewModel?.ProviderType &&
                                 string.Equals(choice.ModelId, current, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnModelItemClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && sender is MenuItem { Tag: ModelChoice choice })
            _viewModel.SelectModel(choice.ProviderType, choice.ModelId);
    }

    private void OnOtherModelClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is null || sender is not MenuItem { Tag: OtherModel other })
            return;

        _viewModel.BeginCustomModel(other.ProviderType);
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

    // Enter confirms the typed model; Escape closes the popup without changing the model.
    private void OnCustomModelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;

        e.Handled = true;
        if (e.Key == Key.Enter)
            _viewModel?.CommitCustomModel();
        if (Resources["CustomModelFlyout"] is Flyout flyout)
            flyout.Hide();
    }

    private void OnCustomModelDone(object? sender, RoutedEventArgs e)
    {
        _viewModel?.CommitCustomModel();
        if (Resources["CustomModelFlyout"] is Flyout flyout)
            flyout.Hide();
    }

    // Opening the usage also reads the account's windows again when the ones shown are old.
    private void OnUsageOpened(object? sender, EventArgs e)
    {
        if (sender is Flyout { Content: Control content })
            PreparePopup(content);
        _viewModel?.RefreshRateLimits();
    }

    private async void OnShowLimitsClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null)
            await AiAssistantLimitsDialog.ShowAsync(this, _viewModel.AssistantLimits);
    }

    private async void OnOpenUsageClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            if (_viewModel?.UsagePage is { } page)
                await topLevel.Launcher.LaunchUriAsync(page);
        }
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
