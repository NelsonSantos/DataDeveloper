using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Threading.Tasks;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using AvaloniaEdit;
using AvaloniaEdit.Search;
using DataDeveloper.Core;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.EventAggregators;
using DataDeveloper.Interfaces;
using DataDeveloper.NextGrid.UI;
using DataDeveloper.Services;
using DataDeveloper.Views;
using ReactiveUI;
using ReactiveUI.Reactive;
using Microsoft.Extensions.DependencyInjection;
using ReactiveUI.SourceGenerators;

namespace DataDeveloper.ViewModels;

public partial class MainWindowViewModel : ViewModelBase
{
    private readonly IServiceProvider _serviceProvider;
    private readonly IConnectionDialogService _connectionDialogService;
    private readonly IEventAggregatorService _eventAggregatorService;
    private readonly IDialogService _dialogService;
    private readonly IReleaseUpdateService _releaseUpdateService;
    private readonly IGenerateGuidWindowService _generateGuidWindowService;
    private readonly ISchemaCompareDialogService _schemaCompareDialogService;
    private readonly IFileImportDialogService _fileImportDialogService;
    private readonly IPreferencesDialogService _preferencesDialogService;
    private readonly IRecentFilesService _recentFilesService;
    private const int MaxRecentFiles = 20;
    private const int MaxRecentConnections = 10;
    private readonly IRecentConnectionsService _recentConnectionsService;
    private readonly KeyModifiers _primaryShortcutModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    private TextEditor? _activeEditor;
    private DatabaseType _activeDatabaseType;
    private NextGridControl? _activeGrid;
    private ClipboardFocusTarget _clipboardFocusTarget = ClipboardFocusTarget.None;

    private enum ClipboardFocusTarget
    {
        None,
        Editor,
        Grid
    }

