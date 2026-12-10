using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using DataDeveloper.Core;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Ai.Mcp;
using DataDeveloper.Data.Interfaces;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Services;
using DataDeveloper.Interfaces;
using ReactiveUI;
using ReactiveUI.Reactive;
using ReactiveUI.SourceGenerators;

namespace DataDeveloper.ViewModels;

/// <summary>The AI chat of one connection: its conversation (persisted), pending attachments and the call to the provider.</summary>
public partial class AiChatViewModel : ViewModelBase
{
    private const int MaxAttachmentFileBytes = 1_000_000;
    private const int MaxLoadedMessages = 200;
    private const int RelevantHistoryMessages = 6;

    private readonly IConnectionSettings _connection;
    private readonly AiProviderFactoryService _providerFactory;
    private readonly IAiSettingsRepository _settingsRepository;
    private readonly IAiChatHistoryRepository _historyRepository;
    private readonly AiSqlContextBuilder _contextBuilder;
    private readonly AiToolServer? _toolServer;
    private readonly AiMetadataTools? _metadataTools;
    private readonly List<AiChatMessage> _history = [];
    private Guid? _chatId;
    private bool _isApplyingChat;
    private IReadOnlyList<DbObjectRef> _allObjects = [];
    private CancellationTokenSource? _cancellation;
    // What this session consumed and the account's usage windows, kept per provider: each has its own account.
    private readonly Dictionary<AiProviderType, AiUsage> _sessionUsage = [];
    private AiUsage? _lastUsage;
    private bool _sessionStarted;
    private string? _providerSessionId;
    private bool _redescribeSchema;
    private long? _contextWindow;
    private readonly Dictionary<AiProviderType, Dictionary<string, AiRateLimit>> _rateLimits = [];
    private FailedTurn? _failedTurn;
    private readonly AiModelCatalog? _modelCatalog;
    private readonly AiRateLimitMonitor? _rateLimitMonitor;

    public AiChatViewModel(
        IConnectionSettings connection,
        AiProviderFactoryService providerFactory,
        IAiSettingsRepository settingsRepository,
        IAiChatHistoryRepository historyRepository,
        AiSqlContextBuilder contextBuilder,
        AiToolServer? toolServer = null,
        AiMetadataTools? metadataTools = null,
        AiModelCatalog? modelCatalog = null,
        AiRateLimitMonitor? rateLimitMonitor = null)
    {
        _connection = connection;
        _providerFactory = providerFactory;
        _settingsRepository = settingsRepository;
        _historyRepository = historyRepository;
        _contextBuilder = contextBuilder;
        _toolServer = toolServer;
        _metadataTools = metadataTools;
        _modelCatalog = modelCatalog;
        _rateLimitMonitor = rateLimitMonitor;
        _providerType = NewChatProvider();
        _customModelProvider = _providerType;

        // The panel opens the connection's most recently active conversation; a new one is created on first use.
        LoadChat(historyRepository.ListChats(connection.Id).FirstOrDefault());
        RefreshChats();

        var canSend = this.WhenAnyValue(vm => vm.IsBusy, vm => vm.Draft, (busy, draft) => !busy && !string.IsNullOrWhiteSpace(draft));
        SendCommand = ReactiveCommand.CreateFromTask(() => SendFromComposerAsync(Draft), canSend);
        _retryCommand = ReactiveCommand.CreateFromTask(RetryAsync, this.WhenAnyValue(vm => vm.IsBusy, busy => !busy));
        _allowToolsCommand = ReactiveCommand.CreateFromTask(AllowToolsAndRetryAsync, this.WhenAnyValue(vm => vm.IsBusy, busy => !busy));
        StopCommand = ReactiveCommand.Create(Stop, this.WhenAnyValue(vm => vm.IsBusy));
        ClearCommand = ReactiveCommand.Create(ClearHistory, this.WhenAnyValue(vm => vm.IsBusy, busy => !busy));
        NewChatCommand = ReactiveCommand.Create(StartNewChat, this.WhenAnyValue(vm => vm.IsBusy, busy => !busy));
        AttachWholeQueryCommand = ReactiveCommand.Create(() => AttachCurrentQuery(selectionOnly: false));
        AttachSelectionCommand = ReactiveCommand.Create(() => AttachCurrentQuery(selectionOnly: true));

        _sendWithModifier = settingsRepository.LoadSendWithModifier();
        this.WhenAnyValue(vm => vm.SendWithModifier).Skip(1).Subscribe(settingsRepository.SaveSendWithModifier);

        this.WhenAnyValue(vm => vm.ObjectFilter).Subscribe(_ => ApplyObjectFilter());
        this.WhenAnyValue(vm => vm.SendWithModifier).Subscribe(_ =>
        {
            this.RaisePropertyChanged(nameof(InputHint));
        });
        this.WhenAnyValue(vm => vm.Model).Subscribe(_ =>
        {
            this.RaisePropertyChanged(nameof(ModelLabel));
            this.RaisePropertyChanged(nameof(ModelButtonText));
        });
        this.WhenAnyValue(vm => vm.CustomModelProvider).Skip(1).Subscribe(_ => this.RaisePropertyChanged(nameof(CustomModelHint)));
        this.WhenAnyValue(vm => vm.ProviderType).Skip(1).Subscribe(providerType =>
        {
            CustomModelProvider = providerType;
            RefreshRateLimits();
            foreach (var name in new[]
                     {
                         nameof(Provider), nameof(ModelOptions), nameof(ModelLabel), nameof(ModelButtonText), nameof(UsagePage),
                         nameof(UsageLinkText), nameof(UsageLinkTip), nameof(ReportsRateLimits), nameof(AssistantLimits)
                     })
                this.RaisePropertyChanged(name);
            RefreshUsage();
        });
        this.WhenAnyValue(vm => vm.Model).Skip(1).Subscribe(model =>
        {
            if (!_isApplyingChat && _chatId is { } chatId)
                _historyRepository.SetChatModel(chatId, model);
        });

        if (modelCatalog is not null)
        {
            SubscribeWeakly(handler => modelCatalog.ModelsChanged += handler, handler => modelCatalog.ModelsChanged -= handler,
                (chat, providerType) => chat.OnModelsChanged(providerType));
            RefreshModels();
        }

        if (rateLimitMonitor is not null)
        {
            SubscribeWeakly(handler => rateLimitMonitor.RateLimitsChanged += handler, handler => rateLimitMonitor.RateLimitsChanged -= handler,
                (chat, providerType) => chat.ApplyReadRateLimits(providerType));
            foreach (var provider in Providers)
                ApplyReadRateLimits(provider.ProviderType);
            RefreshRateLimits();
        }
    }

