using System;
using System.Collections.Generic;
using System.Linq;
using DataDeveloper.Core;
using DataDeveloper.Data.Ai;
using ReactiveUI;
using ReactiveUI.Reactive;
using ReactiveUI.SourceGenerators;

namespace DataDeveloper.ViewModels;

/// <summary>What Preferences knows about a provider's CLI.</summary>
public enum AiProviderState
{
    /// <summary>Not read yet, or being read.</summary>
    Checking,

    /// <summary>Installed, signed in (when that can be told) and not refused by the check.</summary>
    Ready,

    NotInstalled,
    NotSignedIn,

    /// <summary>Installed, but the provider is not used because its restrictions could not be confirmed.</summary>
    Refused,

    /// <summary>Not used until the user allows what the check found.</summary>
    NeedsApproval,
}

/// <summary>A provider in the list of Preferences, with its state.</summary>
public sealed partial class AiProviderEntryViewModel : ViewModelBase
{
    public AiProviderEntryViewModel(AiProviderInfo info)
    {
        Info = info;
        this.WhenAnyValue(entry => entry.State).Subscribe(_ =>
        {
            this.RaisePropertyChanged(nameof(StateText));
            this.RaisePropertyChanged(nameof(NeedsAttention));
            this.RaisePropertyChanged(nameof(IsReady));
        });
    }

    public AiProviderInfo Info { get; }
    public string DisplayName => Info.DisplayName;

    [Reactive] private AiProviderState _state = AiProviderState.Checking;

    /// <summary>Why the provider is in this state, when the CLI or the check said so.</summary>
    [Reactive] private string _detail = string.Empty;

    public string StateText => State switch
    {
        AiProviderState.Checking => "Checking...",
        AiProviderState.Ready => "Ready",
        AiProviderState.NotInstalled => "Not installed",
        AiProviderState.NotSignedIn => "Not signed in",
        AiProviderState.Refused => "Blocked by the check",
        AiProviderState.NeedsApproval => "Needs your approval",
        _ => string.Empty
    };

    /// <summary>The state stops the provider from being used until the user does something.</summary>
    public bool NeedsAttention => State is not (AiProviderState.Checking or AiProviderState.Ready);

    public bool IsReady => State == AiProviderState.Ready;
}

/// <summary>One usage window of the account, shown as a bar when the CLI reports how much of it is used.</summary>
public sealed record AiUsageBarItem(string Label, double Percent, bool HasPercent, string Text, bool NeedsAttention)
{
    public static IReadOnlyList<AiUsageBarItem> From(IEnumerable<AiRateLimit> limits, DateTime nowLocal) =>
        limits
            .OrderBy(limit => Order(limit.WindowType))
            .Select(limit => new AiUsageBarItem(
                AiUsageFormatter.DescribeWindow(limit.WindowType),
                Math.Clamp(limit.UsedPercent ?? 0, 0, 100),
                limit.UsedPercent is not null,
                AiUsageFormatter.DescribeRateLimitState(limit, nowLocal),
                !limit.IsAllowed || limit.IsUsingOverage || limit.UsedPercent >= 90))
            .ToList();

    // The 5 hour window first, then the weekly one, then whatever else the CLI reports.
    private static int Order(string? windowType) => windowType?.ToLowerInvariant() switch
    {
        "five_hour" => 0,
        "seven_day" => 1,
        _ => 2
    };
}
