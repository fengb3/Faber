using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faber.Registry;
using Faber.Sdk;
using Microsoft.AspNetCore.Http;
using SuperCli.Exceptions;

namespace Faber.Serve;

internal sealed record PairRequest(string Code);
internal sealed record ApiError(QueryError Error);
internal sealed record PrinterList(PrinterInfo[] Items);
internal sealed record PrinterInfo(Guid Id, string Name, string Driver, string Via, string Host,
    string? DeviceId, bool HasSavedAccessCode)
{
    internal static PrinterInfo From(RegisteredPrinter p) => new(p.Id, p.Name, p.Driver, p.Via, p.Host, p.DeviceId, p.HasSavedAccessCode);
}

internal sealed record Sample(Guid PrinterId, string PrinterName, string Source, DateTime ObservedAt,
    string? State, string? JobName, int? ProgressPercent, int? Layer, int? TotalLayers, int? RemainingMinutes,
    double? NozzleCelsius, double? BedCelsius);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PairRequest))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(PrinterList))]
[JsonSerializable(typeof(Sample))]
[JsonSerializable(typeof(PartGroup))]
[JsonSerializable(typeof(AlertReading))]
[JsonSerializable(typeof(JobReading))]
[JsonSerializable(typeof(ProgressReading))]
[JsonSerializable(typeof(ConnectionReading))]
internal sealed partial class ApiJson : JsonSerializerContext;

