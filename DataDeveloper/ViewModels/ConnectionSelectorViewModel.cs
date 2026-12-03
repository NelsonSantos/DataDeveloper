using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using ReactiveUI;
using ReactiveUI.Reactive;
using System.Reactive;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia;
using DataDeveloper.Core;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.Oracle;
using DataDeveloper.Data.Providers.MySql;
using DataDeveloper.Data.Providers.PostgresSql;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Data.Providers.SqlServer;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using DataDeveloper.Enums;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;

namespace DataDeveloper.ViewModels;

public sealed class ConnectionTypeFilterOption
{
    public ConnectionTypeFilterOption(string displayName, DatabaseType? databaseType)
    {
        DisplayName = displayName;
        DatabaseType = databaseType;
    }

    public string DisplayName { get; }
    public DatabaseType? DatabaseType { get; }
    public bool HasDatabaseType => DatabaseType is not null;
}

public sealed class SqlServerAuthenticationOption
{
    public SqlServerAuthenticationOption(string displayName, SqlServerAuthenticationMode value)
    {
        DisplayName = displayName;
        Value = value;
    }

    public string DisplayName { get; }
    public SqlServerAuthenticationMode Value { get; }
}

public sealed class SshAuthenticationOption
{
    public SshAuthenticationOption(string displayName, SshAuthenticationMethod value)
    {
        DisplayName = displayName;
        Value = value;
    }

    public string DisplayName { get; }
    public SshAuthenticationMethod Value { get; }
}

public sealed class DmlTransactionModeOption
{
    public DmlTransactionModeOption(string displayName, DmlTransactionMode value)
    {
        DisplayName = displayName;
        Value = value;
    }

    public string DisplayName { get; }
    public DmlTransactionMode Value { get; }
}

public class ConnectionSelectorViewModel : ViewModelBase
{
    private static readonly int[] SupportedStatementTimeouts = [15, 30, 60, 120, 240, 480];
    private const int SshTunnelTabIndex = 1;
    private const string SavedSecretWatermark = "(saved - click Edit to view or change)";
    private static readonly ConnectionGroup UngroupedOption = new() { Id = Guid.Empty, Name = "(Ungrouped)" };
    private readonly IConnectionSettingsRepository _connectionSettingsRepository;
    private readonly IConnectionGroupRepository _connectionGroupRepository;
    private readonly IConnectionGroupDialogService _connectionGroupDialogService;
    private readonly IConnectionExportService _connectionExportService;
    private readonly IConnectionImportService _connectionImportService;
    private readonly IExportConnectionsOptionsDialogService _exportConnectionsOptionsDialogService;
    private readonly DatabaseProviderFactoryService _databaseProviderFactoryService;
    private readonly ISecretStore _secretStore;
    private readonly IDialogService _dialogService;
    private readonly ObservableCollection<ConnectionSettings> _allConnections = new();
    private readonly ObservableCollection<string> _availableDatabaseNames = new();

    private readonly IAiConnectionCleanup? _aiConnectionCleanup;
    private readonly IDiagramViewStateStore? _diagramViewStateStore;

