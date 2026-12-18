namespace LanAdmin.Contracts;

public record StorageSettings(string Database, string BackupDirectory, bool Automatic = true,
    string Time = "02:00", int KeepDays = 30);
public record StorageRequest(string Action, string? Target = null, StorageSettings? Settings = null);
public record BackupItem(string Name, DateTime Created, long Bytes);
public record StorageOperation(string Time, string Type, string Result, string Detail);
public record StorageStatus(StorageSettings Settings, long Bytes, BackupItem[] Backups, StorageOperation[] History);
