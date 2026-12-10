using System.Reactive.Threading.Tasks;
using DataDeveloper.Data.Ai;
using DataDeveloper.Data.Enums;
using DataDeveloper.Data.Models;
using DataDeveloper.Data.Providers.SqLite;
using DataDeveloper.Interfaces;
using DataDeveloper.Services;
using DataDeveloper.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DataDeveloper.Tests.Ai;

/// <summary>Choosing the provider of each chat, with Claude and a second, fake provider.</summary>
public class AiProviderChoiceTests : IDisposable
{
    private const AiProviderType Other = (AiProviderType)99;

    private const string AnswerWithLimits = """
        {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1793242800,"rateLimitType":"five_hour"}}
        {"type":"result","is_error":false,"result":"ok","usage":{"input_tokens":10,"output_tokens":5},"modelUsage":{"claude-sonnet-5":{"inputTokens":10,"outputTokens":5,"contextWindow":1000000}}}
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("ai-choice").FullName;
    private readonly SqLiteConnectionSettings _connection = new() { Id = Guid.NewGuid(), Name = "test", Database = "test.db" };
    private readonly SqliteAiChatHistoryRepository _history;
    private readonly InMemorySettings _settings = new();
    private readonly TwoProviderFactory _factory;

    public AiProviderChoiceTests()
    {
        _history = new SqliteAiChatHistoryRepository(Path.Combine(_folder, "state.db"));
        _factory = new TwoProviderFactory(Path.Combine(_folder, "sessions"));

        var executable = Path.Combine(_folder, "claude");
        File.WriteAllText(executable, string.Empty);
        _settings.Save(new AiProviderSettings { ExecutablePath = executable });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_folder, recursive: true);
    }

    private AiChatViewModel CreateViewModel(AiRateLimitMonitor? monitor = null) =>
        new(_connection, _factory, _settings, _history, new AiSqlContextBuilder(new EmptySource(), DatabaseType.SqLite),
            rateLimitMonitor: monitor);

    // History

    [Fact]
    public void History_StoresTheProviderOfEachChat()
    {
        var claude = _history.CreateChat(_connection.Id);
        var other = _history.CreateChat(_connection.Id, providerType: Other);

        var stored = _history.ListChats(_connection.Id).ToDictionary(chat => chat.Id);

        Assert.Equal(AiProviderType.ClaudeCode, claude.ProviderType);
        Assert.Equal(AiProviderType.ClaudeCode, stored[claude.Id].ProviderType);
        Assert.Equal(Other, stored[other.Id].ProviderType);
    }

    [Fact]
    public void History_ChangingTheProviderForgetsTheSessionOfTheOldOne()
    {
        var chat = _history.CreateChat(_connection.Id, model: "opus");
        _history.SetSessionStarted(chat.Id, true, "thread-1");

        _history.SetChatProvider(chat.Id, Other, "fast");

        var stored = _history.ListChats(_connection.Id).Single();
        Assert.Equal(Other, stored.ProviderType);
        Assert.Equal("fast", stored.Model);
        Assert.False(stored.SessionStarted);
        Assert.Null(stored.ProviderSessionId);
    }

    [Fact]
    public void History_ChatsStoredBeforeProvidersWereChosenAreClaudeChats()
    {
        var database = Path.Combine(_folder, "old.db");
        using (var connection = new SqliteConnection($"Data Source={database}"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                                  create table ai_chat (id text primary key, connection_id text not null, title text not null, model text null, created_at text not null, updated_at text not null, cli_session_started integer not null default 0, provider_session_id text null);
                                  insert into ai_chat values ('0f8fad5b-d9cb-469f-a165-70867728950e', '7c9e6679-7425-40de-944b-e07fc1f90ae7', 'Old', 'opus', '2026-10-01T00:00:00.0000000Z', '2026-10-01T00:00:00.0000000Z', 1, null);
                                  """;
            command.ExecuteNonQuery();
        }

        var chat = new SqliteAiChatHistoryRepository(database).ListChats(Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7")).Single();

        Assert.Equal(AiProviderType.ClaudeCode, chat.ProviderType);
        Assert.Equal("opus", chat.Model);
        Assert.True(chat.SessionStarted);
    }

    // Settings

    [Fact]
    public void Settings_DefaultProviderIsUnsetUntilSavedAndRoundTrips()
    {
        var database = Path.Combine(_folder, "settings.db");
        Assert.Null(new SqliteAiSettingsRepository(database).LoadDefaultProvider());

        new SqliteAiSettingsRepository(database).SaveDefaultProvider(Other);
        Assert.Equal(Other, new SqliteAiSettingsRepository(database).LoadDefaultProvider());

        new SqliteAiSettingsRepository(database).SaveDefaultProvider(AiProviderType.ClaudeCode);
        Assert.Equal(AiProviderType.ClaudeCode, new SqliteAiSettingsRepository(database).LoadDefaultProvider());
    }

    [Fact]
    public void Settings_AreKeptPerProvider()
    {
        var repository = new SqliteAiSettingsRepository(Path.Combine(_folder, "settings.db"));
        repository.Save(new AiProviderSettings { Model = "opus" });
        repository.Save(new AiProviderSettings { ProviderType = Other, Model = "fast", ExecutablePath = "/opt/other" });

        Assert.Equal("opus", repository.Load(AiProviderType.ClaudeCode).Model);
        Assert.Null(repository.Load(AiProviderType.ClaudeCode).ExecutablePath);
        Assert.Equal("fast", repository.Load(Other).Model);
        Assert.Equal(Other, repository.Load(Other).ProviderType);
    }

    // Cleanup

    [Fact]
    public void Cleanup_ForgetsEachSessionWithTheProviderOfItsChat()
    {
        var claude = _history.CreateChat(_connection.Id);
        var other = _history.CreateChat(_connection.Id, providerType: Other);
        _history.SetSessionStarted(other.Id, true, "thread-9");

        new AiConnectionCleanup(_history, _settings, _factory).Forget(_connection.Id);

        Assert.Equal([claude.Id], _factory.ClaudeForgotten);
        Assert.Equal("thread-9", Assert.Single(_factory.Fake.Forgotten).ProviderSessionId);
        Assert.Empty(_history.ListChats(_connection.Id));
    }

    // Chat

    [Fact]
    public void NewChat_UsesTheProviderChosenInPreferences()
    {
        Assert.Equal(AiProviderType.ClaudeCode, CreateViewModel().ProviderType);

        _settings.SaveDefaultProvider(Other);
        var viewModel = CreateViewModel();

        Assert.Equal(Other, viewModel.ProviderType);
        Assert.Equal("fast", viewModel.Model);
        Assert.Equal(["fast", "deep"], viewModel.ModelOptions.Select(option => option.Id));
        Assert.Contains("fake-1", viewModel.CustomModelHint);
    }

    [Fact]
    public void NewChat_FallsBackToTheFirstProviderWhenTheChosenOneIsGone()
    {
        _settings.SaveDefaultProvider((AiProviderType)1234);

        Assert.Equal(AiProviderType.ClaudeCode, CreateViewModel().ProviderType);
    }

    [Fact]
    public void StoredChat_OpensWithItsOwnProvider()
    {
        _history.CreateChat(_connection.Id, model: "deep", providerType: Other);

        var viewModel = CreateViewModel();

        Assert.Equal(Other, viewModel.ProviderType);
        Assert.Equal("deep", viewModel.Model);
        Assert.Null(viewModel.UsagePage);
        Assert.False(viewModel.ReportsRateLimits);
        Assert.Empty(viewModel.UsageLimits);
    }

    [Fact]
    public void SelectModel_OfTheSameProvider_OnlyChangesTheModel()
    {
        var chat = _history.CreateChat(_connection.Id);
        _history.Append(chat.Id, new AiChatMessage(AiChatRole.User, "q", DateTime.UtcNow));
        var viewModel = CreateViewModel();

        Assert.False(viewModel.StartsNewChat(AiProviderType.ClaudeCode));
        viewModel.SelectModel(AiProviderType.ClaudeCode, "opus");

        Assert.Equal("opus", viewModel.Model);
        Assert.Single(_history.ListChats(_connection.Id));
        Assert.Equal("opus", _history.ListChats(_connection.Id).Single().Model);
    }

    [Fact]
    public void SelectModel_OfAnotherProvider_StartsANewChatWhenTheCurrentOneHasMessages()
    {
        var chat = _history.CreateChat(_connection.Id);
        _history.Append(chat.Id, new AiChatMessage(AiChatRole.User, "q", DateTime.UtcNow));
        var viewModel = CreateViewModel();

        Assert.True(viewModel.StartsNewChat(Other));
        viewModel.SelectModel(Other, "deep");

        Assert.Equal(Other, viewModel.ProviderType);
        Assert.Equal("deep", viewModel.Model);
        Assert.False(viewModel.HasMessages);
        Assert.Equal(AiProviderType.ClaudeCode, _history.ListChats(_connection.Id).Single().ProviderType);
    }

    [Fact]
    public async Task SelectModel_OfAnotherProvider_MovesAnEmptyStoredChatAndForgetsItsSession()
    {
        _factory.Runner.Answer(AnswerWithLimits);
        var viewModel = CreateViewModel();
        await viewModel.AskAsync("first");
        viewModel.ClearCommand.Execute().Subscribe();

        viewModel.SelectModel(Other, "fast");

        var stored = _history.ListChats(_connection.Id).Single();
        Assert.Equal(Other, stored.ProviderType);
        Assert.Equal("fast", stored.Model);
        Assert.False(stored.SessionStarted);
        Assert.Contains(stored.Id, _factory.ClaudeForgotten);
    }

    [Fact]
    public async Task Answers_GoToTheProviderOfTheChatAndUsageIsKeptPerProvider()
    {
        _factory.Runner.Answer(AnswerWithLimits);
        var viewModel = CreateViewModel();
        await viewModel.AskAsync("to claude");
        Assert.Equal(2, viewModel.UsageLimits.Count);
        Assert.StartsWith("This session:", viewModel.SessionUsageText);

        viewModel.SelectModel(Other, "fast");
        Assert.Empty(viewModel.UsageLimits);
        Assert.Empty(viewModel.SessionUsageText);
        Assert.Null(viewModel.UsagePage);

        await viewModel.AskAsync("to the other one");

        Assert.Equal("fast", Assert.Single(_factory.Fake.Requests).Model);
        Assert.Equal("fake answer", viewModel.Messages.Last().Content);
        Assert.Equal(
            [AiProviderType.ClaudeCode, Other],
            _history.ListChats(_connection.Id).Select(chat => chat.ProviderType).OrderBy(type => (int)type));

        viewModel.SelectModel(AiProviderType.ClaudeCode, "sonnet");
        Assert.Equal(2, viewModel.UsageLimits.Count);
        Assert.StartsWith("This session:", viewModel.SessionUsageText);
        Assert.Equal("Open usage in Claude", viewModel.UsageLinkText);
    }

    [Fact]
    public void ChatList_NamesTheProviderOfEachChat()
    {
        _history.CreateChat(_connection.Id, providerType: Other);

        var item = Assert.Single(CreateViewModel().Chats);

        Assert.StartsWith(FakeProvider.Name + " · ", item.Subtitle);
    }

    [Fact]
    public void DescribeUnavailable_SaysWhyAMissingCliCannotBeUsed()
    {
        var viewModel = CreateViewModel();

        Assert.Null(viewModel.DescribeUnavailable(_factory.Find(AiProviderType.ClaudeCode)!));
        Assert.Equal("not found, set its path in Preferences", viewModel.DescribeUnavailable(_factory.Find(Other)!));
    }

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void ModelMenu_GroupsTheModelsByProviderAndSaysWhyOneCannotBeUsed()
    {
        var viewModel = CreateViewModel();
        var view = new DataDeveloper.Views.AiChatView { DataContext = viewModel };
        var window = new Avalonia.Controls.Window { Content = view };
        window.Show();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();

        var button = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(view)
            .OfType<Avalonia.Controls.Button>().First(b => b.Name == "ModelButton");
        var menu = Assert.IsType<Avalonia.Controls.MenuFlyout>(button.Flyout);
        var providers = menu.Items.OfType<Avalonia.Controls.MenuItem>().ToList();

        Assert.Equal(2, providers.Count);
        Assert.Equal("Claude Code", providers[0].Header);
        Assert.True(providers[0].IsEnabled);
        Assert.True(providers[0].IsChecked);
        var claude = providers[0].Items.OfType<Avalonia.Controls.MenuItem>().Select(i => i.Header as string).ToList();
        foreach (var option in ClaudeCodeAiProvider.ProviderCapabilities.Models)
            Assert.Contains(option.Label, claude);
        Assert.Equal("Other Claude Code model...", claude[^1]);

        // A provider that can't be used says why, and offers no models.
        Assert.Equal($"{FakeProvider.Name} (not found, set its path in Preferences)", providers[1].Header);
        Assert.False(providers[1].IsEnabled);
        Assert.False(providers[1].IsChecked);
        Assert.Empty(providers[1].Items);
    }

    // Usage windows read without a message

    private static readonly DateTime FiveHourReset = new(2026, 12, 8, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Usage_ShowsTheWindowsReadFromTheCliBeforeTheFirstAnswer()
    {
        _factory.ClaudeLimits =
        [
            new AiRateLimit("allowed", FiveHourReset, "five_hour", UsedPercent: 20),
            new AiRateLimit("allowed", null, "seven_day", UsedPercent: 5)
        ];
        var monitor = new AiRateLimitMonitor(_factory, _settings.Load);
        await monitor.RefreshAsync(AiProviderType.ClaudeCode);

        var viewModel = CreateViewModel(monitor);

        Assert.Equal(["Session (5h)", "Weekly"], viewModel.UsageLimits.Select(limit => limit.Label));
        Assert.StartsWith("20% used", viewModel.UsageLimits[0].Detail, StringComparison.Ordinal);
        Assert.Equal("5% used", viewModel.UsageLimits[1].Detail);
        Assert.Empty(new AiRateLimitMonitor(_factory, _settings.Load).GetRateLimits(AiProviderType.ClaudeCode));
    }

    [Fact]
    public async Task Usage_IsReadAgainAfterAnAnswerAndKeepsTheShareTheAnswerDoesNotGive()
    {
        _factory.ClaudeLimits = [new AiRateLimit("allowed", FiveHourReset, "five_hour", UsedPercent: 20)];
        var monitor = new AiRateLimitMonitor(_factory, _settings.Load);
        await monitor.RefreshAsync(AiProviderType.ClaudeCode);
        var viewModel = CreateViewModel(monitor);

        // The next read fails, so the share comes from the earlier read and the rest from the answer.
        _factory.ClaudeLimits = null;
        _factory.Runner.Answer(AnswerWithLimits);
        await viewModel.AskAsync("hello");
        await monitor.RefreshAsync(AiProviderType.ClaudeCode);

        Assert.Equal(2, _factory.ClaudeLimitReads);
        Assert.StartsWith("20% used", viewModel.UsageLimits.Single(limit => limit.Label == "Session (5h)").Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Usage_IsNotReadForAProviderThatCantReadIt()
    {
        var monitor = new AiRateLimitMonitor(_factory, _settings.Load);

        await monitor.RefreshAsync(Other);

        Assert.Empty(monitor.GetRateLimits(Other));
        Assert.Equal(0, _factory.Fake.LimitReads);
    }

    // Typing a model

    [Fact]
    public void CustomModel_IsTypedForTheProviderItWasOpenedFor()
    {
        var viewModel = CreateViewModel();
        viewModel.Model = "opus";

        viewModel.BeginCustomModel(AiProviderType.ClaudeCode);
        Assert.Equal("opus", viewModel.CustomModelText);
        Assert.StartsWith("Claude Code model id", viewModel.CustomModelHint, StringComparison.Ordinal);

        viewModel.BeginCustomModel(Other);
        Assert.Equal(string.Empty, viewModel.CustomModelText);
        Assert.Contains("fake-1", viewModel.CustomModelHint);

        viewModel.CustomModelText = "  deep-3  ";
        viewModel.CommitCustomModel();

        Assert.Equal(Other, viewModel.ProviderType);
        Assert.Equal("deep-3", viewModel.Model);
        Assert.Equal($"{FakeProvider.Name} \u00B7 deep-3", viewModel.ModelButtonText);
    }

    [Fact]
    public async Task CustomModel_ForAnotherProviderStartsANewChatWhenTheCurrentOneHasMessages()
    {
        _factory.Runner.Answer(AnswerWithLimits);
        var viewModel = CreateViewModel();
        await viewModel.AskAsync("hello");
        var firstChat = viewModel.Chats.Single(chat => chat.IsCurrent).Id;

        viewModel.BeginCustomModel(Other);
        viewModel.CustomModelText = "deep-3";
        viewModel.CommitCustomModel();

        Assert.Equal(Other, viewModel.ProviderType);
        Assert.Empty(viewModel.Messages);
        Assert.Equal(AiProviderType.ClaudeCode, _history.ListChats(_connection.Id).Single(chat => chat.Id == firstChat).ProviderType);
    }

    [Fact]
    public void CustomModel_EmptyChoosesTheCliDefault()
    {
        var viewModel = CreateViewModel();
        viewModel.Model = "opus";

        viewModel.BeginCustomModel(AiProviderType.ClaudeCode);
        viewModel.CustomModelText = "   ";
        viewModel.CommitCustomModel();

        Assert.Equal(string.Empty, viewModel.Model);
        Assert.Equal("Claude Code \u00B7 CLI default", viewModel.ModelButtonText);
    }

    // Preferences

    [Fact]
    public void Preferences_KeepTheEditsOfEachProviderAndSaveThemTogether()
    {
        _settings.Save(new AiProviderSettings { ProviderType = Other, Model = "deep" });
        var preferences = new PreferencesViewModel(_settings, _factory);
        Assert.True(preferences.HasSeveralProviders);
        Assert.Equal("Claude Code", preferences.ProviderName);

        preferences.Model = "opus";
        preferences.SelectedProvider = preferences.Providers[1];
        Assert.Equal(FakeProvider.Name, preferences.ProviderName);
        Assert.Equal("deep", preferences.Model);
        Assert.False(preferences.SupportsSignIn);
        Assert.Equal(["fast", "deep"], preferences.ModelSuggestions);

        preferences.Model = "fast";
        preferences.SelectedProvider = preferences.Providers[0];
        Assert.Equal("opus", preferences.Model);

        preferences.DefaultProvider = preferences.Providers[1];
        preferences.SaveAll();

        Assert.Equal("opus", _settings.Load(AiProviderType.ClaudeCode).Model);
        Assert.Equal("fast", _settings.Load(Other).Model);
        Assert.Equal(Other, _settings.LoadDefaultProvider());
    }

    [Fact]
    public void Preferences_OpenOnTheProviderNewChatsUse()
    {
        _settings.SaveDefaultProvider(Other);

        var preferences = new PreferencesViewModel(_settings, _factory);

        Assert.Equal(Other, preferences.SelectedProvider!.ProviderType);
        Assert.Equal(Other, preferences.DefaultProvider!.ProviderType);
    }

    // Models listed by the CLI

    [Fact]
    public async Task Chat_OffersTheModelsTheCliListsAndKeepsAModelNoLongerListed()
    {
        _factory.Fake.Listed = [new AiModelOption("deep-2", "Deep 2", Description: "Newest")];
        var catalog = new AiModelCatalog(_factory, _settings.Load);
        var chat = new AiChatViewModel(_connection, _factory, _settings, _history,
            new AiSqlContextBuilder(new EmptySource(), DatabaseType.SqLite), modelCatalog: catalog);

        chat.SelectModel(Other, "deep-2");
        await catalog.RefreshAsync(Other);

        Assert.Equal(["deep-2"], chat.ModelOptions.Select(option => option.Id));
        Assert.Equal("Deep 2", chat.ModelLabel);
        // Claude's CLI listed nothing here, so its fallback aliases stay.
        Assert.Equal(ClaudeCodeAiProvider.ProviderCapabilities.Models, chat.ModelsOf(AiProviderType.ClaudeCode));

        chat.SelectModel(Other, "retired-model");
        Assert.Equal("retired-model", chat.Model);
        Assert.Equal("retired-model", chat.ModelLabel);
    }

    [Fact]
    public async Task Chat_WithoutACliListUsesTheProvidersOwnModels()
    {
        var catalog = new AiModelCatalog(_factory, _settings.Load);
        var chat = new AiChatViewModel(_connection, _factory, _settings, _history,
            new AiSqlContextBuilder(new EmptySource(), DatabaseType.SqLite), modelCatalog: catalog);

        chat.SelectModel(Other, "deep");
        await catalog.RefreshAsync(Other);

        Assert.Equal(FakeProvider.ProviderCapabilities.Models, chat.ModelOptions);
        Assert.Equal("Deep", chat.ModelLabel);
    }

    [Fact]
    public async Task Preferences_SuggestTheModelsTheCliLists()
    {
        _factory.Fake.Listed = [new AiModelOption("deep-2", "Deep 2")];
        var catalog = new AiModelCatalog(_factory, _settings.Load);
        await catalog.RefreshAsync(Other);
        var preferences = new PreferencesViewModel(_settings, _factory, catalog);

        preferences.SelectedProvider = preferences.Providers.Single(provider => provider.ProviderType == Other);

        Assert.Equal(["deep-2"], preferences.ModelSuggestions);
    }

    // Sign-ins that end with a code

    [Fact]
    public async Task Preferences_AskForTheCodeOfASignInAndForgetIt()
    {
        _factory.Fake.AsksForACode = true;
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;
        preferences.SelectedProvider = EntryOf(preferences, Other).Info;

        var signingIn = preferences.SignInCommand.Execute().ToTask();
        Assert.True(preferences.IsAskingForCode);
        Assert.Equal("https://accounts.example.test/auth", preferences.SignInLink);

        // Another provider's page doesn't ask for it.
        preferences.SelectedProvider = EntryOf(preferences, AiProviderType.ClaudeCode).Info;
        Assert.False(preferences.IsAskingForCode);
        preferences.SelectedProvider = EntryOf(preferences, Other).Info;
        Assert.True(preferences.IsAskingForCode);

        preferences.AuthorizationCode = "the-code";
        await preferences.ConfirmCodeCommand.Execute().ToTask();
        await signingIn;

        Assert.Equal("the-code", _factory.Fake.ReceivedCode);
        Assert.False(preferences.IsAskingForCode);
        Assert.Empty(preferences.AuthorizationCode);
    }

    [Fact]
    public async Task Preferences_CancelASignInWaitingForItsCode()
    {
        _factory.Fake.AsksForACode = true;
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;
        preferences.SelectedProvider = EntryOf(preferences, Other).Info;

        var signingIn = preferences.SignInCommand.Execute().ToTask();
        preferences.CancelSignIn();
        await signingIn;

        Assert.Null(_factory.Fake.ReceivedCode);
        Assert.False(preferences.IsAskingForCode);
        Assert.True(preferences.TestFailed);
    }

    // What the assistant can and can't do

    [Fact]
    public void Limits_ExplainEachThingThatIsTurnedOffWithItsReason()
    {
        var limits = AiAssistantLimits.For(AiProviderType.ClaudeCode);

        Assert.Contains(limits.Can, text => text.Contains("metadata"));
        Assert.Contains(limits.Off, item => item.Title == "Web search" && item.Reason.Contains("query written by the model"));
        Assert.Contains(limits.Off, item => item.Title.StartsWith("Shell"));
        Assert.All(limits.Off, item => Assert.False(string.IsNullOrWhiteSpace(item.Reason)));
        Assert.Same(AiAssistantLimits.For(AiProviderType.Codex).Off, limits.Off);
    }

    [Fact]
    public void Limits_HaveANoteOnlyWhereTheProviderDiffers()
    {
        Assert.True(AiAssistantLimits.For(AiProviderType.ClaudeCode).HasNote);
        Assert.True(AiAssistantLimits.For(AiProviderType.Codex).HasNote);
        Assert.NotEqual(AiAssistantLimits.For(AiProviderType.ClaudeCode).Note, AiAssistantLimits.For(AiProviderType.Codex).Note);
        Assert.False(AiAssistantLimits.For(Other).HasNote);
    }

    [Fact]
    public void Limits_FollowTheProviderOfThePreferencesPageAndOfTheChat()
    {
        var preferences = new PreferencesViewModel(_settings, _factory);
        Assert.Equal(AiAssistantLimits.For(AiProviderType.ClaudeCode), preferences.AssistantLimits);
        preferences.SelectedProvider = preferences.Providers.Single(provider => provider.ProviderType == Other);
        Assert.Equal(AiAssistantLimits.For(Other), preferences.AssistantLimits);

        var chat = CreateViewModel();
        Assert.Equal(AiAssistantLimits.For(AiProviderType.ClaudeCode), chat.AssistantLimits);
        chat.SelectModel(Other, "fast");
        Assert.Equal(AiAssistantLimits.For(Other), chat.AssistantLimits);
    }

    // Provider pages

    private PreferencesViewModel PreferencesWithTheFakeInstalled()
    {
        var executable = Path.Combine(_folder, "fake-cli");
        File.WriteAllText(executable, string.Empty);
        _settings.Save(new AiProviderSettings { ProviderType = Other, ExecutablePath = executable });
        return new PreferencesViewModel(_settings, _factory);
    }

    private static AiProviderEntryViewModel EntryOf(PreferencesViewModel preferences, AiProviderType providerType) =>
        preferences.Entries.Single(entry => entry.Info.ProviderType == providerType);

    [Fact]
    public async Task Preferences_ListEveryProviderWithTheStateOfItsCli()
    {
        _factory.Fake.Account = new AiAccountInfo(true, "someone@example.com", "plus");
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;

        Assert.Equal([AiProviderType.ClaudeCode, Other], preferences.Entries.Select(entry => entry.Info.ProviderType));
        Assert.Equal(AiProviderState.Ready, EntryOf(preferences, Other).State);
        Assert.Equal("Ready", EntryOf(preferences, Other).StateText);
        Assert.False(EntryOf(preferences, Other).NeedsAttention);
    }

    [Fact]
    public async Task Preferences_ShowAProviderWhoseCliIsNotInstalled()
    {
        var preferences = new PreferencesViewModel(_settings, _factory);
        await preferences.InitialRead;

        var entry = EntryOf(preferences, Other);
        Assert.Equal(AiProviderState.NotInstalled, entry.State);
        Assert.True(entry.NeedsAttention);

        preferences.SelectedProvider = entry.Info;
        Assert.Contains("was not found", preferences.StateDetail);
        Assert.Empty(preferences.AccountText);
    }

    [Fact]
    public async Task Preferences_ShowAProviderThatIsNotSignedIn()
    {
        _factory.Fake.Account = new AiAccountInfo(false);
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;

        preferences.SelectedProvider = EntryOf(preferences, Other).Info;

        Assert.Equal(AiProviderState.NotSignedIn, EntryOf(preferences, Other).State);
        Assert.Contains("not signed in", preferences.StateDetail);
        Assert.False(preferences.HasUsage);
    }

    [Fact]
    public async Task Preferences_ShowAProviderTheCheckRefusesAndOneWaitingForApproval()
    {
        _factory.Fake.Availability = new AiProviderAvailability(false, null, null, "its restrictions could not be confirmed");
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;

        Assert.Equal(AiProviderState.Refused, EntryOf(preferences, Other).State);
        preferences.SelectedProvider = EntryOf(preferences, Other).Info;
        Assert.Equal("its restrictions could not be confirmed", preferences.StateDetail);

        var consent = new AiToolConsent("k", "Fake 1", ["tool: does something"]);
        _factory.Fake.Availability = new AiProviderAvailability(false, null, null, "needs approval", consent);
        await preferences.ReadProviderAsync(EntryOf(preferences, Other));

        Assert.Equal(AiProviderState.NeedsApproval, EntryOf(preferences, Other).State);
    }

    [Fact]
    public async Task Preferences_ShowTheAccountAndTheUsageOfTheSelectedProvider()
    {
        _factory.Fake.Account = new AiAccountInfo(true, "someone@example.com", "plus");
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;

        preferences.SelectedProvider = EntryOf(preferences, Other).Info;

        Assert.Equal("someone@example.com \u00B7 Plus plan", preferences.AccountText);
        Assert.True(preferences.HasUsage);
        var bar = Assert.Single(preferences.UsageBars);
        Assert.Equal("Session (5h)", bar.Label);
        Assert.Equal(1, bar.Percent);
        Assert.True(bar.HasPercent);

        // Another provider's page doesn't show the first one's account.
        preferences.SelectedProvider = EntryOf(preferences, AiProviderType.ClaudeCode).Info;
        Assert.Empty(preferences.AccountText);
    }

    [Fact]
    public async Task Preferences_SelectingInTheListShowsThePageAndKeepsTheEdits()
    {
        var preferences = PreferencesWithTheFakeInstalled();
        await preferences.InitialRead;

        preferences.Model = "opus";
        preferences.SelectedEntry = EntryOf(preferences, Other);

        Assert.Equal(Other, preferences.SelectedProvider!.ProviderType);
        Assert.Equal(FakeProvider.Name, preferences.ProviderName);

        preferences.SelectedEntry = EntryOf(preferences, AiProviderType.ClaudeCode);
        Assert.Equal("opus", preferences.Model);
    }

    [Fact]
    public void Preferences_DescribeTheAccount()
    {
        Assert.Equal("someone@example.com \u00B7 Pro plan", PreferencesViewModel.DescribeAccount(new AiAccountInfo(true, "someone@example.com", "pro")));
        Assert.Equal("Signed in", PreferencesViewModel.DescribeAccount(new AiAccountInfo(true)));
        Assert.Equal(string.Empty, PreferencesViewModel.DescribeAccount(new AiAccountInfo(false, "someone@example.com")));
        Assert.Equal(string.Empty, PreferencesViewModel.DescribeAccount(null));
    }

    [Fact]
    public void UsageBars_ListTheSessionBeforeTheWeekAndWarnWhenAWindowIsClose()
    {
        var bars = AiUsageBarItem.From(
        [
            new AiRateLimit("allowed", null, "seven_day", UsedPercent: 40),
            new AiRateLimit("allowed", null, "five_hour", UsedPercent: 95),
            new AiRateLimit("allowed", null, "other_window")
        ], DateTime.Now);

        Assert.Equal(["Session (5h)", "Weekly", "other window"], bars.Select(bar => bar.Label));
        Assert.Equal([true, false, false], bars.Select(bar => bar.NeedsAttention));
        Assert.Equal([true, true, false], bars.Select(bar => bar.HasPercent));
    }

    [Fact]
    public async Task ClaudeReadsTheAccountFromTheAuthStatus()
    {
        var runner = new FixedRunner(0, """{"loggedIn":true,"authMethod":"claude.ai","email":"someone@example.com","subscriptionType":"pro"}""");
        var executable = Path.Combine(_folder, "claude");

        var account = await new ClaudeCodeAiProvider(runner, new AiProviderSettings { ExecutablePath = executable }).ReadAccountAsync();

        Assert.Equal(new AiAccountInfo(true, "someone@example.com", "pro"), account);
        Assert.Equal(["auth", "status"], runner.Requests.Single().Arguments);
    }

    [Theory]
    [InlineData("""{"loggedIn":false,"authMethod":"none"}""", false)]
    [InlineData("not json", null)]
    [InlineData("""{"other":1}""", null)]
    public void ClaudeAccount_NotSignedInOrUnreadable(string output, bool? signedIn)
    {
        var account = ClaudeCodeAiProvider.ReadAccount(output);

        Assert.Equal(signedIn, account?.SignedIn);
        Assert.Null(account?.Account);
    }

    private sealed class TwoProviderFactory(string sessionsRoot) : AiProviderFactoryService(new NeverRunner(), sessionsRoot)
    {
        public ScriptedRunner Runner { get; } = new();
        public FakeProvider Fake { get; } = new();
        public List<Guid> ClaudeForgotten { get; } = [];

        /// <summary>What reading Claude's usage windows returns; null stands for a failed read.</summary>
        public IReadOnlyList<AiRateLimit>? ClaudeLimits { get; set; }
        public int ClaudeLimitReads { get; private set; }

        private IReadOnlyList<AiRateLimit>? ReadClaudeLimits()
        {
            ClaudeLimitReads++;
            return ClaudeLimits;
        }

        public override IReadOnlyList<AiProviderInfo> SupportedProviders { get; } =
        [
            new(AiProviderType.ClaudeCode, ClaudeCodeAiProvider.Name, ClaudeCodeAiProvider.ProviderCapabilities),
            new(Other, FakeProvider.Name, FakeProvider.ProviderCapabilities)
        ];

        public override IAiProvider Create(AiProviderSettings settings)
        {
            if (settings.ProviderType != Other)
                return new RecordingClaude(new ClaudeCodeAiProvider(Runner, settings), ClaudeForgotten, ReadClaudeLimits);

            Fake.Model = settings.Model;
            return Fake;
        }
    }

    // Claude itself, noting which sessions it was asked to forget.
    private sealed class RecordingClaude(IAiProvider inner, List<Guid> forgotten, Func<IReadOnlyList<AiRateLimit>?> readLimits) : IAiProvider
    {
        public Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(readLimits());

        public AiProviderType ProviderType => inner.ProviderType;
        public string DisplayName => inner.DisplayName;
        public AiProviderCapabilities Capabilities => inner.Capabilities;

        public Task<AiProviderAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            inner.CheckAvailabilityAsync(cancellationToken);

        public Task<AiChatResponse> SendMessageAsync(AiChatRequest request, CancellationToken cancellationToken = default) =>
            inner.SendMessageAsync(request, cancellationToken);

        public void ForgetSession(AiSession session) => forgotten.Add(session.Id);

        public Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default) => inner.SignInAsync(cancellationToken);
    }

    private sealed class FakeProvider : IAiProvider
    {
        public const string Name = "Fake AI";

        public static AiProviderCapabilities ProviderCapabilities { get; } = new()
        {
            CommandName = "datadeveloper-missing-fake-cli",
            Models = [new AiModelOption("fast", "Fast"), new AiModelOption("deep", "Deep")],
            DefaultModel = "fast",
            ModelIdExample = "fake-1",
            ListsModels = true
        };

        /// <summary>What the fake CLI lists; null means it can't.</summary>
        public IReadOnlyList<AiModelOption>? Listed { get; set; }

        public Task<IReadOnlyList<AiModelOption>?> ListModelsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Listed);

        public int LimitReads { get; private set; }

        public bool AsksForACode { get; set; }
        public string? ReceivedCode { get; private set; }

        public async Task<AiChatResponse> SignInWithCodeAsync(Func<Uri?, CancellationToken, Task<string?>> askForCode,
            CancellationToken cancellationToken = default)
        {
            if (!AsksForACode)
                return AiChatResponse.Ok(string.Empty);

            ReceivedCode = await askForCode(new Uri("https://accounts.example.test/auth"), cancellationToken);
            return ReceivedCode is null ? AiChatResponse.Fail("cancelled") : AiChatResponse.Ok("Signed in.");
        }

        /// <summary>What the fake CLI says about its account; null means it can't be read.</summary>
        public AiAccountInfo? Account { get; set; }

        public AiProviderAvailability Availability { get; set; } = new(true, null, null, null);

        public Task<AiAccountInfo?> ReadAccountAsync(CancellationToken cancellationToken = default) => Task.FromResult(Account);

        public Task<IReadOnlyList<AiRateLimit>?> ReadRateLimitsAsync(CancellationToken cancellationToken = default)
        {
            LimitReads++;
            return Task.FromResult<IReadOnlyList<AiRateLimit>?>([new AiRateLimit("allowed", null, "five_hour", UsedPercent: 1)]);
        }

        public List<AiSession> Forgotten { get; } = [];
        public List<(string? Model, AiChatRequest Request)> Requests { get; } = [];
        public string? Model { get; set; }

        public AiProviderType ProviderType => Other;
        public string DisplayName => Name;
        public AiProviderCapabilities Capabilities => ProviderCapabilities;

        public Task<AiProviderAvailability> CheckAvailabilityAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Availability);

        public Task<AiChatResponse> SendMessageAsync(AiChatRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add((Model, request));
            return Task.FromResult(AiChatResponse.Ok("fake answer"));
        }

        public void ForgetSession(AiSession session) => Forgotten.Add(session);

        public Task<AiChatResponse> SignInAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(AiChatResponse.Ok(string.Empty));
    }

    private sealed class InMemorySettings : IAiSettingsRepository
    {
        private readonly Dictionary<AiProviderType, AiProviderSettings> _settings = [];
        private AiProviderType? _defaultProvider;

        public AiProviderSettings Load(AiProviderType providerType) => _settings.TryGetValue(providerType, out var stored)
            ? new AiProviderSettings
            {
                ProviderType = providerType,
                ExecutablePath = stored.ExecutablePath,
                Model = stored.Model,
                TimeoutSeconds = stored.TimeoutSeconds
            }
            : new AiProviderSettings { ProviderType = providerType };

        public void Save(AiProviderSettings settings) => _settings[settings.ProviderType] = settings;

        public AiProviderType? LoadDefaultProvider() => _defaultProvider;

        public void SaveDefaultProvider(AiProviderType providerType) => _defaultProvider = providerType;

        public bool LoadSendWithModifier() => false;

        public void SaveSendWithModifier(bool value) { }
    }

    private sealed class ScriptedRunner : ICliProcessRunner
    {
        private readonly Queue<CliProcessResult> _answers = new();

        public void Answer(string json) => _answers.Enqueue(new CliProcessResult(
            true, 0, ClaudeCodeAiProviderTests.Init + "\n" + json, string.Empty, false));

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(_answers.Dequeue());
    }

    private sealed class FixedRunner(int exitCode, string output) : ICliProcessRunner
    {
        public List<CliProcessRequest> Requests { get; } = [];

        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new CliProcessResult(true, exitCode, output, string.Empty, false));
        }
    }

    private sealed class NeverRunner : ICliProcessRunner
    {
        public Task<CliProcessResult> RunAsync(CliProcessRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class EmptySource : IAiSchemaSource
    {
        public Task<IReadOnlyList<DbObjectRef>> ListTablesAndViewsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DbObjectRef>>([]);

        public Task<IReadOnlyList<ColumnModel>> GetColumnsAsync(DbObjectRef table, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ColumnModel>>([]);

        public Task<TableKeys> GetKeysAsync(DbObjectRef table, CancellationToken cancellationToken = default) =>
            Task.FromResult(new TableKeys());
    }
}
