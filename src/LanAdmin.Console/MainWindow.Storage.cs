using System.IO;
using Microsoft.Win32;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows;
using System.Windows.Controls;
using LanAdmin.Contracts;

namespace LanAdmin.Console;

public partial class MainWindow
{
    private static readonly HttpClient StorageClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        { Timeout = TimeSpan.FromMinutes(30) };
    private StorageSettings? currentStorage;

    private async void StorageLoaded(object sender, RoutedEventArgs e)
    {
        if (currentStorage is null && StoragePanel.IsEnabled) await ManageStorage("refresh");
    }

    private static string StorageBytes(long bytes) => bytes >= 1073741824
        ? $"{bytes / 1073741824d:N2} GB" : $"{bytes / 1048576d:N2} MB";

    private record BackupRow(string Name, DateTime Created, long Bytes)
    {
        public string Size => StorageBytes(Bytes);
    }

    private async void StorageClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        await ManageStorage((string)button.Tag, (button.DataContext as BackupRow)?.Name);
    }

    private async Task ManageStorage(string action, string? target = null)
    {
        StoragePanel.IsEnabled = false;
        var completed = false;
        try
        {
            var url = new UriBuilder(_apiClient.BaseAddress!) { Host = "127.0.0.1", Path = "/api/storage" }.Uri;
            async Task<HttpResponseMessage> Send(StorageRequest? request)
            {
                var response = request is null ? await StorageClient.GetAsync(url)
                    : await StorageClient.PostAsJsonAsync(url, request);
                if (response.IsSuccessStatusCode) return response;
                using (response)
                    throw new InvalidOperationException(response.StatusCode == System.Net.HttpStatusCode.BadRequest
                        ? await response.Content.ReadFromJsonAsync<string>()
                        : $"无法访问本机数据管理服务（{(int)response.StatusCode}）。");
            }

            if (action != "refresh")
            {
                string? prompt = null;
                StorageSettings? settings = null;
                if (action is "move" or "backupFolder")
                {
                    var data = action == "move";
                    var folder = data ? StorageFolder.Text : BackupFolder.Text;
                    var picker = new OpenFolderDialog
                    {
                        Title = data ? "选择数据存储路径" : "选择数据备份目录",
                        InitialDirectory = Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder)
                    };
                    if (picker.ShowDialog(this) != true) return;
                    target = picker.FolderName;
                    if (Path.TrimEndingDirectorySeparator(folder).Equals(Path.TrimEndingDirectorySeparator(target),
                        StringComparison.OrdinalIgnoreCase)) return;
                    prompt = data ? $"将现有数据备份并迁移至 {target}，期间暂停数据库访问。继续吗？"
                        : $"将全部历史备份迁移至 {target}，今后的备份也会保存到这里。继续吗？";
                }
                if (action == "delete")
                    prompt = $"确定删除备份 {target}？删除后无法撤销。";
                if (action == "restore")
                    prompt = $"恢复 {target}？所有业务数据将回到备份时的状态，之后的记录仅保留在原库和恢复前备份中。";
                if (action == "settings")
                {
                    if (!int.TryParse(BackupDays.Text, out var days))
                        throw new ArgumentException("保留天数请输入整数。");
                    settings = currentStorage! with { Automatic = AutoBackup.IsChecked == true,
                        Time = BackupTime.Text.Trim(), KeepDays = days };
                }
                if (prompt != null && MessageBox.Show(this, prompt, "数据管理", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                StorageMessage.Text = "正在处理，请稍候…";
                using var result = await Send(new(action, target, settings));
                completed = true;
            }
            using var response = await Send(null);
            var status = (await response.Content.ReadFromJsonAsync<StorageStatus>())!;
            var cfg = status.Settings;
            StorageFolder.Text = Path.GetDirectoryName(cfg.Database);
            StorageSize.Text = StorageBytes(status.Bytes);
            if (currentStorage is null || action is "refresh" or "settings")
            {
                AutoBackup.IsChecked = cfg.Automatic;
                BackupTime.Text = cfg.Time;
                BackupDays.Text = cfg.KeepDays.ToString();
            }
            currentStorage = cfg;
            BackupFolder.Text = cfg.BackupDirectory;
            StorageBackups.ItemsSource = status.Backups.Select(b => new BackupRow(b.Name, b.Created, b.Bytes)).ToArray();
            StorageHistory.ItemsSource = status.History;
            StorageBody.Visibility = Visibility.Visible;
            StorageMessage.Text = completed ? "操作完成" : "";
        }
        catch (Exception ex)
        {
            StorageMessage.Text = (completed ? "操作已完成，刷新失败：" : "") + ex.Message;
        }
        finally { StoragePanel.IsEnabled = true; }
    }
}
