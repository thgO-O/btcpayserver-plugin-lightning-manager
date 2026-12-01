using System.Net.Http.Headers;
using System.Reflection;
using BTCPayServer.Lightning.LND;

namespace BTCPayServer.Plugins.LightningManager.Services;

internal static class LndRestGet
{
    private static readonly FieldInfo? HttpClientField = typeof(LndSwaggerClient)
        .GetField("_httpClient", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? AuthenticationField = typeof(LndSwaggerClient)
        .GetField("_Authentication", BindingFlags.Instance | BindingFlags.NonPublic);

    internal static Task<string>? TryReadAsync(LndSwaggerClient client, string path, CancellationToken token)
    {
        // BTCPay's adapter owns the configured transport and macaroon provider.
        return HttpClientField?.GetValue(client) is HttpClient http &&
               AuthenticationField?.GetValue(client) is LndAuthentication authentication
            ? ReadAsync(http, authentication, $"{client.BaseUrl}{path}", token)
            : null;
    }

    private static async Task<string> ReadAsync(HttpClient http, LndAuthentication authentication, string url,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        authentication.AddAuthentication(request);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(token);
    }
}
