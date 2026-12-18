using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using LanAdmin.Contracts;
using LanAdmin.Server.Diagnostics;
using LanAdmin.Server;
using LanAdmin.Server.Data;
using LanAdmin.Server.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
var fileLoggerOptions = builder.Configuration.GetSection("FileLogging").Get<FileLoggerOptions>() ?? new FileLoggerOptions();

builder.Host.UseWindowsService(options =>
{
    options.ServiceName = "LanAdmin Server";
});

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddProvider(new FileLoggerProvider(fileLoggerOptions));

builder.Services.Configure<DatabaseOptions>(builder.Configuration.GetSection("Database"));
builder.Services.Configure<AgentOptions>(builder.Configuration.GetSection("Agent"));
builder.Services.Configure<BootstrapOptions>(builder.Configuration.GetSection("Bootstrap"));
builder.Services.AddSingleton<DatabaseStorage>();
builder.Services.AddHostedService<BackupWorker>();
builder.Services.AddSingleton<IDeviceRepository, SqliteDeviceRepository>();
builder.Services.AddSingleton<AgentConnectionRegistry>();
builder.Services.AddSingleton<AgentUpdateService>();
builder.Services.AddHostedService<OfflineDeviceMonitor>();

var app = builder.Build();

if (args.Contains("--backup-uninstall"))
{
    await app.Services.GetRequiredService<DatabaseStorage>().RunAsync(new("uninstall"), default);
    return;
}

app.UseWebSockets();

var storageApi = app.MapGroup("/api/storage");
storageApi.AddEndpointFilter(async (context, next) =>
{
    var http = context.HttpContext;
    var ip = http.Connection.RemoteIpAddress;
    if (ip is null || !System.Net.IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)
        || http.Request.Headers.ContainsKey("Origin"))
        return Results.StatusCode(StatusCodes.Status403Forbidden);
    try { return await next(context); }
    catch (Exception ex) { return Results.BadRequest(ex.Message); }
});
storageApi.MapGet("", (DatabaseStorage storage, CancellationToken ct) => storage.StatusAsync(ct));
storageApi.MapPost("", async (StorageRequest request, DatabaseStorage storage, CancellationToken ct) =>
{
    if (request.Action is not ("settings" or "delete" or "backupFolder" or "move" or "restore" or "manual")) return Results.BadRequest();
    await storage.RunAsync(request, ct);
    return Results.Ok();
});

using (var scope = app.Services.CreateScope())
{
    var repository = scope.ServiceProvider.GetRequiredService<IDeviceRepository>();
    await repository.InitializeAsync();
}

app.MapGet("/api/reminder-style", async (IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var style = await repository.GetReminderStyleAsync(cancellationToken);
    return Results.Ok(style);
});

app.MapGet("/api/agent-updates/latest", async (AgentUpdateService updates, CancellationToken cancellationToken) =>
{
    var release = await updates.GetLatestAsync(cancellationToken);
    return release is null ? Results.NotFound() : Results.Ok(release);
});

