namespace Badlook.Core.Mail;

public sealed class SubmissionUncertainException(Exception inner)
    : Exception("The server may have accepted this message. Check before sending again.", inner);
