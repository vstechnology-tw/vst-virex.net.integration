using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using Virex.NET.Contracts;
using Virex.NET.Simulator.Core;

namespace Virex.NET.Contracts.Tests;

public sealed class AtomicStartProductInfoTests
{
    private static ProductInfo Product(Dictionary<string, string>? fields = null) => new()
    { LotID = "L1", WaferID = "W1", Recipe = "Recipe-A", AdditionalFields = fields };

    [Fact]
    public async Task StartPublishesOneProductBeforeRunningOnAllTransports()
    {
        await using var fixture = await PublicTransportFixture.CreateAsync(false);
        var client = fixture.Client;
        await client.InitializeAsync();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", client.Options.TcpPort);
        using var reader = new StreamReader(tcp.GetStream());
        var timeout = TimeSpan.FromSeconds(5);
        Assert.Contains("statusChanged", await reader.ReadLineAsync().WaitAsync(timeout));
        Assert.Contains("productInfoChanged", await reader.ReadLineAsync().WaitAsync(timeout));

        var mqttEvents = new ConcurrentQueue<string>();
        var envelopes = new ConcurrentQueue<string>();
        var mqttReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var subscriptionReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = new MqttFactory();
        using var mqtt = factory.CreateMqttClient();
        mqtt.ApplicationMessageReceivedAsync += args =>
        {
            var message = args.ApplicationMessage;
            string Topic(string name) => MqttTopics.Combine(client.Options.MqttTopic, name);
            using var json = JsonDocument.Parse(message.PayloadSegment.ToArray());
            if (message.Topic == Topic(MqttTopics.ProductInfoChanged))
                mqttEvents.Enqueue(json.RootElement.GetRawText());
            if (message.Topic == Topic(MqttTopics.StatusChanged))
                mqttEvents.Enqueue(json.RootElement.GetProperty("state").GetString()!);
            if (message.Topic == Topic(MqttTopics.CaptureReady)) mqttReady.TrySetResult();
            return Task.CompletedTask;
        };
        await mqtt.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", client.Options.MqttPort).Build());
        await mqtt.SubscribeAsync(factory.CreateSubscribeOptionsBuilder().WithTopicFilter(client.Options.MqttTopic + "/#").Build());
        var subscription = await client.TcpEvents.SubscribeAsync(["productInfoChanged", "statusChanged", "captureReady"], value =>
        {
            if (value.Name == "productInfoChanged") envelopes.Enqueue(value.Payload.GetRawText());
            if (value.Name == "statusChanged") envelopes.Enqueue(value.Payload.GetProperty("state").GetString()!);
            if (value.Name == "captureReady") subscriptionReady.TrySetResult();
        });
        try
        {
            var supplied = Product(new() { ["station"] = "A" });
            var accepted = await client.StartAsync(new SystemStartRequest { ProductInfo = supplied, RunMode = ControlRunModes.Continue });
            Assert.True(accepted.Accepted);
            await Task.WhenAll(mqttReady.Task, subscriptionReady.Task).WaitAsync(timeout);
            var current = await client.GetProductInfoAsync();
            Assert.Equal(ProtocolJson.Serialize(supplied), ProtocolJson.Serialize(current));
            Assert.Equal(TcpSocketEventFormatter.FormatProductInfo(current).TrimEnd(), await reader.ReadLineAsync().WaitAsync(timeout));
            Assert.Contains("\"state\":\"Running\"", await reader.ReadLineAsync().WaitAsync(timeout));
            Assert.Contains("runStarted", await reader.ReadLineAsync().WaitAsync(timeout));
            Assert.Contains("captureReady", await reader.ReadLineAsync().WaitAsync(timeout));
            var expected = new[] { ProtocolJson.Serialize(current), SystemStates.Running };
            Assert.Equal(expected, mqttEvents.ToArray());
            Assert.Equal(expected, envelopes.ToArray());
        }
        finally
        {
            await subscription.CloseAsync();
            await client.StopAsync();
        }
    }

