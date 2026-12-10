using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DataDeveloper.Core;
using DataDeveloper.Data;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Mcp;
using DataDeveloper.Data.Services;
using DataDeveloper.Data.Services.Ssh;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using DataDeveloper.ViewModels;
using DataDeveloper.Views;
using Dock.Settings;
using Microsoft.Extensions.DependencyInjection;
using TabConnectionViewModel = DataDeveloper.ViewModels.TabConnectionViewModel;

namespace DataDeveloper;

public partial class App : Application
{
    private static readonly TimeSpan SplashMinimumDuration = TimeSpan.FromSeconds(2);
    public IServiceProvider ServiceProvider { get; private set; } = null!;

    public override void Initialize()
    {
        // Ctrl+Tab cycles the query tabs of the active connection (MainWindow); Dock's own selector would sit on the
        // outer connection dock and cycle connections instead.
        DockSettings.SelectorEnabled = false;
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        UnhandledErrorReporter.Install();

        SyntaxLoaderService.RegisterSqlHighlighting();
        SyntaxLoaderService.RegisterJsonHighlighting();
        SyntaxLoaderService.RegisterXmlHighlighting();
        
        var services = new ServiceCollection();
        var viewResolver = new ViewResolverService(services);

        services.AddSingleton<IViewResolverService, ViewResolverService>(provider => viewResolver);

        var viewLocator = new ViewLocatorService(viewResolver);
        
        services.AddSingleton<ViewLocatorService>(provider => viewLocator);
        services.AddTransient<IMainWindow, MainWindow>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<IReleaseUpdateService, ReleaseUpdateService>();
        services.AddTransient<IStructuredTextCellDialogService, StructuredTextCellDialogService>();

        this.RegisterServices(services);
        this.RegisterViewViewModel(viewResolver);
        
        ServiceProvider = services.BuildServiceProvider();
        
        DatabaseExtensionsMethods.SetServiceProvider(ServiceProvider);
        
        viewResolver.SetServiceProvider(ServiceProvider);
        
        this.DataTemplates.Add(new ViewLocatorService(viewResolver));
        DockMenu.Install(this, ServiceProvider);
        
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += (_, _) => ServiceProvider.GetRequiredService<ISshTunnelService>().Dispose();
            desktop.Exit += (_, _) => ServiceProvider.GetRequiredService<AiToolServer>().Dispose();
            _ = ShowMainWindowAsync(desktop);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void RegisterServices(IServiceCollection services)
    {
        services.AddTransient<MainWindowViewModel>();
        services.AddSingleton<IEventAggregatorService, EventAggregatorService>();
        services.AddSingleton<AppDataFileService>();
        services.AddSingleton<ISecretStore, PlatformSecretStore>();
        services.AddSingleton<IConnectionSettingsRepository, SqliteConnectionSettingsRepository>();
        services.AddSingleton<IConnectionGroupRepository, SqliteConnectionGroupRepository>();
        services.AddTransient<IConnectionDialogService, ConnectionDialogService>();
        services.AddTransient<IConnectionGroupDialogService, ConnectionGroupDialogService>();
        services.AddTransient<IConnectionExportService, ConnectionExportService>();
        services.AddTransient<IConnectionImportService, ConnectionImportService>();
        services.AddTransient<IExportConnectionsOptionsDialogService, ExportConnectionsOptionsDialogService>();
        services.AddTransient<IGenerateGuidWindowService, GenerateGuidWindowService>();
        services.AddTransient<GenerateGuidViewModel>();
        services.AddTransient<ISchemaCompareDialogService, SchemaCompareDialogService>();
        services.AddTransient<SchemaCompareViewModel>();
        services.AddTransient<IFileImportDialogService, FileImportDialogService>();
        services.AddSingleton<IWindowStateService, WindowStateService>();
        services.AddSingleton<IRecentFilesService, RecentFilesService>();
        services.AddSingleton<IRecentConnectionsService, RecentConnectionsService>();
        services.AddSingleton<ISessionTabStore, SessionTabStore>();
        services.AddSingleton<IDiagramViewStateStore, SqliteDiagramViewStateStore>();
        services.AddSingleton<DatabaseProviderFactoryService>();
        services.AddSingleton<ISshHostKeyStore, SqliteSshHostKeyStore>();
        services.AddSingleton<ISshHostKeyPrompt, SshHostKeyDialogPrompt>();
        services.AddSingleton<ISshHostKeyVerifier, SshKnownHostsVerifier>();
        services.AddSingleton<ISshTunnelClientFactory, SshNetTunnelClientFactory>();
        services.AddSingleton<ISshTunnelService, SshTunnelService>();
        // Only listens once a chat asks for tools.
        services.AddSingleton<AiToolServer>();
        services.AddSingleton<ICliProcessRunner, CliProcessRunner>();
        // Each connection gets its own folder under ai-sessions, where the CLI keeps that connection's chats. Codex
        // and Antigravity also get folders of the app's own, so the user's settings of those never reach the chat.
        services.AddSingleton(provider => new AiProviderFactoryService(
            provider.GetRequiredService<ICliProcessRunner>(),
            System.IO.Path.Combine(AppDataFileService.AppDataDirectory, "ai-sessions"),
            System.IO.Path.Combine(AppDataFileService.AppDataDirectory, "codex"),
            System.IO.Path.Combine(AppDataFileService.AppDataDirectory, "antigravity")));
        services.AddSingleton<IAiSettingsRepository, SqliteAiSettingsRepository>();
        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<IAiSettingsRepository>();
            return new AiModelCatalog(provider.GetRequiredService<AiProviderFactoryService>(), settings.Load);
        });
        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<IAiSettingsRepository>();
            return new AiRateLimitMonitor(provider.GetRequiredService<AiProviderFactoryService>(), settings.Load);
        });
        services.AddSingleton<IAiChatHistoryRepository, SqliteAiChatHistoryRepository>();
        services.AddSingleton<IAiConnectionCleanup, AiConnectionCleanup>();
        services.AddTransient<PreferencesViewModel>();
        services.AddTransient<IPreferencesDialogService, PreferencesDialogService>();
        services.AddTransient<StatementSplitter>();
    }

    private void RegisterViewViewModel(IViewResolverService resolver)
    {
        resolver.Register<TabConnectionViewModel, TabConnectionView>();
        resolver.Register<TabQueryEditorViewModel, TabQueryEditorView>();
        resolver.Register<TabDataGridViewModel, TabDataGridView>();
        resolver.Register<TabMessageViewModel, TabMessageView>();
        resolver.Register<TabTableDiagramViewModel, TabTableDiagramView>();
        resolver.Register<ConnectionSelectorViewModel, ConnectionSelectorDialog>();
        resolver.Register<ManageConnectionGroupsViewModel, ManageConnectionGroupsDialog>();
        resolver.Register<ExportConnectionsOptionsViewModel, ExportConnectionsOptionsDialog>();
        resolver.Register<PreferencesViewModel, PreferencesDialog>();
        resolver.Register<GenerateGuidViewModel, GenerateGuidWindow>();
        resolver.Register<SchemaCompareViewModel, SchemaCompareWindow>();
        resolver.Register<FileImportViewModel, FileImportWindow>();
    }

    private async void OnAboutMenuClick(object? sender, EventArgs e)
    {
        var version = ApplicationVersionHelper.GetCurrentVersion(typeof(App).Assembly);

        var dialogService = ServiceProvider.GetRequiredService<IDialogService>();
        var releaseUpdateService = ServiceProvider.GetRequiredService<IReleaseUpdateService>();
        await dialogService.ShowAboutAsync(version, () => releaseUpdateService.CheckForUpdatesAsync());
    }

    private async void OnPreferencesMenuClick(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;

        var parent = desktop.Windows.FirstOrDefault(window => window.IsActive) ?? desktop.MainWindow;
        var preferencesDialogService = ServiceProvider.GetRequiredService<IPreferencesDialogService>();
        await preferencesDialogService.ShowAsync(parent);
    }

    private async void OnMainWindowOpened(object? sender, EventArgs e)
    {
        if (sender is Window window)
            window.Opened -= OnMainWindowOpened;

        var releaseUpdateService = ServiceProvider.GetRequiredService<IReleaseUpdateService>();
        await releaseUpdateService.NotifyIfUpdateAvailableAsync();
    }

    private void OnQuitMenuClick(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private async Task ShowMainWindowAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var version = ApplicationVersionHelper.GetCurrentVersion(typeof(App).Assembly);
        var mainWindow = (MainWindow)ServiceProvider.GetRequiredService<IMainWindow>();

        var splashWindow = new SplashWindow(version);
        PositionSplashWindow(splashWindow, mainWindow);
        splashWindow.Show();

        await Task.Delay(SplashMinimumDuration);

        mainWindow.Opened += OnMainWindowOpened;
        desktop.MainWindow = mainWindow;
        mainWindow.Show();
        splashWindow.Close();
    }

    private static void PositionSplashWindow(Window splashWindow, Window mainWindow)
    {
        var splashX = mainWindow.Position.X + (int)Math.Round((mainWindow.Width - splashWindow.Width) / 2d);
        var splashY = mainWindow.Position.Y + (int)Math.Round((mainWindow.Height - splashWindow.Height) / 2d);
        splashWindow.Position = new PixelPoint(splashX, splashY);
    }
}
