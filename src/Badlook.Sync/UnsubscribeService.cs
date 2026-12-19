using System.Net;
using Badlook.Core.Mail;

namespace Badlook.Sync;

/// <param name="Succeeded">The list's server accepted the request.</param>
/// <param name="Error">Why it didn't, in words for the reader.</param>
public sealed record UnsubscribeResult(bool Succeeded, string? Error = null);

/// <summary>
/// One-click unsubscribe (RFC 8058): a single POST to the list's https address, which unsubscribes without any page
/// to visit. Only made when the reader asks for it.
/// </summary>
public sealed class UnsubscribeService : IDisposable
{
    private readonly HttpClient _client;

    public UnsubscribeService(HttpClient? client = null)
    {
        // RFC 8058 asks for no redirects to be followed: the POST goes to the address the list gave, or nowhere
        _client = client ?? PublicWebClient.Create(followRedirects: false, TimeSpan.FromSeconds(30));
    }

    public async Task<UnsubscribeResult> UnsubscribeAsync(MailingList list, CancellationToken cancellationToken = default)
    {
        if (list.OneClickUrl is not { Scheme: "https" } url)
            return new UnsubscribeResult(false, "This list has no one-click unsubscribe address.");

        try
        {
            // The body is exactly what RFC 8058 specifies, and nothing identifies the reader beyond the address itself
            using var content = new FormUrlEncodedContent([new KeyValuePair<string, string>("List-Unsubscribe", "One-Click")]);
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);

            return response.IsSuccessStatusCode
                ? new UnsubscribeResult(true)
                : new UnsubscribeResult(false, $"The list's server answered {(int)response.StatusCode} {Reason(response.StatusCode)}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new UnsubscribeResult(false, ex is TaskCanceledException
                ? "The list's server didn't answer in time."
                : "Could not contact the list server.");
        }
    }

    private static string Reason(HttpStatusCode status) => status switch
    {
        >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => "(a redirect, which one-click unsubscribe doesn't follow)",
        HttpStatusCode.NotFound or HttpStatusCode.Gone => "(the address no longer exists)",
        _ => $"({status})",
    };

    public void Dispose() => _client.Dispose();
}