    [Fact]
    public async Task ExplicitUnchangedProductNotifiesDespiteThrowingObserverAndAllowsRestRead()
    {
        await using var fixture = await PublicTransportFixture.CreateAsync(false);
        await fixture.Client.InitializeAsync();
        var current = await fixture.Client.GetProductInfoAsync();
        var observed = new List<string>();
        fixture.Session.Log += (_, text) =>
        {
            if (text.StartsWith("Event: productInfoChanged", StringComparison.Ordinal)) throw new InvalidOperationException("log");
        };
        fixture.Session.EventProduced += (_, value) =>
        {
            if (value.Name == "productInfoChanged") throw new InvalidOperationException("event");
        };
        var envelopes = new List<EventEnvelope>();
        fixture.Session.EventProduced += (_, value) =>
        {
            if (value.Name == "productInfoChanged") envelopes.Add(value);
        };
        fixture.Session.ProductInfoChanged += (_, _) => throw new InvalidOperationException("observer");
        fixture.Session.ProductInfoChanged += (_, product) =>
        {
            var read = fixture.Client.GetProductInfoAsync().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            observed.Add(ProtocolJson.Serialize(read));
            observed.Add(ProtocolJson.Serialize(product));
        };
        fixture.Session.StatusChanged += (_, status) => observed.Add(status.State);
        Assert.True((await fixture.Client.StartAsync(new SystemStartRequest { ProductInfo = current })).Accepted);
        Assert.Equal(ProtocolJson.Serialize(current), Assert.Single(envelopes).Payload.GetRawText());
        Assert.Equal(new[] { ProtocolJson.Serialize(current), ProtocolJson.Serialize(current), SystemStates.Running }, observed);
        await fixture.Client.StopAsync();
    }

    [Fact]
    public async Task OmittedProductAndFailedStartsLeaveProductAndRecipeUntouchedAndSilent()
    {
        var session = new SimulatorSession();
        await session.InitializeAsync();
        var old = ProtocolJson.Serialize(session.ProductInfo);
        var recipe = session.GetCurrentRecipe().Recipe;
        var changes = 0;
        session.ProductInfoChanged += (_, _) => changes++;
        session.EventProduced += (_, value) => { if (value.Name == "productInfoChanged") changes++; };
        Assert.True((await session.StartAsync(new SystemStartRequest { RunMode = ControlRunModes.Continue })).Accepted);
        Assert.False((await session.StartAsync(new SystemStartRequest { ProductInfo = Product() })).Accepted);
        await session.StopAsync();
        await session.ConfigureCaptureSimulationAsync(["source"], failPreparation: true);
        var failed = await session.StartAsync(new SystemStartRequest { ProductInfo = Product() });
        Assert.Equal(CommandErrorCodes.CapturePreparationFailed, failed.ErrorCode);
        Assert.Equal(0, changes);
        Assert.Equal(old, ProtocolJson.Serialize(session.ProductInfo));
        Assert.Equal(recipe, session.GetCurrentRecipe().Recipe);
    }

    [Fact]
    public void OptionalFieldsPreserveLegacyWireAndExplicitEmptyValues()
    {
        var legacy = ProtocolJson.Serialize(new SystemStartRequest());
        Assert.DoesNotContain("productInfo", legacy);
        Assert.DoesNotContain("additionalFields", ProtocolJson.Serialize(new ProductInfo()));
        var info = Product(new() { ["station"] = "", ["orientation"] = "90" });
        var parsed = CommandPayloadJson.ReadObject<SystemStartRequest>(ProtocolJson.Serialize(new SystemStartRequest { ProductInfo = info }))!;
        Assert.Equal("", parsed.ProductInfo!.AdditionalFields!["station"]);
        Assert.False(parsed.ProductInfo.AdditionalFields.ContainsKey("absent"));
        Assert.Equal("90", parsed.ProductInfo.Snapshot().AdditionalFields!["orientation"]);
    }