    // The catalog and the monitor live as long as the app; a weak reference lets a closed chat go. Their events may
    // come from any thread, so they are handled on the UI thread.
    private void SubscribeWeakly(
        Action<Action<AiProviderType>> subscribe,
        Action<Action<AiProviderType>> unsubscribe,
        Action<AiChatViewModel, AiProviderType> handle)
    {
        var chat = new WeakReference<AiChatViewModel>(this);
        Action<AiProviderType>? handler = null;
        handler = providerType =>
        {
            if (chat.TryGetTarget(out var target))
                RxSchedulers.MainThreadScheduler.Schedule(() => handle(target, providerType));
            else
                unsubscribe(handler!);
        };
        subscribe(handler);
    }

    /// <summary>
    /// Reads the account's usage windows of the chat's provider again when the ones kept are old (or always, with
    /// <paramref name="force"/>); the usage updates when they arrive.
    /// </summary>
    public void RefreshRateLimits(bool force = false)
    {
        if (_rateLimitMonitor is not null)
            _ = _rateLimitMonitor.RefreshAsync(ProviderType, force);
    }

    // The windows read from the CLI replace those known from answers. Whether extra usage is being used comes only
    // with answers, so it is kept while the window is the same one.
    private void ApplyReadRateLimits(AiProviderType providerType)
    {
        if (_rateLimitMonitor is null)
            return;

        var read = _rateLimitMonitor.GetRateLimits(providerType);
        if (read.Count == 0)
            return;

        var known = RateLimitsOf(providerType);
        foreach (var limit in read)
        {
            var window = limit.WindowType ?? string.Empty;
            known[window] = known.TryGetValue(window, out var previous) && previous.IsUsingOverage && previous.ResetsAtUtc == limit.ResetsAtUtc
                ? limit with { IsUsingOverage = true }
                : limit;
        }

        if (providerType == ProviderType)
            RefreshUsage();
    }

    /// <summary>Raised on the UI thread when a provider's list of models changed, so the model menu can be rebuilt.</summary>
    public event Action? ModelListsChanged;

    /// <summary>Reads the providers' lists of models again when the ones kept are old; the menu updates when they arrive.</summary>
    public void RefreshModels()
    {
        if (_modelCatalog is null)
            return;

        foreach (var provider in Providers)
            _ = _modelCatalog.RefreshAsync(provider.ProviderType);
    }

    /// <summary>The models offered for a provider: the list its CLI reported, or the provider's fallback list.</summary>
    public IReadOnlyList<AiModelOption> ModelsOf(AiProviderType providerType) =>
        _modelCatalog?.GetModels(providerType) ?? _providerFactory.Describe(providerType).Capabilities.Models;

    private void OnModelsChanged(AiProviderType providerType)
    {
        if (providerType == ProviderType)
        {
            this.RaisePropertyChanged(nameof(ModelOptions));
            this.RaisePropertyChanged(nameof(ModelLabel));
            this.RaisePropertyChanged(nameof(ModelButtonText));
        }

        ModelListsChanged?.Invoke();
    }

    /// <summary>The providers the app supports, in the order the model menu offers them.</summary>
    public IReadOnlyList<AiProviderInfo> Providers => _providerFactory.SupportedProviders;

    /// <summary>The provider of the chat being shown.</summary>
    public AiProviderInfo Provider => _providerFactory.Describe(ProviderType);

