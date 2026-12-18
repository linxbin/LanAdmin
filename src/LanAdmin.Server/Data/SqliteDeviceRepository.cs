using LanAdmin.Contracts;
using Microsoft.Data.Sqlite;

using System.Text.Json;

namespace LanAdmin.Server.Data;

public sealed class SqliteDeviceRepository : IDeviceRepository
{
    private static readonly char[] InvalidGroupNameCharacters = ['\\', '/', ':', '*', '?', '"', '<', '>', '|'];
    private readonly DatabaseStorage _storage;

    public SqliteDeviceRepository(DatabaseStorage storage) => _storage = storage;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await InitializeSchemaAsync(connection, cancellationToken);
    }

    internal static async Task InitializeSchemaAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            CREATE TABLE IF NOT EXISTS DeviceGroups (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL UNIQUE,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Devices (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL UNIQUE,
                HostName TEXT NOT NULL,
                IpAddress TEXT NOT NULL,
                MacAddress TEXT NOT NULL,
                CurrentUser TEXT NOT NULL,
                OsVersion TEXT NOT NULL,
                AgentVersion TEXT NOT NULL,
                Status INTEGER NOT NULL,
                LastSeenAt TEXT NOT NULL,
                UptimeSeconds INTEGER NOT NULL DEFAULT 0,
                ShutdownThresholdDays INTEGER NOT NULL DEFAULT 7,
                GroupId INTEGER NULL,
                CreatedAt TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL,
                FOREIGN KEY(GroupId) REFERENCES DeviceGroups(Id)
            );

            CREATE INDEX IF NOT EXISTS IX_Devices_MacAddress
            ON Devices(MacAddress);

            CREATE TABLE IF NOT EXISTS DeviceEvents (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL,
                EventType INTEGER NOT NULL,
                Message TEXT NOT NULL,
                OccurredAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS AppSettings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL,
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS PrintAuditRecords (
                AuditId TEXT PRIMARY KEY,
                AgentId TEXT NOT NULL,
                HostName TEXT NOT NULL DEFAULT '',
                IpAddress TEXT NOT NULL DEFAULT '',
                JobId INTEGER NOT NULL,
                PrinterName TEXT NOT NULL,
                UserName TEXT NOT NULL,
                DocumentName TEXT NOT NULL DEFAULT '',
                SubmittedAt TEXT NOT NULL,
                CompletedAt TEXT NOT NULL,
                TotalPages INTEGER NOT NULL,
                PagesPrinted INTEGER NOT NULL,
                Copies INTEGER NOT NULL,
                DuplexMode TEXT NOT NULL,
                ColorMode INTEGER NOT NULL,
                ColorPages INTEGER NOT NULL,
                MonochromePages INTEGER NOT NULL,
                UnknownColorPages INTEGER NOT NULL,
                Status INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_PrintAuditRecords_CompletedAt
            ON PrintAuditRecords(CompletedAt);

            CREATE INDEX IF NOT EXISTS IX_PrintAuditRecords_AgentId_CompletedAt
            ON PrintAuditRecords(AgentId, CompletedAt);

            CREATE INDEX IF NOT EXISTS IX_PrintAuditRecords_UserName_CompletedAt
            ON PrintAuditRecords(UserName, CompletedAt);
            """;

        await command.ExecuteNonQueryAsync(cancellationToken);
        await EnsureDeviceColumnExistsAsync(connection, "UptimeSeconds", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await EnsureDeviceColumnExistsAsync(connection, "ShutdownThresholdDays", $"INTEGER NOT NULL DEFAULT {ShutdownThresholdDefaults.DefaultDays}", cancellationToken);
        await EnsurePrintAuditColumnExistsAsync(connection, "DocumentName", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsurePrintAuditColumnExistsAsync(connection, "HostName", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await EnsurePrintAuditColumnExistsAsync(connection, "IpAddress", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await using var printAuditIpIndexCommand = connection.CreateCommand();
        printAuditIpIndexCommand.CommandText =
            "CREATE INDEX IF NOT EXISTS IX_PrintAuditRecords_IpAddress_CompletedAt ON PrintAuditRecords(IpAddress, CompletedAt);";
        await printAuditIpIndexCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task UpsertRegistrationAsync(AgentRegisterMessage message, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, message.AgentId, cancellationToken);
        var mergedByMacAddress = false;

        if (existing is null && HasStableMacAddress(message.MacAddress))
        {
            existing = await GetDeviceRecordByMacAddressAsync(connection, transaction, message.MacAddress, cancellationToken);
            mergedByMacAddress = existing is not null;
        }

        var now = message.ReportedAt.ToUniversalTime();

        if (existing is null)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                """
                INSERT INTO Devices (
                    AgentId, HostName, IpAddress, MacAddress, CurrentUser, OsVersion, AgentVersion,
                    Status, LastSeenAt, UptimeSeconds, ShutdownThresholdDays, GroupId, CreatedAt, UpdatedAt
                ) VALUES (
                    $agentId, $hostName, $ipAddress, $macAddress, $currentUser, $osVersion, $agentVersion,
                    $status, $lastSeenAt, $uptimeSeconds, $shutdownThresholdDays, NULL, $createdAt, $updatedAt
                );
                """;
            BindCommon(insert, message.AgentId, message.HostName, message.IpAddress, message.MacAddress, message.CurrentUser, message.OsVersion, message.AgentVersion, now);
            insert.Parameters.AddWithValue("$uptimeSeconds", message.UptimeSeconds);
            insert.Parameters.AddWithValue("$shutdownThresholdDays", ShutdownThresholdDefaults.DefaultDays);
            await insert.ExecuteNonQueryAsync(cancellationToken);

            await InsertEventAsync(connection, transaction, message.AgentId, DeviceEventType.Registered, $"Device {message.HostName} registered.", now, cancellationToken);
            await InsertEventAsync(connection, transaction, message.AgentId, DeviceEventType.Online, $"Device {message.HostName} is online.", now, cancellationToken);
        }
        else
        {
            if (mergedByMacAddress && !string.Equals(existing.AgentId, message.AgentId, StringComparison.OrdinalIgnoreCase))
            {
                await ReassignAgentIdentityAsync(connection, transaction, existing.AgentId, message.AgentId, cancellationToken);
            }

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE Devices
                SET HostName = $hostName,
                    IpAddress = $ipAddress,
                    MacAddress = $macAddress,
                    CurrentUser = $currentUser,
                    OsVersion = $osVersion,
                    AgentVersion = $agentVersion,
                    Status = $status,
                    LastSeenAt = $lastSeenAt,
                    UptimeSeconds = $uptimeSeconds,
                    UpdatedAt = $updatedAt
                WHERE AgentId = $agentId;
                """;
            BindCommon(update, message.AgentId, message.HostName, message.IpAddress, message.MacAddress, message.CurrentUser, message.OsVersion, message.AgentVersion, now);
            update.Parameters.AddWithValue("$uptimeSeconds", message.UptimeSeconds);
            await update.ExecuteNonQueryAsync(cancellationToken);

            if (mergedByMacAddress)
            {
                await InsertEventAsync(
                    connection,
                    transaction,
                    message.AgentId,
                    DeviceEventType.Registered,
                    $"Device {message.HostName} re-associated by MAC address {message.MacAddress}.",
                    now,
                    cancellationToken);
            }

            if (existing.Status == DeviceStatus.Offline || mergedByMacAddress)
            {
                await InsertEventAsync(connection, transaction, message.AgentId, DeviceEventType.Online, $"Device {message.HostName} is online.", now, cancellationToken);
            }
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordHeartbeatAsync(AgentHeartbeatMessage message, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, message.AgentId, cancellationToken);
        if (existing is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return;
        }

        var now = message.ReportedAt.ToUniversalTime();

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE Devices
            SET IpAddress = $ipAddress,
                AgentVersion = COALESCE($heartbeatVersion, AgentVersion),
                CurrentUser = $currentUser,
                Status = $status,
                LastSeenAt = $lastSeenAt,
                UptimeSeconds = $uptimeSeconds,
                UpdatedAt = $updatedAt
            WHERE AgentId = $agentId;
            """;
        update.Parameters.AddWithValue("$agentId", message.AgentId);
        update.Parameters.AddWithValue("$ipAddress", message.IpAddress);
        update.Parameters.AddWithValue("$heartbeatVersion", string.IsNullOrWhiteSpace(message.AgentVersion)
            ? DBNull.Value : message.AgentVersion);
        update.Parameters.AddWithValue("$currentUser", message.CurrentUser);
        update.Parameters.AddWithValue("$status", (int)DeviceStatus.Online);
        update.Parameters.AddWithValue("$lastSeenAt", now.ToString("O"));
        update.Parameters.AddWithValue("$uptimeSeconds", message.UptimeSeconds);
        update.Parameters.AddWithValue("$updatedAt", now.ToString("O"));
        await update.ExecuteNonQueryAsync(cancellationToken);

        if (existing.Status == DeviceStatus.Offline)
        {
            await InsertEventAsync(connection, transaction, message.AgentId, DeviceEventType.Online, $"Device {existing.HostName} is online.", now, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DeviceDto>> GetDevicesAsync(string? search, CancellationToken cancellationToken)
    {
        var results = new List<DeviceDto>();
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT d.AgentId, d.HostName, d.IpAddress, d.MacAddress, d.CurrentUser, d.OsVersion, d.AgentVersion,
                   d.Status, d.LastSeenAt, g.Name, d.UptimeSeconds, d.ShutdownThresholdDays
            FROM Devices d
            LEFT JOIN DeviceGroups g ON g.Id = d.GroupId
            WHERE $search IS NULL OR d.HostName LIKE $pattern OR d.AgentId LIKE $pattern
            ORDER BY d.HostName ASC;
            """;
        command.Parameters.AddWithValue("$search", string.IsNullOrWhiteSpace(search) ? DBNull.Value : search);
        command.Parameters.AddWithValue("$pattern", $"%{search?.Trim()}%");

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new DeviceDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                (DeviceStatus)reader.GetInt32(7),
                DateTimeOffset.Parse(reader.GetString(8)),
                reader.IsDBNull(9) ? null : reader.GetString(9),
                reader.GetInt64(10),
                reader.GetInt32(11)));
        }

        return results;
    }

    public async Task<IReadOnlyList<DeviceEventDto>> GetDeviceEventsAsync(string? agentId, CancellationToken cancellationToken)
    {
        var results = new List<DeviceEventDto>();
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT Id, AgentId, EventType, Message, OccurredAt
            FROM DeviceEvents
            WHERE $agentId IS NULL OR AgentId = $agentId
            ORDER BY OccurredAt DESC
            LIMIT 200;
            """;
        command.Parameters.AddWithValue("$agentId", string.IsNullOrWhiteSpace(agentId) ? DBNull.Value : agentId);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new DeviceEventDto(
                reader.GetInt64(0),
                reader.GetString(1),
                (DeviceEventType)reader.GetInt32(2),
                reader.GetString(3),
                DateTimeOffset.Parse(reader.GetString(4))));
        }

        return results;
    }

    public async Task<IReadOnlyList<DeviceGroupDto>> GetGroupsAsync(CancellationToken cancellationToken)
    {
        var results = new List<DeviceGroupDto>();
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, CreatedAt, UpdatedAt FROM DeviceGroups ORDER BY Name ASC;";

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new DeviceGroupDto(
                reader.GetInt64(0),
                reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2)),
                DateTimeOffset.Parse(reader.GetString(3))));
        }

        return results;
    }

    public async Task<DeviceGroupDto> CreateGroupAsync(string name, CancellationToken cancellationToken)
    {
        name = NormalizeAndValidateGroupName(name);

        if (await GroupNameExistsAsync(name, excludeGroupId: null, cancellationToken))
        {
            throw new InvalidOperationException($"Group '{name}' already exists.");
        }

        var now = DateTimeOffset.UtcNow;
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO DeviceGroups (Name, CreatedAt, UpdatedAt)
            VALUES ($name, $createdAt, $updatedAt);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$createdAt", now.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", now.ToString("O"));

        var id = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return new DeviceGroupDto(id, name, now, now);
    }

    public async Task<DeviceGroupDto?> RenameGroupAsync(long groupId, string name, CancellationToken cancellationToken)
    {
        name = NormalizeAndValidateGroupName(name);

        if (await GroupNameExistsAsync(name, groupId, cancellationToken))
        {
            throw new InvalidOperationException($"Group '{name}' already exists.");
        }

        var now = DateTimeOffset.UtcNow;
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            UPDATE DeviceGroups
            SET Name = $name,
                UpdatedAt = $updatedAt
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", groupId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$updatedAt", now.ToString("O"));

        var updatedRows = await command.ExecuteNonQueryAsync(cancellationToken);
        if (updatedRows == 0)
        {
            return null;
        }

        return new DeviceGroupDto(groupId, name, now, now);
    }

    public async Task<bool> DeleteGroupAsync(long groupId, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var group = await GetGroupRecordAsync(connection, transaction, groupId, cancellationToken);
        if (group is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var affectedDevices = new List<(string AgentId, string HostName)>();
        await using (var queryDevices = connection.CreateCommand())
        {
            queryDevices.Transaction = transaction;
            queryDevices.CommandText =
                """
                SELECT AgentId, HostName
                FROM Devices
                WHERE GroupId = $groupId;
                """;
            queryDevices.Parameters.AddWithValue("$groupId", groupId);

            await using var reader = await queryDevices.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                affectedDevices.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        await using (var clearGroup = connection.CreateCommand())
        {
            clearGroup.Transaction = transaction;
            clearGroup.CommandText =
                """
                UPDATE Devices
                SET GroupId = NULL,
                    UpdatedAt = $updatedAt
                WHERE GroupId = $groupId;
                """;
            clearGroup.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            clearGroup.Parameters.AddWithValue("$groupId", groupId);
            await clearGroup.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var device in affectedDevices)
        {
            await InsertEventAsync(
                connection,
                transaction,
                device.AgentId,
                DeviceEventType.GroupChanged,
                $"Device {device.HostName} removed from deleted group {group.Name}.",
                DateTimeOffset.UtcNow,
                cancellationToken);
        }

        await using var deleteGroup = connection.CreateCommand();
        deleteGroup.Transaction = transaction;
        deleteGroup.CommandText = "DELETE FROM DeviceGroups WHERE Id = $groupId;";
        deleteGroup.Parameters.AddWithValue("$groupId", groupId);
        var deletedRows = await deleteGroup.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return deletedRows > 0;
    }

    public async Task<bool> AssignGroupAsync(string agentId, long? groupId, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, agentId, cancellationToken);
        if (existing is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        string? groupName = null;
        if (groupId.HasValue)
        {
            await using var groupCommand = connection.CreateCommand();
            groupCommand.Transaction = transaction;
            groupCommand.CommandText = "SELECT Name FROM DeviceGroups WHERE Id = $id;";
            groupCommand.Parameters.AddWithValue("$id", groupId.Value);
            groupName = (string?)await groupCommand.ExecuteScalarAsync(cancellationToken);
            if (groupName is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return false;
            }
        }

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE Devices
            SET GroupId = $groupId,
                UpdatedAt = $updatedAt
            WHERE AgentId = $agentId;
            """;
        update.Parameters.AddWithValue("$groupId", groupId.HasValue ? groupId.Value : DBNull.Value);
        update.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        update.Parameters.AddWithValue("$agentId", agentId);
        await update.ExecuteNonQueryAsync(cancellationToken);

        var eventMessage = groupName is null
            ? $"Device {existing.HostName} removed from group."
            : $"Device {existing.HostName} assigned to group {groupName}.";
        await InsertEventAsync(connection, transaction, agentId, DeviceEventType.GroupChanged, eventMessage, DateTimeOffset.UtcNow, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<int> AssignGroupsAsync(IReadOnlyList<string> agentIds, long? groupId, CancellationToken cancellationToken)
    {
        var normalizedAgentIds = agentIds
            .Where(agentId => !string.IsNullOrWhiteSpace(agentId))
            .Select(agentId => agentId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedAgentIds.Count == 0)
        {
            return 0;
        }

        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        string? groupName = null;
        if (groupId.HasValue)
        {
            await using var groupCommand = connection.CreateCommand();
            groupCommand.Transaction = transaction;
            groupCommand.CommandText = "SELECT Name FROM DeviceGroups WHERE Id = $id;";
            groupCommand.Parameters.AddWithValue("$id", groupId.Value);
            groupName = (string?)await groupCommand.ExecuteScalarAsync(cancellationToken);
            if (groupName is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return 0;
            }
        }

        var updatedCount = 0;
        foreach (var agentId in normalizedAgentIds)
        {
            var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, agentId, cancellationToken);
            if (existing is null)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE Devices
                SET GroupId = $groupId,
                    UpdatedAt = $updatedAt
                WHERE AgentId = $agentId;
                """;
            update.Parameters.AddWithValue("$groupId", groupId.HasValue ? groupId.Value : DBNull.Value);
            update.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$agentId", agentId);
            updatedCount += await update.ExecuteNonQueryAsync(cancellationToken);

            var eventMessage = groupName is null
                ? $"Device {existing.HostName} removed from group."
                : $"Device {existing.HostName} assigned to group {groupName}.";
            await InsertEventAsync(connection, transaction, agentId, DeviceEventType.GroupChanged, eventMessage, DateTimeOffset.UtcNow, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return updatedCount;
    }

    public async Task<int?> GetShutdownThresholdDaysAsync(string agentId, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ShutdownThresholdDays FROM Devices WHERE AgentId = $agentId;";
        command.Parameters.AddWithValue("$agentId", agentId);

        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? null : Convert.ToInt32(result);
    }

    public async Task<bool> SetShutdownThresholdAsync(string agentId, int shutdownThresholdDays, CancellationToken cancellationToken)
    {
        ValidateShutdownThresholdDays(shutdownThresholdDays);

        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, agentId, cancellationToken);
        if (existing is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await UpdateShutdownThresholdAsync(connection, transaction, existing, shutdownThresholdDays, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<int> SetShutdownThresholdsAsync(IReadOnlyList<string> agentIds, int shutdownThresholdDays, CancellationToken cancellationToken)
    {
        ValidateShutdownThresholdDays(shutdownThresholdDays);

        var normalizedAgentIds = agentIds
            .Where(agentId => !string.IsNullOrWhiteSpace(agentId))
            .Select(agentId => agentId.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedAgentIds.Count == 0)
        {
            return 0;
        }

        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        var updatedCount = 0;
        foreach (var agentId in normalizedAgentIds)
        {
            var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, agentId, cancellationToken);
            if (existing is null)
            {
                continue;
            }

            updatedCount += await UpdateShutdownThresholdAsync(connection, transaction, existing, shutdownThresholdDays, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return updatedCount;
    }

    public async Task<ReminderStyleDto> GetReminderStyleAsync(CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM AppSettings WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", "ReminderStyle");

        var value = (string?)await command.ExecuteScalarAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(value))
        {
            return ReminderStyleDefaults.CreateDefault();
        }

        try
        {
            return JsonSerializer.Deserialize<ReminderStyleDto>(value, JsonDefaults.Options)
                   ?? ReminderStyleDefaults.CreateDefault();
        }
        catch (JsonException)
        {
            return ReminderStyleDefaults.CreateDefault();
        }
    }

    public async Task<ReminderStyleDto> SetReminderStyleAsync(ReminderStyleDto style, CancellationToken cancellationToken)
    {
        style.UpdatedAt = DateTimeOffset.UtcNow;
        var json = JsonSerializer.Serialize(style, JsonDefaults.Options);

        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            INSERT INTO AppSettings (Key, Value, UpdatedAt)
            VALUES ($key, $value, $updatedAt)
            ON CONFLICT(Key) DO UPDATE SET
                Value = excluded.Value,
                UpdatedAt = excluded.UpdatedAt;
            """;
        command.Parameters.AddWithValue("$key", "ReminderStyle");
        command.Parameters.AddWithValue("$value", json);
        command.Parameters.AddWithValue("$updatedAt", style.UpdatedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);

        return style;
    }

    public async Task AddDeviceEventAsync(string agentId, DeviceEventType eventType, string message, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await InsertEventAsync(connection, transaction, agentId, eventType, message, DateTimeOffset.UtcNow, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> DeleteDeviceAsync(string agentId, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        var existing = await GetDeviceRecordByAgentIdAsync(connection, transaction, agentId, cancellationToken);
        if (existing is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await using (var deleteEvents = connection.CreateCommand())
        {
            deleteEvents.Transaction = transaction;
            deleteEvents.CommandText = "DELETE FROM DeviceEvents WHERE AgentId = $agentId;";
            deleteEvents.Parameters.AddWithValue("$agentId", agentId);
            await deleteEvents.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var deleteDevice = connection.CreateCommand();
        deleteDevice.Transaction = transaction;
        deleteDevice.CommandText = "DELETE FROM Devices WHERE AgentId = $agentId;";
        deleteDevice.Parameters.AddWithValue("$agentId", agentId);
        var deletedRows = await deleteDevice.ExecuteNonQueryAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return deletedRows > 0;
    }

    public async Task<int> MarkOfflineDevicesAsync(DateTimeOffset threshold, CancellationToken cancellationToken)
    {
        var marked = 0;
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var query = connection.CreateCommand();
        query.Transaction = transaction;
        query.CommandText =
            """
            SELECT AgentId, HostName
            FROM Devices
            WHERE Status = $status AND LastSeenAt < $threshold;
            """;
        query.Parameters.AddWithValue("$status", (int)DeviceStatus.Online);
        query.Parameters.AddWithValue("$threshold", threshold.ToString("O"));

        var offlineCandidates = new List<(string AgentId, string HostName)>();
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                offlineCandidates.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        foreach (var candidate in offlineCandidates)
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE Devices
                SET Status = $status,
                    UpdatedAt = $updatedAt
                WHERE AgentId = $agentId;
                """;
            update.Parameters.AddWithValue("$status", (int)DeviceStatus.Offline);
            update.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
            update.Parameters.AddWithValue("$agentId", candidate.AgentId);
            marked += await update.ExecuteNonQueryAsync(cancellationToken);

            await InsertEventAsync(connection, transaction, candidate.AgentId, DeviceEventType.Offline, $"Device {candidate.HostName} is offline.", DateTimeOffset.UtcNow, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return marked;
    }

    public async Task<IReadOnlyList<string>> AddPrintAuditRecordsAsync(
        IReadOnlyList<PrintAuditRecordDto> records,
        CancellationToken cancellationToken)
    {
        var acceptedAuditIds = new List<string>();
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        foreach (var record in records)
        {
            if (!IsValidPrintAuditRecord(record))
            {
                continue;
            }

            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT OR IGNORE INTO PrintAuditRecords (
                    AuditId, AgentId, HostName, IpAddress, JobId, PrinterName, UserName, DocumentName, SubmittedAt, CompletedAt,
                    TotalPages, PagesPrinted, Copies, DuplexMode, ColorMode, ColorPages,
                    MonochromePages, UnknownColorPages, Status)
                VALUES (
                    $auditId, $agentId, $hostName, $ipAddress, $jobId, $printerName, $userName, $documentName, $submittedAt, $completedAt,
                    $totalPages, $pagesPrinted, $copies, $duplexMode, $colorMode, $colorPages,
                    $monochromePages, $unknownColorPages, $status);
                """;
            command.Parameters.AddWithValue("$auditId", record.AuditId);
            command.Parameters.AddWithValue("$agentId", record.AgentId);
            command.Parameters.AddWithValue("$hostName", record.HostName ?? "");
            command.Parameters.AddWithValue("$ipAddress", record.IpAddress ?? "");
            command.Parameters.AddWithValue("$jobId", record.JobId);
            command.Parameters.AddWithValue("$printerName", record.PrinterName);
            command.Parameters.AddWithValue("$userName", record.UserName);
            command.Parameters.AddWithValue("$documentName", record.DocumentName ?? "");
            command.Parameters.AddWithValue("$submittedAt", record.SubmittedAt.ToUniversalTime().ToString("O"));
            command.Parameters.AddWithValue("$completedAt", record.CompletedAt.ToUniversalTime().ToString("O"));
            command.Parameters.AddWithValue("$totalPages", record.TotalPages);
            command.Parameters.AddWithValue("$pagesPrinted", record.PagesPrinted);
            command.Parameters.AddWithValue("$copies", record.Copies);
            command.Parameters.AddWithValue("$duplexMode", record.DuplexMode);
            command.Parameters.AddWithValue("$colorMode", (int)record.ColorMode);
            command.Parameters.AddWithValue("$colorPages", record.ColorPages);
            command.Parameters.AddWithValue("$monochromePages", record.MonochromePages);
            command.Parameters.AddWithValue("$unknownColorPages", record.UnknownColorPages);
            command.Parameters.AddWithValue("$status", (int)record.Status);

            await command.ExecuteNonQueryAsync(cancellationToken);
            acceptedAuditIds.Add(record.AuditId);
        }

        await transaction.CommitAsync(cancellationToken);
        return acceptedAuditIds;
    }

    public async Task<PrintAuditSummaryDto> GetPrintAuditSummaryAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? agentId,
        string? userName,
        string? ipAddress,
        string? hostName,
        string? documentName,
        string? printerName,
        PrintColorMode? colorMode,
        string? duplexMode,
        PrintAuditStatus? status,
        CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(*),
                   COALESCE(SUM(ColorPages + MonochromePages + UnknownColorPages), 0),
                   COALESCE(SUM(ColorPages), 0),
                   COALESCE(SUM(MonochromePages), 0),
                   COALESCE(SUM(UnknownColorPages), 0),
                   COALESCE(SUM(
                       CASE
                           WHEN p.DuplexMode IN ('DuplexLongEdge', 'DuplexShortEdge')
                               THEN (p.ColorPages + p.MonochromePages + p.UnknownColorPages + 1) / 2
                           ELSE p.ColorPages + p.MonochromePages + p.UnknownColorPages
                       END), 0)
            FROM PrintAuditRecords AS p
            LEFT JOIN Devices AS d ON d.AgentId = p.AgentId
            WHERE p.Status = COALESCE($status, $completed)
              AND p.CompletedAt >= $from
              AND p.CompletedAt < $to
              AND ($agentId IS NULL OR p.AgentId = $agentId)
              AND ($userName IS NULL OR p.UserName LIKE $userNamePattern)
              AND ($ipAddress IS NULL OR COALESCE(NULLIF(p.IpAddress, ''), d.IpAddress, '') = $ipAddress)
              AND ($hostName IS NULL OR COALESCE(NULLIF(p.HostName, ''), d.HostName, '') LIKE $hostNamePattern)
              AND ($documentName IS NULL OR p.DocumentName LIKE $documentNamePattern)
              AND ($printerName IS NULL OR p.PrinterName LIKE $printerNamePattern)
              AND ($colorMode IS NULL OR p.ColorMode = $colorMode)
              AND ($duplexMode IS NULL OR p.DuplexMode = $duplexMode OR
                   ($duplexMode = 'Duplex' AND p.DuplexMode IN ('DuplexLongEdge', 'DuplexShortEdge')));
            """;
        BindPrintAuditFilters(command, from, to, agentId, userName, ipAddress, hostName, documentName, printerName, colorMode, duplexMode, status);
        command.Parameters.AddWithValue("$completed", (int)PrintAuditStatus.Completed);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new PrintAuditSummaryDto(0, 0, 0, 0, 0, 0);
        }

        return new PrintAuditSummaryDto(
            checked((int)reader.GetInt64(0)),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetInt64(4),
            reader.GetInt64(5));
    }

    public async Task<PrintAuditPageDto> GetPrintAuditRecordsAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        string? agentId,
        string? userName,
        string? ipAddress,
        string? hostName,
        string? documentName,
        string? printerName,
        PrintColorMode? colorMode,
        string? duplexMode,
        PrintAuditStatus? status,
        int page,
        int pageSize,
        CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        var requestedPage = Math.Max(1, page);
        var normalizedPageSize = Math.Clamp(pageSize, 1, 1000);

        const string fromAndJoin =
            "FROM PrintAuditRecords AS p LEFT JOIN Devices AS d ON d.AgentId = p.AgentId";
        const string whereClause =
            """
            WHERE p.CompletedAt >= $from
              AND p.CompletedAt < $to
              AND ($agentId IS NULL OR p.AgentId = $agentId)
              AND ($userName IS NULL OR p.UserName LIKE $userNamePattern)
              AND ($ipAddress IS NULL OR COALESCE(NULLIF(p.IpAddress, ''), d.IpAddress, '') = $ipAddress)
              AND ($hostName IS NULL OR COALESCE(NULLIF(p.HostName, ''), d.HostName, '') LIKE $hostNamePattern)
              AND ($documentName IS NULL OR p.DocumentName LIKE $documentNamePattern)
              AND ($printerName IS NULL OR p.PrinterName LIKE $printerNamePattern)
              AND ($colorMode IS NULL OR p.ColorMode = $colorMode)
              AND ($duplexMode IS NULL OR p.DuplexMode = $duplexMode OR
                   ($duplexMode = 'Duplex' AND p.DuplexMode IN ('DuplexLongEdge', 'DuplexShortEdge')))
              AND ($status IS NULL OR p.Status = $status)
            """;

        await using var countCommand = connection.CreateCommand();
        countCommand.CommandText = $"SELECT COUNT(*) {fromAndJoin} {whereClause};";
        BindPrintAuditFilters(countCommand, from, to, agentId, userName, ipAddress, hostName, documentName, printerName, colorMode, duplexMode, status);
        var totalCount = checked((int)(long)(await countCommand.ExecuteScalarAsync(cancellationToken) ?? 0L));
        var totalPages = Math.Max(1, (totalCount + normalizedPageSize - 1) / normalizedPageSize);
        var normalizedPage = Math.Min(requestedPage, totalPages);

        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT p.AuditId, p.AgentId, p.JobId, p.PrinterName, p.UserName, p.DocumentName,
                   p.SubmittedAt, p.CompletedAt, p.TotalPages, p.PagesPrinted, p.Copies,
                   p.DuplexMode, p.ColorMode, p.ColorPages, p.MonochromePages,
                   p.UnknownColorPages, p.Status,
                   COALESCE(NULLIF(p.HostName, ''), d.HostName, ''),
                   COALESCE(NULLIF(p.IpAddress, ''), d.IpAddress, '')
            {fromAndJoin}
            {whereClause}
            ORDER BY p.CompletedAt DESC, p.AuditId DESC
            LIMIT $pageSize OFFSET $offset;
            """;
        BindPrintAuditFilters(command, from, to, agentId, userName, ipAddress, hostName, documentName, printerName, colorMode, duplexMode, status);
        command.Parameters.AddWithValue("$pageSize", normalizedPageSize);
        command.Parameters.AddWithValue("$offset", (normalizedPage - 1) * normalizedPageSize);

        var records = new List<PrintAuditRecordDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(new PrintAuditRecordDto(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                DateTimeOffset.Parse(reader.GetString(6)),
                DateTimeOffset.Parse(reader.GetString(7)),
                reader.GetInt32(8),
                reader.GetInt32(9),
                reader.GetInt32(10),
                reader.GetString(11),
                (PrintColorMode)reader.GetInt32(12),
                reader.GetInt32(13),
                reader.GetInt32(14),
                reader.GetInt32(15),
                (PrintAuditStatus)reader.GetInt32(16))
            {
                HostName = reader.GetString(17),
                IpAddress = reader.GetString(18)
            });
        }

        return new PrintAuditPageDto(records, totalCount, normalizedPage, normalizedPageSize);
    }

    private static void BindPrintAuditFilters(
        SqliteCommand command,
        DateTimeOffset from,
        DateTimeOffset to,
        string? agentId,
        string? userName,
        string? ipAddress,
        string? hostName,
        string? documentName,
        string? printerName,
        PrintColorMode? colorMode,
        string? duplexMode,
        PrintAuditStatus? status)
    {
        command.Parameters.AddWithValue("$from", from.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$to", to.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$agentId", string.IsNullOrWhiteSpace(agentId) ? DBNull.Value : agentId.Trim());
        command.Parameters.AddWithValue("$userName", string.IsNullOrWhiteSpace(userName) ? DBNull.Value : userName.Trim());
        command.Parameters.AddWithValue("$userNamePattern", BuildLikePattern(userName));
        command.Parameters.AddWithValue("$ipAddress", string.IsNullOrWhiteSpace(ipAddress) ? DBNull.Value : ipAddress.Trim());
        command.Parameters.AddWithValue("$hostName", string.IsNullOrWhiteSpace(hostName) ? DBNull.Value : hostName.Trim());
        command.Parameters.AddWithValue("$hostNamePattern", BuildLikePattern(hostName));
        command.Parameters.AddWithValue("$documentName", string.IsNullOrWhiteSpace(documentName) ? DBNull.Value : documentName.Trim());
        command.Parameters.AddWithValue("$documentNamePattern", BuildLikePattern(documentName));
        command.Parameters.AddWithValue("$printerName", string.IsNullOrWhiteSpace(printerName) ? DBNull.Value : printerName.Trim());
        command.Parameters.AddWithValue("$printerNamePattern", BuildLikePattern(printerName));
        command.Parameters.AddWithValue("$colorMode", colorMode.HasValue ? (int)colorMode.Value : DBNull.Value);
        command.Parameters.AddWithValue("$duplexMode", string.IsNullOrWhiteSpace(duplexMode) ? DBNull.Value : duplexMode.Trim());
        command.Parameters.AddWithValue("$status", status.HasValue ? (int)status.Value : DBNull.Value);
    }

    private static string BuildLikePattern(string? value) => $"%{value?.Trim() ?? ""}%";

    private static bool IsValidPrintAuditRecord(PrintAuditRecordDto record)
    {
        return !string.IsNullOrWhiteSpace(record.AuditId) &&
               record.AuditId.Length <= 128 &&
               !string.IsNullOrWhiteSpace(record.AgentId) &&
               !string.IsNullOrWhiteSpace(record.PrinterName) &&
               record.PrinterName.Length <= 512 &&
               record.UserName.Length <= 256 &&
               (record.HostName is null || record.HostName.Length <= 256) &&
               (record.IpAddress is null || record.IpAddress.Length <= 64) &&
               (record.DocumentName is null || record.DocumentName.Length <= 1024) &&
               record.TotalPages >= 0 &&
               record.PagesPrinted >= 0 &&
               record.Copies is >= 1 and <= 999 &&
               record.ColorPages >= 0 &&
               record.MonochromePages >= 0 &&
               record.UnknownColorPages >= 0 &&
               Enum.IsDefined(record.ColorMode) &&
               Enum.IsDefined(record.Status);
    }

    private static async Task EnsureDeviceColumnExistsAsync(SqliteConnection connection, string columnName, string columnDefinition, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(Devices);";

        var exists = false;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists)
        {
            return;
        }

        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE Devices ADD COLUMN {columnName} {columnDefinition};";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsurePrintAuditColumnExistsAsync(
        SqliteConnection connection,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(PrintAuditRecords);";

        var exists = false;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (exists)
        {
            return;
        }

        await using var alterCommand = connection.CreateCommand();
        alterCommand.CommandText = $"ALTER TABLE PrintAuditRecords ADD COLUMN {columnName} {columnDefinition};";
        await alterCommand.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void ValidateShutdownThresholdDays(int shutdownThresholdDays)
    {
        if (shutdownThresholdDays < ShutdownThresholdDefaults.MinDays || shutdownThresholdDays > ShutdownThresholdDefaults.MaxDays)
        {
            throw new InvalidOperationException($"Shutdown threshold must be between {ShutdownThresholdDefaults.MinDays} and {ShutdownThresholdDefaults.MaxDays} days.");
        }
    }

    private static async Task<int> UpdateShutdownThresholdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        DeviceRecord existing,
        int shutdownThresholdDays,
        CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText =
            """
            UPDATE Devices
            SET ShutdownThresholdDays = $shutdownThresholdDays,
                UpdatedAt = $updatedAt
            WHERE AgentId = $agentId;
            """;
        update.Parameters.AddWithValue("$shutdownThresholdDays", shutdownThresholdDays);
        update.Parameters.AddWithValue("$updatedAt", DateTimeOffset.UtcNow.ToString("O"));
        update.Parameters.AddWithValue("$agentId", existing.AgentId);
        var updatedRows = await update.ExecuteNonQueryAsync(cancellationToken);

        if (updatedRows > 0)
        {
            await InsertEventAsync(
                connection,
                transaction,
                existing.AgentId,
                DeviceEventType.ShutdownThresholdChanged,
                $"Device {existing.HostName} shutdown threshold set to {shutdownThresholdDays} day(s).",
                DateTimeOffset.UtcNow,
                cancellationToken);
        }

        return updatedRows;
    }

    private async Task<bool> GroupNameExistsAsync(string name, long? excludeGroupId, CancellationToken cancellationToken)
    {
        using var lease = await _storage.EnterAsync(cancellationToken);
        using var connection = _storage.Open();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT COUNT(1)
            FROM DeviceGroups
            WHERE Name = $name COLLATE NOCASE
              AND ($excludeGroupId IS NULL OR Id <> $excludeGroupId);
            """;
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$excludeGroupId", excludeGroupId.HasValue ? excludeGroupId.Value : DBNull.Value);

        var count = (long)(await command.ExecuteScalarAsync(cancellationToken) ?? 0L);
        return count > 0;
    }

    private static string NormalizeAndValidateGroupName(string rawName)
    {
        var name = rawName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("Group name is required.");
        }

        if (name.Length > 64)
        {
            throw new InvalidOperationException("Group name must be 64 characters or fewer.");
        }

        if (name.Any(char.IsControl) || name.IndexOfAny(InvalidGroupNameCharacters) >= 0)
        {
            throw new InvalidOperationException("Group name contains invalid characters.");
        }

        return name;
    }

    private static void BindCommon(SqliteCommand command, string agentId, string hostName, string ipAddress, string macAddress, string currentUser, string osVersion, string agentVersion, DateTimeOffset timestamp)
    {
        command.Parameters.AddWithValue("$agentId", agentId);
        command.Parameters.AddWithValue("$hostName", hostName);
        command.Parameters.AddWithValue("$ipAddress", ipAddress);
        command.Parameters.AddWithValue("$macAddress", macAddress);
        command.Parameters.AddWithValue("$currentUser", currentUser);
        command.Parameters.AddWithValue("$osVersion", osVersion);
        command.Parameters.AddWithValue("$agentVersion", agentVersion);
        command.Parameters.AddWithValue("$status", (int)DeviceStatus.Online);
        command.Parameters.AddWithValue("$lastSeenAt", timestamp.ToString("O"));
        command.Parameters.AddWithValue("$createdAt", timestamp.ToString("O"));
        command.Parameters.AddWithValue("$updatedAt", timestamp.ToString("O"));
    }

    private static async Task InsertEventAsync(SqliteConnection connection, SqliteTransaction transaction, string agentId, DeviceEventType eventType, string message, DateTimeOffset occurredAt, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            INSERT INTO DeviceEvents (AgentId, EventType, Message, OccurredAt)
            VALUES ($agentId, $eventType, $message, $occurredAt);
            """;
        command.Parameters.AddWithValue("$agentId", agentId);
        command.Parameters.AddWithValue("$eventType", (int)eventType);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$occurredAt", occurredAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<DeviceRecord?> GetDeviceRecordByAgentIdAsync(SqliteConnection connection, SqliteTransaction transaction, string agentId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT AgentId, HostName, Status FROM Devices WHERE AgentId = $agentId;";
        command.Parameters.AddWithValue("$agentId", agentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DeviceRecord(reader.GetString(0), reader.GetString(1), (DeviceStatus)reader.GetInt32(2));
    }

    private static async Task<DeviceRecord?> GetDeviceRecordByMacAddressAsync(SqliteConnection connection, SqliteTransaction transaction, string macAddress, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            """
            SELECT AgentId, HostName, Status
            FROM Devices
            WHERE MacAddress = $macAddress
            ORDER BY UpdatedAt DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$macAddress", macAddress);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new DeviceRecord(reader.GetString(0), reader.GetString(1), (DeviceStatus)reader.GetInt32(2));
    }

    private static async Task<GroupRecord?> GetGroupRecordAsync(SqliteConnection connection, SqliteTransaction transaction, long groupId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Id, Name FROM DeviceGroups WHERE Id = $groupId;";
        command.Parameters.AddWithValue("$groupId", groupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new GroupRecord(reader.GetInt64(0), reader.GetString(1));
    }

    private static async Task ReassignAgentIdentityAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string existingAgentId,
        string newAgentId,
        CancellationToken cancellationToken)
    {
        await using var updateEvents = connection.CreateCommand();
        updateEvents.Transaction = transaction;
        updateEvents.CommandText =
            """
            UPDATE DeviceEvents
            SET AgentId = $newAgentId
            WHERE AgentId = $existingAgentId;
            """;
        updateEvents.Parameters.AddWithValue("$newAgentId", newAgentId);
        updateEvents.Parameters.AddWithValue("$existingAgentId", existingAgentId);
        await updateEvents.ExecuteNonQueryAsync(cancellationToken);

        await using var updateDevice = connection.CreateCommand();
        updateDevice.Transaction = transaction;
        updateDevice.CommandText =
            """
            UPDATE Devices
            SET AgentId = $newAgentId
            WHERE AgentId = $existingAgentId;
            """;
        updateDevice.Parameters.AddWithValue("$newAgentId", newAgentId);
        updateDevice.Parameters.AddWithValue("$existingAgentId", existingAgentId);
        await updateDevice.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool HasStableMacAddress(string macAddress)
    {
        return !string.IsNullOrWhiteSpace(macAddress) &&
               !string.Equals(macAddress, "UNKNOWN", StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(macAddress, "000000000000", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record DeviceRecord(string AgentId, string HostName, DeviceStatus Status);
    private sealed record GroupRecord(long Id, string Name);
}
