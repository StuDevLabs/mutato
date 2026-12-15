using System.Net;

namespace Mutato.Cli.Records;

/// <summary>A request to a GitHub service, sent again after a pause while the service answers that it is busy.</summary>
internal static class HttpRetry
{
    public const int Attempts = 3;
    private static readonly TimeSpan Delay = TimeSpan.FromSeconds(2);

    /// <summary>The first answer that is a success or <paramref name="accept"/>, else the last one: an answer worth
    /// retrying on the final try, or any other failure at once, since a missing API or a refused token answers the
    /// same every time. The caller disposes it.</summary>
    /// <param name="request">Makes the request afresh for each try: a request is sent only once.</param>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient http, Func<HttpRequestMessage> request,
        TimeProvider time, CancellationToken ct, HttpStatusCode? accept = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var message = request();
            var response = await http.SendAsync(message, ct);
            if (response.IsSuccessStatusCode || response.StatusCode == accept || attempt == Attempts
                || (int)response.StatusCode is not (408 or 429 or >= 500))
            {
                return response;
            }

            response.Dispose();
            await Task.Delay(Delay * attempt, time, ct);
        }
    }
}
