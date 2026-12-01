using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DotNext.Net.Cluster.Discovery.HyParView.Http;

using HttpPeerClient = Net.Http.HttpPeerClient;

[Collection(TestCollections.Raft)]
public sealed class HttpPeerControllerTests : Test
{
    private static IHost CreateHost<TStartup>(int port, IDictionary<string, string> configuration, IPeerLifetime lifetime = null)
        where TStartup : class
    {
        return new HostBuilder()
            .ConfigureWebHost(webHost => webHost.UseKestrel(options => options.ListenLocalhost(port))
                .ConfigureServices(services =>
                {
                    if (lifetime is not null)
                        services.AddSingleton(lifetime);
                })
                .UseStartup<TStartup>()
            )
            .ConfigureHostOptions(static options => options.ShutdownTimeout = DefaultTimeout)
            .ConfigureAppConfiguration(builder => builder.AddInMemoryCollection(configuration))
            .ConfigureLogging(static builder => builder.AddDebug().SetMinimumLevel(LogLevel.Debug))
            .JoinMesh()
            .Build();
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task ConnectDisconnect()
    {
        AllocatePorts(out var port1, out var port2);
        var node1Uri = $"http://localhost:{port1}/";
        var node2Uri = $"http://localhost:{port2}/";

        var config1 = new Dictionary<string, string>
            {
                {"lowerShufflePeriod", "10"},
                {"upperShufflePeriod", "5"},
                {"requestTimeout", "00:01:00"},
                {"localNode", node1Uri}
            };

        var config2 = new Dictionary<string, string>
            {
                {"lowerShufflePeriod", "10"},
                {"upperShufflePeriod", "5"},
                {"requestTimeout", "00:01:00"},
                {"localNode", node2Uri},
                {"contactNode", node1Uri},
            };

        var listener1 = new MembershipChangeEventListener();
        using var peer1 = CreateHost<Startup>(port1, config1, listener1);
        await peer1.StartAsync(TestToken);

        var listener2 = new MembershipChangeEventListener();
        using var peer2 = CreateHost<Startup>(port2, config2, listener2);
        await peer2.StartAsync(TestToken);

        await Task.WhenAll(listener1.DiscoveryTask, listener1.DiscoveryTask).WaitAsync(TestToken);

        Equal(new UriEndPoint(new(node1Uri, UriKind.Absolute)), await listener2.DiscoveryTask, UriEndPoint.Comparer);
        Equal(new UriEndPoint(new(node2Uri, UriKind.Absolute)), await listener1.DiscoveryTask, UriEndPoint.Comparer);

        // shutdown peer gracefully
        await peer2.StopAsync(TestToken);

        Equal(new UriEndPoint(new(node2Uri, UriKind.Absolute)), await listener1.DisconnectionTask.WaitAsync(TestToken), UriEndPoint.Comparer);

        await peer1.StopAsync(TestToken);
    }

    [Fact(Timeout = TestTimeouts.Default)]
    public static async Task DependencyInjection()
    {
        var port = AllocatePort();
        var config1 = new Dictionary<string, string>
            {
                {"lowerShufflePeriod", "10"},
                {"upperShufflePeriod", "5"},
                {"requestTimeout", "00:01:00"},
                {"localNode", $"http://localhost:{port}/"}
            };

        using var peer1 = CreateHost<Startup>(port, config1);
        await peer1.StartAsync(TestToken);

        NotNull(peer1.Services.GetService<PeerController>());
        NotNull(peer1.Services.GetService<IPeerMesh<HttpPeerClient>>());

        await peer1.StopAsync(TestToken);
    }
}