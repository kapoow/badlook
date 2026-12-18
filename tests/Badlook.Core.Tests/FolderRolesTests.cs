using Badlook.Core.Mail;

namespace Badlook.Core.Tests;

public sealed class FolderRolesTests
{
    private static readonly Guid Account = Guid.NewGuid();

    [Fact]
    public void ServerRolesWin_AndNamesFillTheGaps()
    {
        var folders = FolderRoles.Resolve(
        [
            Folder("INBOX", MailFolderRole.Inbox),
            Folder("Sent Items"),
            Folder("Outgoing", MailFolderRole.Sent),
            Folder("Papperskorg"),
            Folder("Junk E-mail"),
            Folder("Projects"),
        ]);

        Assert.Equal(MailFolderRole.Inbox, RoleOf(folders, "INBOX"));
        Assert.Equal((MailFolderRole.Sent, MailFolderRoleSource.Server), RoleAndSource(folders, "Outgoing"));
        Assert.Equal(MailFolderRole.Unknown, RoleOf(folders, "Sent Items")); // Sent is already taken
        Assert.Equal((MailFolderRole.Trash, MailFolderRoleSource.Name), RoleAndSource(folders, "Papperskorg"));
        Assert.Equal(MailFolderRole.Spam, RoleOf(folders, "Junk E-mail"));
        Assert.Equal(MailFolderRole.Unknown, RoleOf(folders, "Projects"));
    }

    [Fact]
    public void UserChoice_BeatsServerAndName()
    {
        var folders = FolderRoles.Resolve(
        [
            Folder("Trash", MailFolderRole.Trash),
            Folder("Old stuff") with { Role = MailFolderRole.Trash, RoleSource = MailFolderRoleSource.User },
        ]);

        Assert.Equal((MailFolderRole.Trash, MailFolderRoleSource.User), RoleAndSource(folders, "Old stuff"));
        Assert.Equal(MailFolderRole.Unknown, RoleOf(folders, "Trash"));
    }

    [Fact]
    public void Choose_MovesTheRoleAndAutomaticGivesItBack()
    {
        IReadOnlyList<MailFolder> folders = FolderRoles.Resolve([Folder("Archive"), Folder("Kept")]);
        Assert.Equal(MailFolderRole.Archive, RoleOf(folders, "Archive"));

        var kept = folders.Single(folder => folder.Name == "Kept");
        folders = FolderRoles.Choose(folders, MailFolderRole.Archive, kept.Id);
        Assert.Equal((MailFolderRole.Archive, MailFolderRoleSource.User), RoleAndSource(folders, "Kept"));
        Assert.Equal(MailFolderRole.Unknown, RoleOf(folders, "Archive"));

        folders = FolderRoles.Choose(folders, MailFolderRole.Archive, null);
        Assert.Equal((MailFolderRole.Archive, MailFolderRoleSource.Name), RoleAndSource(folders, "Archive"));
        Assert.Equal(MailFolderRole.Unknown, RoleOf(folders, "Kept"));
    }

    [Fact]
    public void Choose_GivesAFolderOneRole()
    {
        IReadOnlyList<MailFolder> folders = FolderRoles.Resolve([Folder("Stuff"), Folder("Trash")]);
        var stuff = folders.Single(folder => folder.Name == "Stuff");

        folders = FolderRoles.Choose(folders, MailFolderRole.Archive, stuff.Id);
        folders = FolderRoles.Choose(folders, MailFolderRole.Spam, stuff.Id);

        Assert.Equal(MailFolderRole.Spam, RoleOf(folders, "Stuff"));
        Assert.DoesNotContain(folders, folder => folder.Role == MailFolderRole.Archive);
    }

    private static MailFolder Folder(string name, MailFolderRole serverRole = MailFolderRole.Unknown) =>
        new(Guid.NewGuid(), Account, name, $"INBOX.{name}", MailFolderRole.Unknown, serverRole);

    private static MailFolderRole RoleOf(IReadOnlyList<MailFolder> folders, string name) =>
        folders.Single(folder => folder.Name == name).Role;

    private static (MailFolderRole, MailFolderRoleSource) RoleAndSource(IReadOnlyList<MailFolder> folders, string name)
    {
        var folder = folders.Single(folder => folder.Name == name);
        return (folder.Role, folder.RoleSource);
    }
}
