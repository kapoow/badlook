using System.Windows.Input;
using Badlook.UI.ViewModels;
using CommunityToolkit.Mvvm.Input;

namespace Badlook.UI.Tests;

/// <summary>
/// The expanded draft's editor is thrown away when the draft leaves the centre, and the page reports
/// typing only after a pause. Whatever takes a draft out of the centre must fetch the last typing first
/// (F11 in SMOKE_TEST_WINDOWS.md).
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
        };

        return (viewModel, draft);
    }

    private static Task Run(ICommand command) => ((IAsyncRelayCommand)command).ExecuteAsync(null);
}