internal sealed class PrinterApi(PrinterRegistry registry, PrinterSession session, ClientGrants grants,
    CancellationToken stopping, DashboardOrigins? dashboardOrigins = null)
{
    private readonly DashboardOrigins origins = dashboardOrigins ?? new(null);
    private readonly CameraHttp cameras = new(registry, session, stopping);
    private readonly DashboardThemes themes = new(registry.DirectoryPath);
    private readonly StateHub hub = new(() => registry.List(), TimeProvider.System);

    internal async Task MonitorAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            do
            {
                hub.Poll(ProbeAsync, token);
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        finally
        {
            await hub.DrainAsync();
        }
    }

    internal async Task<ProbeResult> ProbeAsync(RegisteredPrinter printer, CancellationToken token)
    {
        using var limit = Deadline(printer, token);
        return await session.RunServiceAsync(printer, async (target, ct) =>
        {
            if (target.Driver.CheckConnection(new(printer.Host, printer.DeviceId)).Error is not null)
                return ProbeResult.Failed(ProbeFailure.Configuration);
            try
            {
                if (Missing(printer, target) is { } missing) return ProbeResult.Failed(missing);
            }
            catch (InvalidOperationException)
            {
                return ProbeResult.Failed(ProbeFailure.Configuration);
            }

            var probe = target.Probe is { } driver
                ? await driver.ProbeAsync(ct)
                : await ProbeLegacyAsync(target.Driver, ct);
            ct.ThrowIfCancellationRequested();
            return ProjectProbe(printer, target, probe, ct);
        }, limit.Token);
    }

    private static async Task<PrinterProbe> ProbeLegacyAsync(IPrinterDriver driver, CancellationToken token)
    {
        try
        {
            return new(await driver.ReadAsync(new(["status"]), token), null);
        }
        catch (PluginServiceException) when (!token.IsCancellationRequested)
        {
            // The old native ABI has no failure category. Never infer one from private exception text.
            return new(null, ProbeFailure.Transport);
        }
    }

    private ProbeResult ProjectProbe(RegisteredPrinter printer, BoundPrinter target, PrinterProbe probe, CancellationToken token)
    {
        if (probe.Failure is { } failure) return ProbeResult.Failed(failure);
        if (probe.Observation is null) return ProbeResult.Failed(ProbeFailure.Protocol);
        try
        {
            var sample = Validate(printer, target, probe.Observation, probe: true);
            var alerts = AlertMonitor.Read(probe.Observation, target.Current);
            var status = ObservationOutput.Summary(probe.Observation);
            if (target.Current.ContainsCredential(status.DeviceTaskId ?? "")
                || (status.Job is not null && target.Current.ContainsCredential(
                    JsonSerializer.Serialize(status.Job, ComponentJson.Default.JobDetails))))
                return ProbeResult.Failed(ProbeFailure.Protocol);
            var observation = target.HasCameraStream ? probe.Observation : CameraPipeline.DisableUnavailableOperations(probe.Observation);
            var parts = PartReadings.Project(observation, target.Current.ContainsCredential, printer.Id);
            var tracking = registry.Track(printer, status, probe.Observation.ObservedAt, monitor: true, token);
            return new ProbeResult(new(sample.ObservedAt, sample.ProgressPercent, sample.Layer,
                sample.TotalLayers, sample.RemainingMinutes), null, new(status, tracking), alerts, parts);
        }
        catch (InvalidOperationException)
        {
            return ProbeResult.Failed(ProbeFailure.Protocol);
        }
    }

    internal async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        context.Response.Headers.CacheControl = "no-store";
        bool events = HttpMethods.IsGet(request.Method) && request.Path.Value == "/api/v1/events"
            && !request.QueryString.HasValue && context.WebSockets.IsWebSocketRequest;
        if (!events) context.Response.Headers.Connection = "close";
        try
        {
            if (Dashboard.Find(request) is { } asset)
                await asset.WriteAsync(context, origins);
            else if (request.Path.StartsWithSegments(DashboardThemes.Route))
                await themes.WriteAsync(context);
            else if (request.Path.StartsWithSegments("/api/v1") && !origins.AllowApi(context))
                await ErrorAsync(context, 403, "origin_forbidden", "此来源未获准访问服务。");
            else if (HttpMethods.IsOptions(request.Method) && context.Response.StatusCode == 204)
                return;
            else if (HttpMethods.IsPost(request.Method) && request.Path.Value == "/api/v1/pair")
                await PairAsync(context);
            else if (events)
                await new EventSocket(hub, grants).RunAsync(context, stopping);
            else
                await AuthorizedAsync(context);
        }
        catch (Exception) when (context.RequestAborted.IsCancellationRequested || context.Response.HasStarted)
        {
            context.Abort();
        }
        catch (Exception)
        {
            // Never pass plugin, credential, filesystem or JSON diagnostics to the client.
            await ErrorAsync(context, 503, "printer_unavailable", "服务或打印机暂时不可用。");
        }
    }

    private async Task PairAsync(HttpContext context)
    {
        var request = context.Request;
        PairRequest? body;
        try
        {
            body = await JsonSerializer.DeserializeAsync(request.Body, ApiJson.Default.PairRequest, context.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
        {
            body = null;
        }
        if (request.QueryString.HasValue || string.IsNullOrWhiteSpace(body?.Code))
        {
            await InvalidAsync(context);
            return;
        }
        var auth = grants.Exchange(body.Code, out int retryAfter);
        if (retryAfter > 0)
        {
            context.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
            await ErrorAsync(context, 429, "rate_limited", "配对尝试过于频繁。");
        }
        else if (auth is null)
        {
            await ErrorAsync(context, 401, "invalid_pairing_code", "配对码无效或已过期。");
        }
        else
        {
            context.Response.StatusCode = 201;
            await context.Response.WriteAsJsonAsync(auth, ServiceJson.Default.Authorization, contentType: null, cancellationToken: context.RequestAborted);
        }
    }

    private async Task AuthorizedAsync(HttpContext context)
    {
        string header = context.Request.Headers.Authorization.ToString();
        Action abort = context.Abort;
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            || grants.Authorize(header[7..], abort) is not Guid id)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await ErrorAsync(context, 401, "unauthorized", "需要有效的客户端授权。");
            return;
        }
        try
        {
            await QueryAsync(context);
        }
        finally
        {
            grants.Release(id, abort);
        }
    }

    private Task QueryAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method)) return UnknownAsync(context);
        string[] parts = request.Path.Value?.Split('/') ?? [];
        return parts switch
        {
            ["", "api", "v1", "events"] => InvalidAsync(context),
            ["", "api", "v1", "topics"] => TopicsAsync(context),
            ["", "api", "v1", "printers"] => ListAsync(context),
            ["", "api", "v1", "printers", var id] => PrinterAsync(context, id, null),
            ["", "api", "v1", "printers", var id, "cameras", var name, "snapshot" or "live"] =>
                cameras.ServeAsync(context, id, name, parts[^1]),
            ["", "api", "v1", "printers", var id, "status"] => PrinterAsync(context, id, "status"),
            ["", "api", "v1", "printers", var id, "connection"] => PrinterAsync(context, id, "connection"),
            _ => UnknownAsync(context)
        };
    }

    private Task TopicsAsync(HttpContext context)
    {
        var query = context.Request.Query;
        if (query.Count != 0)
        {
            if (query.Count != 1 || !Guid.TryParseExact(query["printerId"].ToString(), "D", out var id))
                return InvalidAsync(context);
            if (!registry.List().Any(p => p.Id == id))
                return ErrorAsync(context, 404, "printer_not_found", "找不到已登记的打印机。");
        }
        var result = new TopicList(StateHub.Topics.Select(t => new Topic(t)).ToArray());
        return context.Response.WriteAsJsonAsync(result, EventJson.Default.TopicList, contentType: null, cancellationToken: context.RequestAborted);
    }

    private Task ListAsync(HttpContext context)
    {
        var query = context.Request.Query;
        string? driver = null;
        if (query.Count != 0)
        {
            if (query.Count != 1 || !query.TryGetValue("driver", out var values) || values.Count != 1
                || string.IsNullOrWhiteSpace(values[0]) || values[0]!.Any(c => char.IsWhiteSpace(c) || c == '/'))
                return InvalidAsync(context);
            driver = values[0];
        }
        var result = new PrinterList(registry.List(driver).Select(PrinterInfo.From).ToArray());
        return context.Response.WriteAsJsonAsync(result, ApiJson.Default.PrinterList, contentType: null, cancellationToken: context.RequestAborted);
    }

    private Task PrinterAsync(HttpContext context, string value, string? resource)
    {
        if (context.Request.QueryString.HasValue || !Guid.TryParseExact(value, "D", out var id))
            return InvalidAsync(context);
        var printer = registry.List().FirstOrDefault(p => p.Id == id);
        if (printer is null) return ErrorAsync(context, 404, "printer_not_found", "找不到已登记的打印机。");
        if (resource == "status") return StatusAsync(context, printer);
        if (resource == "connection")
            return context.Response.WriteAsJsonAsync(hub.Connection(printer), ApiJson.Default.ConnectionReading,
                contentType: null, cancellationToken: context.RequestAborted);
        return context.Response.WriteAsJsonAsync(PrinterInfo.From(printer), ApiJson.Default.PrinterInfo, contentType: null, cancellationToken: context.RequestAborted);
    }

    private CancellationTokenSource Deadline(RegisteredPrinter printer, CancellationToken token)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        // Set a deadline before the native drivers collapse transport timeouts into plugin errors.
        limit.CancelAfter(TimeSpan.FromSeconds(printer.Driver.Equals("moonraker", StringComparison.OrdinalIgnoreCase) ? 9 : 19));
        return limit;
    }

    private ProbeFailure? Missing(RegisteredPrinter printer, BoundPrinter target)
    {
        if (printer.Driver.Equals("bambu", StringComparison.OrdinalIgnoreCase) && printer.DeviceId is null)
            return ProbeFailure.MissingConfiguration;
        var input = target.Driver.CredentialInput;
        if (input?.MissingForStatusMessage is not null && registry.GetSavedAccessCode(printer) is null)
            return ProbeFailure.MissingCredential;
        return null;
    }

    private static Sample Validate(RegisteredPrinter printer, BoundPrinter target, PrinterObservation observation, bool probe = false)
    {
        ObservationValidation.Check(observation, probe && observation.Sections is { } sections
            ? sections.Select(s => s.Section).Append("status").Distinct(StringComparer.Ordinal).ToArray() : ["status"]);
        var status = ObservationOutput.Status(printer, observation);
        if (string.IsNullOrWhiteSpace(status.State) && string.IsNullOrWhiteSpace(status.JobName)
            && status.ProgressPercent is null && status.Layer is null && status.TotalLayers is null
            && status.RemainingMinutes is null && status.NozzleCelsius is null && status.BedCelsius is null)
            throw new InvalidOperationException("设备未返回可用的状态数据。");
        if (target.Current.ContainsCredential(status.State ?? "") || target.Current.ContainsCredential(status.JobName ?? ""))
            throw new InvalidOperationException("设备报告含有认证数据。");
        return new Sample(printer.Id, status.PrinterName, status.Source,
            DateTimeOffset.Parse(status.ObservedAt, CultureInfo.InvariantCulture).UtcDateTime,
            status.State, status.JobName, status.ProgressPercent, status.Layer, status.TotalLayers,
            status.RemainingMinutes, status.NozzleCelsius, status.BedCelsius);
    }

    private Task<Sample?> ReadAsync(RegisteredPrinter printer, CancellationToken token) =>
        session.RunServiceAsync(printer, async (target, ct) =>
        {
            if (Missing(printer, target) is not null) return null;
            return Validate(printer, target, await target.Driver.ReadAsync(new(["status"]), ct));
        }, token);

    private async Task StatusAsync(HttpContext context, RegisteredPrinter printer)
    {
        using var limit = Deadline(printer, context.RequestAborted);
        Sample? sample;
        try
        {
            sample = await ReadAsync(printer, limit.Token);
        }
        catch (Exception ex) when (ex is TimeoutException || limit.IsCancellationRequested)
        {
            context.RequestAborted.ThrowIfCancellationRequested();
            await ErrorAsync(context, 504, "printer_timeout", "等待打印机报告超时。");
            return;
        }
        var current = registry.List().FirstOrDefault(p => p.Id == printer.Id);
        if (current is null)
            await ErrorAsync(context, 404, "printer_not_found", "找不到已登记的打印机。");
        else if (!current.MatchesObservation(printer))
            await ErrorAsync(context, 503, "printer_unavailable", "打印机连接已更改，请重试。");
        else if (sample is null)
            await ErrorAsync(context, 409, "printer_not_configured", "请核对打印机序列号和凭据。");
        else
            await context.Response.WriteAsJsonAsync(sample with { PrinterName = current.Name }, ApiJson.Default.Sample,
                contentType: null, cancellationToken: context.RequestAborted);
    }

    private static Task InvalidAsync(HttpContext context) => ErrorAsync(context, 400, "invalid_request", "请求格式无效。");
    private static Task UnknownAsync(HttpContext context) => ErrorAsync(context, 404, "not_found", "接口不存在。");

    internal static Task ErrorAsync(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ApiError(new(code, message)), ApiJson.Default.ApiError, contentType: null, cancellationToken: context.RequestAborted);
    }
}
