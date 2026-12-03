using System;
using System.Linq;
using System.Reactive;
using System.Threading;
using System.Threading.Tasks;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Diagram;
using DataDeveloper.Enums;
using DataDeveloper.Interfaces;
using DataDeveloper.Models;
using DataDeveloper.Services;
using ReactiveUI;
using ReactiveUI.Reactive;

namespace DataDeveloper.ViewModels;

public enum TableDiagramTabState
{
    /// <summary>Reading the catalog or arranging the tables; the user can cancel.</summary>
    Loading,

    /// <summary>The connection has more tables than the limit and the user has to choose what to load.</summary>
    ConfirmLimit,

    Loaded,
    Error,
    Cancelled
}

/// <summary>
/// A table diagram opened as a document tab of a connection. It loads the tables in the background, reporting
/// progress the user can cancel, and asks before loading more tables than the limit.
/// </summary>
public sealed class TabTableDiagramViewModel : BaseTabContent
{
    private enum LimitChoice
    {
        Ask,
        UpToLimit,
        Everything
    }

    private readonly TableDiagramLoader _loader;
    private readonly IDiagramLayout _layout;
    private readonly Func<TableDiagram, Func<DiagramTable, DiagramSize>> _measureFactory;
    private readonly int _tableLimit;
    private readonly IDiagramViewStateStore? _viewStateStore;
    private readonly Guid _connectionId;
    private readonly TimeSpan _saveDelay;

    private DiagramViewState? _savedViewState;
    private bool _isViewStateRead;
    private bool _hasUnsavedViewState;
    private CancellationTokenSource? _pendingSave;

    private CancellationTokenSource? _cancellation;
    private int _runId;
    private LimitChoice _limitChoice = LimitChoice.Ask;

    private TableDiagramTabState _state = TableDiagramTabState.Loading;
    private string _progressText = string.Empty;
    private double _progressValue;
    private double _progressMaximum;
    private bool _isProgressIndeterminate = true;
    private string? _errorMessage;
    private int _totalTables;
    private string? _truncationNotice;
    private TableDiagram? _diagram;
    private DiagramLayoutResult? _layoutResult;

    public TabTableDiagramViewModel(
        TableDiagramScope scope,
        TableDiagramLoader loader,
        IDiagramLayout layout,
        IServiceProvider serviceProvider,
        Func<TableDiagram, Func<DiagramTable, DiagramSize>>? measureFactory = null,
        int tableLimit = TableDiagramLoader.DefaultMaxTables,
        IDiagramViewStateStore? viewStateStore = null,
        Guid connectionId = default,
        TimeSpan? saveDelay = null)
        : base(TabType.Diagram, scope.Title, canClose: true, serviceProvider)
    {
        Scope = scope;
        _loader = loader;
        _layout = layout;
        _measureFactory = measureFactory ?? TableDiagramCanvas.CreateMeasure;
        _tableLimit = tableLimit;
        _viewStateStore = viewStateStore;
        _connectionId = connectionId;
        _saveDelay = saveDelay ?? TimeSpan.FromMilliseconds(500);

        CancelCommand = ReactiveCommand.Create(Cancel);
        RefreshCommand = ReactiveCommand.CreateFromTask(RefreshAsync);
        LoadUpToLimitCommand = ReactiveCommand.CreateFromTask(LoadUpToLimitAsync);
        LoadAllCommand = ReactiveCommand.CreateFromTask(LoadAllAsync);
    }

    public TableDiagramScope Scope { get; }

    public int TableLimit => _tableLimit;

    public ReactiveCommand<Unit, Unit> CancelCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshCommand { get; }
    public ReactiveCommand<Unit, Unit> LoadUpToLimitCommand { get; }
    public ReactiveCommand<Unit, Unit> LoadAllCommand { get; }

    public TableDiagramTabState State
    {
        get => _state;
        private set
        {
            if (_state == value)
                return;

            this.RaiseAndSetIfChanged(ref _state, value);
            this.RaisePropertyChanged(nameof(IsLoading));
            this.RaisePropertyChanged(nameof(IsConfirmingLimit));
            this.RaisePropertyChanged(nameof(IsLoaded));
            this.RaisePropertyChanged(nameof(HasError));
            this.RaisePropertyChanged(nameof(IsCancelled));
            this.RaisePropertyChanged(nameof(IsEmpty));
            this.RaisePropertyChanged(nameof(HasTruncationNotice));
        }
    }

    public bool IsLoading => State == TableDiagramTabState.Loading;
    public bool IsConfirmingLimit => State == TableDiagramTabState.ConfirmLimit;
    public bool IsLoaded => State == TableDiagramTabState.Loaded && !IsEmpty;
    public bool HasError => State == TableDiagramTabState.Error;
    public bool IsCancelled => State == TableDiagramTabState.Cancelled;

