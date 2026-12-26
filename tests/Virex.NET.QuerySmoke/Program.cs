using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Text.Json;
using Virex.NET.Client;
using Virex.NET.Contracts;
using Virex.NET.Simulator.Core;
using Virex.NET.Simulator.WPF.Services;

internal static class Program
{
    private static async Task<int> Main()
    {
        var root = Path.Combine(Path.GetTempPath(), "virex-smoke-" + Guid.NewGuid().ToString("N"));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var prefix = "http://127.0.0.1:" + port + "/";
        var session = new SimulatorSession(root);
        var server = new RestSimulatorServer(session, prefix);
        await server.StartAsync();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(prefix) };
            var client = new VirexRestClient(http);
            Console.WriteLine(System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);
            foreach (var name in new[] { " source / 零 value ", " factory.extra / Δ? ", " / 零+&?%🚀 " })
            {
                using (var value = JsonDocument.Parse("0"))
                    await session.ConfigureLiveDataSourceAsync(name, "integer", value.RootElement);
                using var response = await http.GetAsync(RestRoutes.DataSourceValue(name));
                response.EnsureSuccessStatusCode();
                var actual = ProtocolJson.Deserialize<DataSourceValue>(await response.Content.ReadAsStringAsync())!;
                Require(actual.Name == name, "HTTP exact UTF-8 name");
                Require((await client.ReadDataSourceAsync(name)).Name == name, "SDK exact UTF-8 name");
            }
            Require((await client.GetRecipesAsync()).Count >= 2, "Recipe catalog");
            try
            {
                await client.GetCurrentRecipeAsync();
                throw new InvalidOperationException("No-current query falsely succeeded.");
            }
            catch (VirexClientException error)
            {
                Require(error.StatusCode == 409, "No current recipe");
            }
            Require((await client.InitializeAsync()).Accepted, "Legacy Initialize");
            var current = await client.GetCurrentRecipeAsync();
            var parameters = await client.GetCurrentRecipeParametersAsync();
            Require(current.Recipe == parameters.Recipe && current.Revision == parameters.Revision, "Loaded snapshot consistency");
            Require(parameters.Groups[0].Parameters[0].Value.GetInt32() == 1000, "Parameter value");
            Require((await client.StartAsync()).Accepted, "Legacy Start");
            Require((await session.RunCompletedAsync()).Accepted, "Result commit");
            var list = await client.QueryResultsAsync();
            Require(list.Count == 1, "Legacy result list");
            var detail = await client.GetResultDetailAsync(list.Items[0].ResultId);
            Require(detail.ResultId == list.Items[0].ResultId && detail.SchemaVersion == 1 && detail.Findings.Length == 0, "Exact zero-Findings detail");
            var artifact = ProtocolJson.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(list.Items[0].ResultPath))!;
            using var incomplete = JsonDocument.Parse(ProtocolJson.Serialize(new
            {
                schemaVersion = 1,
                resultId = detail.ResultId,
                summary = detail.Summary,
                findings = new[] { new
                {
                    findingId = "F", kind = "Defect", label = "fixture",
                    productPolygon = new[] { new Dictionary<string, object>() },
                    diagnosticImageIds = Array.Empty<string>(),
                } },
            }));
            artifact["detail"] = incomplete.RootElement.Clone();
            File.WriteAllText(list.Items[0].ResultPath, ProtocolJson.Serialize(artifact));
            try
            {
                await client.GetResultDetailAsync(detail.ResultId);
                throw new InvalidOperationException("Incomplete geometry query falsely succeeded.");
            }
            catch (VirexClientException error)
            {
                Require(error.StatusCode == 503 && ProtocolJson.Deserialize<QueryError>(error.ResponseBody)!.ErrorCode == QueryErrorCodes.QueryFailed, "Incomplete geometry");
            }
            File.Delete(list.Items[0].ResultPath);
            try
            {
                await client.GetResultDetailAsync(detail.ResultId);
                throw new InvalidOperationException("Deleted-result query falsely succeeded.");
            }
            catch (VirexClientException error)
            {
                Require(error.StatusCode == 410, "Deleted result");
            }
            Require((await client.GetStatusAsync()).State == SystemStates.Ready && !(await client.GetErrorAsync()).HasError, "Read-only errors");
            var notifications = new List<string>();
            session.ProductInfoChanged += (_, info) => notifications.Add(info.WaferID);
            session.StatusChanged += (_, status) => notifications.Add(status.State);
            var product = await client.GetProductInfoAsync();
            product.WaferID = "W2";
            Require((await client.StartAsync(new SystemStartRequest { ProductInfo = product, RunMode = ControlRunModes.Continue })).Accepted, "Start with product");
            Require(notifications.Count == 2 && notifications[0] == "W2" && notifications[1] == SystemStates.Running, "Start product before Running");
            Require((await client.GetProductInfoAsync()).WaferID == "W2", "Start product readback");
            Require((await client.StopAsync()).Accepted, "Stop");
            Require((await client.DeinitializeAsync()).Accepted, "Legacy Deinitialize");
            Console.WriteLine("PASS: runtime=" + Environment.Version + "; four REST queries, errors and legacy flow.");
            return 0;
        }
        finally
        {
            if (session.State == SimulatorState.Running)
                await session.StopAsync();
            await server.StopAsync();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void Require(bool condition, string check)
    {
        if (!condition)
            throw new InvalidOperationException("FAIL: " + check);
    }
}
