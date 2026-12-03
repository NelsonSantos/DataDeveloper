using System.Reactive.Linq;
using System.ComponentModel;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Models.Diagram;
using DataDeveloper.Data.Services.Diagram;
using DataDeveloper.Diagram;
using DataDeveloper.Interfaces;
using DataDeveloper.Models;
using DataDeveloper.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DataDeveloper.Tests.Diagram;

public sealed class TabTableDiagramViewModelTests
{
    private static readonly IServiceProvider Services = new ServiceCollection().BuildServiceProvider();

    private static DbObjectRef Ref(string name) => new(DbObjectKind.Table, "main", name);

    private static TableDiagram DiagramOf(params string[] names) =>
        new(names.Select(name => new DiagramTable { Schema = "main", Name = name }).ToList(), []);

    private static TabTableDiagramViewModel Create(
        FakeLoader loader,
        FakeLayout? layout = null,
        TableDiagramScope? scope = null,
        int tableLimit = 3)
    {
        return new TabTableDiagramViewModel(
            scope ?? TableDiagramScope.AllTables(),
            loader,
            layout ?? new FakeLayout(),
            Services,
            _ => _ => new DiagramSize(100, 50),
            tableLimit);
    }

    [Fact]
    public async Task StartAsync_LoadsAndArrangesTheDiagram()
    {
        var loader = new FakeLoader { Tables = ["a", "b"] };
        var viewModel = Create(loader);

        await viewModel.StartAsync();

        Assert.Equal(TableDiagramTabState.Loaded, viewModel.State);
        Assert.True(viewModel.IsLoaded);
        Assert.False(viewModel.IsLoading);
        Assert.Equal(2, viewModel.Diagram!.Tables.Count);
        Assert.Equal(2, viewModel.LayoutResult!.Tables.Count);
        Assert.Equal("2 tables, 0 relationships", viewModel.Summary);
    }

    [Fact]
    public async Task Summary_UsesTheSingularForOne()
    {
        var viewModel = Create(new FakeLoader { Tables = ["a"] });

        await viewModel.StartAsync();

        Assert.Equal("1 table, 0 relationships", viewModel.Summary);
    }

    [Fact]
    public void BeforeStarting_TheTabIsLoading()
    {
        var viewModel = Create(new FakeLoader());

        Assert.True(viewModel.IsLoading);
        Assert.False(viewModel.IsLoaded);
        Assert.Equal("Diagram", viewModel.Name);
    }

    [Fact]
    public void TheTabNameFollowsTheScope()
    {
        Assert.Equal("Diagram: dbo", Create(new FakeLoader(), scope: TableDiagramScope.AllTables("dbo")).Name);
        Assert.Equal("Diagram: main.city", Create(new FakeLoader(), scope: TableDiagramScope.RelatedTo(Ref("city"))).Name);
    }

    [Fact]
    public async Task Loading_ReportsProgress()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c"], Gate = new TaskCompletionSource() };
        var viewModel = Create(loader, tableLimit: 10);

        var run = viewModel.StartAsync();
        await loader.Reached.Task;

        Assert.True(viewModel.IsLoading);
        Assert.False(viewModel.IsProgressIndeterminate);
        Assert.Equal("Reading tables: 1 of 3", viewModel.ProgressText);
        Assert.Equal(1, viewModel.ProgressValue);
        Assert.Equal(3, viewModel.ProgressMaximum);