    public ConnectionSelectorViewModel(
        IConnectionSettingsRepository connectionSettingsRepository,
        IConnectionGroupRepository connectionGroupRepository,
        IConnectionGroupDialogService connectionGroupDialogService,
        IConnectionExportService connectionExportService,
        IConnectionImportService connectionImportService,
        IExportConnectionsOptionsDialogService exportConnectionsOptionsDialogService,
        DatabaseProviderFactoryService databaseProviderFactoryService,
        ISecretStore secretStore,
        IDialogService dialogService,
        IAiConnectionCleanup? aiConnectionCleanup = null,
        IDiagramViewStateStore? diagramViewStateStore = null)
    {
        _aiConnectionCleanup = aiConnectionCleanup;
        _diagramViewStateStore = diagramViewStateStore;
        _connectionSettingsRepository = connectionSettingsRepository;
        _connectionGroupRepository = connectionGroupRepository;
        _connectionGroupDialogService = connectionGroupDialogService;
        _connectionExportService = connectionExportService;
        _connectionImportService = connectionImportService;
        _exportConnectionsOptionsDialogService = exportConnectionsOptionsDialogService;
        _databaseProviderFactoryService = databaseProviderFactoryService;
        _secretStore = secretStore;
        _dialogService = dialogService;
        AvailableConnectionFilters =
        [
            new ConnectionTypeFilterOption("(All)", null),
            new ConnectionTypeFilterOption("SQL Server", DatabaseType.SqlServer),
            new ConnectionTypeFilterOption("Oracle", DatabaseType.Oracle),
            new ConnectionTypeFilterOption("PostgreSQL", DatabaseType.PostgresSql),
            new ConnectionTypeFilterOption("MySQL", DatabaseType.MySql),
            new ConnectionTypeFilterOption("SQLite", DatabaseType.SqLite)
        ];
        SqlServerAuthenticationModes =
        [
            new SqlServerAuthenticationOption("SQL Server Authentication", SqlServerAuthenticationMode.SqlLogin),
            new SqlServerAuthenticationOption("Windows Authentication", SqlServerAuthenticationMode.WindowsIntegrated)
        ];
        SshAuthenticationModes =
        [
            new SshAuthenticationOption("Password", SshAuthenticationMethod.Password),
            new SshAuthenticationOption("Private key", SshAuthenticationMethod.PrivateKey)
        ];
        DmlTransactionModes =
        [
            new DmlTransactionModeOption("Auto commit", DmlTransactionMode.AutoCommit),
            new DmlTransactionModeOption("Manual commit/rollback", DmlTransactionMode.ManualCommitRollback)
        ];
        StatementTimeoutOptions = new ObservableCollection<int>(SupportedStatementTimeouts);
        AvailableDatabaseNames = new ReadOnlyObservableCollection<string>(_availableDatabaseNames);
        LoadGroups();
        LoadConnections();
        SelectedConnectionFilter = AvailableConnectionFilters[0];
        
        AddCommand = ReactiveCommand.Create(() =>
        {
            if (SelectedConnectionFilter?.DatabaseType is not DatabaseType databaseType)
                return;

            var newConn = CreateConnectionSettings(databaseType);
            _allConnections.Add(newConn);
            RefreshFilteredConnections();
            SelectedConnection = newConn;
            IsEditing = true;
        });

        ApplyCommand = ReactiveCommand.CreateFromTask<StyledElement>(ApplyOnlyAsync,
            this.WhenAnyValue(x => x.IsEditing)
        );

        EditCommand = ReactiveCommand.CreateFromTask<ConnectionSettings>(
            async connectionModel =>
            {
                IsEditing = true;
                if (connectionModel is not null)
                    await Task.Run(() => _connectionSettingsRepository.LoadPassword(connectionModel));
                SelectedConnection = connectionModel;
                RaiseSecretWatermarksChanged();
            }
        );

        BulkDeleteCommand = ReactiveCommand.CreateFromTask(BulkDeleteAsync,
            this.WhenAnyValue(x => x.HasBulkSelection)
        );
        BulkExportCommand = ReactiveCommand.CreateFromTask<StyledElement>(BulkExportAsync,
            this.WhenAnyValue(x => x.HasBulkSelection)
        );
        ImportCommand = ReactiveCommand.CreateFromTask(ImportAsync);

        TestCommand = ReactiveCommand.CreateFromTask<StyledElement>(TestConnection,
            this.WhenAnyValue(x => x.SelectedConnection).Select(conn => conn is not null)
        );

        OkCommand = ReactiveCommand.CreateFromTask<StyledElement>(OkAsync,
            this.WhenAnyValue(x => x.SelectedConnection).Select(conn => conn is not null)
        );

        CancelCommand = ReactiveCommand.Create<StyledElement>(CancelAsync);
        ManageGroupsCommand = ReactiveCommand.CreateFromTask<StyledElement>(ManageGroupsAsync);
        DuplicateConnectionCommand = ReactiveCommand.CreateFromTask(DuplicateConnectionAsync,
            this.WhenAnyValue(x => x.SelectedConnection).Select(conn => conn is not null)
        );
        SelectSqLiteFileCommand = ReactiveCommand.CreateFromTask(
            SelectSqLiteFileAsync,
            this.WhenAnyValue(x => x.SelectedConnection, x => x.IsSqLiteConnectionSelected, x => x.IsEditing,
                (connection, isSqLite, isEditing) => connection is not null && isSqLite && isEditing));
        CreateSqLiteFileCommand = ReactiveCommand.CreateFromTask(
            CreateSqLiteFileAsync,
            this.WhenAnyValue(x => x.SelectedConnection, x => x.IsSqLiteConnectionSelected, x => x.IsEditing,
                (connection, isSqLite, isEditing) => connection is not null && isSqLite && isEditing));
        RefreshDatabaseNamesCommand = ReactiveCommand.CreateFromTask(
            RefreshDatabaseNamesAsync,
            this.WhenAnyValue(x => x.SelectedConnection, x => x.CanRefreshDatabaseNames, x => x.IsEditing,
                (connection, canRefresh, isEditing) => connection is not null && canRefresh && isEditing));

        this.WhenAnyValue(x => x.SelectedConnection)
            .Select(connection => connection is SqlServerConnectionSettings sqlServer
                ? sqlServer.WhenAnyValue(x => x.AuthenticationMode)
                : Observable.Return(SqlServerAuthenticationMode.SqlLogin))
            .Switch()
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(UsesCredentialsForSelectedConnection));
                this.RaisePropertyChanged(nameof(SelectedSqlServerAuthenticationOption));
            });

        SelectPrivateKeyFileCommand = ReactiveCommand.CreateFromTask(
            SelectPrivateKeyFileAsync,
            this.WhenAnyValue(x => x.SelectedConnection, x => x.IsEditing,
                (connection, isEditing) => connection is ServerConnectionSettings && isEditing));

        this.WhenAnyValue(x => x.SelectedConnection)
            .Select(connection => connection is ServerConnectionSettings server
                ? server.SshTunnel.WhenAnyValue(x => x.AuthenticationMethod)
                : Observable.Return(SshAuthenticationMethod.Password))
            .Switch()
            .Subscribe(_ =>
            {
                this.RaisePropertyChanged(nameof(UsesSshPassword));
                this.RaisePropertyChanged(nameof(UsesSshPrivateKey));
                this.RaisePropertyChanged(nameof(SelectedSshAuthenticationOption));
            });

        this.WhenAnyValue(x => x.SelectedConnection)
            .Subscribe(connection =>
            {
                LoadAvailableDatabaseNames(GetCurrentDatabaseName(connection));
                this.RaisePropertyChanged(nameof(CanRefreshDatabaseNames));
            });
    }

    private async Task DuplicateConnectionAsync()
    {
        if (SelectedConnection is null)
            return;

        await Task.Run(() => _connectionSettingsRepository.LoadPassword(SelectedConnection));
        ConnectionSettings? duplicate = SelectedConnection.DatabaseType switch
        {
            DatabaseType.SqlServer => (ConnectionSettings?)SelectedConnection.Map<SqlServerConnectionSettings>(),
            DatabaseType.Oracle => (ConnectionSettings?)SelectedConnection.Map<OracleConnectionSettings>(),
            DatabaseType.PostgresSql => (ConnectionSettings?)SelectedConnection.Map<PostgresConnectionSettings>(),
            DatabaseType.MySql => (ConnectionSettings?)SelectedConnection.Map<MySqlConnectionSettings>(),
            DatabaseType.SqLite => (ConnectionSettings?)SelectedConnection.Map<SqLiteConnectionSettings>(),
            _ => null
        };
        if (duplicate == null) throw new Exception("Type not recognized");
        duplicate.Name = $"Copy of {duplicate.Name}";
        duplicate.Id = Guid.NewGuid();
        duplicate.CredentialId = null;
        duplicate.LoadedPasswordSnapshot = null;
        (duplicate as ServerConnectionSettings)?.SshTunnel.ResetSecretReferences();
        _allConnections.Add(duplicate);
        RefreshFilteredConnections();
        SelectedConnection = duplicate;
        IsEditing = true;
    }

    private async Task TestConnection(StyledElement element)
    {
        if (SelectedConnection is null)
            return;

        await Task.Run(() => _connectionSettingsRepository.LoadPassword(SelectedConnection));
        var databaseProvider = _databaseProviderFactoryService.GetDatabaseProvider(SelectedConnection);
        if (await ReportTunnelSettingsErrorAsync(databaseProvider))
            return;

        var result = await databaseProvider.TestConnectionAsync();
        await _dialogService.ShowDialogAsync(
            result.Success
                ? result.ResultMessage
                : $"{DescribeFailure(result.ResultMessage, "Could not connect to database")}\r\n\r\n{result.ResultMessage}",
            "Connection...",
            DialogButtons.Ok,
            result.Success ? DialogIcon.Success : DialogIcon.Error);
    }

    /// <summary>Shows what is wrong with the tunnel settings, if anything, before they are used or saved.</summary>
    private async Task<bool> ReportTunnelSettingsErrorAsync(IDatabaseProvider databaseProvider)
    {
        if (databaseProvider.GetTunnelSettingsError() is not { } error)
            return false;

        SelectedEditorTabIndex = SshTunnelTabIndex;
        await _dialogService.ShowDialogAsync(error, "Connection...", DialogButtons.Ok, DialogIcon.Warning);
        return true;
    }

    private static string DescribeFailure(string message, string databaseFailure) =>
        message.StartsWith(SshTunnelException.MessagePrefix, StringComparison.Ordinal)
            ? "Could not open the SSH tunnel"
            : databaseFailure;

    private void CancelAsync(StyledElement element)
    {
        var window = element.GetParentWindow();
        window?.Close();
    }

    public bool HasBulkSelection => _allConnections.Any(connection => connection.IsBulkSelected);

    public void RefreshBulkSelectionState()
    {
        this.RaisePropertyChanged(nameof(HasBulkSelection));
    }

    private async Task BulkDeleteAsync()
    {
        var selectedConnections = _allConnections.Where(connection => connection.IsBulkSelected).ToList();
        if (selectedConnections.Count == 0)
            return;

        var result = await _dialogService.ShowDialogAsync(
            $"Delete {selectedConnections.Count} selected connection(s)?",
            "Connection...",
            DialogButtons.YesNo,
            DialogIcon.Question);

        if (result != DialogResult.Yes)
            return;

        foreach (var connection in selectedConnections)
        {
            await Task.Run(() =>
            {
                _connectionSettingsRepository.Delete(connection);
                _aiConnectionCleanup?.Forget(connection.Id);
                _diagramViewStateStore?.DeleteConnection(connection.Id);
            });
            _allConnections.Remove(connection);
        }

        RefreshFilteredConnections();
        RefreshBulkSelectionState();
        SelectedConnection = Connections.FirstOrDefault();
        IsEditing = false;
    }

    private async Task BulkExportAsync(StyledElement element)
    {
        var selectedConnections = _allConnections.Where(connection => connection.IsBulkSelected).ToList();
        if (selectedConnections.Count == 0)
            return;

        var window = element.GetParentWindow();
        if (window is null)
            return;

        var options = await _exportConnectionsOptionsDialogService.ShowDialogAsync(window);
        if (options is null)
            return;

        var filePath = await _dialogService.ShowSaveJsonFileDialogAsync("connections.json", "Export connections...");
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        await _connectionExportService.ExportAsync(selectedConnections, filePath, options.IncludePasswords);

        foreach (var connection in selectedConnections)
            connection.IsBulkSelected = false;

        RefreshBulkSelectionState();
    }

    private async Task ImportAsync()
    {
        var filePath = await _dialogService.ShowOpenJsonFileDialogAsync("Import connections...");
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        int importedCount;
        try
        {
            // Save() blocks on the secret store when a connection carries a password
            // (see SaveConnectionAsync); run off the UI thread to avoid hanging it.
            importedCount = await Task.Run(() => _connectionImportService.ImportAsync(filePath));
        }
        catch (InvalidOperationException ex)
        {
            await _dialogService.ShowDialogAsync(ex.Message, "Import connections...", DialogButtons.Ok, DialogIcon.Error);
            return;
        }

        LoadGroups();
        LoadConnections();

        await _dialogService.ShowMessageAsync($"Imported {importedCount} connection(s).", "Import connections...");
    }

    public ObservableCollection<ConnectionSettings> Connections { get; private set; } = new();
    public ObservableCollection<ConnectionGroup> Groups { get; } = new();
    public ObservableCollection<ConnectionGroup> GroupOptions { get; } = new();
    public ObservableCollection<object> RootNodes { get; } = new();
    public ReadOnlyObservableCollection<string> AvailableDatabaseNames { get; }
    public IReadOnlyList<ConnectionTypeFilterOption> AvailableConnectionFilters { get; }
    public IReadOnlyList<SqlServerAuthenticationOption> SqlServerAuthenticationModes { get; }
    public IReadOnlyList<SshAuthenticationOption> SshAuthenticationModes { get; }
    public IReadOnlyList<DmlTransactionModeOption> DmlTransactionModes { get; }
    public ObservableCollection<int> StatementTimeoutOptions { get; }

    private ConnectionSettings? _selectedConnection;
    public ConnectionSettings? SelectedConnection
    {
        get => _selectedConnection;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedConnection, value);
            this.RaisePropertyChanged(nameof(IsMySqlConnectionSelected));
            this.RaisePropertyChanged(nameof(IsOracleConnectionSelected));
            this.RaisePropertyChanged(nameof(IsPostgresConnectionSelected));
            this.RaisePropertyChanged(nameof(IsSqLiteConnectionSelected));
            this.RaisePropertyChanged(nameof(IsSqlServerConnectionSelected));
            this.RaisePropertyChanged(nameof(IsPortConnectionSelected));
            this.RaisePropertyChanged(nameof(IsServerConnectionSelected));
            this.RaisePropertyChanged(nameof(UsesCredentials));
            this.RaisePropertyChanged(nameof(ShowsSecurityOptions));
            this.RaisePropertyChanged(nameof(DatabaseLabel));
            this.RaisePropertyChanged(nameof(UsesSqlServerAuthenticationMode));
            this.RaisePropertyChanged(nameof(UsesCredentialsForSelectedConnection));
            this.RaisePropertyChanged(nameof(SelectedSqlServerAuthenticationOption));
            this.RaisePropertyChanged(nameof(SelectedStatementTimeoutSeconds));
            this.RaisePropertyChanged(nameof(SelectedDmlTransactionModeOption));
            this.RaisePropertyChanged(nameof(SelectedConnectionGroup));
            this.RaisePropertyChanged(nameof(ShowsSshTunnel));
            this.RaisePropertyChanged(nameof(ShowsNamedInstanceTunnelHint));
            this.RaisePropertyChanged(nameof(SelectedSshTunnel));
            RaiseSecretWatermarksChanged();

            // A hidden tab would otherwise stay on screen.
            if (!ShowsSshTunnel && SelectedEditorTabIndex == SshTunnelTabIndex)
                SelectedEditorTabIndex = 0;
        }
    }

    public string PasswordWatermark =>
        SelectedConnection is { CredentialId: not null, IsPasswordLoaded: false }
            ? SavedSecretWatermark
            : string.Empty;

    public string SshPasswordWatermark =>
        SelectedSshTunnel is { PasswordCredentialId: not null, AreSecretsLoaded: false }
            ? SavedSecretWatermark
            : string.Empty;

    public string SshPassphraseWatermark => SelectedSshTunnel switch
    {
        { PassphraseCredentialId: not null, AreSecretsLoaded: false } => SavedSecretWatermark,
        _ => "(only if the key has one)"
    };

    private void RaiseSecretWatermarksChanged()
    {
        this.RaisePropertyChanged(nameof(PasswordWatermark));
        this.RaisePropertyChanged(nameof(SshPasswordWatermark));
        this.RaisePropertyChanged(nameof(SshPassphraseWatermark));
    }

    private int _selectedEditorTabIndex;
    public int SelectedEditorTabIndex
    {
        get => _selectedEditorTabIndex;
        set => this.RaiseAndSetIfChanged(ref _selectedEditorTabIndex, value);
    }

    /// <summary>Only servers reached over the network can go through a tunnel.</summary>
    public bool ShowsSshTunnel => SelectedConnection is ServerConnectionSettings;
    public SshTunnelSettings? SelectedSshTunnel => (SelectedConnection as ServerConnectionSettings)?.SshTunnel;
    public bool UsesSshPassword => SelectedSshTunnel?.AuthenticationMethod == SshAuthenticationMethod.Password;
    public bool UsesSshPrivateKey => SelectedSshTunnel?.AuthenticationMethod == SshAuthenticationMethod.PrivateKey;
    public bool ShowsNamedInstanceTunnelHint => SelectedConnection is SqlServerConnectionSettings;

    public SshAuthenticationOption? SelectedSshAuthenticationOption
    {
        get => SshAuthenticationModes.FirstOrDefault(option => option.Value == SelectedSshTunnel?.AuthenticationMethod);
        set
        {
            if (SelectedSshTunnel is null || value is null)
                return;

            SelectedSshTunnel.AuthenticationMethod = value.Value;
        }
    }

    private object? _selectedTreeItem;
    public object? SelectedTreeItem
    {
        get => _selectedTreeItem;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedTreeItem, value);
            SelectedConnection = value as ConnectionSettings;
            // Picking a different row in the tree always lands in view-only mode;
            // editing must be entered explicitly via the Edit button for that row.
            IsEditing = false;
        }
    }

    public ConnectionGroup? SelectedConnectionGroup
    {
        get => SelectedConnection is null
            ? null
            : GroupOptions.FirstOrDefault(group => group.Id == (SelectedConnection.GroupId ?? Guid.Empty));
        set
        {
            if (SelectedConnection is null || value is null)
                return;

            var newGroupId = value.Id == Guid.Empty ? (Guid?)null : value.Id;
            if (SelectedConnection.GroupId == newGroupId)
                return;

            // Only reflected in RootNodes once Apply/OK persists it, so the tree doesn't
            // move the connection (and lose the open detail panel) while still editing.
            SelectedConnection.GroupId = newGroupId;
        }
    }

    private ConnectionTypeFilterOption? _selectedConnectionFilter;
    public ConnectionTypeFilterOption? SelectedConnectionFilter
    {
        get => _selectedConnectionFilter;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedConnectionFilter, value);
            // Changing the filter always clears the current selection (and its tree
            // highlight) rather than guessing a replacement, even back to "(All)".
            SelectedTreeItem = null;
            RefreshFilteredConnections();
            this.RaisePropertyChanged(nameof(CanAddConnection));
            this.RaisePropertyChanged(nameof(ShowFilterSelectionHint));
        }
    }

    private bool _isConnectionFilterLocked;
    public bool IsConnectionFilterLocked
    {
        get => _isConnectionFilterLocked;
        private set => this.RaiseAndSetIfChanged(ref _isConnectionFilterLocked, value);
    }

    /// <summary>
    /// Pins the connection-type filter to a single type and disables the filter dropdown,
    /// for callers (e.g. the Schema Compare wizard) that only make sense for one database
    /// type at a time.
    /// </summary>
    public void LockConnectionTypeFilter(ConnectionTypeFilterOption option)
    {
        SelectedConnectionFilter = option;
        IsConnectionFilterLocked = true;
    }

    private bool _isEditing;
    public bool IsEditing
    {
        get => _isEditing;
        set
        {
            this.RaiseAndSetIfChanged(ref _isEditing, value);
            RaiseSecretWatermarksChanged();
        }
    }

    public bool IsMySqlConnectionSelected => SelectedConnection?.DatabaseType == DatabaseType.MySql;
    public bool IsOracleConnectionSelected => SelectedConnection?.DatabaseType == DatabaseType.Oracle;
    public bool IsPostgresConnectionSelected => SelectedConnection?.DatabaseType == DatabaseType.PostgresSql;
    public bool IsSqLiteConnectionSelected => SelectedConnection?.DatabaseType == DatabaseType.SqLite;
    public bool IsSqlServerConnectionSelected => SelectedConnection?.DatabaseType == DatabaseType.SqlServer;
    public bool IsPortConnectionSelected =>
        SelectedConnection?.DatabaseType is DatabaseType.SqlServer or DatabaseType.MySql or DatabaseType.PostgresSql or DatabaseType.Oracle;
    public bool IsServerConnectionSelected => SelectedConnection?.DatabaseType != DatabaseType.SqLite;
    public bool UsesCredentials => SelectedConnection?.DatabaseType != DatabaseType.SqLite;
    public bool UsesSqlServerAuthenticationMode => SelectedConnection?.DatabaseType == DatabaseType.SqlServer;
    public bool UsesCredentialsForSelectedConnection =>
        SelectedConnection switch
        {
            SqlServerConnectionSettings sqlServer => sqlServer.AuthenticationMode == SqlServerAuthenticationMode.SqlLogin,
            null => false,
            _ => UsesCredentials
        };
    public bool ShowsSecurityOptions => SelectedConnection?.DatabaseType is DatabaseType.SqlServer or DatabaseType.PostgresSql or DatabaseType.MySql;
    public bool CanRefreshDatabaseNames => SelectedConnection?.DatabaseType is DatabaseType.SqlServer or DatabaseType.MySql or DatabaseType.PostgresSql;
    public string DatabaseLabel => SelectedConnection?.DatabaseType switch
    {
        DatabaseType.Oracle => "Service Name",
        DatabaseType.SqLite => "Database File",
        _ => "Database"
    };
    public bool IsSecureStorageUnavailable => !_secretStore.IsAvailable;
    public string SecureStorageWarningMessage => _secretStore.UnavailableReason ?? string.Empty;
    public bool CanAddConnection => SelectedConnectionFilter?.DatabaseType is not null;
    public bool ShowFilterSelectionHint => !CanAddConnection;
    public SqlServerAuthenticationOption? SelectedSqlServerAuthenticationOption
    {
        get => SelectedConnection is SqlServerConnectionSettings sqlServer
            ? SqlServerAuthenticationModes.FirstOrDefault(option => option.Value == sqlServer.AuthenticationMode)
            : null;
        set
        {
            if (SelectedConnection is not SqlServerConnectionSettings sqlServer || value is null)
                return;

            sqlServer.AuthenticationMode = value.Value;
        }
    }

    public int SelectedStatementTimeoutSeconds
    {
        get => NormalizeStatementTimeout(SelectedConnection?.StatementTimeoutSeconds);
        set
        {
            if (SelectedConnection is null)
                return;

            SelectedConnection.StatementTimeoutSeconds = NormalizeStatementTimeout(value);
            this.RaisePropertyChanged();
        }
    }

    public DmlTransactionModeOption? SelectedDmlTransactionModeOption
    {
        get => SelectedConnection is null
            ? null
            : DmlTransactionModes.FirstOrDefault(option => option.Value == SelectedConnection.DmlTransactionMode);
        set
        {
            if (SelectedConnection is null || value is null)
                return;

            SelectedConnection.DmlTransactionMode = value.Value;
            this.RaisePropertyChanged();
        }
    }
    
    public SqlConnectionInfo? ConnectionInfo { get; private set; }

    public ReactiveCommand<StyledElement, Unit> OkCommand { get; }
    public ReactiveCommand<Unit, Unit> AddCommand { get; }
    public ReactiveCommand<ConnectionSettings, Unit> EditCommand { get; }
    public ReactiveCommand<StyledElement, Unit> ApplyCommand { get; }
    public ReactiveCommand<StyledElement, Unit> TestCommand { get; }
    public ReactiveCommand<StyledElement, Unit> CancelCommand { get; }
    public ReactiveCommand<Unit, Unit> BulkDeleteCommand { get; }
    public ReactiveCommand<StyledElement, Unit> BulkExportCommand { get; }
    public ReactiveCommand<Unit, Unit> ImportCommand { get; }
    public ReactiveCommand<StyledElement, Unit> ManageGroupsCommand { get; }
    public ReactiveCommand<Unit, Unit> DuplicateConnectionCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectSqLiteFileCommand { get; }
    public ReactiveCommand<Unit, Unit> CreateSqLiteFileCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshDatabaseNamesCommand { get; }
    public ReactiveCommand<Unit, Unit> SelectPrivateKeyFileCommand { get; }

    private async Task OkAsync(StyledElement element)
    {
        var applied = await ApplyAsync(element);
        if (!applied || SelectedConnection is null)
            return;

        await Task.Run(() => _connectionSettingsRepository.LoadPassword(SelectedConnection));
        var window = element.GetParentWindow();
        window?.Close(SelectedConnection);
    }

    private async Task ApplyOnlyAsync(StyledElement element)
    {
        await ApplyAsync(element);
    }

    private async Task<bool> ApplyAsync(StyledElement element)
    {
        if (SelectedConnection == null)
        {
            await _dialogService.ShowDialogAsync("There is no connection selected to save!", "Connection...");
            return false;
        }

        SanitizeAuthenticationSensitiveFields(SelectedConnection);
        await Task.Run(() => _connectionSettingsRepository.LoadPassword(SelectedConnection));

        if (await ReportTunnelSettingsErrorAsync(
                _databaseProviderFactoryService.GetDatabaseProvider(SelectedConnection)))
            return false;

        // After loading, so that clearing one also removes it from the secret store.
        ClearUnusedSshSecret(SelectedConnection);

        if (!_secretStore.IsAvailable && HasSecretsToStore(SelectedConnection))
        {
            await _dialogService.ShowDialogAsync(
                $"{_secretStore.UnavailableReason}\n\nThe connection can be saved only after secure credential storage is available or the password fields are left blank.",
                "Secure storage unavailable",
                DialogButtons.Ok,
                DialogIcon.Warning);
            return false;
        }

        await SaveConnectionAsync(SelectedConnection);
        return true;
    }

    private static bool HasSecretsToStore(ConnectionSettings connectionSettings) =>
        !string.IsNullOrWhiteSpace(connectionSettings.Password) ||
        connectionSettings is ServerConnectionSettings { SshTunnel: var tunnel } &&
        (!string.IsNullOrEmpty(tunnel.Password) || !string.IsNullOrEmpty(tunnel.Passphrase));

    private async Task SaveConnectionAsync(ConnectionSettings connectionSettings)
    {
        await Task.Run(() => _connectionSettingsRepository.Save(connectionSettings));
        
        IsEditing = false;

        SortAllConnections();
        RefreshFilteredConnections();
        SelectedConnection = connectionSettings;
    }

    private void LoadConnections()
    {
        var sortedList = _connectionSettingsRepository.LoadAll();
        _allConnections.Clear();
        if (sortedList is not null)
            _allConnections.AddRange(sortedList.OrderBy(s => s.Name));
        RefreshFilteredConnections();
    }

    private void LoadGroups()
    {
        var groups = _connectionGroupRepository.LoadAll();
        Groups.Clear();
        Groups.AddRange(groups.OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase));

        // Persist expand/collapse immediately so it survives reopening the dialog;
        // Skip(1) drops the replay-on-subscribe of the value just loaded.
        foreach (var group in Groups)
        {
            group.WhenAnyValue(x => x.IsExpanded)
                .Skip(1)
                .Subscribe(_ => _connectionGroupRepository.Save(group));
        }

        RefreshGroupOptions();
    }

    private void RefreshGroupOptions()
    {
        GroupOptions.Clear();
        GroupOptions.Add(UngroupedOption);
        GroupOptions.AddRange(Groups);
    }

    private async Task ManageGroupsAsync(StyledElement element)
    {
        var window = element.GetParentWindow();
        if (window is null)
            return;

        await _connectionGroupDialogService.ShowDialogAsync(window);

        ReloadGroupsAndSync();
    }

    private void ReloadGroupsAndSync()
    {
        LoadGroups();

        var validGroupIds = Groups.Select(group => group.Id).ToHashSet();
        foreach (var connection in _allConnections)
        {
            if (connection.GroupId is Guid groupId && !validGroupIds.Contains(groupId))
                connection.GroupId = null;
        }

        RefreshFilteredConnections();
        this.RaisePropertyChanged(nameof(SelectedConnectionGroup));
    }

    private void RefreshTreeNodes()
    {
        var groupedConnections = Connections
            .Where(connection => connection.GroupId is not null)
            .ToLookup(connection => connection.GroupId!.Value);

        // Groups always sort before ungrouped connections, so a group never gets lost
        // in the middle of an alphabetical list of loose connections.
        var groupNodes = Groups
            .Where(group => groupedConnections.Contains(group.Id))
            .OrderBy(group => group.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new ConnectionGroupNode(
                group,
                groupedConnections[group.Id].OrderBy(connection => connection.Name, StringComparer.OrdinalIgnoreCase)));

        var ungroupedConnections = Connections
            .Where(connection => connection.GroupId is null)
            .OrderBy(connection => connection.Name, StringComparer.OrdinalIgnoreCase);

        RootNodes.Clear();
        RootNodes.AddRange(groupNodes.Cast<object>());
        RootNodes.AddRange(ungroupedConnections.Cast<object>());
    }

    private void SortAllConnections()
    {
        var sortedConnections = _allConnections.OrderBy(connection => connection.Name).ToList();
        _allConnections.Clear();
        _allConnections.AddRange(sortedConnections);
    }

    private void RefreshFilteredConnections()
    {
        var selectedConnectionId = SelectedConnection?.Id;
        var filteredConnections = _allConnections
            .Where(connection => SelectedConnectionFilter?.DatabaseType is null || connection.DatabaseType == SelectedConnectionFilter.DatabaseType)
            .OrderBy(connection => connection.Name)
            .ToList();

        Connections.Clear();
        Connections.AddRange(filteredConnections);
        RefreshTreeNodes();

        if (selectedConnectionId is null)
        {
            // Nothing was selected before this refresh (e.g. the dialog just opened);
            // don't surprise the user by auto-picking a connection.
            return;
        }

        SelectedConnection = Connections.FirstOrDefault(connection => connection.Id == selectedConnectionId) ?? Connections.FirstOrDefault();
    }

    private static ConnectionSettings CreateConnectionSettings(DatabaseType databaseType)
    {
        return databaseType switch
        {
            DatabaseType.SqlServer => new SqlServerConnectionSettings
            {
                Id = Guid.NewGuid(),
                Name = "New SQL Server connection",
                Server = "",
                Database = "",
                Port = 1433,
                User = "",
                Password = "",
                Encrypt = true,
                TrustServerCertificate = false,
                StatementTimeoutSeconds = ConnectionSettings.DefaultStatementTimeoutSeconds,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.SqlServer),
                DatabaseType = DatabaseType.SqlServer
            },
            DatabaseType.Oracle => new OracleConnectionSettings
            {
                Id = Guid.NewGuid(),
                Name = "New Oracle connection",
                Server = "",
                Database = "",
                User = "",
                Password = "",
                Port = 1521,
                Encrypt = false,
                TrustServerCertificate = false,
                StatementTimeoutSeconds = ConnectionSettings.DefaultStatementTimeoutSeconds,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.Oracle),
                DatabaseType = DatabaseType.Oracle
            },
            DatabaseType.PostgresSql => new PostgresConnectionSettings
            {
                Id = Guid.NewGuid(),
                Name = "New PostgreSQL connection",
                Server = "",
                Database = "",
                User = "",
                Password = "",
                Port = 5432,
                Encrypt = false,
                TrustServerCertificate = false,
                StatementTimeoutSeconds = ConnectionSettings.DefaultStatementTimeoutSeconds,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.PostgresSql),
                DatabaseType = DatabaseType.PostgresSql
            },
            DatabaseType.MySql => new MySqlConnectionSettings
            {
                Id = Guid.NewGuid(),
                Name = "New MySQL connection",
                Server = "",
                Database = "",
                User = "",
                Password = "",
                Port = 3306,
                Encrypt = false,
                TrustServerCertificate = true,
                StatementTimeoutSeconds = ConnectionSettings.DefaultStatementTimeoutSeconds,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.MySql),
                DatabaseType = DatabaseType.MySql
            },
            DatabaseType.SqLite => new SqLiteConnectionSettings
            {
                Id = Guid.NewGuid(),
                Name = "New SQLite connection",
                Database = "",
                User = "",
                Password = "",
                Encrypt = false,
                TrustServerCertificate = false,
                StatementTimeoutSeconds = ConnectionSettings.DefaultStatementTimeoutSeconds,
                DmlTransactionMode = ConnectionSettings.GetDefaultDmlTransactionMode(DatabaseType.SqLite),
                DatabaseType = DatabaseType.SqLite
            },
            _ => throw new NotSupportedException($"Database type {databaseType} is not supported.")
        };
    }

    private static void SanitizeAuthenticationSensitiveFields(ConnectionSettings connectionSettings)
    {
        if (connectionSettings is not SqlServerConnectionSettings sqlServer ||
            sqlServer.AuthenticationMode != SqlServerAuthenticationMode.WindowsIntegrated)
            return;

        sqlServer.User = string.Empty;
        sqlServer.Password = string.Empty;
        sqlServer.IsPasswordLoaded = true;
        sqlServer.LoadedPasswordSnapshot = string.Empty;
    }

    /// <summary>
    /// Keeps only the secret of the chosen method. A tunnel that is off keeps both, to be switched on again.
    /// </summary>
    private static void ClearUnusedSshSecret(ConnectionSettings connectionSettings)
    {
        if (connectionSettings is not ServerConnectionSettings { SshTunnel: { Enabled: true } tunnel })
            return;

        if (tunnel.AuthenticationMethod == SshAuthenticationMethod.PrivateKey)
            tunnel.Password = string.Empty;
        else
            tunnel.Passphrase = string.Empty;
    }

    private static int NormalizeStatementTimeout(int? timeoutSeconds)
    {
        if (timeoutSeconds is null)
            return ConnectionSettings.DefaultStatementTimeoutSeconds;

        return SupportedStatementTimeouts.Contains(timeoutSeconds.Value)
            ? timeoutSeconds.Value
            : ConnectionSettings.DefaultStatementTimeoutSeconds;
    }

    private async Task SelectSqLiteFileAsync()
    {
        if (SelectedConnection is not SqLiteConnectionSettings sqLiteConnection)
            return;

        var selectedPath = await _dialogService.ShowOpenDatabaseFileAsync("Select SQLite database file...");
        if (!string.IsNullOrWhiteSpace(selectedPath))
            sqLiteConnection.Database = selectedPath;
    }

    private async Task CreateSqLiteFileAsync()
    {
        if (SelectedConnection is not SqLiteConnectionSettings sqLiteConnection)
            return;

        var suggestedName = string.IsNullOrWhiteSpace(sqLiteConnection.Name)
            ? "database.db"
            : $"{sqLiteConnection.Name}.db";
        var createdPath = await _dialogService.ShowCreateDatabaseFileAsync(suggestedName, "Create SQLite database file...");
        if (!string.IsNullOrWhiteSpace(createdPath))
            sqLiteConnection.Database = createdPath;
    }

    private async Task SelectPrivateKeyFileAsync()
    {
        if (SelectedSshTunnel is not { } tunnel)
            return;

        var selectedPath = await _dialogService.ShowOpenPrivateKeyFileAsync("Select SSH private key file...");
        if (!string.IsNullOrWhiteSpace(selectedPath))
            tunnel.PrivateKeyPath = selectedPath;
    }

    private async Task RefreshDatabaseNamesAsync()
    {
        if (SelectedConnection is null)
            return;

        try
        {
            await Task.Run(() => _connectionSettingsRepository.LoadPassword(SelectedConnection));
            SanitizeAuthenticationSensitiveFields(SelectedConnection);
            var databaseProvider = _databaseProviderFactoryService.GetDatabaseProvider(SelectedConnection);
            if (await ReportTunnelSettingsErrorAsync(databaseProvider))
                return;

            var names = await databaseProvider.GetAvailableDatabaseNamesAsync();
            LoadAvailableDatabaseNames(GetCurrentDatabaseName(SelectedConnection), names);
        }
        catch (Exception ex)
        {
            await _dialogService.ShowDialogAsync(
                $"{DescribeFailure(ex.Message, "Could not load databases")}\r\n\r\n{ex.Message}",
                "Connection...",
                DialogButtons.Ok,
                DialogIcon.Error);
        }
    }

    private void LoadAvailableDatabaseNames(string? currentDatabase, IEnumerable<string>? names = null)
    {
        _availableDatabaseNames.Clear();

        var values = (names ?? Enumerable.Empty<string>())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var name in values)
            _availableDatabaseNames.Add(name);

        if (!string.IsNullOrWhiteSpace(currentDatabase) &&
            !_availableDatabaseNames.Contains(currentDatabase, StringComparer.OrdinalIgnoreCase))
        {
            _availableDatabaseNames.Insert(0, currentDatabase);
        }
    }

    private static string? GetCurrentDatabaseName(ConnectionSettings? connectionSettings) =>
        connectionSettings switch
        {
            SqlServerConnectionSettings sqlServer => sqlServer.Database,
            MySqlConnectionSettings mySql => mySql.Database,
            PostgresConnectionSettings postgres => postgres.Database,
            OracleConnectionSettings oracle => oracle.Database,
            SqLiteConnectionSettings sqLite => sqLite.Database,
            _ => null
        };
}
