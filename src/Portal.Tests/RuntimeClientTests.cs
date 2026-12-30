using System.Net;
using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Monitor.Query;
using Azure.ResourceManager;
using Microsoft.Extensions.Logging.Abstractions;
using Portal.Clients;

namespace Portal.Tests;

/// <summary>
/// The runtime reads as they come off the wire, through the real SDK. Azure.ResourceManager.Network
/// 1.16 and 1.17 got two of them wrong in ways that looked like something else, and only a test
/// that goes through the SDK's own request and deserialiser notices either coming back.
/// </summary>
public class RuntimeClientTests
{
    private const string Group = "/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/hub";
    private const string ScaleSet = Group + "/providers/Microsoft.Compute/virtualMachineScaleSets/proxy";

    /// <summary>
    /// Azure/azure-sdk-for-net#61648: <c>PublicIPAddresses</c> was empty whatever ARM sent, so an
    /// exhausted prefix read as an unused one with no error.
    /// </summary>
    [Fact]
    public async Task Addresses_allocated_from_the_prefix_are_counted_as_in_use()
    {
        var pool = await Client(_ => (HttpStatusCode.OK, $$"""
            {
              "name": "egress-prefix",
              "id": "{{Group}}/providers/Microsoft.Network/publicIPPrefixes/egress-prefix",
              "type": "Microsoft.Network/publicIPPrefixes",
              "location": "swedencentral",
              "properties": {
                "prefixLength": 31,
                "ipPrefix": "4.166.55.208/31",
                "publicIPAddresses": [
                  { "id": "{{AddressId(0)}}" },
                  { "id": "{{AddressId(1)}}" }
                ]
              }
            }
            """)).EgressPoolAsync(CancellationToken.None);

        Assert.NotNull(pool);
        Assert.Equal("4.166.55.208/31", pool.Prefix);
        Assert.Equal(2, pool.Capacity);
        Assert.Equal(2, pool.InUse);
        Assert.Equal(0, pool.Available);
    }

    /// <summary>A failed read is unread, never an empty pool.</summary>
    [Fact]
    public async Task A_refused_read_is_not_an_empty_pool()
    {
        var pool = await Client(_ => Refused).EgressPoolAsync(CancellationToken.None);

        Assert.Null(pool);
    }

    /// <summary>
    /// Azure/azure-sdk-for-net#61649: the SDK sent this call an API version that is not rolled out
    /// for the operation in every region, and ARM answered a 400 that read as a permissions problem.
    /// The version is pinned here so a package bump that moves it is checked against
    /// <c>az provider show -n Microsoft.Compute</c> before it ships.
    /// </summary>
    [Fact]
    public async Task Each_node_is_given_its_own_address()
    {
        string? query = null;
        var fleet = await Client(uri =>
        {
            if (IsAddressList(uri))
            {
                query = uri.Query;
                return (HttpStatusCode.OK, $$"""
                    {
                      "value": [
                        { "id": "{{AddressId(0)}}", "name": "pip", "properties": { "ipAddress": "4.166.55.208" } },
                        { "id": "{{AddressId(1)}}", "name": "pip", "properties": { "ipAddress": "4.166.55.209" } }
                      ]
                    }
                    """);
            }

            return Fleet(uri);
        }).ScaleSetAsync(CancellationToken.None);

        Assert.NotNull(fleet);
        Assert.Equal(
            [("0", "4.166.55.208"), ("1", "4.166.55.209")],
            fleet.Instances.Select(i => (i.InstanceId, i.PublicIp)));
        Assert.Contains("api-version=2018-10-01", query, StringComparison.Ordinal);
    }

    /// <summary>Losing the addresses costs a column, not the node table.</summary>
    [Fact]
    public async Task Unreadable_addresses_leave_the_nodes_listed()
    {
        var fleet = await Client(uri => IsAddressList(uri) ? Refused : Fleet(uri))
            .ScaleSetAsync(CancellationToken.None);

        Assert.NotNull(fleet);
        Assert.Equal(2, fleet.Instances.Count);
        Assert.All(fleet.Instances, i => Assert.Null(i.PublicIp));
    }

    private static (HttpStatusCode, string) Refused =>
        (HttpStatusCode.Forbidden, """{"error":{"code":"AuthorizationFailed","message":"no"}}""");

    private static string AddressId(int instance) =>
        $"{ScaleSet}/virtualMachines/{instance}/networkInterfaces/nic/ipConfigurations/ip/publicIPAddresses/pip";

    private static bool IsAddressList(Uri uri) =>
        uri.AbsolutePath.EndsWith("/publicipaddresses", StringComparison.OrdinalIgnoreCase);

    private static (HttpStatusCode, string) Fleet(Uri uri) =>
        uri.AbsolutePath.EndsWith("/virtualMachines", StringComparison.OrdinalIgnoreCase)
            ? (HttpStatusCode.OK, $$"""{ "value": [ {{Node(0)}}, {{Node(1)}} ] }""")
            : (HttpStatusCode.OK, $$"""
                {
                  "id": "{{ScaleSet}}", "name": "proxy", "location": "swedencentral",
                  "type": "Microsoft.Compute/virtualMachineScaleSets",
                  "sku": { "name": "Standard_D2pls_v6", "capacity": 2 }, "properties": {}
                }
                """);

    private static string Node(int instance) => $$"""
        {
          "id": "{{ScaleSet}}/virtualMachines/{{instance}}", "name": "proxy_{{instance}}",
          "type": "Microsoft.Compute/virtualMachineScaleSets/virtualMachines",
          "location": "swedencentral", "instanceId": "{{instance}}", "properties": {}
        }
        """;

    private static RuntimeClient Client(Func<Uri, (HttpStatusCode, string)> respond)
    {
        var credential = new StubCredential();
        var arm = new ArmClient(credential, default(string), new ArmClientOptions
        {
            Transport = new HttpClientTransport(new HttpClient(new StubArm(respond))),
        });

        return new RuntimeClient(
            arm,
            new MetricsQueryClient(credential),
            new RuntimeOptions
            {
                SubscriptionId = "00000000-0000-0000-0000-000000000001",
                ResourceGroup = "hub",
                ScaleSetName = "proxy",
                PublicIpPrefixName = "egress-prefix",
            },
            NullLogger<RuntimeClient>.Instance);
    }

    private sealed class StubArm(Func<Uri, (HttpStatusCode, string)> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = respond(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private sealed class StubCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext context, CancellationToken cancellationToken) =>
            new("stub", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(context, cancellationToken));
    }
}
