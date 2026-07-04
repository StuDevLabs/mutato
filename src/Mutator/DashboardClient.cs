namespace Mutator;

/// <summary>
/// Uploads a full report to the hosted Stryker Dashboard
/// (dashboard.stryker-mutator.io). PUT /api/reports/{project}/{version} with an
/// <c>X-Api-Key</c> header; body is the bare report JSON.
/// </summary>
public static class DashboardClient
{
    public static async Task<string?> UploadAsync(
        string reportJson, string project, string version, string apiKey, string? module = null)
    {
        var url = $"https://dashboard.stryker-mutator.io/api/reports/{project}/{version}";
        if (!string.IsNullOrEmpty(module))
        {
            url += $"?module={Uri.EscapeDataString(module)}";
        }

        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Put, url)
        {
            Content = new StringContent(reportJson, System.Text.Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-Api-Key", apiKey);
        var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        return resp.IsSuccessStatusCode ? body : $"ERROR {(int)resp.StatusCode}: {body}";
    }
}
