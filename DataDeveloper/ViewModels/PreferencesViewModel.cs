using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using DataDeveloper.Core;
using DataDeveloper.Data.Ai;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using ReactiveUI;
using ReactiveUI.Reactive;
using ReactiveUI.SourceGenerators;

namespace DataDeveloper.ViewModels;

public partial class PreferencesViewModel : ViewModelBase
{
    private const string TestPrompt = "Reply with exactly the word: OK";

    private readonly IAiSettingsRepository? _settingsRepository;
    private readonly AiProviderFactoryService? _providerFactory;
    private readonly AiModelCatalog? _modelCatalog;

    // Edits of each provider's settings, kept while the user switches between providers and saved together.
    private readonly Dictionary<AiProviderType, AiProviderSettings> _drafts = [];
    private AiProviderType _providerType = AiProviderType.ClaudeCode;

    // Parameterless constructor is only for the XAML designer.
    public PreferencesViewModel()
    {
        SaveCommand = ReactiveCommand.Create<StyledElement>(_ => { });
        CancelCommand = ReactiveCommand.Create<StyledElement>(_ => { });
        TestCommand = ReactiveCommand.CreateFromTask(() => Task.CompletedTask);
        SignInCommand = ReactiveCommand.CreateFromTask(() => Task.CompletedTask);
        AllowToolsCommand = ReactiveCommand.CreateFromTask(() => Task.CompletedTask);
    }

    public PreferencesViewModel(
        IAiSettingsRepository settingsRepository,
        AiProviderFactoryService providerFactory,
        AiModelCatalog? modelCatalog = null)
    {
        _settingsRepository = settingsRepository;
        _providerFactory = providerFactory;
        _modelCatalog = modelCatalog;

        Providers = providerFactory.SupportedProviders;
        foreach (var provider in Providers)
            _drafts[provider.ProviderType] = settingsRepository.Load(provider.ProviderType);

        var chosen = settingsRepository.LoadDefaultProvider();
        _defaultProvider = Providers.FirstOrDefault(provider => provider.ProviderType == chosen) ?? Providers[0];
        _selectedProvider = _defaultProvider;
        ShowProvider(_selectedProvider);

        this.WhenAnyValue(vm => vm.SelectedProvider).Skip(1).Subscribe(provider =>
        {
            KeepEdits();
            ShowProvider(provider);
        });

        SaveCommand = ReactiveCommand.Create<StyledElement>(element => Save(element));
        CancelCommand = ReactiveCommand.Create<StyledElement>(element => element.GetParentWindow().Close());
        var idle = this.WhenAnyValue(vm => vm.IsBusy, busy => !busy);
        TestCommand = ReactiveCommand.CreateFromTask(TestAsync, idle);
        SignInCommand = ReactiveCommand.CreateFromTask(SignInAsync, idle);
        AllowToolsCommand = ReactiveCommand.CreateFromTask(AllowToolsAsync, idle);
    }

    /// <summary>The providers whose settings can be edited; the dialog lets the user pick one when there are several.</summary>
    public IReadOnlyList<AiProviderInfo> Providers { get; } = [];

    public bool HasSeveralProviders => Providers.Count > 1;

    /// <summary>The provider whose settings are shown.</summary>
    [Reactive] private AiProviderInfo? _selectedProvider;

    /// <summary>The provider new chats start with.</summary>
    [Reactive] private AiProviderInfo? _defaultProvider;

    [Reactive] private string _providerName = "Claude Code";
    [Reactive] private string _detectedPath = string.Empty;
    [Reactive] private bool _supportsSignIn = true;
    [Reactive] private IReadOnlyList<string> _modelSuggestions = [];

    [Reactive] private string _executablePath = string.Empty;
    [Reactive] private string _model = string.Empty;
    [Reactive] private decimal? _timeoutSeconds = AiProviderSettings.DefaultTimeoutSeconds;
    [Reactive] private bool _isBusy;
    [Reactive] private string _testResult = string.Empty;
    [Reactive] private bool _testSucceeded;
    [Reactive] private bool _testFailed;

    /// <summary>The test found tools the user may allow for the installed version.</summary>
    [Reactive] private bool _canAllowTools;
    private AiToolConsent? _toolConsent;

    public ReactiveCommand<StyledElement, Unit> SaveCommand { get; }
    public ReactiveCommand<StyledElement, Unit> CancelCommand { get; }
    public ReactiveCommand<Unit, Unit> TestCommand { get; }
    public ReactiveCommand<Unit, Unit> SignInCommand { get; }

    /// <summary>Allows what the last test found for the installed version, then tests again.</summary>
    public ReactiveCommand<Unit, Unit> AllowToolsCommand { get; }

    public decimal MinTimeoutSeconds => AiProviderSettings.MinTimeoutSeconds;
    public decimal MaxTimeoutSeconds => AiProviderSettings.MaxTimeoutSeconds;

