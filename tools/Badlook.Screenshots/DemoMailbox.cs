using Badlook.Core.Accounts;
using Badlook.Core.Mail;
using Badlook.Storage.Database;

internal static class DemoMailbox
{
    public static async Task CreateAsync(string path)
    {
        var db = new LocalMailDatabase(path);
        await db.InitializeAsync();
        var studio = await AddAccount("Northline Studio", "studio");
        var personal = await AddAccount("Personal", "alex");
        var date = new DateTimeOffset(2026, 5, 14, 10, 32, 0, TimeSpan.Zero);

        const string letter = """
            Hi Alex,

            The ferry tickets are booked for Saturday. We have the whole morning on the island before the first tour group arrives.

            Let’s meet at the east pier at 8:15. I’ll bring the cameras and a spare tripod. Could you pick up the prints from the studio on your way down?

            I’ve attached the updated route. The walk from the lighthouse to the old boathouse takes about twenty minutes, so we should have plenty of time for lunch by the harbour.

            See you Saturday!
            Mira
            """;

        var messages = new[]
        {
            (studio, "Mira Chen", "Saturday on the island", "The ferry tickets are booked for Saturday.", 0),
            (personal, "Theo Brooks", "Re: Dinner on Friday", "Seven works for us. Should we bring dessert?", 18),
            (studio, "Elin Lind", "Spring issue · final proofs", "I moved the map to the inside cover.", 53),
            (studio, "Noah Park", "Notes from the print shop", "The warm white paper is available again.", 86),
            (personal, "Harbour Bookshop", "Your order is ready", "We’ve set aside your copy of Island Atlas.", 147),
            (studio, "Freya Hall", "Gallery opening in June", "Would the first Thursday work for you?", 1090),
            (personal, "Sam Rivera", "Sunday ride", "We’re taking the coastal path this week.", 1180),
            (studio, "Owen Bell", "Re: Cover illustration", "I like the second sketch with the gulls.", 1350),
            (personal, "West End Library", "A reminder about your loans", "Two books are due back next week.", 1490)
        };
        uint uid = 0;
        foreach (var (account, sender, subject, preview, minutes) in messages)
        {
            var id = Guid.NewGuid();
            var address = sender.Split(' ')[0].ToLowerInvariant() + "@example.org";
            var message = new MailMessage(id, account.Id, account.Inbox, ++uid, $"<{uid}@example.org>",
                subject, new EmailAddress(address, sender), date.AddMinutes(-minutes),
                uid is not (2 or 3 or 6), false, uid == 1, preview, uid == 1 ? letter : preview, null,
                To: [account.Address]);
            await db.Messages.AddAsync(message);
            if (message.HasAttachments)
                await db.Attachments.ReplaceForMessageAsync(id,
                    [new AttachmentData(Guid.NewGuid(), "Island route.pdf", "application/pdf", new byte[248_000])]);
        }

        // Two editors continued the same draft independently in the shared mailbox.
        var drafts = (await db.Folders.GetByRoleAsync(studio.Id, MailFolderRole.Drafts))!;
        await db.Folders.SetSyncStateAsync(drafts.Id, new(1, null));
        var tag = Guid.NewGuid();
        foreach (var body in new[] { "I can pick up the prints on Friday.", "Could you bring the prints to the pier?" })
        {
            await db.Messages.AddAsync(new MailMessage(Guid.NewGuid(), studio.Id, drafts.Id, ++uid,
                $"<draft-{uid}@example.org>", "Re: Saturday on the island", studio.Address, date.AddMinutes(uid),
                true, false, false, body, body, null, To: [new EmailAddress("mira@example.org", "Mira Chen")],
                DraftId: tag, UidValidity: 1));
        }

        async Task<(Guid Id, Guid Inbox, EmailAddress Address)> AddAccount(string name, string user)
        {
            var id = Guid.NewGuid();
            var address = new EmailAddress(user + "@example.com", "Alex Morgan");
            await db.Accounts.UpsertAsync(new MailAccount(id, name, address, "imap.example.com", 993, true,
                "smtp.example.com", 465, true));
            var inbox = Guid.NewGuid();
            foreach (var role in FolderRoles.Assignable.Prepend(MailFolderRole.Inbox))
            {
                var folderId = role == MailFolderRole.Inbox ? inbox : Guid.NewGuid();
                await db.Folders.UpsertAsync(new MailFolder(folderId, id, role.ToString(), role.ToString(), role));
            }
            return (id, inbox, address);
        }
    }
}