app.MapPost("/api/agent-updates/package", async (
    HttpRequest request,
    AgentUpdateService updates,
    CancellationToken cancellationToken) =>
{
    var requestSizeFeature = request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
    if (requestSizeFeature is { IsReadOnly: false })
    {
        requestSizeFeature.MaxRequestBodySize = 500L * 1024 * 1024;
    }

    try
    {
        var release = await updates.PublishAsync(request.Body, cancellationToken);
        return Results.Ok(release);
    }
    catch (Exception ex) when (ex is InvalidOperationException or IOException)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapGet("/api/agent-updates/package/{version}", async (
    string version,
    AgentUpdateService updates,
    CancellationToken cancellationToken) =>
{
    var path = await updates.GetPackagePathAsync(version, cancellationToken);
    return path is null
        ? Results.NotFound()
        : Results.File(path, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: true);
});

app.MapGet("/api/agent-updates/status", async (AgentUpdateService updates, CancellationToken cancellationToken) =>
{
    return Results.Ok(await updates.GetAssignmentsAsync(cancellationToken));
});

app.MapGet("/api/print-audits/summary", async (
    DateTimeOffset? from,
    DateTimeOffset? to,
    string? agentId,
    string? userName,
    string? ipAddress,
    string? hostName,
    string? documentName,
    string? printerName,
    PrintColorMode? colorMode,
    string? duplexMode,
    PrintAuditStatus? status,
    IDeviceRepository repository,
    CancellationToken cancellationToken) =>
{
    var range = NormalizePrintAuditRange(from, to);
    if (range is null)
    {
        return Results.BadRequest("Print audit end time must be later than the start time.");
    }

    var summary = await repository.GetPrintAuditSummaryAsync(
        range.Value.From,
        range.Value.To,
        agentId,
        userName,
        ipAddress,
        hostName,
        documentName,
        printerName,
        colorMode,
        duplexMode,
        status,
        cancellationToken);
    return Results.Ok(summary);
});

app.MapGet("/api/print-audits", async (
    DateTimeOffset? from,
    DateTimeOffset? to,
    string? agentId,
    string? userName,
    string? ipAddress,
    string? hostName,
    string? documentName,
    string? printerName,
    PrintColorMode? colorMode,
    string? duplexMode,
    PrintAuditStatus? status,
    int? page,
    int? pageSize,
    IDeviceRepository repository,
    CancellationToken cancellationToken) =>
{
    var range = NormalizePrintAuditRange(from, to);
    if (range is null)
    {
        return Results.BadRequest("Print audit end time must be later than the start time.");
    }

    var records = await repository.GetPrintAuditRecordsAsync(
        range.Value.From,
        range.Value.To,
        agentId,
        userName,
        ipAddress,
        hostName,
        documentName,
        printerName,
        colorMode,
        duplexMode,
        status,
        page ?? 1,
        pageSize ?? 100,
        cancellationToken);
    return Results.Ok(records);
});

app.MapPost("/api/devices/request-agent-update-batch", async (
    BatchRequestAgentUpdateRequest request,
    AgentUpdateService updates,
    AgentConnectionRegistry connections,
    CancellationToken cancellationToken) =>
{
    if (request.AgentIds is null || request.AgentIds.Count == 0)
    {
        return Results.BadRequest("At least one device must be selected.");
    }

    try
    {
        var batch = await updates.RequestUpdatesAsync(request.AgentIds, cancellationToken);
        var onlineNotificationCount = 0;
        foreach (var command in batch.Commands)
        {
            if (await connections.SendAgentUpdateAsync(command.AgentId, command, cancellationToken))
            {
                onlineNotificationCount++;
            }
        }

        return Results.Ok(new BatchRequestAgentUpdateResult(batch.Count, onlineNotificationCount, batch.Version));
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapPut("/api/reminder-style", async (ReminderStyleDto request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    if (!ReminderStyleValidator.TryNormalize(request, out var style, out var errorMessage))
    {
        return Results.BadRequest(errorMessage);
    }

    var saved = await repository.SetReminderStyleAsync(style, cancellationToken);
    return Results.Ok(saved);
});

app.MapGet("/api/reminder-style/background", () =>
{
    var imagePath = GetReminderBackgroundImagePath();
    return File.Exists(imagePath)
        ? Results.File(imagePath, "application/octet-stream")
        : Results.NotFound();
});

app.MapPost("/api/reminder-style/background", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    const long maxImageBytes = 2 * 1024 * 1024;

    try
    {
        using var buffer = new MemoryStream();
        await CopyBoundedAsync(request.Body, buffer, maxImageBytes, cancellationToken);
        if (buffer.Length == 0)
        {
            return Results.BadRequest("Background image is required.");
        }

        if (!IsSupportedImage(buffer.ToArray()))
        {
            return Results.BadRequest("Background image must be a valid PNG, JPG, GIF, or BMP file.");
        }

        var imagePath = GetReminderBackgroundImagePath();
        var directory = Path.GetDirectoryName(imagePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = imagePath + ".tmp";
        await File.WriteAllBytesAsync(tempPath, buffer.ToArray(), cancellationToken);

        if (File.Exists(imagePath))
        {
            File.Replace(tempPath, imagePath, destinationBackupFileName: null, ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(tempPath, imagePath);
        }

        var url = $"/api/reminder-style/background?v={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        return Results.Ok(new ReminderBackgroundImageUploadResult(url));
    }
    catch (IOException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapGet("/api/devices", async (string? search, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var devices = await repository.GetDevicesAsync(search, cancellationToken);
    return Results.Ok(devices);
});

app.MapGet("/api/events", async (string? agentId, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var events = await repository.GetDeviceEventsAsync(agentId, cancellationToken);
    return Results.Ok(events);
});

app.MapGet("/api/groups", async (IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var groups = await repository.GetGroupsAsync(cancellationToken);
    return Results.Ok(groups);
});

app.MapPost("/api/groups", async (CreateGroupRequest request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Name))
    {
        return Results.BadRequest("Group name is required.");
    }

    try
    {
        var group = await repository.CreateGroupAsync(request.Name.Trim(), cancellationToken);
        return Results.Ok(group);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapPut("/api/groups/{groupId:long}", async (long groupId, RenameGroupRequest request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    if (string.IsNullOrWhiteSpace(request.Name))
    {
        return Results.BadRequest("Group name is required.");
    }

    try
    {
        var group = await repository.RenameGroupAsync(groupId, request.Name.Trim(), cancellationToken);
        return group is null ? Results.NotFound() : Results.Ok(group);
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapDelete("/api/groups/{groupId:long}", async (long groupId, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var deleted = await repository.DeleteGroupAsync(groupId, cancellationToken);
    return deleted ? Results.Ok() : Results.NotFound();
});

app.MapPost("/api/devices/{agentId}/assign-group", async (string agentId, AssignGroupRequest request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var updated = await repository.AssignGroupAsync(agentId, request.GroupId, cancellationToken);
    return updated ? Results.Ok() : Results.NotFound();
});

app.MapPost("/api/devices/assign-group-batch", async (BatchAssignGroupRequest request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    if (request.AgentIds is null || request.AgentIds.Count == 0)
    {
        return Results.BadRequest("At least one device must be selected.");
    }

    var updated = await repository.AssignGroupsAsync(request.AgentIds, request.GroupId, cancellationToken);
    return Results.Ok(new { updated });
});

app.MapPost("/api/devices/{agentId}/shutdown-threshold", async (string agentId, SetShutdownThresholdRequest request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    if (!TryValidateShutdownThresholdDays(request.ShutdownThresholdDays, out var errorMessage))
    {
        return Results.BadRequest(errorMessage);
    }

    try
    {
        var updated = await repository.SetShutdownThresholdAsync(agentId, request.ShutdownThresholdDays, cancellationToken);
        return updated ? Results.Ok() : Results.NotFound();
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapPost("/api/devices/shutdown-threshold-batch", async (BatchSetShutdownThresholdRequest request, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    if (request.AgentIds is null || request.AgentIds.Count == 0)
    {
        return Results.BadRequest("At least one device must be selected.");
    }

    if (!TryValidateShutdownThresholdDays(request.ShutdownThresholdDays, out var errorMessage))
    {
        return Results.BadRequest(errorMessage);
    }

    try
    {
        var updated = await repository.SetShutdownThresholdsAsync(request.AgentIds, request.ShutdownThresholdDays, cancellationToken);
        return Results.Ok(new { updated });
    }
    catch (InvalidOperationException ex)
    {
        return Results.BadRequest(ex.Message);
    }
});

app.MapPost("/api/devices/prompt-shutdown-reminder-batch", async (
    BatchPromptShutdownReminderRequest request,
    AgentConnectionRegistry connections,
    IDeviceRepository repository,
    CancellationToken cancellationToken) =>
{
    if (request.AgentIds is null || request.AgentIds.Count == 0)
    {
        return Results.BadRequest("At least one device must be selected.");
    }

    var normalizedAgentIds = request.AgentIds
        .Where(agentId => !string.IsNullOrWhiteSpace(agentId))
        .Select(agentId => agentId.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    if (normalizedAgentIds.Count == 0)
    {
        return Results.BadRequest("At least one device must be selected.");
    }

    var offlineAgentIds = new List<string>();
    var sentCount = 0;

    foreach (var agentId in normalizedAgentIds)
    {
        if (!await connections.SendManualShutdownReminderAsync(agentId, cancellationToken))
        {
            offlineAgentIds.Add(agentId);
            continue;
        }

        sentCount++;
        await repository.AddDeviceEventAsync(
            agentId,
            DeviceEventType.ManualShutdownReminderRequested,
            "管理员手动触发了关机提醒。",
            cancellationToken);
    }

    return Results.Ok(new BatchPromptShutdownReminderResult(
        normalizedAgentIds.Count,
        sentCount,
        offlineAgentIds));
});

app.MapDelete("/api/devices/{agentId}", async (string agentId, IDeviceRepository repository, CancellationToken cancellationToken) =>
{
    var deleted = await repository.DeleteDeviceAsync(agentId, cancellationToken);
    return deleted ? Results.Ok() : Results.NotFound();
});

app.MapGet("/api/bootstrap/agent", (IOptions<BootstrapOptions> bootstrapOptions, IOptions<AgentOptions> agentOptions) =>
{
    var serverBaseUrl = bootstrapOptions.Value.ServerBaseUrl.TrimEnd('/');
    var response = new AgentBootstrapResponse(
        serverBaseUrl,
        BuildAgentWebSocketUrl(serverBaseUrl),
        agentOptions.Value.HeartbeatSeconds);

    return Results.Ok(response);
});

app.Map("/ws/agent", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
    var repository = context.RequestServices.GetRequiredService<IDeviceRepository>();
    var connections = context.RequestServices.GetRequiredService<AgentConnectionRegistry>();
    var updates = context.RequestServices.GetRequiredService<AgentUpdateService>();
    var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AgentSocket");

    var buffer = new byte[16 * 1024];
    string? connectedAgentId = null;
    string? connectedVersion = null;

    try
    {
        while (webSocket.State == WebSocketState.Open)
        {
            var payload = await ReceiveMessageAsync(webSocket, buffer, context.RequestAborted);
            if (payload is null)
            {
                break;
            }

            try
            {
                var envelope = JsonSerializer.Deserialize<AgentEnvelope>(payload, JsonDefaults.Options);
                if (envelope is null)
                {
                    continue;
                }

                switch (envelope.Type)
                {
                    case AgentMessageTypes.Register:
                    {
                        var message = envelope.Payload.Deserialize<AgentRegisterMessage>(JsonDefaults.Options);
                        if (message is not null)
                        {
                            connectedAgentId = message.AgentId;
                            connectedVersion = message.AgentVersion;
                            connections.Bind(message.AgentId, webSocket);
                            await repository.UpsertRegistrationAsync(message, context.RequestAborted);
                            await SendAgentConfigurationAsync(connections, repository, message.AgentId, context.RequestAborted);
                            await SendPendingAgentUpdateAsync(updates, connections, message.AgentId, connectedVersion, context.RequestAborted);
                        }

                        break;
                    }
                    case AgentMessageTypes.Heartbeat:
                    {
                        var message = envelope.Payload.Deserialize<AgentHeartbeatMessage>(JsonDefaults.Options);
                        if (message is not null)
                        {
                            connectedAgentId ??= message.AgentId;
                            connections.Bind(message.AgentId, webSocket);
                            await repository.RecordHeartbeatAsync(message, context.RequestAborted);
                            if (!string.IsNullOrWhiteSpace(message.AgentVersion))
                            {
                                connectedVersion = message.AgentVersion;
                            }
                            await SendAgentConfigurationAsync(connections, repository, message.AgentId, context.RequestAborted);
                            await SendPendingAgentUpdateAsync(updates, connections, message.AgentId, connectedVersion, context.RequestAborted);
                        }

                        break;
                    }
                    case AgentMessageTypes.UpdateStatus:
                    {
                        var message = envelope.Payload.Deserialize<AgentUpdateStatusMessage>(JsonDefaults.Options);
                        if (message is not null)
                        {
                            connectedAgentId ??= message.AgentId;
                            await updates.ReportStatusAsync(message, context.RequestAborted);
                        }

                        break;
                    }
                    case AgentMessageTypes.PrintAuditBatch:
                    {
                        var batch = envelope.Payload.Deserialize<PrintAuditBatchMessage>(JsonDefaults.Options);
                        if (batch is null ||
                            !string.Equals(batch.AgentId, connectedAgentId, StringComparison.OrdinalIgnoreCase) ||
                            batch.Records is null ||
                            batch.Records.Count > 100)
                        {
                            break;
                        }

                        var records = batch.Records
                            .Where(record => string.Equals(record.AgentId, connectedAgentId, StringComparison.OrdinalIgnoreCase))
                            .ToList();
                        var acceptedIds = await repository.AddPrintAuditRecordsAsync(records, context.RequestAborted);
                        var ack = new PrintAuditAckMessage(batch.BatchId, batch.AgentId, acceptedIds);
                        await connections.SendPrintAuditAckAsync(batch.AgentId, ack, context.RequestAborted);
                        break;
                    }
                    default:
                        logger.LogWarning("Unknown agent message type: {Type}", envelope.Type);
                        break;
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Invalid agent payload received.");
            }
        }
    }
    finally
    {
        if (!string.IsNullOrWhiteSpace(connectedAgentId))
        {
            connections.Unbind(connectedAgentId, webSocket);
        }
    }
});

await app.RunAsync();

static string BuildAgentWebSocketUrl(string serverBaseUrl)
{
    var baseUri = new Uri(serverBaseUrl, UriKind.Absolute);
    var builder = new UriBuilder(baseUri)
    {
        Scheme = string.Equals(baseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws",
        Path = "/ws/agent"
    };

    if ((builder.Scheme == "ws" && baseUri.Port == 80) || (builder.Scheme == "wss" && baseUri.Port == 443))
    {
        builder.Port = -1;
    }

    return builder.Uri.ToString();
}

static (DateTimeOffset From, DateTimeOffset To)? NormalizePrintAuditRange(DateTimeOffset? from, DateTimeOffset? to)
{
    var normalizedFrom = (from ?? DateTimeOffset.UtcNow.Date).ToUniversalTime();
    var normalizedTo = (to ?? DateTimeOffset.UtcNow.AddDays(1).Date).ToUniversalTime();
    if (normalizedTo <= normalizedFrom)
    {
        return null;
    }

    return (normalizedFrom, normalizedTo);
}

static bool TryValidateShutdownThresholdDays(int shutdownThresholdDays, out string? errorMessage)
{
    if (shutdownThresholdDays < ShutdownThresholdDefaults.MinDays || shutdownThresholdDays > ShutdownThresholdDefaults.MaxDays)
    {
        errorMessage = $"Shutdown threshold must be between {ShutdownThresholdDefaults.MinDays} and {ShutdownThresholdDefaults.MaxDays} days.";
        return false;
    }

    errorMessage = null;
    return true;
}

static async Task SendAgentConfigurationAsync(
    AgentConnectionRegistry connections,
    IDeviceRepository repository,
    string agentId,
    CancellationToken cancellationToken)
{
    var shutdownThresholdDays = await repository.GetShutdownThresholdDaysAsync(agentId, cancellationToken);
    if (shutdownThresholdDays is null)
    {
        return;
    }

    var reminderStyle = await repository.GetReminderStyleAsync(cancellationToken);
    var payload = new AgentConfigurationMessage(
        agentId,
        shutdownThresholdDays.Value,
        DateTimeOffset.UtcNow,
        reminderStyle);

    await connections.SendConfigurationAsync(agentId, payload, cancellationToken);
}

static async Task SendPendingAgentUpdateAsync(
    AgentUpdateService updates,
    AgentConnectionRegistry connections,
    string agentId,
    string? agentVersion,
    CancellationToken cancellationToken)
{
    var command = await updates.GetPendingCommandAsync(agentId, agentVersion, cancellationToken);
    if (command is not null)
    {
        await connections.SendAgentUpdateAsync(agentId, command, cancellationToken);
    }
}

static async Task<string?> ReceiveMessageAsync(WebSocket webSocket, byte[] buffer, CancellationToken cancellationToken)
{
    using var stream = new MemoryStream();

    while (true)
    {
        var result = await webSocket.ReceiveAsync(buffer, cancellationToken);

        if (result.MessageType == WebSocketMessageType.Close)
        {
            await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", cancellationToken);
            return null;
        }

        stream.Write(buffer, 0, result.Count);

        if (result.EndOfMessage)
        {
            return Encoding.UTF8.GetString(stream.ToArray());
        }
    }
}

static string GetReminderBackgroundImagePath()
{
    return Path.Combine(AppContext.BaseDirectory, "reminder-assets", "reminder-background.img");
}

static async Task CopyBoundedAsync(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
{
    var buffer = new byte[81920];
    long total = 0;

    while (true)
    {
        var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
        if (read == 0)
        {
            return;
        }

        total += read;
        if (total > maxBytes)
        {
            throw new IOException($"Image exceeds the maximum allowed size of {maxBytes} bytes.");
        }

        await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
    }
}

static bool IsSupportedImage(byte[] bytes)
{
    if (bytes.Length >= 8 &&
        bytes[0] == 0x89 &&
        bytes[1] == 0x50 &&
        bytes[2] == 0x4E &&
        bytes[3] == 0x47 &&
        bytes[4] == 0x0D &&
        bytes[5] == 0x0A &&
        bytes[6] == 0x1A &&
        bytes[7] == 0x0A)
    {
        return true;
    }

    if (bytes.Length >= 3 &&
        bytes[0] == 0xFF &&
        bytes[1] == 0xD8 &&
        bytes[2] == 0xFF)
    {
        return true;
    }

    if (bytes.Length >= 6 &&
        bytes[0] == 0x47 &&
        bytes[1] == 0x49 &&
        bytes[2] == 0x46 &&
        bytes[3] == 0x38 &&
        (bytes[4] == 0x37 || bytes[4] == 0x39) &&
        bytes[5] == 0x61)
    {
        return true;
    }

    return bytes.Length >= 2 && bytes[0] == 0x42 && bytes[1] == 0x4D;
}
