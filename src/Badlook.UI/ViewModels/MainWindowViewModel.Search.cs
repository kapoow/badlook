using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Badlook.Core.Mail;

namespace Badlook.UI.ViewModels;

public partial class MainWindowViewModel
{
    private const int SearchPageSize = 100;
    private readonly Stack<SearchCursor?> _previousPages = new();
    private SearchCursor? _pageStart;
    private SearchCursor? _nextPage;
    private MailSearch? _search;
    private FolderItemViewModel? _returnFolder;
    private Guid? _returnMessageId;
    private string _searchText = "";
    private string _searchStatus = "";
    private bool _searchBusy;
    private string? _searchError;

    public string? SearchError
    {
        get => _searchError;
        private set => SetProperty(ref _searchError, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value ?? ""))
                SearchError = null;
        }
    }

    public bool ShowingSearch => _search != null;
    public bool HasPreviousPage => !_searchBusy && _previousPages.Count > 0;
    public bool HasNextPage => !_searchBusy && _nextPage != null;
    public string SearchStatus => _searchStatus;
    public string EmptyListText => ShowingSearch ? _searchStatus : _listError ?? "No messages";

    private void UpdateSearchStatus(string status, bool busy = false)
    {
        _searchBusy = busy;
        _searchStatus = status;
        OnPropertyChanged(nameof(ShowingSearch));
        OnPropertyChanged(nameof(MessageListTitle));
        OnPropertyChanged(nameof(EmptyListText));
        OnPropertyChanged(nameof(SearchStatus));
        OnPropertyChanged(nameof(HasNextPage));
        OnPropertyChanged(nameof(HasPreviousPage));
    }

    public async Task SearchAsync()
    {
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            ClearSearch();
            return;
        }

        MailSearch query;
        try
        {
            query = MailSearch.Parse(SearchText);
        }
        catch (FormatException error)
        {
            SearchError = error.Message;
            return;
        }

        if (!ShowingSearch)
        {
            _returnFolder = SelectedFolder;
            _returnMessageId = SelectedMessage?.Id;
            SelectedFolder = null;
        }
        _search = query;
        _previousPages.Clear();
        _pageStart = null;
        await LoadSearchPageAsync();
    }

    public Task ChangeSearchPageAsync(bool next)
    {
        if (next ? !HasNextPage : !HasPreviousPage)
            return Task.CompletedTask;
        if (next)
        {
            _previousPages.Push(_pageStart);
            _pageStart = _nextPage;
        }
        else
        {
            _pageStart = _previousPages.Pop();
        }
        return LoadSearchPageAsync();
    }

    private async Task LoadSearchPageAsync(Guid? selectedId = null)
    {
        if (_messageRepository is not { } repository || _search is not { } query)
            return;

        var version = ++_messageLoadVersion;
        var start = _pageStart;
        _nextPage = null;
        UpdateSearchStatus("Searching…", busy: true);
        SelectedMessage = null;
        Messages.Clear();
        try
        {
            var results = await Task.Run(() => repository.SearchAsync(query, SearchPageSize + 1, start));
            if (version != _messageLoadVersion)
                return;

            var folders = Folders.Where(f => f.Kind == SidebarItemKind.Folder).ToDictionary(f => f.Id);
            foreach (var message in results.Take(SearchPageSize))
            {
                var folder = folders.GetValueOrDefault(message.FolderId);
                var item = ToMessageListItem(message, true, folder?.Role == MailFolderRole.Drafts);
                Messages.Add(item with { Location = folder?.Name });
            }
            if (results.Count > SearchPageSize)
            {
                var last = results[SearchPageSize - 1];
                _nextPage = new(last.Date, last.Id);
            }
            // Searching must never mark the first unread hit as read.
            RestoreSelection(Messages.FirstOrDefault(m => m.Id == selectedId));
            var offset = _previousPages.Count * SearchPageSize;
            UpdateSearchStatus(Messages.Count == 0 ? "No matching messages" :
                $"{offset + 1}–{offset + Messages.Count} · All accounts");
        }
        catch (Exception ex)
        {
            if (version != _messageLoadVersion) return;
            Console.WriteLine($"Mail search failed: {ex.GetType().Name}");
            UpdateSearchStatus("Search failed. Try again.");
        }
    }

    public void ClearSearch()
    {
        SearchText = "";
        if (!ShowingSearch) return;
        SelectedFolder = Folders.FirstOrDefault(f => f.Key == _returnFolder?.Key)
                         ?? Folders.FirstOrDefault(f => f.IsSelectable);
        if (SelectedFolder == null)
            ResetSearch();
    }

    private void ResetSearch()
    {
        ++_messageLoadVersion;
        _search = null;
        _returnFolder = null;
        _returnMessageId = null;
        _previousPages.Clear();
        _pageStart = _nextPage = null;
        SearchText = "";
        UpdateSearchStatus("");
    }
}