    public MainWindowViewModel(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
        _connectionDialogService = _serviceProvider.GetRequiredService<IConnectionDialogService>();
        _eventAggregatorService = _serviceProvider.GetRequiredService<IEventAggregatorService>();
        _dialogService = _serviceProvider.GetRequiredService<IDialogService>();
        _releaseUpdateService = _serviceProvider.GetRequiredService<IReleaseUpdateService>();
        _generateGuidWindowService = _serviceProvider.GetRequiredService<IGenerateGuidWindowService>();
        _schemaCompareDialogService = _serviceProvider.GetRequiredService<ISchemaCompareDialogService>();
        _fileImportDialogService = _serviceProvider.GetRequiredService<IFileImportDialogService>();
        _preferencesDialogService = _serviceProvider.GetRequiredService<IPreferencesDialogService>();
        _recentFilesService = _serviceProvider.GetRequiredService<IRecentFilesService>();

        foreach (var file in _recentFilesService.Load().Take(MaxRecentFiles))
            RecentFiles.Add(file);

        _recentConnectionsService = _serviceProvider.GetRequiredService<IRecentConnectionsService>();
        foreach (var connectionId in _recentConnectionsService.Load().Take(MaxRecentConnections))
            RecentConnectionIds.Add(connectionId);

        _eventAggregatorService.Subscribe<ShowCursorDataEvent>(this, ShowCursorDataEvent);
        _eventAggregatorService.Subscribe<ShowExecutionStatusEvent>(this, ShowExecutionStatusEvent);

        this.NewWindowCommand = ReactiveCommand.Create(NewWindow);
        this.NewConnectionCommand = ReactiveCommand.CreateFromTask<StyledElement>(NewConnection);
        this.CloseTabConnectionCommand = ReactiveCommand.CreateFromTask<TabConnectionViewModel, bool>(CloseTabConnection);
        
        this.NewQueryTabCommand = ReactiveCommand.CreateFromTask(NewQueryTab, this.WhenAnyValue(vm => vm.HasConnections));
        this.OpenFileCommand = ReactiveCommand.CreateFromTask(OpenFile, this.WhenAnyValue(vm => vm.HasConnections));
        this.SaveCurrentEditorTabCommand = ReactiveCommand.CreateFromTask(() => SaveCurrentEditorTab(), this.WhenAnyValue(vm => vm.HasEditor));
        this.SaveAsCurrentEditorTabCommand = ReactiveCommand.CreateFromTask(() => SaveCurrentEditorTab(isSaveAs: true), this.WhenAnyValue(vm => vm.HasEditor));
        this.RevealCurrentFileCommand = ReactiveCommand.CreateFromTask(RevealCurrentFile, this.WhenAnyValue(vm => vm.HasCurrentFile));
        this.OpenRecentFileCommand = ReactiveCommand.CreateFromTask<string>(OpenRecentFile);
        this.ClearRecentFilesCommand = ReactiveCommand.Create(ClearRecentFiles);
        this.AboutCommand = ReactiveCommand.CreateFromTask(ShowAboutAsync);
        this.PreferencesCommand = ReactiveCommand.CreateFromTask<StyledElement>(ShowPreferences);
        this.GenerateGuidCommand = ReactiveCommand.Create<StyledElement>(GenerateGuid);
        this.CompareSchemasCommand = ReactiveCommand.CreateFromTask<StyledElement>(CompareSchemas);
        this.ImportFileCommand = ReactiveCommand.CreateFromTask<StyledElement>(ImportFile);
        this.CutCommand = ReactiveCommand.Create(Cut, this.WhenAnyValue(vm => vm.CanCut));
        this.CopyCommand = ReactiveCommand.CreateFromTask(Copy, this.WhenAnyValue(vm => vm.CanCopy));
        this.PasteCommand = ReactiveCommand.Create(Paste, this.WhenAnyValue(vm => vm.CanPaste));
        this.UndoCommand = ReactiveCommand.Create(Undo, this.WhenAnyValue(vm => vm.CanUndo));
        this.RedoCommand = ReactiveCommand.Create(Redo, this.WhenAnyValue(vm => vm.CanRedo));
        this.FindCommand = ReactiveCommand.Create(Find, this.WhenAnyValue(vm => vm.HasActiveEditor));
        this.ReplaceCommand = ReactiveCommand.Create(Replace, this.WhenAnyValue(vm => vm.HasActiveEditor));
        this.UpperCommand = ReactiveCommand.Create(Upper, this.WhenAnyValue(vm => vm.HasSelection));
        this.LowerCommand = ReactiveCommand.Create(Lower, this.WhenAnyValue(vm => vm.HasSelection));
        this.BeautifyCommand = ReactiveCommand.Create(Beautify, this.WhenAnyValue(vm => vm.HasActiveEditor));
        this.IndentCommand = ReactiveCommand.Create(Indent, this.WhenAnyValue(vm => vm.HasActiveEditor));
        this.UnindentCommand = ReactiveCommand.Create(Unindent, this.WhenAnyValue(vm => vm.HasActiveEditor));
        this.CommentCommand = ReactiveCommand.Create(Comment, this.WhenAnyValue(vm => vm.HasSelection));
        this.UncommentCommand = ReactiveCommand.Create(Uncomment, this.WhenAnyValue(vm => vm.HasSelection));
        
        this.WhenAnyValue(vm => vm.SelectedTabConnectionIndex).Subscribe(_ => OnSelectedTabConnectionIndexChanged());
    }

    // The selected indexes can briefly point past the end while a tab is being removed (Dock unloads a closed
    // editor's view in the middle of the removal, and that view asks for the current editor).
    private TabQueryEditorViewModel? GetCurrentTabQueryEditorViewModel()
    {
        if (SelectedTabConnectionIndex < 0 || SelectedTabConnectionIndex >= Connections.Count)
            return null;

        var connection = this.Connections[this.SelectedTabConnectionIndex];
        var editorIndex = connection.SelectedEditor;

        return editorIndex >= 0 && editorIndex < connection.QueryEditors.Count
            ? connection.QueryEditors[editorIndex]
            : null;
    }

    private async Task SaveCurrentEditorTab(bool isSaveAs = false)
    {
        if (GetCurrentTabQueryEditorViewModel() is not { } queryEditor)
            return;

        var connection = this.Connections[this.SelectedTabConnectionIndex];
        var saved = await connection.SaveChanges(queryEditor, isSaveAs);
        this.RaisePropertyChanged(nameof(HasCurrentFile));

        if (saved && !string.IsNullOrWhiteSpace(queryEditor.File))
            AddRecentFile(queryEditor.File);
    }

    private Task RevealCurrentFile()
    {
        var queryEditor = GetCurrentTabQueryEditorViewModel();
        return string.IsNullOrWhiteSpace(queryEditor?.File)
            ? Task.CompletedTask
            : FileExplorerLauncher.RevealAsync(queryEditor.File);
    }

