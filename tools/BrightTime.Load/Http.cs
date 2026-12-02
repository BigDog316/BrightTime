using System.Net;
using System.Net.Sockets;

namespace BrightTime.Load;

internal static class Http
{
    public const string ApiKeyHeader = "X-Api-Key";

    /// <summary>One client for the run, with as many connections as there are requests in flight.</summary>
    /// <param name="inFlight">Requests in flight at once: one connection each, at most.</param>
    /// <param name="apiKey">A partner key (D149) sent on every request, for its own rate limit.</param>
    /// <param name="connect">
    /// An address to connect to whatever the URL's host, keeping its name for TLS and tenancy
    /// (curl's <c>--resolve</c>): <c>127.0.0.1</c> for <c>kettle.localhost</c>, which Windows
    /// doesn't resolve, or one server behind a load balancer.
    /// </param>
    public static HttpClient Client(int inFlight, string? apiKey, IPAddress? connect = null)
    {
#pragma warning disable CA2000 // The client owns the handler and disposes it.
        SocketsHttpHandler handler = new()
        {
            MaxConnectionsPerServer = Math.Max(inFlight, 2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            EnableMultipleHttp2Connections = true,
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        };
        if (connect is not null)
        {
            handler.ConnectCallback = async (context, ct) =>
            {
                Socket socket = new(connect.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(connect, context.DnsEndPoint.Port), ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
#pragma warning restore CA2000
        HttpClient client = new(handler, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("BrightTime.Load/1.0");
        if (apiKey is not null)
        {
            client.DefaultRequestHeaders.Add(ApiKeyHeader, apiKey);
        }

        return client;
    }

    /// <summary>The status, after the whole body has arrived; 0 for no answer, -1 for a timeout.</summary>
    public static async Task<int> GetAsync(HttpClient http, Uri uri, CancellationToken ct)
    {
        try
        {
            using HttpResponseMessage response = await http.GetAsync(uri, HttpCompletionOption.ResponseContentRead, ct);
            return (int)response.StatusCode;
        }
        catch (HttpRequestException)
        {
            return 0;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return -1;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return -1;
        }
    }
}
