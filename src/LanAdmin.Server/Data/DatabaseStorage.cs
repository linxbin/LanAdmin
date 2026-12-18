using System.Security.Cryptography;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using LanAdmin.Contracts;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace LanAdmin.Server.Data;

public sealed class DatabaseStorage
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly string root;
    private readonly string config;
    private readonly ILogger<DatabaseStorage> logger;
    private StorageSettings settings;
    private string HistoryFile => Path.Combine(root, "operations.log");

    public DatabaseStorage(IOptions<DatabaseOptions> options, ILogger<DatabaseStorage> logger)
    {
        this.logger = logger;
        root = options.Value.StorageRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LanAdmin", "Server");
        var permissions = new DirectorySecurity();
        permissions.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), WindowsIdentity.GetCurrent().User! })
            permissions.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var dir = new DirectoryInfo(root);
        if (!dir.Exists) dir.Create(permissions);
        else dir.SetAccessControl(permissions);

        config = Path.Combine(root, "storage.json");
        if (File.Exists(config))
        {
            settings = JsonSerializer.Deserialize<StorageSettings>(File.ReadAllText(config))
                ?? throw new InvalidDataException(config);
            using var db = Open();
            CheckSource(db);
            return;
        }

        var target = Path.Combine(root, "Data", "lanadmin.db");
        var legacy = Path.GetFullPath("data/lanadmin.db", AppContext.BaseDirectory);
        var source = Path.GetFullPath(options.Value.Path, AppContext.BaseDirectory);
        var custom = !source.Equals(legacy, StringComparison.OrdinalIgnoreCase);
        var candidates = new[] { source, legacy, target }.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists).ToArray();
        if (candidates.Length > 1 || (custom && !File.Exists(source)))
            throw new InvalidDataException($"旧库位置不明确或自定义库不存在，请核对 {source}、{legacy}、{target}");
        settings = new(target, Path.Combine(root, "Backups"));
        if (candidates.Length == 1 && !target.Equals(candidates[0], StringComparison.OrdinalIgnoreCase))
        {
            using var old = Connect(candidates[0], SqliteOpenMode.ReadOnly);
            CheckSource(old);
            Backup(old, "upgrade");
            Copy(old, target, true);
            Log("move", $"已迁移旧库 {candidates[0]} → {target}");
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var db = Connect(target, candidates.Length == 0 ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite);
            if (candidates.Length != 0) CheckSource(db);
            SqliteDeviceRepository.InitializeSchemaAsync(db, default).GetAwaiter().GetResult();
        }
        Save(settings);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    public async Task<IDisposable> EnterAsync(CancellationToken cancellation)
    {
        await gate.WaitAsync(cancellation);
        return new Lease(gate);
    }

    public SqliteConnection Open() => Connect(settings.Database, SqliteOpenMode.ReadWrite);

    private static SqliteConnection Connect(string path, SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = mode, Pooling = false }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static string Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    private static void CheckSource(SqliteConnection db)
    {
        Scalar(db, "SELECT AgentId FROM Devices LIMIT 1");
        if (Scalar(db, "PRAGMA integrity_check") != "ok") throw new InvalidDataException("数据库完整性检查失败");
    }

    private static void Prepare(string directory, long size)
    {
        if (!Path.IsPathFullyQualified(directory) || !char.IsAsciiLetter(directory[0]) || directory[1] != ':')
            throw new ArgumentException("请输入服务器本地磁盘绝对路径");
        var drive = new DriveInfo(Path.GetPathRoot(directory)!);
        if (drive.DriveType != DriveType.Fixed || drive.AvailableFreeSpace < size + 1024 * 1024)
            throw new IOException("需要可用空间充足的本地固定磁盘");
        Directory.CreateDirectory(directory);
        using var probe = new FileStream(Path.Combine(directory, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose);
    }

    private static void Copy(SqliteConnection source, string target, bool initialize = false)
    {
        if (new[] { "", "-wal", "-shm", "-journal" }.Any(x => File.Exists(target + x)))
            throw new IOException("目标已有数据库或日志文件，请选择空目录");
        Prepare(Path.GetDirectoryName(target)!, long.Parse(Scalar(source, "PRAGMA page_count")) *
            long.Parse(Scalar(source, "PRAGMA page_size")));
        var temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var dest = Connect(temp, SqliteOpenMode.ReadWriteCreate))
            {
                source.BackupDatabase(dest);
                Scalar(dest, "PRAGMA journal_mode=DELETE");
                if (initialize) SqliteDeviceRepository.InitializeSchemaAsync(dest, default).GetAwaiter().GetResult();
                CheckSource(dest);
                using var tables = source.CreateCommand();
                tables.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'";
                using var rows = tables.ExecuteReader();
                while (rows.Read())
                {
                    var sql = "SELECT COUNT(*) FROM \"" + rows.GetString(0).Replace("\"", "\"\"") + "\"";
                    if (Scalar(source, sql) != Scalar(dest, sql)) throw new InvalidDataException("数据表行数不一致");
                }
            }
            File.Move(temp, target);
        }
        finally { File.Delete(temp); }
    }

    private void Save(StorageSettings next)
    {
        var temp = config + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(next, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, config, true);
        settings = next;
    }

    private static string ActionName(string action) => action switch
    {
        "auto" or "schedule" => "自动备份",
        "manual" => "手动备份",
        "uninstall" => "卸载备份",
        "upgrade" => "升级备份",
        "move" => "数据迁移",
        "backupFolder" => "备份迁移",
        "settings" => "备份设置",
        "restore" => "恢复数据",
        "delete" => "删除备份",
        _ => action
    };

    private void Log(string type, string detail, string result = "成功")
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\t{ActionName(type)}\t{result}\t{detail.ReplaceLineEndings(" ")}";
        logger.LogInformation("{Operation}", line);
        try { File.AppendAllText(HistoryFile, line + "\n"); }
        catch (Exception e) { logger.LogWarning(e, "无法写入操作日志"); }
    }

    private static StorageOperation ReadOperation(string line)
    {
        var fields = line.Split('\t', 4);
        if (fields.Length == 4) return new(fields[0], fields[1], fields[2], fields[3]);
        var old = line.Split("  ", 2);
        return new(old.Length == 2 ? old[0] : "", "历史操作", old[^1].Contains("失败") ? "失败" : "—", old[^1]);
    }

    private void MoveBackups(string directory)
    {
        var files = Backups();
        Prepare(directory, files.Sum(f => new FileInfo(f).Length) + new FileInfo(settings.Database).Length);
        var destination = Path.GetFullPath(directory);
        var copied = new List<string>();
        try
        {
            foreach (var source in files)
            {
                var target = Path.Combine(destination, Path.GetFileName(source));
                if (File.Exists(target)) throw new IOException($"存在同名备份，迁移已取消：{target}");
                var temp = target + "." + Guid.NewGuid().ToString("N");
                try
                {
                    File.Copy(source, temp);
                    using (var original = File.OpenRead(source))
                    using (var copy = File.OpenRead(temp))
                    {
                        if (!SHA256.HashData(original).SequenceEqual(SHA256.HashData(copy)))
                            throw new IOException($"备份校验失败：{source}");
                    }
                    File.Move(temp, target);
                    copied.Add(target);
                }
                finally { File.Delete(temp); }
            }
            Save(settings with { BackupDirectory = destination });
        }
        catch
        {
            foreach (var copy in copied) RemoveCopy(copy);
            throw;
        }
        Log("backupFolder", $"已迁移 {files.Length} 个备份至 {destination}");
        foreach (var source in files) RemoveCopy(source);
    }

    private void RemoveCopy(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) { Log("清理副本", $"{path}：{ex.Message}", "失败"); }
    }

    private string[] Backups() => Directory.Exists(settings.BackupDirectory)
        ? Directory.GetFiles(settings.BackupDirectory, "lanadmin-*.db")
            .Where(f => Regex.IsMatch(Path.GetFileName(f), @"^lanadmin-\d{8}-\d{6}-\d{7}-(auto|manual|upgrade|move|restore|uninstall)\.db$"))
            .OrderDescending().ToArray() : [];

    private void Backup(SqliteConnection db, string type)
    {
        var file = Path.Combine(settings.BackupDirectory, $"lanadmin-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{type}.db");
        Copy(db, file);
        Log(type switch { "move" => "迁移前备份", "restore" => "恢复前备份", _ => type }, file);
    }

    private void Switch(SqliteConnection db, string path)
    {
        Copy(db, path, true);
        try { Save(settings with { Database = path }); }
        catch { File.Delete(path); throw; }

    }

    public async Task RunAsync(StorageRequest request, CancellationToken token)
    {
        using var lease = await EnterAsync(token);
        try
        {
            using var db = Open();
            switch (request.Action)
            {
                case "settings":
                    var next = request.Settings ?? throw new ArgumentException("缺少设置");
                    if (!TimeOnly.TryParseExact(next.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                        || next.KeepDays is < 1 or > 36500)
                        throw new ArgumentException("时间格式 HH:mm，保留天数 1–36500");
                    Save(next with { Database = settings.Database, BackupDirectory = settings.BackupDirectory });
                    Log("settings", $"自动备份：{(settings.Automatic ? "开启" : "关闭")}，时间 {settings.Time}，保留 {settings.KeepDays} 天");
                    break;
                case "backupFolder":
                    MoveBackups(request.Target ?? throw new ArgumentException("缺少备份目录"));
                    break;
                case "manual":
                case "uninstall":
                    Backup(db, request.Action);
                    break;
                case "move":
                    Prepare(request.Target!, new FileInfo(settings.Database).Length);
                    var target = Path.Combine(Path.GetFullPath(request.Target!), "lanadmin.db");
                    Backup(db, "move");
                    Switch(db, target);
                    Log("move", target);
                    break;
                case "delete":
                case "restore":
                    var file = Backups().SingleOrDefault(f => Path.GetFileName(f) == request.Target)
                        ?? throw new ArgumentException("备份不存在");
                    if (request.Action == "delete")
                    {
                        File.Delete(file);
                        Log("delete", file);
                        break;
                    }
                    using (var snapshot = Connect(file, SqliteOpenMode.ReadOnly))
                    {
                        CheckSource(snapshot);
                        Backup(db, "restore");
                        Switch(snapshot, Path.Combine(Path.GetDirectoryName(settings.Database)!, $"restored-{Guid.NewGuid():N}.db"));
                        Log("restore", file);
                    }
                    break;
                case "schedule":
                    var now = DateTime.Now;
                    if (!settings.Automatic || TimeOnly.FromDateTime(now) < TimeOnly.ParseExact(settings.Time, "HH:mm", CultureInfo.InvariantCulture)
                        || Backups().Any(f => Path.GetFileName(f).StartsWith($"lanadmin-{now:yyyyMMdd}-") && f.EndsWith("-auto.db"))) return;
                    Backup(db, "auto");
                    foreach (var f in Backups().Where(f => f.EndsWith("-auto.db") && File.GetLastWriteTime(f) < now.AddDays(-settings.KeepDays)))
                        File.Delete(f);
                    break;
                default: throw new ArgumentException("未知操作");
            }
        }
        catch (Exception ex)
        {
            Log(request.Action, ex.Message, "失败");
            throw;
        }
    }

    public async Task<StorageStatus> StatusAsync(CancellationToken token)
    {
        using var lease = await EnterAsync(token);
        var backups = Backups().Select(path =>
        {
            var file = new FileInfo(path);
            if (!DateTime.TryParseExact(file.Name.Substring(9, 23), "yyyyMMdd-HHmmss-fffffff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var created)) created = file.LastWriteTime;
            return new BackupItem(file.Name, created, file.Length);
        }).ToArray();
        return new(settings, new FileInfo(settings.Database).Length, backups,
            File.Exists(HistoryFile) ? File.ReadLines(HistoryFile).TakeLast(30).Reverse().Select(ReadOperation).ToArray() : []);
    }
}

public sealed class BackupWorker(DatabaseStorage storage, ILogger<BackupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await storage.RunAsync(new("schedule"), stoppingToken); }
            catch (Exception ex) { logger.LogError(ex, "自动备份失败"); }
        }
    }
}