    private async Task OpenRecentFile(string filePath)
    {
        if (!HasConnections)
            return;

        if (!File.Exists(filePath))
        {
            RemoveRecentFile(filePath);
            await _dialogService.ShowMessageAsync($"The file \"{filePath}\" no longer exists.", "File not found");
            return;
        }

        await this.Connections[this.SelectedTabConnectionIndex].AddQueryEditorCommand.Execute(filePath).ToTask();
        AddRecentFile(filePath);
    }

    private void ClearRecentFiles()
    {
        RecentFiles.Clear();
        this.RaisePropertyChanged(nameof(HasRecentFiles));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));
        _recentFilesService.Save(RecentFiles);
    }

    private void AddRecentFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        RecentFiles.Remove(filePath);
        RecentFiles.Insert(0, filePath);

        while (RecentFiles.Count > MaxRecentFiles)
            RecentFiles.RemoveAt(RecentFiles.Count - 1);

        this.RaisePropertyChanged(nameof(HasRecentFiles));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));
        _recentFilesService.Save(RecentFiles);
    }

    private void RemoveRecentFile(string filePath)
    {
        if (!RecentFiles.Remove(filePath))
            return;

        this.RaisePropertyChanged(nameof(HasRecentFiles));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));
        _recentFilesService.Save(RecentFiles);
    }

    private async Task OpenFile()
    {
        if (!HasConnections)
            return;

        var fileToOpen = await _dialogService.ShowOpenFileAsync();
        if (fileToOpen != null)
        {
            await this.Connections[this.SelectedTabConnectionIndex].AddQueryEditorCommand.Execute(fileToOpen).ToTask();
            AddRecentFile(fileToOpen);
        }

    }

    private async Task NewQueryTab()
    {
        if (!HasConnections)
            return;

        await this.Connections[this.SelectedTabConnectionIndex].AddQueryEditorCommand.Execute().ToTask();
    }

    /// <summary>Opens the switcher, or moves its highlight when it is already open (Ctrl+Tab / Ctrl+Shift+Tab).</summary>
    public void ShowSwitcher(int step)
    {
        if (Switcher is { } switcher)
        {
            switcher.Move(step);
            return;
        }

        if (!HasConnections)
            return;

        Switcher = new QuerySwitcherViewModel(Connections, SelectedTabConnectionIndex, step, CommitSwitcher, CloseSwitcher);
    }

    public void CloseSwitcher() => Switcher = null;

    private void CommitSwitcher(QuerySwitcherViewModel switcher)
    {
        if (!ReferenceEquals(Switcher, switcher))
            return;

        Switcher = null;
        if (switcher.SelectedConnection is not { } connection)
            return;

        SelectedTabConnectionIndex = Connections.IndexOf(connection);
        if (switcher.SelectedEditor is { } editor && connection.QueryEditors.IndexOf(editor) is var index and >= 0)
            connection.SelectedEditor = index;
    }

    private async Task<bool> CloseTabConnection(TabConnectionViewModel connection)
    {
        connection.SuspendAutosave();
        connection.PersistSessionSnapshot();

        var count = connection.QueryEditors.Count;
        var countClosed = 0;
        for (var indexQueryEditor = count - 1; indexQueryEditor >= 0; indexQueryEditor--)
        {
            connection.SelectedEditor = indexQueryEditor;
            await Task.Delay(100);
            var queryEditor = connection.QueryEditors[indexQueryEditor];
            if (!(await connection.CloseTabQueryEditor(queryEditor, showDialog: false, persistSession: true)))
                break;
            countClosed++;
        }

        if (countClosed == count)
        {
            connection.CancelAiRequests();
            Connections.Remove(connection);
            connection.ReleaseTunnel();
        }
        else
            connection.ResumeAutosave();

        this.RaisePropertyChanged(nameof(HasConnections));
        this.RaisePropertyChanged(nameof(HasEditor));
        this.RaisePropertyChanged(nameof(HasCurrentFile));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));

        return countClosed == count;
    }

    public ReactiveCommand<Unit, Unit> NewWindowCommand { get; }
    public ReactiveCommand<Unit, Unit> NewQueryTabCommand { get; }
    public ReactiveCommand<Unit, Unit> OpenFileCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveCurrentEditorTabCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveAsCurrentEditorTabCommand { get; }
    public ReactiveCommand<Unit, Unit> RevealCurrentFileCommand { get; }
    public ReactiveCommand<string, Unit> OpenRecentFileCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearRecentFilesCommand { get; }
    public ObservableCollection<string> RecentFiles { get; } = new();

    /// <summary>Ids of the most recently opened connections, most recent first.</summary>
    public ObservableCollection<Guid> RecentConnectionIds { get; } = new();

    public bool HasRecentFiles => RecentFiles.Count > 0;

    public bool CanOpenRecentFiles => HasRecentFiles && HasConnections;
    public ReactiveCommand<Unit, Unit> AboutCommand { get; }
    public ReactiveCommand<StyledElement, Unit> PreferencesCommand { get; }
    public ReactiveCommand<StyledElement, Unit> GenerateGuidCommand { get; }
    public ReactiveCommand<StyledElement, Unit> CompareSchemasCommand { get; }
    public ReactiveCommand<StyledElement, Unit> ImportFileCommand { get; }
    public ReactiveCommand<Unit, Unit> CutCommand { get; }
    public ReactiveCommand<Unit, Unit> CopyCommand { get; }
    public ReactiveCommand<Unit, Unit> PasteCommand { get; }
    public ReactiveCommand<Unit, Unit> UndoCommand { get; }
    public ReactiveCommand<Unit, Unit> RedoCommand { get; }
    public ReactiveCommand<Unit, Unit> FindCommand { get; }
    public ReactiveCommand<Unit, Unit> ReplaceCommand { get; }
    public ReactiveCommand<Unit, Unit> UpperCommand { get; }
    public ReactiveCommand<Unit, Unit> LowerCommand { get; }
    public ReactiveCommand<Unit, Unit> BeautifyCommand { get; }
    public ReactiveCommand<Unit, Unit> IndentCommand { get; }
    public ReactiveCommand<Unit, Unit> UnindentCommand { get; }
    public ReactiveCommand<Unit, Unit> CommentCommand { get; }
    public ReactiveCommand<Unit, Unit> UncommentCommand { get; }
    public ReactiveCommand<TabConnectionViewModel, bool> CloseTabConnectionCommand { get; }
    public ReactiveCommand<StyledElement, Unit> NewConnectionCommand { get; }
    public ObservableCollection<TabConnectionViewModel> Connections { get; } =  new();
    [Reactive] private int _selectedTabConnectionIndex;

    /// <summary>The Ctrl+Tab switcher while it is open.</summary>
    [Reactive(SetModifier = AccessModifier.Private)] private QuerySwitcherViewModel? _switcher;
    [Reactive] private int _cursorOffSet;
    [Reactive] private int _cursorLine;
    [Reactive] private int _cursorColumn;
    [Reactive] private bool _isExecutionStatusVisible;
    [Reactive] private string _executionStatusMessage = string.Empty;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _hasActiveEditor;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _hasSelection;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _canCut;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _canCopy;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _canPaste;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _canUndo;
    [Reactive(SetModifier = AccessModifier.Private)] private bool _canRedo;
    public KeyGesture OpenFileGesture => CreatePrimaryGesture(Key.O);
    public KeyGesture SaveGesture => CreatePrimaryGesture(Key.S);
    public KeyGesture SaveAsGesture => CreatePrimaryGesture(Key.S, KeyModifiers.Shift);
    public KeyGesture NewQueryTabGesture => CreatePrimaryGesture(Key.T);
    public KeyGesture CutGesture => CreatePrimaryGesture(Key.X);
    public KeyGesture CopyGesture => CreatePrimaryGesture(Key.C);
    public KeyGesture PasteGesture => CreatePrimaryGesture(Key.V);
    public KeyGesture UndoGesture => CreatePrimaryGesture(Key.Z);
    public KeyGesture RedoGesture => CreatePrimaryGesture(Key.Y);
    public KeyGesture FindGesture => CreatePrimaryGesture(Key.F);
    public KeyGesture ReplaceGesture => CreatePrimaryGesture(Key.H);
    public KeyGesture UpperGesture => CreatePrimaryGesture(Key.U, KeyModifiers.Shift);
    public KeyGesture LowerGesture => CreatePrimaryGesture(Key.U);
    public KeyGesture BeautifyGesture => CreatePrimaryGesture(Key.B);
    public KeyGesture IndentGesture => new(Key.Tab);
    public KeyGesture UnindentGesture => new(Key.Tab, KeyModifiers.Shift);
    public KeyGesture CommentGesture => CreatePrimaryGesture(Key.K);
    public KeyGesture UncommentGesture => CreatePrimaryGesture(Key.K, KeyModifiers.Shift);
    public bool UsesMacShortcuts => OperatingSystem.IsMacOS();
    public bool ShowHelpMenu => !OperatingSystem.IsMacOS();

    // On macOS Preferences lives in the application menu (Cmd+,), like every native app.
    public bool ShowPreferencesMenu => !OperatingSystem.IsMacOS();

    public bool HasConnections
    {
        get => Connections.Any();
        set { }
    }

    public bool HasEditor
    {
        get => GetCurrentTabQueryEditorViewModel() != null;
        set { }
    }

    public bool HasCurrentFile
    {
        get
        {
            var file = GetCurrentTabQueryEditorViewModel()?.File;
            return !string.IsNullOrWhiteSpace(file) && File.Exists(file);
        }
        set { }
    }

    public string RevealInFileExplorerLabel
    {
        get
        {
            if (OperatingSystem.IsMacOS())
                return "Reveal in Finder";

            if (OperatingSystem.IsWindows())
                return "Show in Explorer";

            return "Open Containing Folder";
        }
    }

    private void OnSelectedTabConnectionIndexChanged()
    {
        if (!Connections.Any()) return;
        GetCurrentTabQueryEditorViewModel()?.ShowCursorData();
        this.RaisePropertyChanged(nameof(HasConnections));
        this.RaisePropertyChanged(nameof(HasEditor));
        this.RaisePropertyChanged(nameof(HasCurrentFile));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));
    }

    private void NewWindow()
    {
        var newWindow = (MainWindow)_serviceProvider.CreateScope().ServiceProvider.GetRequiredService<IMainWindow>();
        newWindow.Show();
    }

    private async Task ShowAboutAsync()
    {
        var version = ApplicationVersionHelper.GetCurrentVersion(typeof(MainWindowViewModel).Assembly);
        await _dialogService.ShowAboutAsync(version, () => _releaseUpdateService.CheckForUpdatesAsync());
    }

    private async Task ShowPreferences(StyledElement control)
    {
        await _preferencesDialogService.ShowAsync(control.TryGetParentWindow());
    }

    private void GenerateGuid(StyledElement control)
    {
        var window = ServicesExtensionMethods.GetParentWindow(control);
        _generateGuidWindowService.Show(window);
    }

    private async Task CompareSchemas(StyledElement control)
    {
        var window = ServicesExtensionMethods.GetParentWindow(control);
        await _schemaCompareDialogService.ShowDialogAsync(window);
    }

    private async Task ImportFile(StyledElement control)
    {
        var window = ServicesExtensionMethods.GetParentWindow(control);
        var usedConnection = await _fileImportDialogService.ShowDialogAsync(window);
        if (usedConnection is null)
            return;

        var tab = Connections.FirstOrDefault(connection => connection.ConnectionSettings.Id == usedConnection.Id);
        if (tab is not null)
            await tab.SchemaExplorer.RefreshSchemaAsync();
    }

    public void SetActiveEditor(TextEditor editor, DatabaseType databaseType)
    {
        _activeEditor = editor;
        _activeDatabaseType = databaseType;
        _clipboardFocusTarget = ClipboardFocusTarget.Editor;
        RefreshActiveEditorState();
    }

    public void ClearActiveEditor(TextEditor editor)
    {
        if (!ReferenceEquals(_activeEditor, editor))
            return;

        _activeEditor = null;
        if (_clipboardFocusTarget == ClipboardFocusTarget.Editor)
            _clipboardFocusTarget = ClipboardFocusTarget.None;

        RefreshActiveEditorState();
    }

    public void SetActiveGrid(NextGridControl grid)
    {
        _activeGrid = grid;
        _clipboardFocusTarget = ClipboardFocusTarget.Grid;
        RefreshActiveEditorState();
    }

    public void ClearActiveGrid(NextGridControl grid)
    {
        if (!ReferenceEquals(_activeGrid, grid))
            return;

        _activeGrid = null;
        if (_clipboardFocusTarget == ClipboardFocusTarget.Grid)
            _clipboardFocusTarget = ClipboardFocusTarget.None;

        RefreshActiveEditorState();
    }

    public void ClearActiveClipboardFocus()
    {
        _clipboardFocusTarget = ClipboardFocusTarget.None;
        RefreshActiveEditorState();
    }

    public void RefreshActiveEditorState()
    {
        var isEditorFocus = _clipboardFocusTarget == ClipboardFocusTarget.Editor;
        var isGridFocus = _clipboardFocusTarget == ClipboardFocusTarget.Grid;

        HasActiveEditor = isEditorFocus && _activeEditor is not null;
        HasSelection = isEditorFocus && _activeEditor?.SelectionLength > 0;
        CanCut = isEditorFocus && _activeEditor?.CanCut == true;
        CanCopy = isGridFocus ? _activeGrid?.CanCopy == true : isEditorFocus && _activeEditor?.CanCopy == true;
        CanPaste = isEditorFocus && _activeEditor is not null;
        CanUndo = isEditorFocus && _activeEditor?.CanUndo == true;
        CanRedo = isEditorFocus && _activeEditor?.CanRedo == true;
        this.RaisePropertyChanged(nameof(HasEditor));
        this.RaisePropertyChanged(nameof(HasConnections));
        this.RaisePropertyChanged(nameof(HasCurrentFile));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));
    }

    private void Cut()
    {
        if (_activeEditor?.CanCut == true)
            _activeEditor.Cut();

        RefreshActiveEditorState();
    }

    private async Task Copy()
    {
        if (_clipboardFocusTarget == ClipboardFocusTarget.Grid && _activeGrid?.CanCopy == true)
            await _activeGrid.CopySelectionAsync();
        else if (_activeEditor?.CanCopy == true)
            _activeEditor.Copy();
    }

    private void Paste()
    {
        if (_activeEditor?.CanPaste == true)
            _activeEditor.Paste();
    }

    private void Undo()
    {
        if (_activeEditor?.CanUndo == true)
            _activeEditor.Undo();

        RefreshActiveEditorState();
    }

    private void Redo()
    {
        if (_activeEditor?.CanRedo == true)
            _activeEditor.Redo();

        RefreshActiveEditorState();
    }

    private void Find()
    {
        if (_activeEditor is null)
            return;

        var panel = SearchPanel.Install(_activeEditor);
        InitializeSearchPattern(_activeEditor, panel);
        panel.IsReplaceMode = false;
        panel.Open();
        panel.Reactivate();
    }

    private void Replace()
    {
        if (_activeEditor is null)
            return;

        var panel = SearchPanel.Install(_activeEditor);
        InitializeSearchPattern(_activeEditor, panel);
        panel.IsReplaceMode = true;
        panel.Open();
        panel.Reactivate();
    }

    private void Upper()
    {
        if (_activeEditor is null)
            return;

        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.ToUpper(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength));
    }

    private void Lower()
    {
        if (_activeEditor is null)
            return;

        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.ToLower(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength));
    }

    private void Beautify()
    {
        if (_activeEditor is null)
            return;

        var indentation = GetIndentation(_activeEditor);
        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.Beautify(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength, indentation, _activeDatabaseType));
    }

    private void Indent()
    {
        if (_activeEditor is null)
            return;

        var indentation = GetIndentation(_activeEditor);
        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.Indent(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength, indentation));
    }

    private void Unindent()
    {
        if (_activeEditor is null)
            return;

        var indentation = GetIndentation(_activeEditor);
        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.Unindent(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength, indentation));
    }

    private void Comment()
    {
        if (_activeEditor is null)
            return;

        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.Comment(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength));
    }

    private void Uncomment()
    {
        if (_activeEditor is null)
            return;

        ApplyTextEdit(_activeEditor, SqlEditorTextOperations.Uncomment(_activeEditor.Text ?? string.Empty, _activeEditor.SelectionStart, _activeEditor.SelectionLength));
    }

    private async Task NewConnection(StyledElement control)
    {
        try
        {
            await Task.Delay(100);
            var window = ServicesExtensionMethods.GetParentWindow(control);
            var connectionSettings = await _connectionDialogService.ShowDialogAsync(window);

            if (connectionSettings is not null)
                OpenConnection(connectionSettings);
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
        }
    }

    /// <summary>Shows the connection's tab, opening it first when it is not open yet.</summary>
    public void OpenConnection(IConnectionSettings connectionSettings)
    {
        var existingIndex = FindConnectionIndex(Connections, connectionSettings.Id);

        if (existingIndex >= 0)
        {
            SelectedTabConnectionIndex = existingIndex;
        }
        else
        {
            var tab = new TabConnectionViewModel(connectionSettings, true, _serviceProvider);
            Connections.Add(tab);
            SelectedTabConnectionIndex = Connections.Count - 1;
        }

        AddRecentConnection(connectionSettings.Id);
        this.RaisePropertyChanged(nameof(HasConnections));
        this.RaisePropertyChanged(nameof(HasEditor));
        this.RaisePropertyChanged(nameof(HasCurrentFile));
        this.RaisePropertyChanged(nameof(CanOpenRecentFiles));
    }

    /// <summary>Opens a saved connection (e.g. a recent one from the Dock menu), loading its password first.</summary>
    public async Task OpenSavedConnectionAsync(ConnectionSettings connectionSettings)
    {
        if (FindConnectionIndex(Connections, connectionSettings.Id) < 0)
        {
            var repository = _serviceProvider.GetRequiredService<IConnectionSettingsRepository>();
            await Task.Run(() => repository.LoadPassword(connectionSettings));
        }

        OpenConnection(connectionSettings);
    }

    public void ClearRecentConnections()
    {
        RecentConnectionIds.Clear();
        _recentConnectionsService.Save(RecentConnectionIds);
    }

    private void AddRecentConnection(Guid connectionId)
    {
        RecentConnectionIds.Remove(connectionId);
        RecentConnectionIds.Insert(0, connectionId);

        while (RecentConnectionIds.Count > MaxRecentConnections)
            RecentConnectionIds.RemoveAt(RecentConnectionIds.Count - 1);

        _recentConnectionsService.Save(RecentConnectionIds);
    }

    public static int FindConnectionIndex(IReadOnlyList<TabConnectionViewModel> connections, Guid connectionId)
    {
        for (var i = 0; i < connections.Count; i++)
        {
            if (connections[i].ConnectionSettings.Id == connectionId)
                return i;
        }

        return -1;
    }
    
    private void ShowCursorDataEvent(ShowCursorDataEvent message)
    {
        this.CursorOffSet = message.CursorOffSet;
        this.CursorLine = message.CursorLine;
        this.CursorColumn = message.CursorColumn;
    }

    private void ShowExecutionStatusEvent(ShowExecutionStatusEvent message)
    {
        IsExecutionStatusVisible = message.IsVisible;
        ExecutionStatusMessage = message.Message;
    }

    private static void InitializeSearchPattern(TextEditor editor, SearchPanel panel)
    {
        if (!string.IsNullOrWhiteSpace(editor.SelectedText))
            panel.SearchPattern = editor.SelectedText;
    }

    private static string GetIndentation(TextEditor editor)
    {
        var options = editor.Options;
        if (options.ConvertTabsToSpaces)
            return new string(' ', Math.Max(1, options.IndentationSize));

        return string.IsNullOrEmpty(options.IndentationString)
            ? "\t"
            : options.IndentationString;
    }

    private static void ApplyTextEdit(TextEditor editor, TextEditResult? edit)
    {
        if (edit is null || editor.Document is null)
            return;

        using (editor.Document.RunUpdate())
        {
            editor.Document.Replace(edit.Value.ReplaceStart, edit.Value.ReplaceLength, edit.Value.ReplacementText);
        }

        if (edit.Value.SelectionLength == 0)
        {
            editor.SelectionLength = 0;
            editor.SelectionStart = edit.Value.SelectionStart;
            editor.Focus();
            return;
        }

        editor.Select(edit.Value.SelectionStart, edit.Value.SelectionLength);
        editor.Focus();
    }

    private KeyGesture CreatePrimaryGesture(Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        return new KeyGesture(key, _primaryShortcutModifier | modifiers);
    }

    public bool HasPrimaryShortcutModifier(KeyEventArgs e)
    {
        return e.KeyModifiers.HasFlag(_primaryShortcutModifier);
    }
}
