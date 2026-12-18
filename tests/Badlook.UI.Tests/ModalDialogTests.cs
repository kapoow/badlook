using Avalonia.Controls;
using Badlook.UI.Views;

namespace Badlook.UI.Tests;

[Collection("Headless")]
public sealed class ModalDialogTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnerReactivationIsScopedToDialogLifetime(bool suppress)
    {
        var saved = await TestApp.Session.Dispatch<bool>(async () =>
        {
            var owner = new Window();
            owner.Show();
            try
            {
                var platform = owner.PlatformImpl!;
                var callback = platform.GetType().GetProperty("GotInputWhenDisabled")!;
                var original = Assert.IsType<Action>(callback.GetValue(platform));
                var dialog = new Window();
                var result = ModalDialog.ShowAsync(dialog, owner, suppress);
                Assert.True(dialog.IsDialog);
                Assert.Same(suppress ? null : original, callback.GetValue(platform));
                dialog.Close(true);
                var accepted = await result;
                Assert.Same(original, callback.GetValue(platform));
                return accepted;
            }
            finally
            {
                owner.Close();
            }
        }, CancellationToken.None);
        Assert.True(saved);
    }
}