    [Fact]
    public void SnapshotOwnsDictionaryAndPreventsMutationThroughCast()
    {
        var fields = new Dictionary<string, string> { ["station"] = "A" };
        var source = Product(fields); var owned = source.Snapshot();
        fields["station"] = "B"; source.WaferID = "W2";
        Assert.Equal("A", owned.AdditionalFields!["station"]); Assert.Equal("W1", owned.WaferID);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)owned.AdditionalFields)["station"] = "C");
    }

    [Theory]
    [InlineData("{\"productInfo\":{\"waferID\":null}}")]
    [InlineData("{\"productInfo\":{\"additionalFields\":{\"station\":null}}}")]
    [InlineData("{\"productInfo\":{\"additionalFields\":{\"\":\"A\"}}}")]
    [InlineData("{\"productInfo\":{\"additionalFields\":{\"station\":123}}}")]
    public void InvalidNestedProductIsRejectedForRestMqttAndTcp(string json)
    {
        Assert.Throws<JsonException>(() => CommandPayloadJson.ReadObject<SystemStartRequest>(json));
        Assert.Throws<JsonException>(() => CommandPayloadJson.ReadObject<MqttCommandRequest>(json));
        Assert.False(TcpSocketMessageParser.TryParse(json.Insert(1, "\"type\":\"start\","), out _, out _));
        using var payload = JsonDocument.Parse(json);
        var scoped = new ScopedControlRequest { Command = ScopedControlCommands.Start, Payload = payload.RootElement.Clone() };
        Assert.Throws<JsonException>(() => ScopedControlJson.ReadPayload<SystemStartRequest>(scoped));
    }

    [Fact]
    public void TcpOptionsAndProductFramesRetainCompleteContext()
    {
        var request = new SystemStartRequest { RequestId = "start-one", ProductInfo = Product(new() { ["station"] = "A" }), Condition = "top", RunMode = ControlRunModes.SingleRun };
        Assert.True(TcpSocketMessageParser.TryParse(TcpSocketEventFormatter.FormatStartWithOptionsCommand(request), out var start, out var error), error);
        Assert.Equal("start-one", start.RequestId); Assert.Equal("A", start.ProductInfo!.AdditionalFields!["station"]);
        Assert.True(TcpSocketMessageParser.TryParse(TcpSocketEventFormatter.FormatProductInfoCommand(request.ProductInfo), out var product, out error), error);
        Assert.Equal("A", product.ProductInfo!.AdditionalFields!["station"]);
    }

    [Fact]
    public async Task AcceptedStartOwnsCompleteProductThroughSavedResultAndRejectedStartDoesNotReplaceIt()
    {
        var session = new SimulatorSession(); await session.InitializeAsync();
        var fields = new Dictionary<string, string> { ["station"] = "A", ["optional"] = "" };
        var supplied = Product(fields);
        var accepted = await session.StartAsync(new SystemStartRequest { ProductInfo = supplied, RunMode = ControlRunModes.SingleRun });
        Assert.True(accepted.Accepted);
        supplied.WaferID = "mutated"; fields["station"] = "mutated";
        var rejected = await session.StartAsync(new SystemStartRequest { ProductInfo = new ProductInfo { WaferID = "wrong" } });
        Assert.False(rejected.Accepted); Assert.Equal("W1", session.ProductInfo.WaferID);
        Assert.Equal("A", session.ProductInfo.AdditionalFields!["station"]);
        await session.RunCompletedAsync();
        var result = Assert.Single(session.Results);
        Assert.Equal("W1", result.WaferID); Assert.Equal("A", result.AdditionalFields!["station"]);
        var saved = ProtocolJson.Deserialize<ResultSummary>(await File.ReadAllTextAsync(result.ResultPath))!;
        Assert.Equal("A", saved.AdditionalFields!["station"]); Assert.Equal("", saved.AdditionalFields["optional"]);
        var detail = await session.GetResultDetailAsync(result.ResultId);
        Assert.Equal("A", detail.Summary.AdditionalFields!["station"]);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestSdkAndScopedSdkRetainAtomicProduct(bool scoped)
    {
        var session = new SimulatorSession();
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start(); var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var prefix = "http://127.0.0.1:" + port + "/";
        var server = new Virex.NET.Simulator.WPF.Services.RestSimulatorServer(session, prefix);
        await server.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(prefix) };
            var client = new Virex.NET.Client.VirexRestClient(http);
            await client.InitializeAsync();
            var request = new SystemStartRequest { ProductInfo = Product(new() { ["station"] = "A" }) };
            var result = scoped
                ? await client.StartScopedAsync(new ControlTarget { AppId = session.AppId, InstanceId = session.InstanceId, WorkspaceScope = session.CurrentWorkspaceScope }, request)
                : await client.StartAsync(request);
            Assert.True(result.Accepted);
            Assert.Equal("W1", session.ProductInfo.WaferID);
            Assert.Equal("A", session.ProductInfo.AdditionalFields!["station"]);
            await session.RunCompletedAsync();
            Assert.Equal("A", Assert.Single(session.Results).AdditionalFields!["station"]);
        }
        finally { await server.StopAsync(); }
    }

}