    /// <summary>
    /// The diagram loaded, but there is nothing to draw.
    /// </summary>
    public bool IsEmpty => State == TableDiagramTabState.Loaded && (_diagram?.Tables.Count ?? 0) == 0;

    public string ProgressText
    {
        get => _progressText;
        private set => this.RaiseAndSetIfChanged(ref _progressText, value);
    }

    public double ProgressValue
    {
        get => _progressValue;
        private set => this.RaiseAndSetIfChanged(ref _progressValue, value);
    }

    public double ProgressMaximum
    {
        get => _progressMaximum;
        private set => this.RaiseAndSetIfChanged(ref _progressMaximum, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => this.RaiseAndSetIfChanged(ref _isProgressIndeterminate, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => this.RaiseAndSetIfChanged(ref _errorMessage, value);
    }

    /// <summary>
    /// The number of tables the connection has, known once the limit was exceeded or the load finished.
    /// </summary>
    public int TotalTables
    {
        get => _totalTables;
        private set
        {
            this.RaiseAndSetIfChanged(ref _totalTables, value);
            this.RaisePropertyChanged(nameof(LimitWarningText));
        }
    }

    public string LimitWarningText =>
        $"This connection has {TotalTables} tables. Drawing that many can be slow and hard to read. Load the first {_tableLimit}, or all {TotalTables}?";

    /// <summary>
    /// Set when only part of the tables was loaded because of the limit.
    /// </summary>
    public string? TruncationNotice
    {
        get => _truncationNotice;
        private set
        {
            this.RaiseAndSetIfChanged(ref _truncationNotice, value);
            this.RaisePropertyChanged(nameof(HasTruncationNotice));
        }
    }

    public bool HasTruncationNotice => IsLoaded && !string.IsNullOrEmpty(TruncationNotice);

    public TableDiagram? Diagram
    {
        get => _diagram;
        private set => this.RaiseAndSetIfChanged(ref _diagram, value);
    }

    public DiagramLayoutResult? LayoutResult
    {
        get => _layoutResult;
        private set => this.RaiseAndSetIfChanged(ref _layoutResult, value);
    }

    /// <summary>
    /// How the user left this diagram: read from the store on the first load, then kept up to date.
    /// </summary>
    public DiagramViewState? SavedViewState
    {
        get => _savedViewState;
        private set => this.RaiseAndSetIfChanged(ref _savedViewState, value);
    }

    /// <summary>
    /// Takes how the diagram is now and saves it shortly after the user stops changing it.
    /// </summary>
    public void UpdateViewState(DiagramViewState state)
    {
        SavedViewState = state;
        _hasUnsavedViewState = true;

        CancelPendingSave();
        _pendingSave = new CancellationTokenSource();
        _ = SaveLaterAsync(_pendingSave.Token);
    }

    /// <summary>
    /// Forgets how the user left the diagram, here and in the store.
    /// </summary>
    public void ResetViewState()
    {
        CancelPendingSave();
        _hasUnsavedViewState = false;
        SavedViewState = null;
        UseStore(store => store.Delete(_connectionId, Scope.StorageKey));
    }

    /// <summary>
    /// Saves now whatever is waiting to be saved.
    /// </summary>
    public void FlushViewState()
    {
        CancelPendingSave();
        if (!_hasUnsavedViewState || _savedViewState is not { } state)
            return;

        _hasUnsavedViewState = false;
        UseStore(store => store.Save(_connectionId, Scope.StorageKey, state));
    }

    private async Task SaveLaterAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(_saveDelay, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        FlushViewState();
    }

    private void CancelPendingSave()
    {
        _pendingSave?.Cancel();
        _pendingSave?.Dispose();
        _pendingSave = null;
    }

    private void ReadViewState()
    {
        if (_isViewStateRead)
            return;

        _isViewStateRead = true;
        UseStore(store => SavedViewState = store.Load(_connectionId, Scope.StorageKey));
    }

    // Remembering the layout is a convenience: a store that fails must not break the diagram.
    private void UseStore(Action<IDiagramViewStateStore> action)
    {
        if (_viewStateStore is null)
            return;

        try
        {
            action(_viewStateStore);
        }
        catch (Exception exception)
        {
            UnhandledErrorReporter.Log(exception, "Table diagram layout");
        }
    }

    /// <summary>
    /// "12 tables, 9 relationships" for a loaded diagram.
    /// </summary>
    public string Summary => _diagram is null
        ? string.Empty
        : $"{_diagram.Tables.Count} {(_diagram.Tables.Count == 1 ? "table" : "tables")}, {_diagram.Relationships.Count} {(_diagram.Relationships.Count == 1 ? "relationship" : "relationships")}";

    /// <summary>
    /// Loads the diagram, asking first when the connection has more tables than the limit.
    /// </summary>
    public Task StartAsync() => RunAsync();

    /// <summary>
    /// Loads the diagram again, with the same choice about the limit the user made before.
    /// </summary>
    public Task RefreshAsync() => RunAsync();

    /// <summary>
    /// Loads only the first tables, up to the limit.
    /// </summary>
    public Task LoadUpToLimitAsync()
    {
        _limitChoice = LimitChoice.UpToLimit;
        return RunAsync();
    }

    /// <summary>
    /// Loads every table, however many there are.
    /// </summary>
    public Task LoadAllAsync()
    {
        _limitChoice = LimitChoice.Everything;
        return RunAsync();
    }

    /// <summary>
    /// Stops the load in progress, or dismisses the question about the limit.
    /// </summary>
    public void Cancel()
    {
        if (_cancellation is { } cancellation)
            cancellation.Cancel();
        else if (State == TableDiagramTabState.ConfirmLimit)
            State = TableDiagramTabState.Cancelled;
    }

    /// <summary>
    /// Stops whatever is running because the tab was closed and saves how the diagram was left; nothing is
    /// reported after this.
    /// </summary>
    public void Close()
    {
        _runId++;
        _cancellation?.Cancel();
        FlushViewState();
    }

    private async Task RunAsync()
    {
        _cancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        var runId = ++_runId;

        ErrorMessage = null;
        TruncationNotice = null;
        ReportProgress(TableDiagramPhase.ListingTables, 0, 0);
        State = TableDiagramTabState.Loading;

        try
        {
            var diagram = await LoadDiagramAsync(runId, cancellation.Token);
            if (diagram is null || runId != _runId)
                return;

            SetIndeterminate("Arranging tables…");
            var layout = await _layout.LayoutAsync(diagram, _measureFactory(diagram), cancellation.Token);
            if (runId != _runId)
                return;

            ReadViewState();
            Diagram = diagram;
            LayoutResult = layout;
            this.RaisePropertyChanged(nameof(Summary));
            State = TableDiagramTabState.Loaded;
            this.RaisePropertyChanged(nameof(IsEmpty));
            this.RaisePropertyChanged(nameof(IsLoaded));
            this.RaisePropertyChanged(nameof(HasTruncationNotice));
        }
        catch (Exception exception) when (cancellation.IsCancellationRequested)
        {
            // Providers do not all signal a cancelled query with OperationCanceledException.
            _ = exception;
            if (runId == _runId)
                State = TableDiagramTabState.Cancelled;
        }
        catch (Exception exception)
        {
            if (runId == _runId)
            {
                ErrorMessage = exception.Message;
                State = TableDiagramTabState.Error;
            }
        }
        finally
        {
            if (ReferenceEquals(_cancellation, cancellation))
                _cancellation = null;
            cancellation.Dispose();
        }
    }

    /// <returns>The diagram, or null when the user has to answer the question about the limit first.</returns>
    private async Task<TableDiagram?> LoadDiagramAsync(int runId, CancellationToken cancellationToken)
    {
        var progress = new SynchronousProgress(report =>
        {
            if (runId == _runId)
                ReportProgress(report.Phase, report.Completed, report.Total);
        });

        if (Scope.Table is { } table)
            return await _loader.LoadRelatedAsync(table, progress, cancellationToken);

        var options = new TableDiagramLoadOptions
        {
            Schema = Scope.Schema,
            MaxTables = _limitChoice == LimitChoice.Everything ? null : _tableLimit
        };

        var result = await _loader.LoadSchemaAsync(options, progress, cancellationToken);
        TotalTables = result.TotalTables;

        if (!result.LimitExceeded)
            return result.Diagram;

        if (_limitChoice == LimitChoice.Ask)
        {
            State = TableDiagramTabState.ConfirmLimit;
            return null;
        }

        var partial = await _loader.LoadAsync(result.Tables.Take(_tableLimit).ToList(), progress, cancellationToken);
        TruncationNotice = $"Showing the first {_tableLimit} of {result.TotalTables} tables.";
        return partial;
    }

    private void ReportProgress(TableDiagramPhase phase, int completed, int total)
    {
        switch (phase)
        {
            case TableDiagramPhase.ListingTables:
                SetIndeterminate("Listing tables…");
                break;
            case TableDiagramPhase.ReadingRelationships:
                SetDeterminate($"Reading relationships: {completed} of {total} tables", completed, total);
                break;
            default:
                SetDeterminate($"Reading tables: {completed} of {total}", completed, total);
                break;
        }
    }

    private void SetIndeterminate(string text)
    {
        ProgressText = text;
        IsProgressIndeterminate = true;
        ProgressValue = 0;
        ProgressMaximum = 0;
    }

    private void SetDeterminate(string text, int completed, int total)
    {
        ProgressText = text;
        IsProgressIndeterminate = total <= 0;
        ProgressMaximum = total;
        ProgressValue = completed;
    }

    private sealed class SynchronousProgress(Action<TableDiagramProgress> report) : IProgress<TableDiagramProgress>
    {
        public void Report(TableDiagramProgress value) => report(value);
    }
}
