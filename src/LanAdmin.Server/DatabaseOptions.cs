namespace LanAdmin.Server;

public sealed class DatabaseOptions
{
    public string? StorageRoot { get; set; }
    public string Path { get; set; } = "data/lanadmin.db";
}