    public ObservableCollection<AiChatMessageViewModel> Messages { get; } = [];
    public ObservableCollection<AiAttachmentItem> Attachments { get; } = [];
    public ObservableCollection<DbObjectRef> ObjectChoices { get; } = [];

    /// <summary>The connection's conversations as listed in the picker, most recently active first.</summary>
    public ObservableCollection<AiChatListItem> Chats { get; } = [];

    /// <summary>
    /// Models the chat's provider offers in the picker; any other model or pinned version can be typed through
    /// "Other model...".
    /// </summary>
    public IReadOnlyList<AiModelOption> ModelOptions => ModelsOf(ProviderType);

    /// <summary>The provider "Other model..." was opened for; the typed model is chosen for it.</summary>
    [Reactive] private AiProviderType _customModelProvider;

    /// <summary>The model id being typed in "Other model...".</summary>
    [Reactive] private string _customModelText = string.Empty;

    public string CustomModelHint => _providerFactory.Describe(CustomModelProvider).Capabilities.ModelIdExample is { } example
        ? $"{_providerFactory.Describe(CustomModelProvider).DisplayName} model id (e.g. {example}) or alias"
        : $"{_providerFactory.Describe(CustomModelProvider).DisplayName} model id or alias";

    /// <summary>Starts typing a model for the provider; the current model is offered when it is the chat's provider.</summary>
    public void BeginCustomModel(AiProviderType providerType)
    {
        CustomModelProvider = providerType;
        CustomModelText = providerType == ProviderType ? Model?.Trim() ?? string.Empty : string.Empty;
    }

    /// <summary>
    /// Chooses the typed model, like a model picked from the menu: for another provider this starts a new chat when the
    /// current one has messages. An empty text chooses the CLI's default.
    /// </summary>
    public void CommitCustomModel() => SelectModel(CustomModelProvider, CustomModelText?.Trim() ?? string.Empty);

    /// <summary>Text of the model button: with several providers it also names the chat's provider.</summary>
    public string ModelButtonText => Providers.Count > 1 ? $"{Provider.DisplayName} \u00B7 {ModelLabel}" : ModelLabel;

    public Uri? UsagePage => Provider.Capabilities.UsagePage;

    public string UsageLinkText => $"Open usage in {Provider.Capabilities.UsagePageName ?? Provider.DisplayName}";

    public string UsageLinkTip => $"Your plan's full usage is shown by {Provider.Capabilities.UsagePageName ?? Provider.DisplayName}.";

    /// <summary>What the assistant can and can't do with this chat's provider.</summary>
    public AiAssistantLimitsText AssistantLimits => AiAssistantLimits.For(ProviderType);

    public bool ReportsRateLimits => Provider.Capabilities.ReportsRateLimits;

    /// <summary>Text of the model button: the friendly name when the model is known, otherwise the id typed by the user.</summary>
    public string ModelLabel => string.IsNullOrWhiteSpace(Model)
        ? "CLI default"
        : ModelOptions.FirstOrDefault(option => string.Equals(option.Id, Model.Trim(), StringComparison.OrdinalIgnoreCase))?.Label
          ?? Model.Trim();

    /// <summary>
    /// Name and text of the active query; the argument asks for the selection only (null when nothing is selected).
    /// Set by the connection view model.
    /// </summary>
    public Func<bool, (string Name, string Text)?>? CurrentQueryProvider { get; set; }

    /// <summary>Puts code into the active query editor; returns false when there is none.</summary>
    public Func<string, bool>? InsertIntoEditor { get; set; }

    public bool HasMessages => Messages.Count > 0;

    /// <summary>The account's usage windows as last reported by the CLI; the CLI gives their state and reset time, not a percentage.</summary>
    public ObservableCollection<AiUsageLimitItem> UsageLimits { get; } = [];

    private const string NoUsageYet = "Appears after the first answer.";
    private const double ContextWarningFraction = 0.8;

    [Reactive] private string _draft = string.Empty;
    [Reactive] private bool _isBusy;
    [Reactive] private string _statusText = string.Empty;
    [Reactive] private string _model = string.Empty;
    [Reactive] private AiProviderType _providerType;
    [Reactive] private string _objectFilter = string.Empty;

    /// <summary>How full the model's context is for this chat, 0 to 1; drives the ring next to the model button.</summary>
    [Reactive] private double _contextFraction;

    /// <summary>"35.1k / 1.0M · 3%", or a hint until the first answer reports it.</summary>
    [Reactive] private string _contextText = NoUsageYet;

    /// <summary>True when a usage window is not "allowed", extra usage is being spent or the context is nearly full.</summary>
    [Reactive] private bool _usageNeedsAttention;

    /// <summary>What the latest answer consumed, empty until the first answer.</summary>
    [Reactive] private string _lastAnswerText = string.Empty;

    /// <summary>What the answers of this session consumed so far, empty until the first answer.</summary>
    [Reactive] private string _sessionUsageText = string.Empty;

    /// <summary>Title of the conversation being shown ("New chat" until its first question names it).</summary>
    [Reactive] private string _chatTitle = AiChatTitles.Default;

