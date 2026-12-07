using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using WinDFIR.Core.Repository;

namespace WinDFIR.Tests;

/// <summary>
/// Sends HttpClient requests straight into an <see cref="IntakeRequestRouter"/> in-process, so client tests run
/// the intake's real pipeline (rate limit, auth, routing, limits) without a socket, URL ACL or Administrator.
/// </summary>
internal sealed class InProcessIntakeHandler : HttpMessageHandler
{
    private readonly IntakeRequestRouter _router;
    private readonly string _client;

    public InProcessIntakeHandler(IntakeRequestRouter router, string client = "127.0.0.1")
    {
        _router = router;
        _client = client;
    }

    /// <summary>A handler over a fresh router for <paramref name="service"/>, without an audit log.</summary>
    public static InProcessIntakeHandler For(BundleIntakeService service, string? expectedToken = null) =>
        new(new IntakeRequestRouter(service, new IntakeServerOptions { AuthToken = expectedToken, DisableAuditLog = true }));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.TryGetValues(IntakeAuth.HeaderName, out var authValues);
        string? sha = null;
        long? length = null;
        Stream body = Stream.Null;
        if (request.Content is not null)
        {
            if (request.Content.Headers.TryGetValues(HttpIntakeContract.Sha256Header, out var shaValues))
                sha = string.Join("", shaValues);
            length = request.Content.Headers.ContentLength;
            body = await request.Content.ReadAsStreamAsync(cancellationToken);
        }

        var response = await _router.HandleAsync(new IntakeRequest
        {
            Method = request.Method.Method,
            Path = request.RequestUri!.AbsolutePath,
            FilePath = QueryValue(request.RequestUri.Query, "path"),
            Authorization = authValues is null ? null : string.Join(",", authValues),
            ContentSha256 = sha,
            ContentLength = length,
            Body = body,
            Client = _client
        }, cancellationToken);

        var message = new HttpResponseMessage((System.Net.HttpStatusCode)response.StatusCode);
        if (response.Body is not null)
        {
            var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(response.Body, response.Body.GetType(), HttpIntakeContract.Json);
            message.Content = new ByteArrayContent(bytes) { Headers = { ContentType = new("application/json") } };
        }
        if (response.RetryAfter is { } retry)
            message.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retry);
        return message;
    }

    private static string? QueryValue(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq >= 0 && Uri.UnescapeDataString(pair[..eq]) == key)
                return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }
}
