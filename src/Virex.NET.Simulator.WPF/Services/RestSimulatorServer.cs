using System.Collections.Specialized;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Virex.NET.Contracts;
using Virex.NET.Simulator.Core;

namespace Virex.NET.Simulator.WPF.Services;

public sealed class RestSimulatorServer
{
    private static readonly string[] AllowedResultQueryKeys = ["waferID", "lotID", "recipe"];

    private readonly SimulatorSession _session;
    private readonly string _prefix;
    private readonly HttpListener _listener = new HttpListener();
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public RestSimulatorServer(SimulatorSession session, string prefix)
    {
        _session = session;
        _prefix = string.IsNullOrWhiteSpace(prefix) ? "http://127.0.0.1:5088/" : EnsureTrailingSlash(prefix);
    }

    public Task StartAsync()
    {
        _cts = new CancellationTokenSource();
        _listener.Prefixes.Add(_prefix);
        _listener.Start();
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        _session.WriteLog("REST listening at " + _prefix);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_listener.IsListening)
            _listener.Stop();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch { }
        }
        _listener.Close();
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch when (token.IsCancellationRequested || !_listener.IsListening)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context), token);
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var operation = CommandName(context.Request);
        try
        {
            var path = context.Request.Url?.AbsolutePath ?? "/";
            _session.WriteLog("REST " + context.Request.HttpMethod + " " + path);

            if (path == RestRoutes.Health)
            {
                await JsonAsync(context, new { status = "ok" }).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiEvents && context.Request.HttpMethod == "GET")
            {
                await JsonAsync(context, _session.GetEventCatalog()).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiScopedControl)
            {
                if (context.Request.HttpMethod != "POST")
                {
                    context.Response.StatusCode = 405;
                    context.Response.Headers["Allow"] = "POST";
                    await TextAsync(context, "This endpoint supports POST only.", "text/plain").ConfigureAwait(false);
                }
                else
                {
                    var request = ScopedControlJson.ReadRequest(await ReadBodyAsync(context).ConfigureAwait(false));
                    await CommandAsync(context, await _session.ExecuteScopedAsync(request).ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
            else if (path == RestRoutes.ApiStatus && context.Request.HttpMethod == "GET")
            {
                await JsonAsync(context, _session.Status).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiOperationMode && context.Request.HttpMethod == "GET")
            {
                await JsonAsync(context, _session.OperationMode).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiOperationMode && context.Request.HttpMethod == "POST")
            {
                var request = CommandPayloadJson.ReadObject<SetOperationModeRequest>(await ReadBodyAsync(context).ConfigureAwait(false))!;
                await CommandAsync(context, await _session.SetOperationModeAsync(request).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiError && context.Request.HttpMethod == "GET")
            {
                await JsonAsync(context, _session.Error).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiProductInfo && context.Request.HttpMethod == "GET")
            {
                await JsonAsync(context, _session.ProductInfo).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiDataSourceValue)
            {
                var query = ReadUtf8Query(context.Request.RawUrl ?? string.Empty);
                if (context.Request.HttpMethod != "GET")
                {
                    context.Response.Headers["Allow"] = "GET";
                    await QueryErrorAsync(context, 405, QueryErrorCodes.InvalidQuery, "This endpoint supports GET only.").ConfigureAwait(false);
                }
                else if (query.AllKeys.Any(key => key is not "name" and not "resultId") ||
                    query.GetValues("name")?.Length != 1 ||
                    query.GetValues("resultId")?.Length > 1)
                    await QueryErrorAsync(context, 400, QueryErrorCodes.InvalidQuery, "Supply one exact name and at most one explicit resultId.").ConfigureAwait(false);
                else
                    await JsonAsync(context, await _session.ReadDataSourceAsync(query["name"]!,
                        query["resultId"]).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (IsDetailQuery(path))
            {
                if (context.Request.HttpMethod != "GET")
                {
                    context.Response.Headers["Allow"] = "GET";
                    await QueryErrorAsync(context, 405, QueryErrorCodes.InvalidQuery, "This endpoint supports GET only.").ConfigureAwait(false);
                }
                else if (context.Request.QueryString.Count > 0)
                {
                    await QueryErrorAsync(context, 400, QueryErrorCodes.InvalidQuery, "This endpoint does not accept query parameters.").ConfigureAwait(false);
                }
                else if (path == RestRoutes.ApiRecipes)
                    await JsonAsync(context, _session.GetRecipes()).ConfigureAwait(false);
                else if (path == RestRoutes.ApiCurrentRecipe)
                    await JsonAsync(context, _session.GetCurrentRecipe()).ConfigureAwait(false);
                else if (path == RestRoutes.ApiCurrentRecipeParameters)
                    await JsonAsync(context, _session.GetCurrentRecipeParameters()).ConfigureAwait(false);
                else if (path == RestRoutes.ApiSoftwareVersion)
                    await JsonAsync(context, new SoftwareVersionInfo
                    {
                        Version = typeof(RestSimulatorServer).Assembly
                            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion,
                    }).ConfigureAwait(false);
                else if (path == RestRoutes.ApiDataSources)
                    await JsonAsync(context, await _session.GetDataSourcesAsync().ConfigureAwait(false)).ConfigureAwait(false);
                else if (path == RestRoutes.ApiAlarms)
                    await JsonAsync(context, await _session.GetAlarmsAsync().ConfigureAwait(false)).ConfigureAwait(false);
                else if (path == RestRoutes.ApiCurrentResult)
                    await JsonAsync(context, await _session.GetCurrentResultAsync().ConfigureAwait(false)).ConfigureAwait(false);
                else
                {
#if NET10_0_OR_GREATER
                    var resultId = Uri.UnescapeDataString(path.AsSpan(RestRoutes.ApiResults.Length + 1));
#else
                    var resultId = Uri.UnescapeDataString(path.Substring(RestRoutes.ApiResults.Length + 1));
#endif
                    await JsonAsync(context, await _session.GetResultDetailAsync(resultId).ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
            else if (path == RestRoutes.ApiProductInfo && context.Request.HttpMethod == "POST")
            {
                var body = await ReadBodyAsync(context).ConfigureAwait(false);
                var info = CommandPayloadJson.ReadObject<ProductInfo>(body) ?? throw new JsonException("ProductInfo is required.");
                await CommandAsync(context, await _session.SetProductInfoAsync(info).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiSystemInitialize && context.Request.HttpMethod == "POST")
            {
                _ = await ReadOptionalJsonAsync<JsonElement>(context).ConfigureAwait(false);
                await CommandAsync(context, await _session.InitializeAsync().ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiSystemDeinitialize && context.Request.HttpMethod == "POST")
            {
                _ = await ReadOptionalJsonAsync<JsonElement>(context).ConfigureAwait(false);
                await CommandAsync(context, await _session.DeinitializeAsync().ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiSystemReset && context.Request.HttpMethod == "POST")
            {
                _ = await ReadOptionalJsonAsync<JsonElement>(context).ConfigureAwait(false);
                await CommandAsync(context, await _session.ResetAsync().ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiSystemStart && context.Request.HttpMethod == "POST")
            {
                var request = await ReadOptionalJsonAsync<SystemStartRequest>(context).ConfigureAwait(false) ?? new SystemStartRequest();
                await CommandAsync(context, await _session.StartAsync(request).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiSystemStop && context.Request.HttpMethod == "POST")
            {
                var request = await ReadOptionalJsonAsync<SystemStopRequest>(context).ConfigureAwait(false) ?? new SystemStopRequest();
                await CommandAsync(context, await _session.StopAsync(request).ConfigureAwait(false)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.ApiResults && context.Request.HttpMethod == "GET")
            {
                var invalid = context.Request.QueryString.AllKeys
                    .Where(key => !string.IsNullOrWhiteSpace(key) &&
                        !AllowedResultQueryKeys.Contains(key!, StringComparer.OrdinalIgnoreCase))
                    .ToArray();
                if (invalid.Length > 0)
                {
                    _session.ReportFailure("QueryResults", CommandErrorCodes.InvalidPayload,
                        "Only waferID, lotID, and recipe are supported query parameters.");
                    context.Response.StatusCode = 400;
                    await JsonAsync(context, new
                    {
                        error = "Only waferID, lotID, and recipe are supported query parameters.",
                        invalid,
                    }).ConfigureAwait(false);
                    return;
                }

                var items = _session.QueryResults(
                    context.Request.QueryString["lotID"],
                    context.Request.QueryString["waferID"],
                    context.Request.QueryString["recipe"]);
                await JsonAsync(context, new ResultList { Items = items, Count = items.Length }).ConfigureAwait(false);
            }
            else if (path == RestRoutes.OpenApiJson)
            {
                await JsonAsync(context, OpenApiDocument.Create(_prefix)).ConfigureAwait(false);
            }
            else if (path == RestRoutes.Scalar)
            {
                await TextAsync(context, ScalarHtml(), "text/html").ConfigureAwait(false);
            }
            else
            {
                context.Response.StatusCode = 404;
                await TextAsync(context, "Not found", "text/plain").ConfigureAwait(false);
            }
        }
        catch (SimulatorQueryException ex)
        {
            await QueryErrorAsync(context, ex.StatusCode, ex.ErrorCode, ex.Message).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            await CommandAsync(context, _session.ReportFailure(operation, CommandErrorCodes.InvalidPayload,
                "The request body must be a valid JSON object for this operation.")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _session.WriteLog("REST operation failed: " + ex.Message);
            if (IsDetailQuery(context.Request.Url?.AbsolutePath ?? "/"))
            {
                await QueryErrorAsync(context, 503, QueryErrorCodes.QueryFailed, "The query could not be completed.").ConfigureAwait(false);
                return;
            }
            await CommandAsync(context, _session.ReportFailure(operation, CommandErrorCodes.CommandFailed,
                "The operation could not be completed.")).ConfigureAwait(false);
        }
    }

    private static NameValueCollection ReadUtf8Query(string rawUrl)
    {
        // HttpListener.QueryString on .NET Framework uses ContentEncoding (Windows-1252 by default).
        // Public source names are UTF-8 URL components and must not depend on the request body charset.
        // Request.Url is rebuilt from the operating system's parsed URL, so only RawUrl keeps the exact escapes.
        var query = new NameValueCollection(StringComparer.Ordinal);
        var start = rawUrl.IndexOf('?');
        if (start < 0 || start == rawUrl.Length - 1) return query;
        foreach (var component in rawUrl.Substring(start + 1).Split('&'))
        {
            var separator = component.IndexOf('=');
            var key = separator < 0 ? component : component.Substring(0, separator);
            var value = separator < 0 ? string.Empty : component.Substring(separator + 1);
            query.Add(WebUtility.UrlDecode(key), WebUtility.UrlDecode(value));
        }
        return query;
    }

    private static bool IsDetailQuery(string path) =>
        path == RestRoutes.ApiAlarms ||
        path == RestRoutes.ApiDataSources || path == RestRoutes.ApiDataSourceValue || path == RestRoutes.ApiCurrentResult ||
        path == RestRoutes.ApiSoftwareVersion || path == RestRoutes.ApiRecipes || path == RestRoutes.ApiCurrentRecipe ||
        path == RestRoutes.ApiCurrentRecipeParameters || path.StartsWith(RestRoutes.ApiResults + "/", StringComparison.Ordinal);

    private static Task QueryErrorAsync(HttpListenerContext context, int statusCode, string errorCode, string message)
    {
        context.Response.StatusCode = statusCode;
        return JsonAsync(context, new QueryError { ErrorCode = errorCode, Message = message });
    }

    private static async Task<string> ReadBodyAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    private static string CommandName(HttpListenerRequest request) => request.Url?.AbsolutePath switch
    {
        RestRoutes.ApiScopedControl => "ScopedControl",
        RestRoutes.ApiStatus => "GetStatus",
        RestRoutes.ApiOperationMode => request.HttpMethod == "GET" ? "GetOperationMode" : "SetOperationMode",
        RestRoutes.ApiError => "GetError",
        RestRoutes.ApiResults => "QueryResults",
        RestRoutes.ApiProductInfo => request.HttpMethod == "GET" ? "GetProductInfo" : "SetProductInfo",
        RestRoutes.ApiSystemInitialize => "Initialize",
        RestRoutes.ApiSystemDeinitialize => "Deinitialize",
        RestRoutes.ApiSystemReset => "Reset",
        RestRoutes.ApiSystemStart => "Start",
        RestRoutes.ApiSystemStop => "Stop",
        _ => "Unknown",
    };

    private static async Task<T?> ReadOptionalJsonAsync<T>(HttpListenerContext context)
    {
        if (!context.Request.HasEntityBody)
            return default;

        var body = await ReadBodyAsync(context).ConfigureAwait(false);
        return CommandPayloadJson.ReadObject<T>(body, allowEmpty: true);
    }

    private static Task CommandAsync(HttpListenerContext context, CommandResponse response)
    {
        if (!response.Accepted)
            context.Response.StatusCode = response.ErrorCode is CommandErrorCodes.InvalidRunMode or CommandErrorCodes.InvalidInspectionMode or CommandErrorCodes.InvalidOperationMode or CommandErrorCodes.InvalidPayload ? 400
                : response.ErrorCode is CommandErrorCodes.CommandFailed or CommandErrorCodes.CapturePreparationFailed ? 503 : 409;
        return JsonAsync(context, response);
    }

    private static Task JsonAsync<T>(HttpListenerContext context, T value) =>
        TextAsync(context, ProtocolJson.Serialize(value), "application/json");

    private static async Task TextAsync(HttpListenerContext context, string text, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.ContentType = contentType;
        context.Response.ContentEncoding = Encoding.UTF8;
        context.Response.ContentLength64 = bytes.Length;
        await WriteResponseAsync(context.Response.OutputStream, bytes).ConfigureAwait(false);
        context.Response.Close();
    }

    private static string EnsureTrailingSlash(string value) => value.Trim().TrimEnd('/') + "/";

    private static string ScalarHtml() =>
        @"<!doctype html>
<html>
<head>
  <meta charset=""utf-8"" />
  <meta name=""viewport"" content=""width=device-width, initial-scale=1"" />
  <title>Virex.NET Simulator API</title>
</head>
<body>
  <script id=""api-reference"" data-url=""/openapi/v1.json""></script>
  <script src=""https://cdn.jsdelivr.net/npm/@scalar/api-reference""></script>
</body>
</html>";

    private static Task WriteResponseAsync(Stream stream, byte[] bytes)
    {
#if NET48
        return stream.WriteAsync(bytes, 0, bytes.Length);
#else
        return stream.WriteAsync(bytes, CancellationToken.None).AsTask();
#endif
    }
}
