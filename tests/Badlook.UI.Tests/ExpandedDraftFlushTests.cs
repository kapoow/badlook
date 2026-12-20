using System.Windows.Input;
using Badlook.UI.ViewModels;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.Tests;

/// <summary>
/// The expanded draft's editor is thrown away when the draft leaves the centre, and the page reports
/// typing only after a pause. Whatever takes a draft out of the centre must fetch the last typing first.
/// </summary>
public sealed class ExpandedDraftFlushTests
{
    private const string LastTyping = "<div>typed just before</div>";

    [Fact]
    public async Task Collapse_KeepsTypingFromTheExpandedEditor()
    {
        var (viewModel, draft) = await ExpandedDraftAsync();

        await Run(draft.CollapseCommand);

        Assert.False(draft.IsExpanded);
        Assert.Equal(LastTyping, draft.BodyHtml);
    }

    [Fact]
    public async Task ToggleExpanded_KeepsTypingFromTheExpandedEditor()
    {
        var (_, draft) = await ExpandedDraftAsync();

        await Run(draft.ToggleExpandedCommand);

        Assert.False(draft.IsExpanded);
        Assert.Equal(LastTyping, draft.BodyHtml);
    }

    [Fact]
    public async Task Minimize_KeepsTypingFromTheExpandedEditor()
    {
        var (_, draft) = await ExpandedDraftAsync();

        await Run(draft.ToggleMinimizedCommand);

        Assert.True(draft.IsMinimized);
        Assert.Equal(LastTyping, draft.BodyHtml);
    }

    [Fact]
    public async Task NewMessage_KeepsTypingFromTheExpandedEditor()
    {
        var (viewModel, draft) = await ExpandedDraftAsync();

        await Run(viewModel.NewMessageCommand);

        Assert.Equal(2, viewModel.Composers.Count);
        Assert.False(draft.IsExpanded);
        Assert.Equal(LastTyping, draft.BodyHtml);
    }

    [Fact]
    public async Task NarrowWindow_AllDraftsRemainReachableAfterResize()
    {
        var owner = new MainWindowViewModel();
        owner.SetComposerArea(900, 600);
        for (var i = 0; i < 5; i++)
            await Run(owner.NewMessageCommand);
        Assert.Equal(5, owner.Composers.Count);
        Assert.True(owner.HasDraftOverflow);
        Assert.Equal(4, owner.MinimizedDrafts.Count);
        var oldest = owner.MinimizedDrafts.Last();
        await Run(oldest.ToggleMinimizedCommand);
        Assert.True(oldest.IsOpenInStrip);
        owner.SetComposerArea(1800, 750);
        Assert.False(owner.HasDraftOverflow);
        Assert.All(owner.Composers, draft => Assert.True(draft.IsInStrip));
    }

    [Fact]
    public async Task FailedRead_BlocksCloseCollapseAndShutdown()
    {
        var (owner, draft) = await ExpandedDraftAsync();
        draft.FlushEditor = () => throw new IOException("Editor unavailable");
        await Run(draft.CollapseCommand);
        Assert.True(draft.IsExpanded);
        await owner.CloseDraftAsync(draft);
        Assert.Same(draft, Assert.Single(owner.Composers));
        Assert.False(await owner.ShutdownAsync());
        Assert.True(draft.HasError);
    }

    [Fact]
    public async Task FailedOrSupersededRead_RequiresRetryBeforeCollapse()
    {
        var (_, draft) = await ExpandedDraftAsync();
        draft.FlushEditor = () => Task.FromResult(false);
        await Run(draft.CollapseCommand);
        Assert.True(draft.IsExpanded);
        var reply = new TaskCompletionSource<bool>();
        draft.FlushEditor = () => reply.Task;
        var collapse = Run(draft.CollapseCommand);
        draft.FlushEditor = () => Task.FromResult(true);
        reply.SetResult(true);
        await collapse;
        Assert.True(draft.IsExpanded);
        await Run(draft.CollapseCommand);
        Assert.False(draft.IsExpanded);
        Assert.False(draft.HasError);
    }

    private static async Task<(MainWindowViewModel, ComposerViewModel)> ExpandedDraftAsync()
    {
        var viewModel = new MainWindowViewModel();
        await Run(viewModel.NewMessageCommand);
        var draft = Assert.Single(viewModel.Composers);
        await Run(draft.ToggleExpandedCommand);
        Assert.True(draft.IsExpanded);

        // Like the real editor: the page answers a moment later, and only while the expanded view
        // that asked still exists
        draft.FlushEditor = async () =>
        {
            await Task.Delay(50);
            if (draft.IsExpanded)
            {
                draft.BodyHtml = LastTyping;
            }
            return draft.IsExpanded;
        };

        return (viewModel, draft);
    }

    private static Task Run(ICommand command) => ((IAsyncRelayCommand)command).ExecuteAsync(null);
}