    /// <summary>True when Cmd/Ctrl+Enter sends and Enter adds a line; false (default) when Enter sends.</summary>
    [Reactive] private bool _sendWithModifier;

    // Handed to the latest error bubble only, which is where "Try again" shows.
    private readonly ReactiveCommand<Unit, Unit> _retryCommand;
    private readonly ReactiveCommand<Unit, Unit> _allowToolsCommand;

    public ReactiveCommand<Unit, Unit> SendCommand { get; }
    public ReactiveCommand<Unit, Unit> StopCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearCommand { get; }
    public ReactiveCommand<Unit, Unit> NewChatCommand { get; }
    public ReactiveCommand<Unit, Unit> AttachWholeQueryCommand { get; }
    public ReactiveCommand<Unit, Unit> AttachSelectionCommand { get; }

    /// <summary>The key that sends together with Enter on this platform: Cmd on macOS, Ctrl elsewhere.</summary>
    public static string ModifierName => OperatingSystem.IsMacOS() ? "Cmd+" : "Ctrl+";

    public string InputHint => SendWithModifier
        ? $"Ask something... ({ModifierName}Enter sends, Enter adds a line)"
        : "Ask something... (Enter sends, Shift+Enter adds a line)";

    /// <summary>Forget the cached object list (after a schema refresh).</summary>
    public void InvalidateSchema()
    {
        _contextBuilder.Invalidate();
        _metadataTools?.Invalidate();
        _allObjects = [];

        // Structures the conversation already holds may be out of date now, so the next message describes them again.
        _redescribeSchema = true;
    }

    /// <summary>Stops a running request; called when the connection closes.</summary>
    public void CancelPendingRequest() => _cancellation?.Cancel();

    /// <summary>Sends a message built by the app (for example "fix this error") with optional attachments.</summary>
    public async Task AskAsync(string prompt, IEnumerable<AiAttachmentItem>? attachments = null)
    {
        if (IsBusy)
        {
            StatusText = "Wait for the current answer first.";
            return;
        }

        if (attachments is not null)
        {
            foreach (var attachment in attachments)
                Attachments.Add(attachment);
        }

        await SendFromComposerAsync(prompt);
    }

    public AiAttachmentItem CreateTextAttachment(string name, string content) =>
        new(name, content, null, RemoveAttachment);

    public async Task AttachFileAsync(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxAttachmentFileBytes)
            {
                StatusText = $"\"{info.Name}\" is larger than {MaxAttachmentFileBytes / 1_000_000} MB.";
                return;
            }

