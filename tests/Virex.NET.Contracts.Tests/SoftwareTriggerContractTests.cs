using System.Net;
using System.Text.Json;
using Virex.NET.Client;
using Virex.NET.Contracts;

namespace Virex.NET.Contracts.Tests;

public sealed class SoftwareTriggerContractTests
{
    private static ControlTarget Target() => new()
    {
        AppId = "app",
        InstanceId = "instance",
        WorkspaceScope = new WorkspaceScopeIdentity
        {
            WorkspaceId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            RegistrationId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            ActivationId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
        },
    };

    [Theory]
    [InlineData("""{"requestId":"r","jobId":"j","captureId":"c"}""", true)]
    [InlineData("""{"requestId":"r","jobId":"j"}""", false)]
    [InlineData("""{"requestId":"r","jobId":"","captureId":"c"}""", false)]
    [InlineData("""{"requestId":"r","jobId":"j","captureId":"c","extra":1}""", false)]
    [InlineData("""{"requestId":"r","jobId":"j","captureId":"c","captureId":"d"}""", false)]
    public void StrictPayloadRequiresExactlyTheCaptureIdentity(string payload, bool valid)
    {
        var target = ProtocolJson.Serialize(Target());
        var json = "{\"expectedTarget\":" + target + ",\"command\":\"SoftwareTrigger\",\"payload\":" + payload + "}";
        if (valid)
            Assert.Equal("c", ScopedControlJson.ReadPayload<SoftwareTriggerRequest>(ScopedControlJson.ReadRequest(json)).CaptureId);
        else
            Assert.Throws<JsonException>(() => ScopedControlJson.ReadRequest(json));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientOnlySendsWhenExactTargetAdvertisesCapability(bool supported)
    {
        var handler = new CatalogHandler(supported);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1/") };
        var client = new VirexRestClient(http);
        var request = new SoftwareTriggerRequest { RequestId = "r", JobId = "j", CaptureId = "c" };
        if (supported)
        {
            Assert.True((await client.SoftwareTriggerScopedAsync(Target(), request)).Accepted);
            Assert.Equal(1, handler.Posts);
            Assert.Equal("c", ScopedControlJson.ReadPayload<SoftwareTriggerRequest>(
                ScopedControlJson.ReadRequest(handler.Body)).CaptureId);
        }
        else
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => client.SoftwareTriggerScopedAsync(Target(), request));
            Assert.Equal(0, handler.Posts);
        }
    }

    [Fact]
    public async Task ClientNeverSendsWhenCatalogIsForAnotherActivation()
    {
        var handler = new CatalogHandler(true, wrongActivation: true);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1/") };
        var client = new VirexRestClient(http);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.SoftwareTriggerScopedAsync(Target(),
            new SoftwareTriggerRequest { RequestId = "r", JobId = "j", CaptureId = "c" }));
        Assert.Equal(0, handler.Posts);
    }

    [Fact]
    public void LegacyCatalogDoesNotGainANullCapabilityField()
    {
        Assert.DoesNotContain("controlCapabilities", ProtocolJson.Serialize(new EventCatalog()));
    }

    private sealed class CatalogHandler(bool supported, bool wrongActivation = false) : HttpMessageHandler
    {
        public int Posts { get; private set; }
        public string Body { get; private set; } = string.Empty;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method == HttpMethod.Get)
            {
                var target = Target();
                if (wrongActivation) target.WorkspaceScope!.ActivationId = Guid.NewGuid();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ProtocolJson.Serialize(new EventCatalog
                    {
                        AppId = target.AppId, InstanceId = target.InstanceId, WorkspaceScope = target.WorkspaceScope,
                        ControlCapabilities = supported ? [ScopedControlCommands.SoftwareTrigger] : null,
                    })),
                };
            }
            Posts++;
            Body = await request.Content!.ReadAsStringAsync(token);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"accepted":true}""") };
        }
    }
}
