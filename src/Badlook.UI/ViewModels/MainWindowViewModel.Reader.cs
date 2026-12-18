using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Mail;
using Badlook.Sync;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

public enum UnsubscribeState
{
    Available,
    Confirming,
    Working,
    Done,
    Failed,
}

/// <summary>
/// The notices above a message: remote images that were blocked, and the mailing list it came from.
/// </summary>
public partial class MainWindowViewModel
{
    // Lists left this session, by unsubscribe address, so their other messages say so too
    private readonly Dictionary<string, UnsubscribeResult> _unsubscribed = new(StringComparer.Ordinal);
    private Guid? _remoteImagesShownFor;
    private UnsubscribeState _unsubscribeState;
    private string? _unsubscribeError;
    private ICommand? _showRemoteImagesCommand;
    private ICommand? _unsubscribeCommand;
    private ICommand? _confirmUnsubscribeCommand;
    private ICommand? _cancelUnsubscribeCommand;
    private ICommand? _openUnsubscribePageCommand;

    /// <summary>Downloads remote images for the reader; only used once the reader asks for them.</summary>
    public RemoteImageService RemoteImages { get; } = new();

    private UnsubscribeService Unsubscriber { get; } = new();

    /// <summary>Opens a web address in the browser; set by the window, which has the launcher.</summary>
    public Func<Uri, Task>? OpenUri { get; set; }

    // Remote images

    /// <summary>The reader chose to load remote images for the selected message (until another is selected).</summary>
    public bool ShowRemoteImages => SelectedMessage != null && _remoteImagesShownFor == SelectedMessage.Id;

    public bool ShowRemoteImagesNotice => SelectedMessage is { HasRemoteImages: true } && !ShowRemoteImages;

    public ICommand ShowRemoteImagesCommand => _showRemoteImagesCommand ??= new RelayCommand(() =>
    {
        _remoteImagesShownFor = SelectedMessage?.Id;
        OnReaderNoticesChanged();
    });

    // Mailing list

    public bool ShowMailingListNotice => SelectedMessage is { MailingList: not null, IsDraft: false };

    public UnsubscribeState UnsubscribeState
    {
        get => _unsubscribeState;
        private set
        {
            if (SetProperty(ref _unsubscribeState, value))
                OnMailingListNoticeChanged();
        }
    }

    public string MailingListText
    {
        get
        {
            var list = SelectedMessage?.MailingList;
            return UnsubscribeState switch
            {
                UnsubscribeState.Confirming => $"Unsubscribe from {SelectedMessage?.Sender}? The sender is told to stop sending you this list.",
                UnsubscribeState.Working => "Unsubscribing…",
                UnsubscribeState.Done => "Unsubscribed. It can take a few days for the mail to stop.",
                UnsubscribeState.Failed => $"Couldn't unsubscribe: {_unsubscribeError}",
                _ when list is { IsOneClick: true } => "This sender accepts a one-click unsubscribe",
                _ when list?.WebUrl != null => "Unsubscribe on the sender's website",
                _ => "Unsubscribe by sending an email to the list",
            };
        }
    }

    /// <summary>The single action button while nothing is going on; confirming shows its own two.</summary>
    public bool ShowUnsubscribeButton => UnsubscribeState == UnsubscribeState.Available;

    public string UnsubscribeButtonText => SelectedMessage?.MailingList is { IsOneClick: true } ? "Unsubscribe" : "Unsubscribe…";

    public string UnsubscribeButtonToolTip => SelectedMessage?.MailingList switch
    {
        { IsOneClick: true } => "Asks the sender to remove you, after you confirm",
        { WebUrl: { } url } => $"Opens {url.Host} in your browser",
        { Mailto: not null } => "Opens a message to the list for you to send",
        _ => string.Empty,
    };

    public bool IsConfirmingUnsubscribe => UnsubscribeState == UnsubscribeState.Confirming;

    public bool CanOpenUnsubscribePage =>
        UnsubscribeState == UnsubscribeState.Failed && SelectedMessage?.MailingList?.WebUrl != null;

    public ICommand UnsubscribeCommand => _unsubscribeCommand ??= new AsyncRelayCommand(async () =>
    {
        if (SelectedMessage is not { MailingList: { } mailingList } message)
            return;

        switch (mailingList)
        {
            case { IsOneClick: true }:
                UnsubscribeState = UnsubscribeState.Confirming;
                break;
            case { WebUrl: { } url }:
                await OpenInBrowserAsync(url);
                break;
            case { } list when list.CreateMailtoDraft() is { } draft:
                await OpenComposerAsync(
                    "Unsubscribe",
                    draft,
                    string.Empty,
                    [],
                    message.AccountId,
                    $"unsubscribe:{message.Id}",
                    Guid.NewGuid(),
                    isStored: false);
                break;
        }
    });

    public ICommand ConfirmUnsubscribeCommand => _confirmUnsubscribeCommand ??= new AsyncRelayCommand(async () =>
    {
        if (SelectedMessage is not { MailingList: { OneClickUrl: { } url } list } message)
            return;

        UnsubscribeState = UnsubscribeState.Working;
        var result = await Task.Run(() => Unsubscriber.UnsubscribeAsync(list));
        if (result.Succeeded)
            _unsubscribed[url.AbsoluteUri] = result;

        // The reader may have moved on to another message while this ran
        if (SelectedMessage?.Id != message.Id)
            return;

        _unsubscribeError = result.Error;
        UnsubscribeState = result.Succeeded ? UnsubscribeState.Done : UnsubscribeState.Failed;
        StatusText = result.Succeeded ? $"Unsubscribed from {message.Sender}" : "Unsubscribe failed";
    });

    public ICommand CancelUnsubscribeCommand => _cancelUnsubscribeCommand ??= new RelayCommand(() =>
        UnsubscribeState = UnsubscribeState.Available);

    public ICommand OpenUnsubscribePageCommand => _openUnsubscribePageCommand ??= new AsyncRelayCommand(async () =>
    {
        if (SelectedMessage?.MailingList?.WebUrl is { } url)
            await OpenInBrowserAsync(url);
    });

    private async Task OpenInBrowserAsync(Uri url)
    {
        if (OpenUri != null && RemoteContent.MayOpenLink(url.AbsoluteUri))
            await OpenUri(url);
    }

    /// <summary>Called when another message is selected.</summary>
    private void UpdateReaderNotices()
    {
        _unsubscribeError = null;
        _unsubscribeState = SelectedMessage?.MailingList?.OneClickUrl is { } url && _unsubscribed.ContainsKey(url.AbsoluteUri)
            ? UnsubscribeState.Done
            : UnsubscribeState.Available;
        OnPropertyChanged(nameof(UnsubscribeState));
        OnReaderNoticesChanged();
    }

    private void OnReaderNoticesChanged()
    {
        OnPropertyChanged(nameof(ShowRemoteImages));
        OnPropertyChanged(nameof(ShowRemoteImagesNotice));
        OnPropertyChanged(nameof(ShowMailingListNotice));
        OnPropertyChanged(nameof(UnsubscribeButtonText));
        OnPropertyChanged(nameof(UnsubscribeButtonToolTip));
        OnMailingListNoticeChanged();
    }

    private void OnMailingListNoticeChanged()
    {
        OnPropertyChanged(nameof(MailingListText));
        OnPropertyChanged(nameof(ShowUnsubscribeButton));
        OnPropertyChanged(nameof(IsConfirmingUnsubscribe));
        OnPropertyChanged(nameof(CanOpenUnsubscribePage));
    }
}