        loader.Gate.SetResult();
        await run;
        Assert.True(viewModel.IsLoaded);
    }

    [Fact]
    public async Task Cancel_WhileReadingTables_StopsTheLoad()
    {
        var loader = new FakeLoader { Tables = ["a", "b"], Gate = new TaskCompletionSource() };
        var viewModel = Create(loader, tableLimit: 10);

        var run = viewModel.StartAsync();
        await loader.Reached.Task;
        viewModel.Cancel();
        await run;

        Assert.Equal(TableDiagramTabState.Cancelled, viewModel.State);
        Assert.True(viewModel.IsCancelled);
        Assert.Null(viewModel.Diagram);
        Assert.Null(viewModel.LayoutResult);
    }

    [Fact]
    public async Task Cancel_WhileArranging_StopsTheLayout()
    {
        var layout = new FakeLayout { Gate = new TaskCompletionSource() };
        var viewModel = Create(new FakeLoader { Tables = ["a"] }, layout, tableLimit: 10);

        var run = viewModel.StartAsync();
        await layout.Reached.Task;
        Assert.Equal("Arranging tables…", viewModel.ProgressText);
        Assert.True(viewModel.IsProgressIndeterminate);
        viewModel.Cancel();
        await run;

        Assert.True(viewModel.IsCancelled);
        Assert.Null(viewModel.LayoutResult);
    }

    [Fact]
    public async Task Cancel_WhenTheProviderThrowsSomethingElse_IsStillACancel()
    {
        var loader = new FakeLoader { Tables = ["a"], Gate = new TaskCompletionSource(), ThrowAfterCancel = new InvalidOperationException("query was cancelled by the user") };
        var viewModel = Create(loader, tableLimit: 10);

        var run = viewModel.StartAsync();
        await loader.Reached.Task;
        viewModel.Cancel();
        await run;

        Assert.True(viewModel.IsCancelled);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public async Task MoreTablesThanTheLimit_AsksBeforeLoading()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c", "d", "e"] };
        var viewModel = Create(loader, tableLimit: 3);

        await viewModel.StartAsync();

        Assert.Equal(TableDiagramTabState.ConfirmLimit, viewModel.State);
        Assert.True(viewModel.IsConfirmingLimit);
        Assert.Equal(5, viewModel.TotalTables);
        Assert.Contains("5 tables", viewModel.LimitWarningText);
        Assert.Contains("first 3", viewModel.LimitWarningText);
        Assert.Null(viewModel.Diagram);
        Assert.Equal(0, loader.LoadCalls);
    }

    [Fact]
    public async Task LoadUpToLimit_LoadsTheFirstTablesAndSaysSo()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c", "d", "e"] };
        var viewModel = Create(loader, tableLimit: 3);
        await viewModel.StartAsync();

        await viewModel.LoadUpToLimitAsync();

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(["a", "b", "c"], viewModel.Diagram!.Tables.Select(table => table.Name));
        Assert.Equal("Showing the first 3 of 5 tables.", viewModel.TruncationNotice);
        Assert.True(viewModel.HasTruncationNotice);
    }

    [Fact]
    public async Task LoadAll_LoadsEveryTableWithoutALimit()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c", "d", "e"] };
        var viewModel = Create(loader, tableLimit: 3);
        await viewModel.StartAsync();

        await viewModel.LoadAllAsync();

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(5, viewModel.Diagram!.Tables.Count);
        Assert.Null(loader.LastOptions!.MaxTables);
        Assert.False(viewModel.HasTruncationNotice);
    }

    [Fact]
    public async Task Cancel_WhileAskingAboutTheLimit_DismissesTheQuestion()
    {
        var viewModel = Create(new FakeLoader { Tables = ["a", "b", "c", "d"] }, tableLimit: 3);
        await viewModel.StartAsync();

        viewModel.Cancel();

        Assert.True(viewModel.IsCancelled);
        Assert.False(viewModel.IsConfirmingLimit);
    }

    [Fact]
    public async Task Refresh_KeepsTheChoiceTheUserMade()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c", "d"] };
        var viewModel = Create(loader, tableLimit: 3);
        await viewModel.StartAsync();
        await viewModel.LoadAllAsync();

        await viewModel.RefreshAsync();

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(4, viewModel.Diagram!.Tables.Count);
        Assert.Equal(3, loader.LoadSchemaCalls);
    }

    [Fact]
    public async Task Refresh_OfATruncatedDiagram_StaysTruncatedWithoutAsking()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c", "d"] };
        var viewModel = Create(loader, tableLimit: 3);
        await viewModel.StartAsync();
        await viewModel.LoadUpToLimitAsync();

        await viewModel.RefreshAsync();

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(3, viewModel.Diagram!.Tables.Count);
        Assert.NotNull(viewModel.TruncationNotice);
    }

    [Fact]
    public async Task AProviderError_IsShownInTheTabAndCanBeRetried()
    {
        var loader = new FakeLoader { Tables = ["a"], Failure = new InvalidOperationException("Login failed for user 'x'") };
        var viewModel = Create(loader, tableLimit: 10);

        await viewModel.StartAsync();

        Assert.Equal(TableDiagramTabState.Error, viewModel.State);
        Assert.True(viewModel.HasError);
        Assert.Equal("Login failed for user 'x'", viewModel.ErrorMessage);

        loader.Failure = null;
        await viewModel.RefreshAsync();

        Assert.True(viewModel.IsLoaded);
        Assert.Null(viewModel.ErrorMessage);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public async Task ALayoutError_IsShownInTheTab()
    {
        var viewModel = Create(new FakeLoader { Tables = ["a"] }, new FakeLayout { Failure = new InvalidOperationException("layout failed") }, tableLimit: 10);

        await viewModel.StartAsync();

        Assert.True(viewModel.HasError);
        Assert.Equal("layout failed", viewModel.ErrorMessage);
    }

    [Fact]
    public async Task ARelatedDiagram_LoadsTheTableAndItsNeighbours()
    {
        var loader = new FakeLoader { Tables = ["city", "country", "person"] };
        var viewModel = Create(loader, scope: TableDiagramScope.RelatedTo(Ref("city")));

        await viewModel.StartAsync();

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(Ref("city"), loader.RelatedTo);
        Assert.Equal(0, loader.LoadSchemaCalls);
    }

    [Fact]
    public async Task ADiagramWithoutTables_IsEmptyNotLoaded()
    {
        var viewModel = Create(new FakeLoader { Tables = [] }, tableLimit: 10);

        await viewModel.StartAsync();

        Assert.True(viewModel.IsEmpty);
        Assert.False(viewModel.IsLoaded);
        Assert.False(viewModel.HasError);
    }

    [Fact]
    public async Task Refresh_WhileLoading_ReplacesTheRunInProgress()
    {
        var loader = new FakeLoader { Tables = ["a"], Gate = new TaskCompletionSource() };
        var viewModel = Create(loader, tableLimit: 10);

        var first = viewModel.StartAsync();
        await loader.Reached.Task;
        loader.Tables = ["x", "y"];
        loader.Gate = null;
        var second = viewModel.RefreshAsync();
        await Task.WhenAll(first, second);

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(["x", "y"], viewModel.Diagram!.Tables.Select(table => table.Name));
    }

    [Fact]
    public async Task Close_WhileLoading_StopsWithoutReportingAnything()
    {
        var loader = new FakeLoader { Tables = ["a"], Gate = new TaskCompletionSource() };
        var viewModel = Create(loader, tableLimit: 10);

        var run = viewModel.StartAsync();
        await loader.Reached.Task;
        viewModel.Close();
        await run;

        Assert.True(viewModel.IsLoading);
        Assert.False(viewModel.IsCancelled);
        Assert.False(viewModel.HasError);
        Assert.Null(viewModel.Diagram);
    }

    [Fact]
    public async Task StateChanges_RaiseTheDerivedProperties()
    {
        var viewModel = Create(new FakeLoader { Tables = ["a"] }, tableLimit: 10);
        var raised = new HashSet<string?>();
        ((INotifyPropertyChanged)viewModel).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        await viewModel.StartAsync();

        Assert.Contains(nameof(TabTableDiagramViewModel.IsLoaded), raised);
        Assert.Contains(nameof(TabTableDiagramViewModel.IsLoading), raised);
        Assert.Contains(nameof(TabTableDiagramViewModel.Summary), raised);
        Assert.Contains(nameof(TabTableDiagramViewModel.State), raised);
    }

    [Fact]
    public async Task TheCommands_DriveTheSameActions()
    {
        var loader = new FakeLoader { Tables = ["a", "b", "c", "d"] };
        var viewModel = Create(loader, tableLimit: 3);
        await viewModel.StartAsync();

        await viewModel.LoadAllCommand.Execute();

        Assert.True(viewModel.IsLoaded);
        Assert.Equal(4, viewModel.Diagram!.Tables.Count);
    }

    private static TabTableDiagramViewModel CreateRemembering(
        FakeStore store, TableDiagramScope? scope = null, TimeSpan? delay = null, Guid? connectionId = null)
    {
        return new TabTableDiagramViewModel(
            scope ?? TableDiagramScope.AllTables(),
            new FakeLoader { Tables = ["a"] },
            new FakeLayout(),
            Services,
            _ => _ => new DiagramSize(100, 50),
            tableLimit: 10,
            viewStateStore: store,
            connectionId: connectionId ?? Connection,
            saveDelay: delay ?? TimeSpan.FromHours(1));
    }

    private static readonly Guid Connection = Guid.NewGuid();

    private static DiagramViewState ViewState(double zoom) => new() { Viewport = new DiagramViewport(zoom, 0, 0) };

    [Fact]
    public async Task StartAsync_ReadsHowTheDiagramWasLeft_BeforeShowingIt()
    {
        var store = new FakeStore();
        store.States[(Connection, "all")] = ViewState(0.5);
        var viewModel = CreateRemembering(store);
        DiagramViewState? whenLaidOut = null;
        ((INotifyPropertyChanged)viewModel).PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TabTableDiagramViewModel.LayoutResult))
                whenLaidOut = viewModel.SavedViewState;
        };

        await viewModel.StartAsync();

        Assert.Equal(ViewState(0.5), whenLaidOut);
    }

    [Fact]
    public async Task EachScopeAndConnection_ReadsItsOwnState()
    {
        var store = new FakeStore();
        store.States[(Connection, "all")] = ViewState(0.5);
        var schema = CreateRemembering(store, TableDiagramScope.AllTables("dbo"));
        var otherConnection = CreateRemembering(store, connectionId: Guid.NewGuid());

        await schema.StartAsync();
        await otherConnection.StartAsync();

        Assert.Null(schema.SavedViewState);
        Assert.Null(otherConnection.SavedViewState);
    }

    [Fact]
    public void Close_SavesWhatIsWaiting()
    {
        var store = new FakeStore();
        var viewModel = CreateRemembering(store);
        viewModel.UpdateViewState(ViewState(0.5));
        viewModel.UpdateViewState(ViewState(0.8));
        Assert.Equal(0, store.Saves);

        viewModel.Close();

        Assert.Equal(1, store.Saves);
        Assert.Equal(ViewState(0.8), store.States[(Connection, "all")]);
    }

    [Fact]
    public void Close_WithoutChanges_SavesNothing()
    {
        var store = new FakeStore();

        CreateRemembering(store).Close();

        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task Changes_AreSavedOnceAfterTheyStop()
    {
        var store = new FakeStore();
        var viewModel = CreateRemembering(store, delay: TimeSpan.FromMilliseconds(50));

        viewModel.UpdateViewState(ViewState(0.5));
        viewModel.UpdateViewState(ViewState(0.8));
        await store.Saved.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(1, store.Saves);
        Assert.Equal(ViewState(0.8), store.States[(Connection, "all")]);
    }

    [Fact]
    public async Task Refresh_KeepsTheLatestState()
    {
        var store = new FakeStore();
        var viewModel = CreateRemembering(store);
        await viewModel.StartAsync();
        viewModel.UpdateViewState(ViewState(0.8));

        await viewModel.RefreshAsync();

        Assert.Equal(ViewState(0.8), viewModel.SavedViewState);
    }

    [Fact]
    public void ResetViewState_ForgetsItAndDropsThePendingSave()
    {
        var store = new FakeStore();
        store.States[(Connection, "all")] = ViewState(0.5);
        var viewModel = CreateRemembering(store);
        viewModel.UpdateViewState(ViewState(0.8));

        viewModel.ResetViewState();
        viewModel.Close();

        Assert.Null(viewModel.SavedViewState);
        Assert.Empty(store.States);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task AStoreThatFails_DoesNotBreakTheDiagram()
    {
        var viewModel = CreateRemembering(new FakeStore { Failure = new IOException("disk") });

        await viewModel.StartAsync();
        viewModel.UpdateViewState(ViewState(0.8));
        viewModel.Close();

        Assert.True(viewModel.IsLoaded);
    }

    private sealed class FakeStore : IDiagramViewStateStore
    {
        public Dictionary<(Guid, string), DiagramViewState> States { get; } = [];
        public TaskCompletionSource Saved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? Failure { get; init; }
        public int Saves { get; private set; }

        public DiagramViewState? Load(Guid connectionId, string scopeKey)
        {
            ThrowIfFailing();
            return States.GetValueOrDefault((connectionId, scopeKey));
        }

        public void Save(Guid connectionId, string scopeKey, DiagramViewState state)
        {
            ThrowIfFailing();
            Saves++;
            States[(connectionId, scopeKey)] = state;
            Saved.TrySetResult();
        }

        public void Delete(Guid connectionId, string scopeKey)
        {
            ThrowIfFailing();
            States.Remove((connectionId, scopeKey));
        }

        public void DeleteConnection(Guid connectionId)
        {
        }

        private void ThrowIfFailing()
        {
            if (Failure is not null)
                throw Failure;
        }
    }

    private sealed class FakeLoader : TableDiagramLoader
    {
        public FakeLoader() : base(null!)
        {
        }

        public List<string> Tables { get; set; } = [];
        public Exception? Failure { get; set; }
        public Exception? ThrowAfterCancel { get; set; }

        /// <summary>When set, loading waits here after reporting its first table.</summary>
        public TaskCompletionSource? Gate { get; set; }

        public TaskCompletionSource Reached { get; } = new();
        public int LoadCalls { get; private set; }
        public int LoadSchemaCalls { get; private set; }
        public TableDiagramLoadOptions? LastOptions { get; private set; }
        public DbObjectRef? RelatedTo { get; private set; }

        public override async Task<TableDiagramLoadResult> LoadSchemaAsync(
            TableDiagramLoadOptions? options = null, IProgress<TableDiagramProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            LoadSchemaCalls++;
            LastOptions = options;
            var tables = Tables.Select(name => Ref(name)).ToList();

            if (options?.MaxTables is { } max && tables.Count > max)
                return new TableDiagramLoadResult { LimitExceeded = true, Tables = tables };

            return new TableDiagramLoadResult { Tables = tables, Diagram = await LoadAsync(tables, progress, cancellationToken) };
        }

        public override async Task<TableDiagram> LoadAsync(
            IReadOnlyList<DbObjectRef> tables, IProgress<TableDiagramProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            LoadCalls++;
            await ReadAsync(tables.Select(table => table.Name).ToList(), progress, cancellationToken);
            return DiagramOf([.. tables.Select(table => table.Name)]);
        }

        public override async Task<TableDiagram> LoadRelatedAsync(
            DbObjectRef table, IProgress<TableDiagramProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            LoadCalls++;
            RelatedTo = table;
            await ReadAsync(Tables, progress, cancellationToken);
            return DiagramOf([.. Tables]);
        }

        private async Task ReadAsync(IReadOnlyList<string> names, IProgress<TableDiagramProgress>? progress, CancellationToken cancellationToken)
        {
            if (Failure is not null)
                throw Failure;

            progress?.Report(new TableDiagramProgress(TableDiagramPhase.ReadingTables, 1, names.Count));
            Reached.TrySetResult();

            if (Gate is { } gate)
            {
                try
                {
                    await gate.Task.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (ThrowAfterCancel is not null)
                {
                    throw ThrowAfterCancel;
                }
            }
        }
    }

    private sealed class FakeLayout : IDiagramLayout
    {
        public TaskCompletionSource? Gate { get; set; }
        public TaskCompletionSource Reached { get; } = new();
        public Exception? Failure { get; set; }

        public async Task<DiagramLayoutResult> LayoutAsync(
            TableDiagram diagram, Func<DiagramTable, DiagramSize> measure, CancellationToken cancellationToken = default)
        {
            Reached.TrySetResult();
            if (Failure is not null)
                throw Failure;

            if (Gate is { } gate)
                await gate.Task.WaitAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            var placements = diagram.Tables.Select((table, index) => new DiagramTablePlacement(table, index * 120, 0, 100, 50)).ToList();
            return new DiagramLayoutResult { Tables = placements, Width = placements.Count * 120, Height = 50 };
        }
    }
}
