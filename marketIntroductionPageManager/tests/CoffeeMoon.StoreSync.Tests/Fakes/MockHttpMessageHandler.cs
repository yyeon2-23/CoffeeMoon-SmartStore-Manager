using System.Net;
using System.Text;

namespace CoffeeMoon.StoreSync.Tests.Fakes;

/// <summary>A recorded request, for assertions about what was actually sent.</summary>
/// <param name="Method">HTTP method.</param>
/// <param name="Path">Absolute path of the request URI.</param>
/// <param name="Body">Request body, empty when there was none.</param>
/// <param name="AuthorizationHeader">Value of the Authorization header, if any.</param>
public readonly record struct RecordedRequest(
    string Method,
    string Path,
    string Body,
    string? AuthorizationHeader);

/// <summary>
/// In-process HTTP stub for the Notion and Naver APIs.
///
/// This is a message handler rather than a listening server on purpose: the tests exercise the real
/// clients end to end without opening a socket, which keeps the "no local HTTP server, no inbound
/// port" constraint true even in the test suite and in CI.
/// </summary>
public sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly List<Route> _routes = [];
    private readonly List<RecordedRequest> _requests = [];
    private readonly Lock _gate = new();

    /// <summary>Every request the handler received, in order.</summary>
    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Requests matching a method and path fragment.</summary>
    public IReadOnlyList<RecordedRequest> RequestsFor(HttpMethod method, string pathFragment)
    {
        lock (_gate)
        {
            return
            [
                .. _requests.Where(request =>
                    string.Equals(request.Method, method.Method, StringComparison.OrdinalIgnoreCase)
                    && request.Path.Contains(pathFragment, StringComparison.OrdinalIgnoreCase))
            ];
        }
    }

    /// <summary>Number of requests matching a method and path fragment.</summary>
    public int CountFor(HttpMethod method, string pathFragment) => RequestsFor(method, pathFragment).Count;

    /// <summary>Registers a handler for requests matching a method and path fragment.</summary>
    public MockHttpMessageHandler When(
        HttpMethod method,
        string pathFragment,
        Func<HttpRequestMessage, string, HttpResponseMessage> responder)
    {
        ArgumentNullException.ThrowIfNull(responder);

        lock (_gate)
        {
            _routes.Add(new Route(method, pathFragment, responder));
        }

        return this;
    }

    /// <summary>Registers a fixed JSON response.</summary>
    public MockHttpMessageHandler WhenJson(
        HttpMethod method,
        string pathFragment,
        string json,
        HttpStatusCode statusCode = HttpStatusCode.OK) =>
        When(method, pathFragment, (_, _) => JsonResponse(json, statusCode));

    /// <summary>Registers a responder whose behaviour changes by call count, for retry tests.</summary>
    public MockHttpMessageHandler WhenSequence(
        HttpMethod method,
        string pathFragment,
        params Func<HttpResponseMessage>[] responses)
    {
        ArgumentNullException.ThrowIfNull(responses);

        int index = -1;
        return When(method, pathFragment, (_, _) =>
        {
            int current = Interlocked.Increment(ref index);
            // The final response repeats, so a client that retries more than expected still gets
            // a deterministic answer instead of an index error.
            return responses[Math.Min(current, responses.Length - 1)]();
        });
    }

    /// <summary>Builds a JSON response.</summary>
    public static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        string body = request.Content is null
            ? string.Empty
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        string path = request.RequestUri?.AbsolutePath ?? string.Empty;

        lock (_gate)
        {
            _requests.Add(new RecordedRequest(
                request.Method.Method,
                path,
                body,
                request.Headers.Authorization?.ToString()));
        }

        Route? match;
        lock (_gate)
        {
            // The most recently registered matching route wins, so a test can override a route
            // established in the constructor simply by registering it again.
            match = _routes.LastOrDefault(route =>
                route.Method == request.Method
                && path.Contains(route.PathFragment, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null)
        {
            // An unrouted request is a test bug, and a 404 would be mistaken for a real API
            // behaviour, so it is reported as clearly as possible.
            return new HttpResponseMessage(HttpStatusCode.NotImplemented)
            {
                Content = new StringContent(
                    $"{{\"code\":\"TEST.NO_ROUTE\",\"message\":\"No mock route for {request.Method} {path}\"}}",
                    Encoding.UTF8,
                    "application/json"),
            };
        }

        return match.Responder(request, body);
    }

    private sealed record Route(
        HttpMethod Method,
        string PathFragment,
        Func<HttpRequestMessage, string, HttpResponseMessage> Responder);
}