    private void ShowProvider(AiProviderInfo? provider)
    {
        if (provider is null)
            return;

        _providerType = provider.ProviderType;
        var settings = _drafts[provider.ProviderType];
        ExecutablePath = settings.ExecutablePath ?? string.Empty;
        Model = settings.Model ?? string.Empty;
        TimeoutSeconds = settings.TimeoutSeconds;
        ProviderName = provider.DisplayName;
        SupportsSignIn = provider.Capabilities.SupportsSignIn;
        ShowModelSuggestions(provider.ProviderType);
        _ = RefreshModelSuggestionsAsync(provider.ProviderType, force: false);
        DetectedPath = CliExecutableLocator.Locate(provider.Capabilities.CommandName) ?? "not found";

        // A result belongs to the provider it was run for.
        TestResult = string.Empty;
        TestSucceeded = false;
        TestFailed = false;
        SetToolConsent(null);
    }

    private void ShowModelSuggestions(AiProviderType providerType) =>
        ModelSuggestions = (_modelCatalog?.GetModels(providerType) ?? _providerFactory?.Describe(providerType).Capabilities.Models ?? [])
            .Select(option => option.Id)
            .ToList();

    // The lists come from the saved settings' executable; suggestions only change while the same provider is shown.
    private async Task RefreshModelSuggestionsAsync(AiProviderType providerType, bool force)
    {
        if (_modelCatalog is null)
            return;

        await _modelCatalog.RefreshAsync(providerType, force);
        if (_providerType == providerType)
            ShowModelSuggestions(providerType);
    }

    private void KeepEdits() => _drafts[_providerType] = BuildSettings();

    private AiProviderSettings BuildSettings() => new()
    {
        ProviderType = _providerType,
        ExecutablePath = string.IsNullOrWhiteSpace(ExecutablePath) ? null : ExecutablePath.Trim(),
        Model = string.IsNullOrWhiteSpace(Model) ? null : Model.Trim(),
        TimeoutSeconds = TimeoutSeconds is { } seconds
            ? AiProviderSettings.NormalizeTimeout((int)seconds)
            : AiProviderSettings.DefaultTimeoutSeconds
    };

    private void Save(StyledElement element)
    {
        SaveAll();
        element.GetParentWindow().Close(true);
    }

    /// <summary>Stores the settings of every provider and the one new chats start with.</summary>
    public void SaveAll()
    {
        if (_settingsRepository is null)
            return;

        KeepEdits();
        foreach (var settings in _drafts.Values)
            _settingsRepository.Save(settings);

        if (DefaultProvider is { } provider)
            _settingsRepository.SaveDefaultProvider(provider.ProviderType);
    }

    private async Task SignInAsync()
    {
        if (_providerFactory is null)
            return;

        IsBusy = true;
        TestSucceeded = false;
        TestFailed = false;
        TestResult = "Waiting for the sign in to finish in your browser...";

        var signedIn = false;
        try
        {
            var provider = _providerFactory.Create(BuildSettings());
            var response = await provider.SignInAsync();
            signedIn = response.Success;

            if (!signedIn)
            {
                TestResult = response.ErrorMessage ?? "Sign in failed.";
                TestFailed = true;
            }
        }
        catch (Exception exception)
        {
            TestResult = exception.Message;
            TestFailed = true;
        }
        finally
        {
            IsBusy = false;
        }

        // Confirm right away that the CLI now answers, and read the models of the account that just signed in.
        if (signedIn)
        {
            _ = RefreshModelSuggestionsAsync(_providerType, force: true);
            await TestAsync();
        }
    }

    private void SetToolConsent(AiToolConsent? consent)
    {
        _toolConsent = consent;
        CanAllowTools = consent is not null;
    }

    private async Task AllowToolsAsync()
    {
        if (_providerFactory is null || _toolConsent is not { } consent)
            return;

        _providerFactory.Create(BuildSettings()).AllowTools(consent);
        SetToolConsent(null);
        await TestAsync();
    }

    private async Task TestAsync()
    {
        if (_providerFactory is null)
            return;

        IsBusy = true;
        TestSucceeded = false;
        TestFailed = false;
        SetToolConsent(null);
        TestResult = "Testing...";

        try
        {
            var provider = _providerFactory.Create(BuildSettings());

            var availability = await provider.CheckAvailabilityAsync();
            if (!availability.IsAvailable)
            {
                TestResult = availability.Detail ?? $"{provider.DisplayName} is not available.";
                TestFailed = true;
                SetToolConsent(availability.ToolConsent);
                return;
            }

            var stopwatch = Stopwatch.StartNew();
            var response = await provider.SendMessageAsync(new AiChatRequest(TestPrompt));
            stopwatch.Stop();

            TestSucceeded = response.Success;
            TestFailed = !response.Success;
            SetToolConsent(response.ToolConsent);
            TestResult = response.Success
                ? $"Connected ({availability.Version}, {availability.ExecutablePath}) - answered \"{response.Content}\" in {stopwatch.Elapsed.TotalSeconds:0.0}s."
                : response.ErrorMessage ?? "The assistant did not answer.";
        }
        catch (Exception exception)
        {
            TestResult = exception.Message;
            TestFailed = true;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
