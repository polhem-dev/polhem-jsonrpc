using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Polhem.JsonRpc.AspNetCore;
using Polhem.JsonRpc.Server;

namespace Polhem.JsonRpc.UnitTests;

/// <summary>
/// A JSON-RPC endpoint at <c>/api</c> for the streaming tests, on the in-memory TestServer or on Kestrel listening on the
/// loopback address. Nothing leaves the machine.
/// </summary>
internal sealed class StreamingHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StreamingHost(WebApplication app, HttpClient client)
    {
        _app = app;
        Client = client;
    }

    public HttpClient Client { get; }

    public static Task<StreamingHost> StartAsync(Action<JsonRpcHttpOptions>? configure = null, Action<JsonRpcServerOptions>? server = null)
        => StartAsync(kestrel: false, bufferBody: false, configure, server);

    public static Task<StreamingHost> StartKestrelAsync(Action<JsonRpcHttpOptions>? configure = null) => StartAsync(kestrel: true, bufferBody: false, configure);

    // A middleware in front of the endpoint holds the response body in a buffer that only a flush empties, as
    // compression and other wrapping middleware do.
    public static Task<StreamingHost> StartBufferedAsync() => StartAsync(kestrel: false, bufferBody: true, configure: null);

    private static async Task<StreamingHost> StartAsync(bool kestrel, bool bufferBody, Action<JsonRpcHttpOptions>? configure, Action<JsonRpcServerOptions>? server = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        if (kestrel)
        {
            builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        }
        else
        {
            builder.WebHost.UseTestServer();
        }
        builder.Services.AddJsonRpcServer(
            options =>
            {
                options.ObjectFactory = new TestObjectFactory();
                server?.Invoke(options);
            },
            http => configure?.Invoke(http));
        var app = builder.Build();
        if (bufferBody)
        {
            app.Use(async (context, next) =>
            {
                var original = context.Response.Body;
                await using var buffered = new BufferedStream(original, 1024 * 1024);
                context.Response.Body = buffered;
                try
                {
                    await next(context);
                    await buffered.FlushAsync();
                }
                finally
                {
                    context.Response.Body = original;
                }
            });
        }
        app.MapJsonRpc("/api");
        await app.StartAsync();

        HttpClient client;
        if (kestrel)
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            client = new HttpClient { BaseAddress = new Uri(address) };
        }
        else
        {
            client = app.GetTestClient();
        }
        return new StreamingHost(app, client);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
    }
}
