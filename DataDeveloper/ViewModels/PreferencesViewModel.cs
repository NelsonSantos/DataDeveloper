using System.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Collections.ObjectModel;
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

    // What was read from each CLI while the dialog is open: the account and the usage windows of the page, and the
    // state shown in the list.
    private readonly Dictionary<AiProviderType, AiAccountInfo?> _accounts = [];
    private readonly Dictionary<AiProviderType, IReadOnlyList<AiRateLimit>> _limits = [];

    // Parameterless constructor is only for the XAML designer.
    public PreferencesViewModel()
    {
        SaveCommand = ReactiveCommand.Create<StyledElement>(_ => { });
        CancelCommand = ReactiveCommand.Create<StyledElement>(_ => { });
        TestCommand = ReactiveCommand.CreateFromTask(() => Task.CompletedTask);
        SignInCommand = ReactiveCommand.CreateFromTask(() => Task.CompletedTask);
        AllowToolsCommand = ReactiveCommand.CreateFromTask(() => Task.CompletedTask);
        ConfirmCodeCommand = ReactiveCommand.Create(() => { });
        CancelCodeCommand = ReactiveCommand.Create(() => { });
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
        Entries = Providers.Select(provider => new AiProviderEntryViewModel(provider)).ToList();
        foreach (var provider in Providers)
            _drafts[provider.ProviderType] = settingsRepository.Load(provider.ProviderType);

        var chosen = settingsRepository.LoadDefaultProvider();
        _defaultProvider = Providers.FirstOrDefault(provider => provider.ProviderType == chosen) ?? Providers[0];
        _selectedProvider = _defaultProvider;
        _selectedEntry = Entries.First(entry => entry.Info == _selectedProvider);
        ShowProvider(_selectedProvider);

        // The list and the page show the same provider.
        this.WhenAnyValue(vm => vm.SelectedEntry).Skip(1).Where(entry => entry is not null)
            .Subscribe(entry => SelectedProvider = entry!.Info);
        this.WhenAnyValue(vm => vm.SelectedProvider).Skip(1).Where(provider => provider is not null)
            .Subscribe(provider => SelectedEntry = Entries.First(entry => entry.Info == provider));

        this.WhenAnyValue(vm => vm.SelectedProvider).Skip(1).Subscribe(provider =>
        {
            KeepEdits();
            ShowProvider(provider);
        });

        SaveCommand = ReactiveCommand.Create<StyledElement>(element => Save(element));
        CancelCommand = ReactiveCommand.Create<StyledElement>(element =>
        {
            CancelSignIn();
            element.GetParentWindow().Close();
        });
        var idle = this.WhenAnyValue(vm => vm.IsBusy, busy => !busy);
        TestCommand = ReactiveCommand.CreateFromTask(TestAsync, idle);
        SignInCommand = ReactiveCommand.CreateFromTask(SignInAsync, idle);
        AllowToolsCommand = ReactiveCommand.CreateFromTask(AllowToolsAsync, idle);
        ConfirmCodeCommand = ReactiveCommand.Create(() => { _pendingCode?.TrySetResult(AuthorizationCode); },
            this.WhenAnyValue(vm => vm.AuthorizationCode, code => !string.IsNullOrWhiteSpace(code)));
        CancelCodeCommand = ReactiveCommand.Create(CancelSignIn);

        InitialRead = ReadAllProvidersAsync();
    }

    /// <summary>The providers with their state, for the list; the page shows the selected one.</summary>
    public IReadOnlyList<AiProviderEntryViewModel> Entries { get; } = [];

    [Reactive] private AiProviderEntryViewModel? _selectedEntry;

    /// <summary>The account and plan the selected provider's CLI is signed in as; empty when unknown.</summary>
    [Reactive] private string _accountText = string.Empty;

    /// <summary>Why the selected provider is not ready, as the CLI or the check said it.</summary>
    [Reactive] private string _stateDetail = string.Empty;

    /// <summary>What the assistant can and can't do with the selected provider.</summary>
    [Reactive] private AiAssistantLimitsText _assistantLimits = AiAssistantLimits.For(AiProviderType.ClaudeCode);

    [Reactive] private bool _reportsUsage;
    [Reactive] private bool _hasUsage;

    /// <summary>The usage windows of the selected provider's account.</summary>
    public ObservableCollection<AiUsageBarItem> UsageBars { get; } = [];

    /// <summary>Completes when every provider's state was read for the first time.</summary>
    public Task InitialRead { get; } = Task.CompletedTask;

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

    // The sign-in waiting for the code of the browser, and the provider it belongs to.
    private TaskCompletionSource<string?>? _pendingCode;
    private AiProviderType _pendingCodeProvider;

    /// <summary>The selected provider's sign-in is waiting for the code the browser showed.</summary>
    [Reactive] private bool _isAskingForCode;

    /// <summary>The page to sign in on, in case the browser did not open by itself.</summary>
    [Reactive] private string _signInLink = string.Empty;

    [Reactive] private string _authorizationCode = string.Empty;

    public ReactiveCommand<Unit, Unit> ConfirmCodeCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelCodeCommand { get; }

    /// <summary>Gives up a sign-in that is waiting for its code.</summary>
    public void CancelSignIn() => _pendingCode?.TrySetResult(null);

    private async Task<string?> AskForCodeAsync(AiProviderType providerType, Uri? page, CancellationToken cancellationToken)
    {
        var pending = new TaskCompletionSource<string?>();
        _pendingCode = pending;
        _pendingCodeProvider = providerType;
        SignInLink = page?.ToString() ?? string.Empty;
        AuthorizationCode = string.Empty;
        IsAskingForCode = _providerType == providerType;

        using var registration = cancellationToken.Register(() => pending.TrySetCanceled(cancellationToken));
        try
        {
            return await pending.Task;
        }
        finally
        {
            // The code is not kept.
            _pendingCode = null;
            IsAskingForCode = false;
            SignInLink = string.Empty;
            AuthorizationCode = string.Empty;
        }
    }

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
        IsAskingForCode = _pendingCode is not null && _pendingCodeProvider == provider.ProviderType;
        SupportsSignIn = provider.Capabilities.SupportsSignIn;
        ReportsUsage = provider.Capabilities.ReadsRateLimits;
        AssistantLimits = AiAssistantLimits.For(provider.ProviderType);
        ShowRead(provider.ProviderType);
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
        CancelSignIn();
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
            var providerType = _providerType;
            var response = await provider.SignInWithCodeAsync((page, token) => AskForCodeAsync(providerType, page, token));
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

    private async Task ReadAllProvidersAsync()
    {
        // The selected one first, so its page fills in before the others'.
        foreach (var entry in Entries.OrderBy(entry => entry.Info == SelectedProvider ? 0 : 1))
            await ReadProviderAsync(entry);
    }

    /// <summary>
    /// Reads the provider's account, whether the check lets it be used and its usage windows, from the settings being
    /// edited, and shows them in the list and (for the selected provider) on the page. Never throws.
    /// </summary>
    public async Task ReadProviderAsync(AiProviderEntryViewModel entry)
    {
        if (_providerFactory is null)
            return;

        var providerType = entry.Info.ProviderType;
        entry.State = AiProviderState.Checking;
        entry.Detail = string.Empty;
        ShowRead(providerType);

        var settings = DraftOf(providerType);
        if (CliExecutableLocator.Locate(entry.Info.Capabilities.CommandName, settings.ExecutablePath) is null)
        {
            _accounts.Remove(providerType);
            _limits.Remove(providerType);
            entry.State = AiProviderState.NotInstalled;
            entry.Detail = $"{entry.Info.DisplayName} was not found. Set its path above or install it.";
            ShowRead(providerType);
            return;
        }

        try
        {
            var provider = _providerFactory.Create(settings);
            var account = await provider.ReadAccountAsync();
            _accounts[providerType] = account;

            if (account is { SignedIn: false })
            {
                _limits.Remove(providerType);
                entry.State = AiProviderState.NotSignedIn;
                entry.Detail = $"{entry.Info.DisplayName} is not signed in. Use Sign in.";
            }
            else
            {
                var availability = await provider.CheckAvailabilityAsync();
                if (availability.IsAvailable)
                {
                    entry.State = AiProviderState.Ready;
                    _limits[providerType] = await provider.ReadRateLimitsAsync() ?? [];
                }
                else
                {
                    _limits.Remove(providerType);
                    entry.State = availability.ToolConsent is not null ? AiProviderState.NeedsApproval : AiProviderState.Refused;
                    entry.Detail = availability.Detail ?? $"{entry.Info.DisplayName} is not available.";
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            entry.State = AiProviderState.Refused;
            entry.Detail = exception.Message;
        }

        ShowRead(providerType);
    }

    // Shows what was read for the provider, when it is the one on the page.
    private void ShowRead(AiProviderType providerType)
    {
        if (providerType != _providerType)
            return;

        var entry = Entries.FirstOrDefault(candidate => candidate.Info.ProviderType == providerType);
        StateDetail = entry?.State is AiProviderState.Checking or AiProviderState.Ready ? string.Empty : entry?.Detail ?? string.Empty;
        AccountText = DescribeAccount(_accounts.GetValueOrDefault(providerType));

        UsageBars.Clear();
        if (_limits.TryGetValue(providerType, out var limits))
            foreach (var bar in AiUsageBarItem.From(limits, DateTime.Now))
                UsageBars.Add(bar);

        HasUsage = UsageBars.Count > 0;
    }

    internal static string DescribeAccount(AiAccountInfo? account)
    {
        if (account is not { SignedIn: true })
            return string.Empty;

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(account.Account))
            parts.Add(account.Account!);
        if (!string.IsNullOrWhiteSpace(account.Plan))
            parts.Add($"{char.ToUpperInvariant(account.Plan![0])}{account.Plan[1..]} plan");

        return parts.Count > 0 ? string.Join(" · ", parts) : "Signed in";
    }

    // The settings being edited: the page's fields for the provider on the page, the kept edits for the others.
    private AiProviderSettings DraftOf(AiProviderType providerType) =>
        providerType == _providerType ? BuildSettings() : _drafts[providerType];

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
            if (SelectedEntry is { } entry)
                await ReadProviderAsync(entry);
        }
    }
}
