using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Badlook.Core.Mail;
using Badlook.Sync;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.ViewModels;

public enum UnsubscribeState { Available, Confirming }

/// <summary>
/// The notices above a message: remote images that were blocked, and the mailing list it came from.
/// </summary>
public partial class MainWindowViewModel
{
    private Guid? _remoteImagesShownFor;
    private UnsubscribeState _unsubscribeState;
    private ICommand? _showRemoteImagesCommand;
    private ICommand? _unsubscribeCommand;
    private ICommand? _confirmUnsubscribeCommand;
    private ICommand? _cancelUnsubscribeCommand;

    /// <summary>Downloads remote images for the reader; only used once the reader asks for them.</summary>
    public RemoteImageService RemoteImages { get; } = new();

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

    public string MailingListText => SelectedMessage?.MailingList switch
    {
        { WebUrl: { } url } => $"Unsubscribe via {url.Scheme}://{url.IdnHost}{(url.IsDefaultPort ? "" : $":{url.Port}")}",
        { Mailto: { } mail } => $"Draft an unsubscribe email to {mail.UserInfo}@{mail.IdnHost}",
        _ => string.Empty,
    };

    public bool ShowUnsubscribeButton => !IsConfirmingUnsubscribe;

    public string UnsubscribeButtonText => SelectedMessage?.MailingList?.WebUrl != null ? "Unsubscribe..." : "Write email";

    public string UnsubscribeButtonToolTip => SelectedMessage?.MailingList?.WebUrl?.AbsoluteUri ?? MailingListText;

    public bool IsConfirmingUnsubscribe => UnsubscribeState == UnsubscribeState.Confirming;

    public ICommand UnsubscribeCommand => _unsubscribeCommand ??= new AsyncRelayCommand(async () =>
    {
        if (SelectedMessage is not { MailingList: { } mailingList } message)
            return;

        switch (mailingList)
        {
            case { WebUrl: not null }:
                UnsubscribeState = UnsubscribeState.Confirming;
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
        if (IsConfirmingUnsubscribe && SelectedMessage?.MailingList?.WebUrl is { } url)
        {
            UnsubscribeState = UnsubscribeState.Available;
            await OpenInBrowserAsync(url);
        }
    });

    public ICommand CancelUnsubscribeCommand => _cancelUnsubscribeCommand ??= new RelayCommand(() =>
        UnsubscribeState = UnsubscribeState.Available);

    private async Task OpenInBrowserAsync(Uri url)
    {
        if (OpenUri != null && RemoteContent.MayOpenLink(url.AbsoluteUri))
            await OpenUri(url);
    }

    /// <summary>Called when another message is selected.</summary>
    private void UpdateReaderNotices()
    {
        _unsubscribeState = UnsubscribeState.Available;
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
    }
}