            var bytes = await File.ReadAllBytesAsync(path);
            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                StatusText = $"\"{info.Name}\" is not a text file.";
                return;
            }

            Attachments.Add(CreateTextAttachment(info.Name, System.Text.Encoding.UTF8.GetString(bytes)));
            StatusText = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText = exception.Message;
        }
    }

    public void AttachObjects(IEnumerable<DbObjectRef> objects)
    {
        foreach (var databaseObject in objects)
        {
            if (Attachments.Any(a => a.DatabaseObject is not null && a.DatabaseObject == databaseObject))
                continue;

            Attachments.Add(new AiAttachmentItem(databaseObject.QualifiedName, null, databaseObject, RemoveAttachment));
        }
    }

    public async Task LoadObjectChoicesAsync()
    {
        try
        {
            _allObjects = await _contextBuilder.GetObjectsAsync();
        }
        catch (Exception exception)
        {
            StatusText = $"The database objects could not be listed: {exception.Message}";
            _allObjects = [];
        }

        ApplyObjectFilter();
    }

    /// <summary>
    /// The warning to show on a suggested script that can lose data (DROP, TRUNCATE, DELETE/UPDATE without a real WHERE,
    /// ALTER TABLE ... DROP), or null. Checked locally, per the connection's dialect; the model is not involved.
    /// </summary>
    public string? AssessRisk(string code)
    {
        var risks = DestructiveSqlDetector.Find(code, _connection.DatabaseType);
        return risks.Count == 0 ? null : string.Join(" ", risks.Select(risk => risk.Description).Distinct());
    }

    public void InsertCode(string code)
    {
        if (InsertIntoEditor?.Invoke(code) != true)
            StatusText = "Open a query tab to insert code into.";
    }

    private void AttachCurrentQuery(bool selectionOnly)
    {
        var query = CurrentQueryProvider?.Invoke(selectionOnly);
        if (query is not { } current || string.IsNullOrWhiteSpace(current.Text))
        {
            StatusText = selectionOnly ? "Select some text in the query first." : "The current query is empty.";
            return;
        }

        Attachments.Add(CreateTextAttachment(current.Name, current.Text));
        StatusText = string.Empty;
    }

    private void RemoveAttachment(AiAttachmentItem attachment) => Attachments.Remove(attachment);

    private void ApplyObjectFilter()
    {
        var filter = ObjectFilter.Trim();
        ObjectChoices.Clear();
        foreach (var item in _allObjects.Where(o => filter.Length == 0 || o.QualifiedName.Contains(filter, StringComparison.OrdinalIgnoreCase)).Take(200))
            ObjectChoices.Add(item);
    }

    private void Stop() => _cancellation?.Cancel();

    /// <summary>Reloads the picker's list; call when it opens so the times and counts are current.</summary>
    public void RefreshChats()
    {
        var now = DateTime.UtcNow;
        Chats.Clear();
        foreach (var chat in _historyRepository.ListChats(_connection.Id))
            Chats.Add(new AiChatListItem(chat, chat.Id == _chatId, now, SwitchToChat, RenameChat, DeleteChat,
                Providers.Count > 1 ? _providerFactory.Describe(chat.ProviderType).DisplayName : null));
    }

    // Shows a conversation (null = a brand new one that is only stored when its first question is sent).
    private void LoadChat(AiChatInfo? chat)
    {
        _isApplyingChat = true;
        _chatId = chat?.Id;
        _sessionStarted = chat?.SessionStarted ?? false;
        _providerSessionId = chat?.ProviderSessionId;
        ChatTitle = chat?.Title ?? AiChatTitles.Default;
        ProviderType = chat?.ProviderType ?? NewChatProvider();
        Model = !string.IsNullOrWhiteSpace(chat?.Model) ? chat.Model : DefaultModelOf(ProviderType);
        _isApplyingChat = false;

        _history.Clear();
        Messages.Clear();
        _failedTurn = null;
        Attachments.Clear();
        StatusText = string.Empty;

        // The context belongs to the conversation, so it starts over until the next answer reports it.
        _lastUsage = null;
        RefreshUsage();

        if (chat is not null)
        {
            foreach (var message in _historyRepository.LoadMessages(chat.Id, MaxLoadedMessages))
            {
                _history.Add(message);
                Messages.Add(new AiChatMessageViewModel(message.Role, message.Content, false, InsertCode, AssessRisk));
            }
        }

        this.RaisePropertyChanged(nameof(HasMessages));
    }

    /// <summary>The provider new chats start with: the one chosen in Preferences, or the first the app supports.</summary>
    private AiProviderType NewChatProvider() =>
        _settingsRepository.LoadDefaultProvider() is { } chosen && _providerFactory.Find(chosen) is not null
            ? chosen
            : _providerFactory.SupportedProviders[0].ProviderType;

    // The model from Preferences, otherwise the provider's own default; empty leaves it to the CLI.
    private string DefaultModelOf(AiProviderType providerType) =>
        _settingsRepository.Load(providerType).Model is { Length: > 0 } preferred && !string.IsNullOrWhiteSpace(preferred)
            ? preferred
            : _providerFactory.Describe(providerType).Capabilities.DefaultModel ?? string.Empty;

    /// <summary>
    /// Picks a model, maybe of another provider. A chat with messages stays with its provider, since only that provider
    /// holds its session: choosing another provider then starts a new chat. An empty chat just changes provider.
    /// </summary>
    public void SelectModel(AiProviderType providerType, string modelId)
    {
        if (IsBusy)
            return;

        if (providerType == ProviderType)
        {
            Model = modelId;
            return;
        }

        if (_providerFactory.Find(providerType) is null)
            return;

        if (_history.Count > 0)
        {
            LoadChat(null);
            RefreshChats();
        }

        _isApplyingChat = true;
        ProviderType = providerType;
        Model = modelId;
        _isApplyingChat = false;

        if (_chatId is { } chatId)
        {
            // A cleared chat may still hold a session of the previous provider.
            ForgetCliSession(chatId, _sessionStarted, _providerSessionId, _historyRepository.ListChats(_connection.Id)
                .FirstOrDefault(chat => chat.Id == chatId)?.ProviderType ?? providerType);
            _historyRepository.SetChatProvider(chatId, providerType, modelId);
            _sessionStarted = false;
            _providerSessionId = null;
        }
    }

    /// <summary>Why the provider can't be used, when that is known without starting it; null otherwise.</summary>
    public string? DescribeUnavailable(AiProviderInfo provider)
    {
        var settings = _settingsRepository.Load(provider.ProviderType);
        return CliExecutableLocator.Locate(provider.Capabilities.CommandName, settings.ExecutablePath) is null
            ? "not found, set its path in Preferences"
            : null;
    }

    /// <summary>True when choosing a model of this provider starts a new chat.</summary>
    public bool StartsNewChat(AiProviderType providerType) => providerType != ProviderType && _history.Count > 0;

    private void StartNewChat()
    {
        // An empty conversation is already a blank page.
        if (_chatId is null || _history.Count == 0)
        {
            if (_chatId is null)
                LoadChat(null);
            return;
        }

        LoadChat(null);
        RefreshChats();
    }

    private void SwitchToChat(AiChatListItem item)
    {
        if (IsBusy || item.Id == _chatId)
            return;

        LoadChat(_historyRepository.ListChats(_connection.Id).FirstOrDefault(chat => chat.Id == item.Id));
        RefreshChats();
    }

    private void RenameChat(AiChatListItem item)
    {
        if (IsBusy && item.Id == _chatId)
            return;

        _historyRepository.RenameChat(item.Id, item.EditTitle);
        if (item.Id == _chatId)
            ChatTitle = AiChatTitles.FromText(item.EditTitle);

        RefreshChats();
    }

    private void DeleteChat(AiChatListItem item)
    {
        if (IsBusy && item.Id == _chatId)
            return;

        var stored = _historyRepository.ListChats(_connection.Id).FirstOrDefault(chat => chat.Id == item.Id);
        _historyRepository.DeleteChat(item.Id);
        ForgetCliSession(item.Id, stored?.SessionStarted ?? false, stored?.ProviderSessionId, stored?.ProviderType ?? ProviderType);
        if (item.Id == _chatId)
            LoadChat(_historyRepository.ListChats(_connection.Id).FirstOrDefault());

        RefreshChats();
    }

    private void ClearHistory()
    {
        if (_chatId is { } chatId)
        {
            // The CLI session remembers the messages that are being cleared, so it has to go too.
            _historyRepository.Clear(chatId);
            ForgetCliSession(chatId, _sessionStarted, _providerSessionId, ProviderType);
            _sessionStarted = false;
            _providerSessionId = null;
        }

        _history.Clear();
        Messages.Clear();
        _failedTurn = null;
        this.RaisePropertyChanged(nameof(HasMessages));
        StatusText = string.Empty;
    }

    // Sends what is in the composer, which is emptied.
    private async Task SendFromComposerAsync(string text)
    {
        text = text.Trim();
        if (text.Length == 0)
            return;

        var attachments = Attachments.ToList();
        Draft = string.Empty;
        Attachments.Clear();

        await SendAsync(text, attachments);
    }

    // The user allows what the provider found (for that installed version) and the question goes again.
    private async Task AllowToolsAndRetryAsync()
    {
        if (IsBusy || _failedTurn?.ToolConsent is not { } toolConsent)
            return;

        _providerFactory.Create(_settingsRepository.Load(toolConsent.Provider)).AllowTools(toolConsent.Consent);
        await RetryAsync();
    }

    // Takes the unanswered question and its error out of the conversation and sends the same message again. The composer
    // is left alone: it may already hold the next question.
    private async Task RetryAsync()
    {
        if (IsBusy || _failedTurn is not { } failed)
            return;

        _failedTurn = null;
        if (_chatId is { } chatId && _history.Count > 0 && ReferenceEquals(_history[^1], failed.Stored))
        {
            _historyRepository.RemoveLastQuestion(chatId);
            _history.RemoveAt(_history.Count - 1);
        }

        Messages.Remove(failed.Error);
        Messages.Remove(failed.Question);

        await SendAsync(failed.Text, failed.Attachments);
    }

    private async Task SendAsync(string text, IReadOnlyList<AiAttachmentItem> attachments)
    {
        if (_failedTurn is { } older)
        {
            older.Error.RetryCommand = null;
            older.Error.AllowToolsCommand = null;
            _failedTurn = null;
        }

        var files = attachments.Where(a => a.TextContent is not null).Select(a => new AiTextAttachment(a.Name, a.TextContent!)).ToList();
        var objects = attachments.Where(a => a.DatabaseObject is not null).Select(a => a.DatabaseObject!).ToList();
        var historyText = AiPromptComposer.DescribeForHistory(text, files, objects.Select(o => o.QualifiedName).ToList());

        StatusText = string.Empty;

        var previous = AiTranscriptFormatter.TrimHistory(_history);

        // Structures already in the conversation are not sent again. Only answered messages count: after a failed call
        // there is no telling whether the model ever received what went with it.
        var redescribeSchema = _redescribeSchema;
        var knownStructure = redescribeSchema
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : AiSqlContextBuilder.FindDescribedObjects(_history
                .Where((_, index) => index + 1 < _history.Count && _history[index + 1].Role == AiChatRole.Assistant)
                .Select(m => m.ModelContent));
        _redescribeSchema = false;

        // The question shows at once; it is stored when the model's view of it is known.
        var userMessage = new AiChatMessage(AiChatRole.User, historyText, DateTime.UtcNow);
        var question = new AiChatMessageViewModel(AiChatRole.User, historyText, false, InsertCode, AssessRisk);
        Messages.Add(question);
        this.RaisePropertyChanged(nameof(HasMessages));
        AiChatMessage? stored = null;
        AiChatMessageViewModel? error = null;
        (AiProviderType Provider, AiToolConsent Consent)? toolConsent = null;

        IsBusy = true;
        _cancellation = new CancellationTokenSource();
        var cancellationToken = _cancellation.Token;

        try
        {
            var settings = _settingsRepository.Load(ProviderType);
            if (!string.IsNullOrWhiteSpace(Model))
                settings.Model = Model.Trim();

            var provider = _providerFactory.Create(settings);

            // The model reads the structures it needs through the app's tools; without them they go with the message.
            using var tools = OpenTools(provider);
            var withTools = tools is not null;

            // Tables mentioned or attached in recent turns stay relevant, so their structure keeps being offered.
            var recentText = string.Join("\n", previous.TakeLast(RelevantHistoryMessages).Select(m => m.ModelContent ?? m.Content));
            var relevantText = text + "\n" + string.Join("\n", files.Select(f => f.Content)) + "\n" + recentText;

            // The system prompt is the same on every call (the CLI caches it); the structure of the relevant objects
            // goes with the message instead, and only what the conversation doesn't have yet.
            // With the tools only the objects attached on purpose are described up front.
            var structureText = withTools ? string.Empty : relevantText;
            var systemPrompt = await _contextBuilder.BuildStableSystemPromptAsync(withTools, cancellationToken);
            var newStructure = await _contextBuilder.BuildStructureContextAsync(structureText, objects, knownStructure, cancellationToken);
            var prompt = AiPromptComposer.Compose(text, files, newStructure);

            // A call that starts from nothing (a new session, a lost one, or no session at all) needs every structure.
            var freshPrompt = knownStructure.Count == 0
                ? prompt
                : AiPromptComposer.Compose(text, files, await _contextBuilder.BuildStructureContextAsync(structureText, objects, null, cancellationToken));

            // Keep what the model saw, so later turns and a rebuilt session still have the attachments and structures.
            var modelContent = files.Count > 0 || newStructure.Length > 0 ? prompt : null;
            var remembered = userMessage with { ModelContent = modelContent };
            Remember(remembered);
            stored = remembered;
            NameChatAfterFirstQuestion(text);

            var session = CreateSession();
            var request = new AiChatRequest(session is null ? freshPrompt : prompt, systemPrompt, previous, session, freshPrompt, tools?.Access);
            var response = await provider.SendMessageAsync(request, cancellationToken);
            RecordUsage(response);

            if (response.Success)
            {
                // The id changes when the provider had to start the session over.
                var providerSessionId = response.SessionId ?? _providerSessionId;
                if (session is not null && (!_sessionStarted || providerSessionId != _providerSessionId))
                {
                    _sessionStarted = true;
                    _providerSessionId = providerSessionId;
                    _historyRepository.SetSessionStarted(session.Id, true, providerSessionId);
                }

                AddMessage(new AiChatMessage(AiChatRole.Assistant, response.Content, DateTime.UtcNow), persist: true);
            }
            else if (response.ToolConsent is { } consent)
            {
                error = AddError(response.ErrorMessage ?? consent.Summary);
                toolConsent = (ProviderType, consent);
            }
            else
            {
                error = AddError($"{response.ErrorMessage} (Check Preferences > AI Assistant.)");
            }
        }
        catch (OperationCanceledException)
        {
            error = AddError("Stopped.");
        }
        catch (Exception exception)
        {
            error = AddError(exception.Message);
        }
        finally
        {
            if (stored is null)
            {
                Remember(userMessage);
                stored = userMessage;
                NameChatAfterFirstQuestion(text);
            }

            if (error is not null)
            {
                _redescribeSchema |= redescribeSchema;
                _failedTurn = new FailedTurn(text, attachments, stored, question, error, toolConsent);
                error.RetryCommand = _retryCommand;
                if (toolConsent is { Consent: var consent })
                {
                    error.AllowToolsCommand = _allowToolsCommand;
                    error.AllowToolsHint = $"Use {consent.Version} with these tools and send the message again. Asked again when the version changes.";
                }
            }

            IsBusy = false;
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    /// <summary>
    /// A new address and token for this one message, revoked when it is answered; null when the provider or the app can't
    /// offer the tools, and the structures then go in the message as before.
    /// </summary>
    private AiToolEndpoint? OpenTools(IAiProvider provider)
    {
        if (_toolServer is null || _metadataTools is null || !provider.Capabilities.SupportsAppTools)
            return null;

        try
        {
            return _toolServer.Open(_metadataTools.Tools);
        }
        catch (Exception exception) when (exception is System.Net.Sockets.SocketException or ObjectDisposedException or IOException)
        {
            return null;
        }
    }

    // The provider keeps the conversation, in a folder of its own for the connection.
    private AiSession? CreateSession()
    {
        var folder = _providerFactory.GetSessionFolder(_connection.Id);
        return folder is null || _chatId is not { } chatId ? null : new AiSession(chatId, _sessionStarted, folder, _providerSessionId);
    }

    private void ForgetCliSession(Guid chatId, bool started, string? providerSessionId, AiProviderType providerType)
    {
        try
        {
            _providerFactory.Create(_settingsRepository.Load(providerType))
                .ForgetSession(new AiSession(chatId, started, _providerFactory.GetSessionFolder(_connection.Id), providerSessionId));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The stored session is only a cache of the conversation; failing to remove it must not block the user.
        }
    }

    private void NameChatAfterFirstQuestion(string text)
    {
        if (_chatId is not { } chatId || ChatTitle != AiChatTitles.Default)
            return;

        var title = AiChatTitles.FromText(text);
        _historyRepository.RenameChat(chatId, title);
        ChatTitle = title;
        RefreshChats();
    }

    // Keeps the running total of the session, the size of the context and the latest state of each usage window the CLI reported.
    private void RecordUsage(AiChatResponse response)
    {
        if (response.Usage is { } usage)
        {
            _sessionUsage[ProviderType] = _sessionUsage.TryGetValue(ProviderType, out var total) ? total.Add(usage) : usage;
            _lastUsage = usage;
            _contextWindow = usage.ContextWindow ?? _contextWindow;
        }

        if (response.RateLimits is { Count: > 0 } limits)
        {
            // An answer may not say how much of a window is used; the share last read stays until it is read again.
            var known = CurrentRateLimits;
            foreach (var limit in limits)
            {
                var window = limit.WindowType ?? string.Empty;
                known[window] = limit.UsedPercent is null && known.TryGetValue(window, out var previous) && previous.UsedPercent is { } used
                    ? limit with { UsedPercent = used }
                    : limit;
            }
        }

        RefreshUsage();
        // The answer used part of the account's windows.
        RefreshRateLimits(force: true);
    }

    private void RefreshUsage()
    {
        if (_lastUsage is { } last)
        {
            ContextFraction = AiUsageFormatter.ContextFraction(last.ContextTokens, _contextWindow);
            ContextText = _contextWindow is { } window
                ? AiUsageFormatter.DescribeContext(last.ContextTokens, window)
                : $"{AiUsageFormatter.FormatTokens(last.ContextTokens)} tokens";
            LastAnswerText = "Last answer: " + AiUsageFormatter.Describe(last);
        }
        else
        {
            ContextFraction = 0;
            ContextText = NoUsageYet;
            LastAnswerText = string.Empty;
        }

        SessionUsageText = _sessionUsage.TryGetValue(ProviderType, out var session) ? "This session: " + AiUsageFormatter.Describe(session) : string.Empty;

        var now = DateTime.Now;
        UsageLimits.Clear();
        if (!ReportsRateLimits)
        {
            UsageNeedsAttention = ContextFraction >= ContextWarningFraction;
            return;
        }

        var limits = CurrentRateLimits;
        AddLimitRow(limits, "five_hour", now);
        AddLimitRow(limits, "seven_day", now);
        foreach (var other in limits.Values.Where(l => l.WindowType is not ("five_hour" or "seven_day")).OrderBy(l => l.WindowType))
            UsageLimits.Add(new AiUsageLimitItem(AiUsageFormatter.DescribeWindow(other.WindowType), AiUsageFormatter.DescribeRateLimitState(other, now), !other.IsAllowed || other.IsUsingOverage));

        UsageNeedsAttention = ContextFraction >= ContextWarningFraction || UsageLimits.Any(l => l.IsWarning);
    }

    private Dictionary<string, AiRateLimit> CurrentRateLimits => RateLimitsOf(ProviderType);

    private Dictionary<string, AiRateLimit> RateLimitsOf(AiProviderType providerType)
    {
        if (!_rateLimits.TryGetValue(providerType, out var limits))
            _rateLimits[providerType] = limits = new Dictionary<string, AiRateLimit>(StringComparer.OrdinalIgnoreCase);
        return limits;
    }

    private void AddLimitRow(Dictionary<string, AiRateLimit> limits, string windowType, DateTime now)
    {
        var label = AiUsageFormatter.DescribeWindow(windowType);
        if (limits.TryGetValue(windowType, out var limit))
            UsageLimits.Add(new AiUsageLimitItem(label, AiUsageFormatter.DescribeRateLimitState(limit, now), !limit.IsAllowed || limit.IsUsingOverage));
        else
            UsageLimits.Add(new AiUsageLimitItem(label, limits.Count == 0 ? NoUsageYet : "Not reported by the CLI.", false));
    }

    // Adds the message to the conversation the model sees and stores it, creating the chat on first use.
    private void Remember(AiChatMessage message)
    {
        _history.Add(message);
        _chatId ??= _historyRepository.CreateChat(_connection.Id, model: Model, providerType: ProviderType).Id;
        _historyRepository.Append(_chatId.Value, message);
    }

    private void AddMessage(AiChatMessage message, bool persist)
    {
        if (persist)
            Remember(message);
        else
            _history.Add(message);

        Messages.Add(new AiChatMessageViewModel(message.Role, message.Content, false, InsertCode, AssessRisk));
        this.RaisePropertyChanged(nameof(HasMessages));
    }

    private AiChatMessageViewModel AddError(string text)
    {
        var error = new AiChatMessageViewModel(AiChatRole.Assistant, text, true, null);
        Messages.Add(error);
        this.RaisePropertyChanged(nameof(HasMessages));
        return error;
    }

    // The latest question that got no answer, kept (in memory only) so it can be sent again as it was.
    private sealed record FailedTurn(
        string Text,
        IReadOnlyList<AiAttachmentItem> Attachments,
        AiChatMessage Stored,
        AiChatMessageViewModel Question,
        AiChatMessageViewModel Error,
        (AiProviderType Provider, AiToolConsent Consent)? ToolConsent = null);
}
