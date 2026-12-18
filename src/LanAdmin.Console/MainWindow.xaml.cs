using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClosedXML.Excel;
using LanAdmin.Console.Services;
using LanAdmin.Contracts;
using Microsoft.Win32;
using MessageBox = System.Windows.MessageBox;

namespace LanAdmin.Console;

public partial class MainWindow : Window
{
    private const string UngroupedName = "未分组";
    private const int PrintAuditPageSize = 100;
    private static readonly TimeZoneInfo BeijingTimeZone = TimeZoneInfo.FindSystemTimeZoneById("China Standard Time");

    private readonly ServerApiClient _apiClient;
    private readonly ObservableCollection<DeviceGroupViewModel> _deviceGroups = new();
    private readonly ObservableCollection<DeviceEventDto> _events = new();
    private readonly ObservableCollection<DeviceGroupDto> _groups = new();
    private readonly ObservableCollection<AgentUpdateAssignmentRowViewModel> _agentUpdateAssignments = new();
    private readonly ObservableCollection<PrintAuditRowViewModel> _printAuditRecords = new();
    private readonly DispatcherTimer _refreshTimer;
    private readonly Dictionary<string, bool> _groupExpansionStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _checkedAgentIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DeviceGroupViewModel> _deviceGroupIndex = new(StringComparer.OrdinalIgnoreCase);
    private bool _isRestoringGroupUiState;
    private bool _isRefreshingDeviceGroups;
    private bool _isSynchronizingSelection;
    private int _printAuditPage = 1;

    private List<DeviceDto> _allDevices = [];
    private string? _selectedAgentId;

    public MainWindow()
    {
        InitializeComponent();

        _apiClient = new ServerApiClient();
        SetAuditRange(AuditDateRange.Load());

        DeviceGroupsItemsControl.ItemsSource = _deviceGroups;
        EventsDataGrid.ItemsSource = _events;
        GroupsComboBox.ItemsSource = _groups;
        ManageGroupsListBox.ItemsSource = _groups;
        AgentUpdateStatusDataGrid.ItemsSource = _agentUpdateAssignments;
        PrintAuditDataGrid.ItemsSource = _printAuditRecords;

        _refreshTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _refreshTimer.Tick += async (_, _) => await RefreshAsync();

        Loaded += async (_, _) =>
        {
            _refreshTimer.Start();
            await RefreshReminderStyleAsync();
            await RefreshAsync();
        };
    }

    private async Task RefreshAsync()
    {
        try
        {
            StatusTextBlock.Text = "加载中...";
            var selectedAssignGroupId = (GroupsComboBox.SelectedItem as DeviceGroupDto)?.Id;
            var selectedManageGroupId = (ManageGroupsListBox.SelectedItem as DeviceGroupDto)?.Id;
            var newGroupNameText = GroupNameTextBox.Text;
            var editGroupNameText = EditGroupNameTextBox.Text;
            var shutdownThresholdText = ShutdownThresholdTextBox.Text;

            var groups = (await _apiClient.GetGroupsAsync())
                .OrderBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            ReplaceItems(_groups, groups);
            RestoreGroupUiState(selectedAssignGroupId, selectedManageGroupId, newGroupNameText, editGroupNameText);
            ShutdownThresholdTextBox.Text = shutdownThresholdText;

            _allDevices = (await _apiClient.GetDevicesAsync(null))
                .Select(ToBeijingDevice)
                .OrderByDescending(device => device.Status == DeviceStatus.Online)
                .ThenBy(device => device.HostName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(device => device.AgentId, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _checkedAgentIds.IntersectWith(_allDevices.Select(device => device.AgentId));

            _isRefreshingDeviceGroups = true;
            RebuildDeviceGroups(SearchTextBox.Text);
            RestoreSelectedDeviceState(refreshEvents: false);
            _isRefreshingDeviceGroups = false;
            UpdateSelectedDeviceDisplay();
            await RefreshEventsAsync();
            await RefreshAgentUpdateStateAsync();
            await RefreshPrintAuditAsync();

            StatusTextBlock.Text = $"上次刷新 {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"加载失败: {ex.Message}";
        }
    }

    private void RestoreGroupUiState(long? selectedAssignGroupId, long? selectedManageGroupId, string newGroupNameText, string editGroupNameText)
    {
        _isRestoringGroupUiState = true;
        try
        {
            GroupsComboBox.SelectedItem = selectedAssignGroupId.HasValue
                ? _groups.FirstOrDefault(group => group.Id == selectedAssignGroupId.Value)
                : null;

            ManageGroupsListBox.SelectedItem = selectedManageGroupId.HasValue
                ? _groups.FirstOrDefault(group => group.Id == selectedManageGroupId.Value)
                : null;
        }
        finally
        {
            _isRestoringGroupUiState = false;
        }

        GroupNameTextBox.Text = newGroupNameText;

        if (ManageGroupsListBox.SelectedItem is null && !selectedManageGroupId.HasValue)
        {
            EditGroupNameTextBox.Text = editGroupNameText;
        }
        else if (ManageGroupsListBox.SelectedItem is not null)
        {
            EditGroupNameTextBox.Text = editGroupNameText;
        }
        else
        {
            EditGroupNameTextBox.Clear();
        }
    }

    private async Task RefreshEventsAsync()
    {
        var selectedDevice = GetSelectedDevice();
        if (selectedDevice is not null)
        {
            var events = (await _apiClient.GetEventsAsync(selectedDevice.AgentId))
                .Select(ToBeijingEvent);
            ReplaceItems(_events, events);
            return;
        }

        _selectedAgentId = null;
        var allEvents = (await _apiClient.GetEventsAsync(null))
            .Select(ToBeijingEvent);
        ReplaceItems(_events, allEvents);
    }

    private void RebuildDeviceGroups(string? rawSearchText)
    {
        var searchText = rawSearchText?.Trim();
        var hasSearch = !string.IsNullOrWhiteSpace(searchText);

        var sections = new List<DeviceGroupViewModel>();

        var ungroupedSection = BuildDeviceGroup(null, UngroupedName, hasSearch, searchText);
        if (ungroupedSection is not null)
        {
            sections.Add(ungroupedSection);
        }

        foreach (var group in _groups)
        {
            var section = BuildDeviceGroup(group.Id, group.Name, hasSearch, searchText);
            if (section is not null)
            {
                sections.Add(section);
            }
        }

        _deviceGroupIndex.Clear();
        foreach (var section in sections)
        {
            _deviceGroupIndex[section.Key] = section;
        }

        ReplaceItems(_deviceGroups, sections);
    }

    private DeviceGroupViewModel? BuildDeviceGroup(long? groupId, string groupName, bool hasSearch, string? searchText)
    {
        var allGroupDevices = _allDevices
            .Where(device => string.Equals(GetEffectiveGroupName(device), groupName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(device => device.Status == DeviceStatus.Online)
            .ThenBy(device => device.HostName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(device => device.AgentId, StringComparer.OrdinalIgnoreCase)
            .Select(device => new DeviceRowViewModel(
                $"group:{groupId?.ToString() ?? "ungrouped"}",
                device,
                _checkedAgentIds.Contains(device.AgentId),
                string.Equals(_selectedAgentId, device.AgentId, StringComparison.OrdinalIgnoreCase),
                HandleDeviceCheckedChanged,
                HandleDeviceSelectionChanged))
            .ToList();

        var groupMatchesSearch = hasSearch && MatchesSearch(groupName, searchText!);
        List<DeviceRowViewModel> visibleDevices = !hasSearch
            ? allGroupDevices
            : groupMatchesSearch
                ? allGroupDevices
                : allGroupDevices.Where(device => DeviceMatchesSearch(device.Device, searchText!)).ToList();

        if (hasSearch && !groupMatchesSearch && visibleDevices.Count == 0)
        {
            return null;
        }

        var key = groupId.HasValue ? $"group:{groupId.Value}" : "group:ungrouped";
        var isExpanded = hasSearch
            ? groupMatchesSearch || visibleDevices.Count > 0
            : _groupExpansionStates.GetValueOrDefault(key, true);

        return new DeviceGroupViewModel(
            key,
            groupId,
            groupName,
            isExpanded,
            visibleDevices);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private async void CreateGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetValidatedGroupName(GroupNameTextBox.Text, out var name))
        {
            return;
        }

        try
        {
            await _apiClient.CreateGroupAsync(name!);
            GroupNameTextBox.Clear();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "创建分组失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ManageGroupsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isRestoringGroupUiState)
        {
            return;
        }

        if (ManageGroupsListBox.SelectedItem is DeviceGroupDto group)
        {
            EditGroupNameTextBox.Text = group.Name;
        }
        else
        {
            EditGroupNameTextBox.Clear();
        }
    }

    private async void RenameGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (ManageGroupsListBox.SelectedItem is not DeviceGroupDto group)
        {
            MessageBox.Show(this, "请先选择分组。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryGetValidatedGroupName(EditGroupNameTextBox.Text, out var newName))
        {
            return;
        }

        try
        {
            await _apiClient.RenameGroupAsync(group.Id, newName!);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "重命名分组失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void DeleteGroupButton_Click(object sender, RoutedEventArgs e)
    {
        if (ManageGroupsListBox.SelectedItem is not DeviceGroupDto group)
        {
            MessageBox.Show(this, "请先选择分组。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var affectedDeviceCount = _allDevices.Count(device => string.Equals(device.GroupName, group.Name, StringComparison.OrdinalIgnoreCase));
        var result = MessageBox.Show(
            this,
            $"确认删除分组 {group.Name} 吗？\n该分组下 {affectedDeviceCount} 台设备将自动移到“{UngroupedName}”。",
            "删除分组",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _apiClient.DeleteGroupAsync(group.Id);
            EditGroupNameTextBox.Clear();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "删除分组失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void AssignGroupButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedAgentIds = GetCheckedAgentIds();
        if (selectedAgentIds.Count == 0)
        {
            MessageBox.Show(this, "请先选择至少一台设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (GroupsComboBox.SelectedItem is not DeviceGroupDto group)
        {
            MessageBox.Show(this, "请选择分组。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _apiClient.AssignGroupsAsync(selectedAgentIds, group.Id);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "分组操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ClearGroupButton_Click(object sender, RoutedEventArgs e)
    {
        var selectedAgentIds = GetCheckedAgentIds();
        if (selectedAgentIds.Count == 0)
        {
            MessageBox.Show(this, "请先选择至少一台设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await _apiClient.AssignGroupsAsync(selectedAgentIds, null);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "分组操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void DeleteDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        var checkedDevices = GetCheckedDevices();
        if (checkedDevices.Count == 0)
        {
            MessageBox.Show(this, "请先勾选至少一台设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var prompt = checkedDevices.Count == 1
            ? $"确认删除设备 {checkedDevices[0].HostName} ({checkedDevices[0].AgentId}) 吗？\n这会同时删除该设备的事件记录。"
            : $"确认删除已勾选的 {checkedDevices.Count} 台设备吗？\n这会同时删除这些设备的事件记录。";
        var result = MessageBox.Show(this, prompt, "删除设备", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            foreach (var device in checkedDevices)
            {
                await _apiClient.DeleteDeviceAsync(device.AgentId);
            }

            foreach (var device in checkedDevices)
            {
                _checkedAgentIds.Remove(device.AgentId);
            }

            _selectedAgentId = null;
            _events.Clear();
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "删除设备失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DeviceGroupExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is Expander { DataContext: DeviceGroupViewModel group })
        {
            _groupExpansionStates[group.Key] = true;
        }
    }

    private void DeviceGroupExpander_Collapsed(object sender, RoutedEventArgs e)
    {
        if (sender is Expander { DataContext: DeviceGroupViewModel group })
        {
            _groupExpansionStates[group.Key] = false;
        }
    }

    private void UpdateSelectedDeviceDisplay()
    {
        var checkedDevices = GetCheckedDevices();
        SelectedDeviceCountTextBlock.Text = $"当前已勾选 {checkedDevices.Count} 台设备";

        var device = GetSelectedDevice();
        if (checkedDevices.Count == 0 && device is null)
        {
            SelectedDeviceTextBlock.Text = "当前未选中设备";
            CurrentDeviceGroupTextBlock.Text = "未选中设备";
            return;
        }

        if (checkedDevices.Count > 1)
        {
            SelectedDeviceTextBlock.Text = $"当前已勾选 {checkedDevices.Count} 台设备";
            CurrentDeviceGroupTextBlock.Text = "已勾选多台设备，可跨分组批量加入或移出分组";
            return;
        }

        if (checkedDevices.Count == 1)
        {
            var checkedDevice = checkedDevices[0];
            SelectedDeviceTextBlock.Text = $"当前勾选设备: {checkedDevice.HostName} | IP: {checkedDevice.IpAddress} | 状态: {FormatDeviceStatus(checkedDevice.Status)} | 运行时长: {FormatUptime(checkedDevice.UptimeSeconds)}";
            CurrentDeviceGroupTextBlock.Text = $"{checkedDevice.HostName} 当前所属分组: {GetEffectiveGroupName(checkedDevice)} | 关机阈值: {checkedDevice.ShutdownThresholdDays} 天";
            return;
        }

        if (device is null)
        {
            SelectedDeviceTextBlock.Text = "当前未选中设备";
            CurrentDeviceGroupTextBlock.Text = "未选中设备";
            return;
        }

        SelectedDeviceTextBlock.Text = $"当前设备: {device.HostName} | IP: {device.IpAddress} | 状态: {FormatDeviceStatus(device.Status)} | 运行时长: {FormatUptime(device.UptimeSeconds)}";
        CurrentDeviceGroupTextBlock.Text = $"{device.HostName} 当前所属分组: {GetEffectiveGroupName(device)} | 关机阈值: {device.ShutdownThresholdDays} 天";
    }

    private DeviceDto? GetSelectedDevice()
    {
        if (string.IsNullOrWhiteSpace(_selectedAgentId))
        {
            return null;
        }

        return _allDevices.FirstOrDefault(device => string.Equals(device.AgentId, _selectedAgentId, StringComparison.OrdinalIgnoreCase));
    }

    private List<string> GetCheckedAgentIds()
    {
        return _checkedAgentIds
            .Where(agentId => _allDevices.Any(device => string.Equals(device.AgentId, agentId, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private List<DeviceDto> GetCheckedDevices()
    {
        return _allDevices
            .Where(device => _checkedAgentIds.Contains(device.AgentId))
            .ToList();
    }

    private List<DeviceDto> GetDevicesForThresholdOperation()
    {
        var checkedDevices = GetCheckedDevices();
        if (checkedDevices.Count > 0)
        {
            return checkedDevices;
        }

        var selectedDevice = GetSelectedDevice();
        return selectedDevice is null ? [] : [selectedDevice];
    }

    private List<DeviceDto> GetDevicesForManualReminderOperation()
    {
        return GetDevicesForThresholdOperation();
    }

    private async Task RefreshAgentUpdateStateAsync()
    {
        var release = await _apiClient.GetLatestAgentUpdateAsync();
        PushAgentUpdateButton.IsEnabled = release is { PackageError: null };
        LatestAgentUpdateTextBlock.Text = release?.PackageError ?? (release is null
            ? "尚未发布升级包"
            : $"当前发布版本: {release.Version} | {release.SizeBytes / 1024d / 1024d:F1} MB | SHA-256: {release.Sha256[..Math.Min(12, release.Sha256.Length)]}...");

        var assignments = await _apiClient.GetAgentUpdateStatusesAsync();
        var names = _allDevices.ToDictionary(device => device.AgentId, device => device.HostName, StringComparer.OrdinalIgnoreCase);
        var selectedId = AgentUpdateStatusDataGrid.SelectedValue;
        ReplaceItems(
            _agentUpdateAssignments,
            assignments.Select(assignment => new AgentUpdateAssignmentRowViewModel(
                assignment, names.GetValueOrDefault(assignment.AgentId, assignment.AgentId))));
        AgentUpdateStatusDataGrid.SelectedValue = selectedId;
    }

    private AuditDateRange _auditRange = new();
    private AuditDateRange? _savedRange;
    private bool _settingDates;
    private int _auditRequest;

    private void SetAuditRange(AuditDateRange range)
    {
        _auditRange = range;
        _settingDates = true;
        try
        {
            var (start, end) = range.Resolve(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, BeijingTimeZone).Date);
            PrintAuditFromDatePicker.SelectedDate = start;
            PrintAuditToDatePicker.SelectedDate = end;
            foreach (var button in AuditRanges.Children.OfType<RadioButton>())
                button.IsChecked = Equals(button.Tag, range.Kind);
        }
        finally
        {
            _settingDates = false;
        }
    }

    private void AuditDate_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_settingDates) return;
        _auditRequest++;
        _printAuditPage = 1;
        var start = PrintAuditFromDatePicker.SelectedDate;
        var end = PrintAuditToDatePicker.SelectedDate;
        if (_auditRange.Kind == "All")
        {
            start ??= end;
            end ??= start;
        }
        SetAuditRange(new("Custom", start, end));
    }

    private void AuditRange_Click(object sender, RoutedEventArgs e)
    {
        var kind = (string)((RadioButton)sender).Tag;
        if (kind == "Custom")
        {
            var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, BeijingTimeZone).Date;
            SetAuditRange(new(kind, PrintAuditFromDatePicker.SelectedDate ?? today.AddDays(-29),
                PrintAuditToDatePicker.SelectedDate ?? today));
        }
        else
        {
            SetAuditRange(new(kind));
        }
        PrintAuditQueryButton_Click(sender, e);
    }

    private async Task RefreshPrintAuditAsync()
    {
        var request = ++_auditRequest;
        if (!TryGetPrintAuditQueryOptions(out var query, out var errorMessage))
        {
            PrintAuditSummaryTextBlock.Text = errorMessage;
            PrintAuditBreakdownTextBlock.Text = "";
            AuditEmptyText.Visibility = Visibility.Collapsed;
            ReplaceItems(_printAuditRecords, []);
            UpdatePrintAuditPagination(0, 1, PrintAuditPageSize);
            return;
        }

        var range = _auditRange;
        var summary = await _apiClient.GetPrintAuditSummaryAsync(
            query!.From,
            query.To,
            userName: query.UserName,
            ipAddress: query.IpAddress,
            hostName: query.HostName,
            documentName: query.DocumentName,
            printerName: query.PrinterName,
            colorMode: query.ColorMode,
            duplexMode: query.DuplexMode,
            status: query.Status);
        if (request != _auditRequest) return;

        var result = await _apiClient.GetPrintAuditsAsync(
            query.From,
            query.To,
            userName: query.UserName,
            page: _printAuditPage,
            pageSize: PrintAuditPageSize,
            ipAddress: query.IpAddress,
            hostName: query.HostName,
            documentName: query.DocumentName,
            printerName: query.PrinterName,
            colorMode: query.ColorMode,
            duplexMode: query.DuplexMode,
            status: query.Status);
        if (request != _auditRequest) return;
        if (range != _savedRange && range.Save()) _savedRange = range;
        AuditEmptyText.Visibility = result.TotalCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        PrintAuditSummaryTextBlock.Text = $"{query.DisplayRange} 打印总计：{summary.TotalPages} 页 / {summary.TotalSheets} 张";
        PrintAuditBreakdownTextBlock.Text =
            $"彩色 {summary.ColorPages} | 黑白 {summary.MonochromePages} | 未知 {summary.UnknownColorPages} | 任务 {summary.JobCount}";
        ReplaceItems(
            _printAuditRecords,
            result.Records.Select(record => new PrintAuditRowViewModel(ToBeijingPrintAudit(record))));
        UpdatePrintAuditPagination(result.TotalCount, result.Page, result.PageSize);
    }

    private bool TryGetPrintAuditQueryOptions(out PrintAuditQueryOptions? query, out string errorMessage)
    {
        query = null;
        if (_auditRange.Kind != "Custom")
        {
            var previousEnd = PrintAuditToDatePicker.SelectedDate;
            SetAuditRange(_auditRange);
            if (previousEnd != PrintAuditToDatePicker.SelectedDate) _printAuditPage = 1;
        }
        var all = _auditRange.Kind == "All";
        var fromDate = PrintAuditFromDatePicker.SelectedDate?.Date;
        var toDate = PrintAuditToDatePicker.SelectedDate?.Date;
        if (!all && (fromDate is null || toDate is null || toDate < fromDate ||
                     fromDate == DateTime.MinValue || toDate == DateTime.MaxValue.Date))
        {
            errorMessage = "请选择有效的开始和结束日期";
            return false;
        }

        static DateTimeOffset Midnight(DateTime date) =>
            TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(date, DateTimeKind.Unspecified), BeijingTimeZone);
        var from = all ? DateTimeOffset.MinValue : Midnight(fromDate!.Value);
        var to = all ? DateTimeOffset.MaxValue : Midnight(toDate!.Value.AddDays(1));
        var displayRange = all ? "全部日期" : fromDate == toDate
            ? $"{fromDate:yyyy-MM-dd}" : $"{fromDate:yyyy-MM-dd} 至 {toDate:yyyy-MM-dd}";

        query = new PrintAuditQueryOptions(
            from,
            to,
            displayRange,
            PrintAuditIpTextBox.Text.Trim(),
            PrintAuditHostNameTextBox.Text.Trim(),
            PrintAuditUserNameTextBox.Text.Trim(),
            PrintAuditDocumentNameTextBox.Text.Trim(),
            PrintAuditPrinterNameTextBox.Text.Trim(),
            TryParseComboBoxTag<PrintColorMode>(PrintAuditColorModeComboBox),
            (PrintAuditDuplexModeComboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString(),
            TryParseComboBoxTag<PrintAuditStatus>(PrintAuditStatusComboBox));
        errorMessage = "";
        return true;
    }

    private async void PrintAuditQueryButton_Click(object sender, RoutedEventArgs e)
    {
        _printAuditPage = 1;
        try
        {
            await RefreshPrintAuditAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"查询打印审计失败：{ex.Message}", "查询失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PrintAuditResetButton_Click(object sender, RoutedEventArgs e)
    {
        _printAuditPage = 1;
        SetAuditRange(new());
        PrintAuditIpTextBox.Clear();
        PrintAuditHostNameTextBox.Clear();
        PrintAuditUserNameTextBox.Clear();
        PrintAuditDocumentNameTextBox.Clear();
        PrintAuditPrinterNameTextBox.Clear();
        PrintAuditColorModeComboBox.SelectedIndex = 0;
        PrintAuditDuplexModeComboBox.SelectedIndex = 0;
        PrintAuditStatusComboBox.SelectedIndex = 0;
        try
        {
            await RefreshPrintAuditAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"重置打印审计查询失败：{ex.Message}", "查询失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PrintAuditExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetPrintAuditQueryOptions(out var query, out var errorMessage))
        {
            MessageBox.Show(this, errorMessage, "无法导出", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var originalContent = PrintAuditExportButton.Content;
        PrintAuditExportButton.IsEnabled = false;
        PrintAuditExportButton.Content = "导出中...";

        try
        {
            var dialog = new SaveFileDialog
            {
                Title = "导出打印审计",
                Filter = "Excel 工作簿|*.xlsx",
                DefaultExt = ".xlsx",
                AddExtension = true,
                FileName = $"打印审计_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx"
            };
            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            const int exportPageSize = 1000;
            var exportNow = DateTimeOffset.UtcNow;
            var exportTo = query!.From < exportNow && query.To > exportNow
                ? exportNow.AddTicks(1)
                : query.To;
            var records = new List<PrintAuditRecordDto>();
            var page = 1;
            var totalPages = 1;

            do
            {
                var result = await _apiClient.GetPrintAuditsAsync(
                    query.From,
                    exportTo,
                    userName: query.UserName,
                    page: page,
                    pageSize: exportPageSize,
                    ipAddress: query.IpAddress,
                    hostName: query.HostName,
                    documentName: query.DocumentName,
                    printerName: query.PrinterName,
                    colorMode: query.ColorMode,
                    duplexMode: query.DuplexMode,
                    status: query.Status);
                records.AddRange(result.Records);
                totalPages = Math.Max(1, (result.TotalCount + result.PageSize - 1) / result.PageSize);
                page++;
            }
            while (page <= totalPages);

            if (records.Count == 0)
            {
                MessageBox.Show(this, "当前筛选条件下没有可导出的打印审计记录。", "没有数据", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var exportRecords = records.Select(ToBeijingPrintAudit).ToList();
            await Task.Run(() => WritePrintAuditExcel(dialog.FileName, exportRecords));
            MessageBox.Show(
                this,
                $"已导出 {records.Count} 条打印审计记录。\n{dialog.FileName}",
                "导出完成",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出打印审计失败：{ex.Message}", "导出失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            PrintAuditExportButton.Content = originalContent;
            PrintAuditExportButton.IsEnabled = true;
        }
    }

    private static void WritePrintAuditExcel(string filePath, IReadOnlyList<PrintAuditRecordDto> records)
    {
        const int maxDataRowsPerSheet = 1_000_000;
        string[] headers = ["时间", "主机名", "IP", "用户", "文档", "打印机", "页数", "张数", "单双面", "份数", "模式", "状态"];
        using var workbook = new XLWorkbook();

        for (var offset = 0; offset < records.Count; offset += maxDataRowsPerSheet)
        {
            var sheetNumber = offset / maxDataRowsPerSheet + 1;
            var count = Math.Min(maxDataRowsPerSheet, records.Count - offset);
            var worksheet = workbook.Worksheets.Add(sheetNumber == 1 ? "打印审计" : $"打印审计{sheetNumber}");

            for (var column = 0; column < headers.Length; column++)
            {
                worksheet.Cell(1, column + 1).Value = headers[column];
            }

            for (var index = 0; index < count; index++)
            {
                var record = records[offset + index];
                var row = new PrintAuditRowViewModel(record);
                var excelRow = index + 2;
                worksheet.Cell(excelRow, 1).Value = row.CompletedAt.DateTime;
                worksheet.Cell(excelRow, 2).Value = row.HostName;
                worksheet.Cell(excelRow, 3).Value = row.IpAddress;
                worksheet.Cell(excelRow, 4).Value = row.UserName;
                worksheet.Cell(excelRow, 5).Value = row.DocumentName ?? "";
                worksheet.Cell(excelRow, 6).Value = row.PrinterName;
                worksheet.Cell(excelRow, 7).Value = row.CountedPages;
                worksheet.Cell(excelRow, 8).Value = row.SheetCount;
                worksheet.Cell(excelRow, 9).Value = row.DuplexModeDisplay;
                worksheet.Cell(excelRow, 10).Value = row.Copies;
                worksheet.Cell(excelRow, 11).Value = row.ColorModeDisplay;
                worksheet.Cell(excelRow, 12).Value = row.StatusDisplay;
            }

            var table = worksheet.Range(1, 1, count + 1, headers.Length).CreateTable($"PrintAudit{sheetNumber}");
            table.Theme = XLTableTheme.TableStyleMedium2;
            worksheet.SheetView.FreezeRows(1);
            worksheet.Column(1).Style.DateFormat.Format = "yyyy-mm-dd hh:mm:ss";
            worksheet.Column(1).Width = 20;
            worksheet.Column(2).Width = 18;
            worksheet.Column(3).Width = 16;
            worksheet.Column(4).Width = 16;
            worksheet.Column(5).Width = 40;
            worksheet.Column(6).Width = 24;
            worksheet.Columns(7, 8).Width = 10;
            worksheet.Column(9).Width = 16;
            worksheet.Column(10).Width = 10;
            worksheet.Columns(11, 12).Width = 12;
            worksheet.Range(2, 7, count + 1, 10).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        workbook.SaveAs(filePath);
    }

    private async void PrintAuditPreviousPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_printAuditPage <= 1)
        {
            return;
        }

        _printAuditPage--;
        await RefreshPrintAuditPageWithErrorAsync();
    }

    private async void PrintAuditNextPageButton_Click(object sender, RoutedEventArgs e)
    {
        _printAuditPage++;
        await RefreshPrintAuditPageWithErrorAsync();
    }

    private async Task RefreshPrintAuditPageWithErrorAsync()
    {
        try
        {
            await RefreshPrintAuditAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"加载打印审计分页失败：{ex.Message}", "加载失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void UpdatePrintAuditPagination(int totalCount, int page, int pageSize)
    {
        var totalPages = Math.Max(1, (totalCount + pageSize - 1) / pageSize);
        _printAuditPage = Math.Clamp(page, 1, totalPages);
        PrintAuditPageTextBlock.Text = $"共 {totalCount} 条 | 第 {_printAuditPage} / {totalPages} 页";
        PrintAuditPreviousPageButton.IsEnabled = _printAuditPage > 1;
        PrintAuditNextPageButton.IsEnabled = _printAuditPage < totalPages;
    }

    private static TEnum? TryParseComboBoxTag<TEnum>(ComboBox comboBox)
        where TEnum : struct, Enum
    {
        var value = (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        return Enum.TryParse<TEnum>(value, out var result) ? result : null;
    }

    private async void UploadAgentUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "LanAgent 安装包|*.exe|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var version = AgentPackageVersion.Read(dialog.FileName);
            var confirm = MessageBox.Show(this,
                $"已识别 Agent {version}，确认发布 {dialog.SafeFileName}？更换升级包会使未完成的旧任务失效。",
                "确认发布升级包", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            var release = await _apiClient.UploadAgentUpdatePackageAsync(dialog.FileName);
            await RefreshAgentUpdateStateAsync();
            MessageBox.Show(
                this,
                $"Agent {release.Version} 升级包已发布。",
                "发布成功",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "发布升级包失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void RequestAgentUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        var devices = GetDevicesForThresholdOperation();
        if (devices.Count == 0)
        {
            MessageBox.Show(this, "请先勾选设备，或单击选中一台设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await PushUpdateAsync(devices.Select(device => device.AgentId).ToList(), $"{devices.Count} 台设备");
    }

    private async void RetryAgentUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (AgentUpdateStatusDataGrid.SelectedItem is not AgentUpdateAssignmentRowViewModel row)
        {
            MessageBox.Show(this, "请先选择要重新推送的升级任务。");
            return;
        }

        if (!row.CanRetry || !PushAgentUpdateButton.IsEnabled)
        {
            MessageBox.Show(this, "请先发布有效安装包，再选择失败、超时或已失效的任务。");
            return;
        }

        await PushUpdateAsync([row.AgentId], row.DeviceName);
    }

    private async Task PushUpdateAsync(IReadOnlyList<string> agentIds, string target)
    {
        var confirmation = MessageBox.Show(
            this,
            $"确认向 {target} 推送当前发布版本吗？升级过程中 Agent 服务会短暂离线。",
            "确认推送升级",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var result = await _apiClient.RequestAgentUpdateAsync(agentIds);
            await RefreshAgentUpdateStateAsync();
            MessageBox.Show(
                this,
                $"已处理 {result.RequestedCount} 台设备的 {result.Version} 升级请求，已向 {result.OnlineNotificationCount} 台发送通知。请在任务列表查看结果。",
                "升级任务已下发",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "推送升级失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool TryGetValidatedGroupName(string rawText, out string? validatedName)
    {
        validatedName = rawText.Trim();
        if (string.IsNullOrWhiteSpace(validatedName))
        {
            MessageBox.Show("请输入分组名称。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            validatedName = null;
            return false;
        }

        if (validatedName.Length > 64)
        {
            MessageBox.Show("分组名称长度不能超过 64 个字符。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            validatedName = null;
            return false;
        }

        if (validatedName.Any(char.IsControl) || validatedName.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            MessageBox.Show("分组名称包含非法字符。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            validatedName = null;
            return false;
        }

        return true;
    }

    private bool TryGetValidatedShutdownThresholdDays(out int shutdownThresholdDays)
    {
        shutdownThresholdDays = 0;
        var rawText = ShutdownThresholdTextBox.Text.Trim();
        if (!int.TryParse(rawText, out shutdownThresholdDays))
        {
            MessageBox.Show(this, "请输入有效的关机阈值天数。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        if (shutdownThresholdDays < ShutdownThresholdDefaults.MinDays || shutdownThresholdDays > ShutdownThresholdDefaults.MaxDays)
        {
            MessageBox.Show(
                this,
                $"关机阈值必须在 {ShutdownThresholdDefaults.MinDays} 到 {ShutdownThresholdDefaults.MaxDays} 天之间。",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return false;
        }

        return true;
    }

    private async void SetShutdownThresholdButton_Click(object sender, RoutedEventArgs e)
    {
        var devices = GetDevicesForThresholdOperation();
        if (devices.Count == 0)
        {
            MessageBox.Show(this, "请先勾选设备，或单击选中一台设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!TryGetValidatedShutdownThresholdDays(out var shutdownThresholdDays))
        {
            return;
        }

        try
        {
            if (devices.Count == 1)
            {
                await _apiClient.SetShutdownThresholdAsync(devices[0].AgentId, shutdownThresholdDays);
            }
            else
            {
                await _apiClient.SetShutdownThresholdsAsync(devices.Select(device => device.AgentId).ToList(), shutdownThresholdDays);
            }

            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "设置关机阈值失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void PromptShutdownReminderButton_Click(object sender, RoutedEventArgs e)
    {
        var devices = GetDevicesForManualReminderOperation();
        if (devices.Count == 0)
        {
            MessageBox.Show(this, "请先勾选设备，或单击选中一台设备。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var result = await _apiClient.PromptShutdownReminderAsync(devices.Select(device => device.AgentId).ToList());
            await RefreshAsync();

            if (result.SentCount == 0)
            {
                MessageBox.Show(this, "选中的设备当前均不在线，未发送关机提醒。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (result.OfflineAgentIds.Count == 0)
            {
                MessageBox.Show(this, $"已向 {result.SentCount} 台在线设备发送关机提醒。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            MessageBox.Show(
                this,
                $"已向 {result.SentCount} 台在线设备发送关机提醒，{result.OfflineAgentIds.Count} 台设备未发送（当前离线）。",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "发送关机提醒失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ResetShutdownThresholdButton_Click(object sender, RoutedEventArgs e)
    {
        ShutdownThresholdTextBox.Text = ShutdownThresholdDefaults.DefaultDays.ToString();
        SetShutdownThresholdButton_Click(sender, e);
    }

    private async Task RefreshReminderStyleAsync()
    {
        try
        {
            var style = await _apiClient.GetReminderStyleAsync();
            ApplyReminderStyleToControls(style);
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"加载弹窗样式失败: {ex.Message}";
        }
    }

    private async void SaveReminderStyleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!TryBuildReminderStyleFromControls(out var style))
        {
            return;
        }

        try
        {
            var saved = await _apiClient.SaveReminderStyleAsync(style!);
            ApplyReminderStyleToControls(saved);
            StatusTextBlock.Text = $"弹窗样式已保存 {DateTime.Now:HH:mm:ss}";
            MessageBox.Show(this, "弹窗样式已保存，在线 Agent 会在下一次配置同步后使用新样式。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "保存弹窗样式失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ReloadReminderStyleButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshReminderStyleAsync();
    }

    private void PreviewReminderStyleButton_Click(object sender, RoutedEventArgs e)
    {
        if (TryBuildReminderStyleFromControls(out var style))
        {
            RenderReminderStylePreview(style!);
        }
    }

    private async void UploadReminderBackgroundImageButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var result = await _apiClient.UploadReminderBackgroundImageAsync(dialog.FileName);
            if (string.IsNullOrWhiteSpace(result.Url))
            {
                MessageBox.Show(this, "背景图片上传成功，但服务端没有返回图片地址。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            ReminderBackgroundImageUrlTextBox.Text = result.Url;
            StatusTextBlock.Text = $"背景图片已上传 {DateTime.Now:HH:mm:ss}";
            MessageBox.Show(this, "背景图片已上传，请保存弹窗样式后下发给 Agent。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "上传背景图片失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ResetReminderStyleButton_Click(object sender, RoutedEventArgs e)
    {
        ApplyReminderStyleToControls(ReminderStyleDefaults.CreateDefault());
    }

    private void ApplyReminderStyleToControls(ReminderStyleDto style)
    {
        ReminderTitleTextBox.Text = style.Title;
        ReminderContentTextBox.Text = style.ContentTemplate;
        ReminderButtonTextBox.Text = style.ButtonText;
        ReminderWidthTextBox.Text = style.Width.ToString(CultureInfo.InvariantCulture);
        ReminderHeightTextBox.Text = style.Height.ToString(CultureInfo.InvariantCulture);
        ReminderCornerRadiusTextBox.Text = style.CornerRadius.ToString(CultureInfo.InvariantCulture);
        ReminderBorderWidthTextBox.Text = style.BorderWidth.ToString(CultureInfo.InvariantCulture);
        ReminderBackgroundColorTextBox.Text = style.BackgroundColor;
        ReminderBorderColorTextBox.Text = style.BorderColor;
        ReminderButtonBackgroundColorTextBox.Text = style.ButtonBackgroundColor;
        ReminderBackgroundImageUrlTextBox.Text = style.BackgroundImageUrl;
        ReminderTopMostCheckBox.IsChecked = style.TopMost;
        ReminderTitleFontSizeTextBox.Text = style.TitleFontSize.ToString(CultureInfo.InvariantCulture);
        ReminderTitleColorTextBox.Text = style.TitleColor;
        ReminderContentFontSizeTextBox.Text = style.ContentFontSize.ToString(CultureInfo.InvariantCulture);
        ReminderContentColorTextBox.Text = style.ContentColor;
        ReminderButtonFontSizeTextBox.Text = style.ButtonFontSize.ToString(CultureInfo.InvariantCulture);
        ReminderButtonTextColorTextBox.Text = style.ButtonTextColor;

        SetComboBoxValue(ReminderPositionComboBox, style.Position);
        SetComboBoxValue(ReminderBackgroundImageLayoutComboBox, style.BackgroundImageLayout);
        SetComboBoxValue(ReminderIconTypeComboBox, style.IconType);
        SetComboBoxValue(ReminderTitleFontStyleComboBox, style.TitleFontStyle);
        SetComboBoxValue(ReminderContentFontStyleComboBox, style.ContentFontStyle);
        SetComboBoxValue(ReminderButtonFontStyleComboBox, style.ButtonFontStyle);
        RenderReminderStylePreview(style);
    }

    private bool TryBuildReminderStyleFromControls(out ReminderStyleDto? style)
    {
        style = null;

        if (!TryParseInt(ReminderWidthTextBox.Text, ReminderStyleDefaults.MinWidth, ReminderStyleDefaults.MaxWidth, "宽度", out var width) ||
            !TryParseInt(ReminderHeightTextBox.Text, ReminderStyleDefaults.MinHeight, ReminderStyleDefaults.MaxHeight, "高度", out var height) ||
            !TryParseInt(ReminderCornerRadiusTextBox.Text, ReminderStyleDefaults.MinCornerRadius, ReminderStyleDefaults.MaxCornerRadius, "圆角", out var cornerRadius) ||
            !TryParseInt(ReminderBorderWidthTextBox.Text, ReminderStyleDefaults.MinBorderWidth, ReminderStyleDefaults.MaxBorderWidth, "边框宽度", out var borderWidth) ||
            !TryParseDouble(ReminderTitleFontSizeTextBox.Text, ReminderStyleDefaults.MinFontSize, ReminderStyleDefaults.MaxFontSize, "标题字号", out var titleFontSize) ||
            !TryParseDouble(ReminderContentFontSizeTextBox.Text, ReminderStyleDefaults.MinFontSize, ReminderStyleDefaults.MaxFontSize, "正文字号", out var contentFontSize) ||
            !TryParseDouble(ReminderButtonFontSizeTextBox.Text, ReminderStyleDefaults.MinFontSize, ReminderStyleDefaults.MaxFontSize, "按钮字号", out var buttonFontSize))
        {
            return false;
        }

        style = ReminderStyleDefaults.CreateDefault();
        style.Title = ReminderTitleTextBox.Text.Trim();
        style.ContentTemplate = ReminderContentTextBox.Text.Trim();
        style.ButtonText = ReminderButtonTextBox.Text.Trim();
        style.Width = width;
        style.Height = height;
        style.Position = GetComboBoxValue(ReminderPositionComboBox, "BottomRight");
        style.CornerRadius = cornerRadius;
        style.BorderWidth = borderWidth;
        style.BorderColor = ReminderBorderColorTextBox.Text.Trim();
        style.BackgroundColor = ReminderBackgroundColorTextBox.Text.Trim();
        style.BackgroundImageUrl = ReminderBackgroundImageUrlTextBox.Text.Trim();
        style.BackgroundImageLayout = GetComboBoxValue(ReminderBackgroundImageLayoutComboBox, "Zoom");
        style.IconType = GetComboBoxValue(ReminderIconTypeComboBox, "Warning");
        style.TitleFontSize = titleFontSize;
        style.TitleFontStyle = GetComboBoxValue(ReminderTitleFontStyleComboBox, "Bold");
        style.TitleColor = ReminderTitleColorTextBox.Text.Trim();
        style.ContentFontSize = contentFontSize;
        style.ContentFontStyle = GetComboBoxValue(ReminderContentFontStyleComboBox, "Regular");
        style.ContentColor = ReminderContentColorTextBox.Text.Trim();
        style.ButtonFontSize = buttonFontSize;
        style.ButtonFontStyle = GetComboBoxValue(ReminderButtonFontStyleComboBox, "Bold");
        style.ButtonTextColor = ReminderButtonTextColorTextBox.Text.Trim();
        style.ButtonBackgroundColor = ReminderButtonBackgroundColorTextBox.Text.Trim();
        style.TopMost = ReminderTopMostCheckBox.IsChecked == true;
        return true;
    }

    private static bool TryParseInt(string rawValue, int min, int max, string displayName, out int value)
    {
        if (!int.TryParse(rawValue.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) ||
            value < min ||
            value > max)
        {
            MessageBox.Show($"{displayName}必须在 {min} 到 {max} 之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        return true;
    }

    private static bool TryParseDouble(string rawValue, double min, double max, string displayName, out double value)
    {
        if (!double.TryParse(rawValue.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
            value < min ||
            value > max)
        {
            MessageBox.Show($"{displayName}必须在 {min.ToString(CultureInfo.InvariantCulture)} 到 {max.ToString(CultureInfo.InvariantCulture)} 之间。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        return true;
    }

    private static void SetComboBoxValue(ComboBox comboBox, string value)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            var itemValue = item.Tag?.ToString() ?? item.Content?.ToString();
            if (string.Equals(itemValue, value, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedItem = item;
                return;
            }
        }

        comboBox.SelectedIndex = 0;
    }

    private static string GetComboBoxValue(ComboBox comboBox, string fallback)
    {
        return comboBox.SelectedItem is ComboBoxItem item
            ? item.Tag?.ToString() ?? item.Content?.ToString() ?? fallback
            : fallback;
    }

    private void RenderReminderStylePreview(ReminderStyleDto style)
    {
        ReminderPreviewBorder.Width = style.Width;
        ReminderPreviewBorder.Height = style.Height;
        ReminderPreviewBorder.CornerRadius = new CornerRadius(style.CornerRadius);
        ReminderPreviewBorder.BorderThickness = new Thickness(style.BorderWidth);
        ReminderPreviewBorder.BorderBrush = ParseBrush(style.BorderColor, "#DC2626");
        ReminderPreviewBorder.Background = CreatePreviewBackground(style);
        RenderPreviewIcon(style);

        ReminderPreviewTitleTextBlock.Text = style.Title;
        ReminderPreviewTitleTextBlock.FontFamily = new FontFamily(style.TitleFontFamily);
        ReminderPreviewTitleTextBlock.FontSize = style.TitleFontSize;
        ApplyTextBlockFontStyle(ReminderPreviewTitleTextBlock, style.TitleFontStyle);
        ReminderPreviewTitleTextBlock.Foreground = ParseBrush(style.TitleColor, "#B91C1C");

        ReminderPreviewContentTextBlock.Text = BuildPreviewContent(style.ContentTemplate);
        ReminderPreviewContentTextBlock.FontFamily = new FontFamily(style.ContentFontFamily);
        ReminderPreviewContentTextBlock.FontSize = style.ContentFontSize;
        ApplyTextBlockFontStyle(ReminderPreviewContentTextBlock, style.ContentFontStyle);
        ReminderPreviewContentTextBlock.Foreground = ParseBrush(style.ContentColor, "#7F1D1D");

        ReminderPreviewButton.Content = style.ButtonText;
        ReminderPreviewButton.FontFamily = new FontFamily(style.ButtonFontFamily);
        ReminderPreviewButton.FontSize = style.ButtonFontSize;
        ApplyControlFontStyle(ReminderPreviewButton, style.ButtonFontStyle);
        ReminderPreviewButton.Foreground = ParseBrush(style.ButtonTextColor, "#FFFFFF");
        ReminderPreviewButton.Background = ParseBrush(style.ButtonBackgroundColor, "#DC2626");
        ReminderPreviewButton.BorderBrush = ParseBrush(style.BorderColor, "#DC2626");
    }

    private void RenderPreviewIcon(ReminderStyleDto style)
    {
        var symbol = ReminderStyleDefaults.IconSymbol(style.IconType);
        ReminderPreviewIconColumn.Width = new GridLength(symbol.Length == 0 ? 0 : 52);
        ReminderPreviewIconTextBlock.Visibility = symbol.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReminderPreviewIconTextBlock.Text = symbol;
        ReminderPreviewIconTextBlock.Foreground = ParseBrush(style.BorderColor, "#DC2626");
    }

    private Brush CreatePreviewBackground(ReminderStyleDto style)
    {
        var fallback = ParseBrush(style.BackgroundColor, "#FFFFFF");
        var imageUrl = style.BackgroundImageUrl?.Trim();
        if (string.IsNullOrWhiteSpace(imageUrl) || !TryBuildPreviewImageUri(imageUrl, out var imageUri))
        {
            return fallback;
        }

        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = imageUri;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();

            return new ImageBrush(bitmap)
            {
                Stretch = ParseStretch(style.BackgroundImageLayout),
                TileMode = string.Equals(style.BackgroundImageLayout, "Tile", StringComparison.OrdinalIgnoreCase)
                    ? TileMode.Tile
                    : TileMode.None,
                Viewport = string.Equals(style.BackgroundImageLayout, "Tile", StringComparison.OrdinalIgnoreCase)
                    ? new Rect(0, 0, 128, 128)
                    : new Rect(0, 0, 1, 1),
                ViewportUnits = string.Equals(style.BackgroundImageLayout, "Tile", StringComparison.OrdinalIgnoreCase)
                    ? BrushMappingMode.Absolute
                    : BrushMappingMode.RelativeToBoundingBox
            };
        }
        catch
        {
            return fallback;
        }
    }

    private bool TryBuildPreviewImageUri(string imageUrl, out Uri imageUri)
    {
        if (Uri.TryCreate(imageUrl, UriKind.Absolute, out imageUri!))
        {
            return imageUri.Scheme is "http" or "https" or "file";
        }

        if (_apiClient.BaseAddress is null)
        {
            return false;
        }

        return Uri.TryCreate(_apiClient.BaseAddress, imageUrl.TrimStart('/'), out imageUri!);
    }

    private static Brush ParseBrush(string value, string fallback)
    {
        try
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(value)!);
        }
        catch
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback)!);
        }
    }

    private static Stretch ParseStretch(string value)
    {
        return value.Trim().ToUpperInvariant() switch
        {
            "STRETCH" => Stretch.Fill,
            "CENTER" or "NONE" or "TILE" => Stretch.None,
            _ => Stretch.Uniform
        };
    }

    private static void ApplyTextBlockFontStyle(TextBlock textBlock, string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        textBlock.FontWeight = normalized is "BOLD" or "BOLDITALIC" ? FontWeights.Bold : FontWeights.Normal;
        textBlock.FontStyle = normalized is "ITALIC" or "BOLDITALIC" ? FontStyles.Italic : FontStyles.Normal;
    }

    private static void ApplyControlFontStyle(Control control, string value)
    {
        var normalized = value.Trim().ToUpperInvariant();
        control.FontWeight = normalized is "BOLD" or "BOLDITALIC" ? FontWeights.Bold : FontWeights.Normal;
        control.FontStyle = normalized is "ITALIC" or "BOLDITALIC" ? FontStyles.Italic : FontStyles.Normal;
    }

    private static string BuildPreviewContent(string template)
    {
        return template
            .Replace("{uptime}", "8天 3小时 15分钟", StringComparison.OrdinalIgnoreCase)
            .Replace("{hostName}", Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            .Replace("{currentUser}", Environment.UserName, StringComparison.OrdinalIgnoreCase)
            .Replace("{thresholdDays}", ShutdownThresholdDefaults.DefaultDays.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private void HandleDeviceCheckedChanged(DeviceRowViewModel deviceRow)
    {
        if (deviceRow.IsChecked)
        {
            _checkedAgentIds.Add(deviceRow.AgentId);
        }
        else
        {
            _checkedAgentIds.Remove(deviceRow.AgentId);
        }

        UpdateSelectedDeviceDisplay();
    }

    private void HandleDeviceSelectionChanged(DeviceRowViewModel deviceRow, bool isSelected)
    {
        if (_isSynchronizingSelection || _isRefreshingDeviceGroups)
        {
            return;
        }

        if (isSelected)
        {
            SetSelectedAgentId(deviceRow.AgentId);
            RefreshEventsForCurrentSelection();
            return;
        }

        if (string.Equals(_selectedAgentId, deviceRow.AgentId, StringComparison.OrdinalIgnoreCase))
        {
            SetSelectedAgentId(null);
            RefreshEventsForCurrentSelection();
        }
    }

    private void SetSelectedAgentId(string? agentId)
    {
        var selectedRows = _deviceGroups
            .SelectMany(group => group.Devices)
            .Where(device => device.IsSelected)
            .ToList();
        var selectionAlreadyApplied =
            (!string.IsNullOrWhiteSpace(agentId) &&
             selectedRows.Count == 1 &&
             string.Equals(selectedRows[0].AgentId, agentId, StringComparison.OrdinalIgnoreCase)) ||
            (string.IsNullOrWhiteSpace(agentId) && selectedRows.Count == 0);

        if (string.Equals(_selectedAgentId, agentId, StringComparison.OrdinalIgnoreCase) && selectionAlreadyApplied)
        {
            UpdateSelectedDeviceDisplay();
            return;
        }

        _isSynchronizingSelection = true;
        try
        {
            _selectedAgentId = agentId;

            foreach (var device in _deviceGroups.SelectMany(group => group.Devices))
            {
                device.SetSelectedSilently(
                    !string.IsNullOrWhiteSpace(agentId) &&
                    string.Equals(device.AgentId, agentId, StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            _isSynchronizingSelection = false;
        }

        UpdateSelectedDeviceDisplay();
    }

    private void RestoreSelectedDeviceState(bool refreshEvents)
    {
        var restoredAgentId = _allDevices.Any(device =>
            string.Equals(device.AgentId, _selectedAgentId, StringComparison.OrdinalIgnoreCase))
            ? _selectedAgentId
            : null;

        SetSelectedAgentId(restoredAgentId);

        if (refreshEvents)
        {
            RefreshEventsForCurrentSelection();
        }
    }

    private async void RefreshEventsForCurrentSelection()
    {
        try
        {
            await RefreshEventsAsync();
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"加载事件失败: {ex.Message}";
        }
    }

    private static string GetEffectiveGroupName(DeviceDto device)
    {
        return string.IsNullOrWhiteSpace(device.GroupName) ? UngroupedName : device.GroupName;
    }

    private static bool DeviceMatchesSearch(DeviceDto device, string searchText)
    {
        return MatchesSearch(device.HostName, searchText) ||
               MatchesSearch(device.AgentId, searchText) ||
               MatchesSearch(device.IpAddress, searchText) ||
               MatchesSearch(device.MacAddress, searchText) ||
               MatchesSearch(device.CurrentUser, searchText) ||
               MatchesSearch(device.AgentVersion, searchText);
    }

    private static bool MatchesSearch(string? value, string searchText)
    {
        return !string.IsNullOrWhiteSpace(value) &&
               value.Contains(searchText, StringComparison.CurrentCultureIgnoreCase);
    }

    private static string FormatUptime(long uptimeSeconds)
    {
        var uptime = TimeSpan.FromSeconds(Math.Max(0, uptimeSeconds));
        if (uptime.TotalDays >= 1)
        {
            return $"{(int)uptime.TotalDays}天 {uptime.Hours}小时";
        }

        if (uptime.TotalHours >= 1)
        {
            return $"{(int)uptime.TotalHours}小时 {uptime.Minutes}分钟";
        }

        return $"{Math.Max(0, (int)uptime.TotalMinutes)}分钟";
    }

    private static string FormatDeviceStatus(DeviceStatus status)
    {
        return status == DeviceStatus.Online ? "在线" : "离线";
    }

    private static DeviceDto ToBeijingDevice(DeviceDto device)
    {
        return device with
        {
            LastSeenAt = TimeZoneInfo.ConvertTime(device.LastSeenAt, BeijingTimeZone)
        };
    }

    private static DeviceEventDto ToBeijingEvent(DeviceEventDto deviceEvent)
    {
        return deviceEvent with
        {
            OccurredAt = TimeZoneInfo.ConvertTime(deviceEvent.OccurredAt, BeijingTimeZone)
        };
    }

    private static PrintAuditRecordDto ToBeijingPrintAudit(PrintAuditRecordDto record)
    {
        return record with
        {
            SubmittedAt = TimeZoneInfo.ConvertTime(record.SubmittedAt, BeijingTimeZone),
            CompletedAt = TimeZoneInfo.ConvertTime(record.CompletedAt, BeijingTimeZone)
        };
    }

    private static void ReplaceItems<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source)
        {
            target.Add(item);
        }
    }

    private sealed class DeviceRowViewModel : INotifyPropertyChanged
    {
        private readonly Action<DeviceRowViewModel> _checkedChanged;
        private readonly Action<DeviceRowViewModel, bool> _selectionChanged;
        private bool _isChecked;
        private bool _isSelected;

        public DeviceRowViewModel(
            string groupKey,
            DeviceDto device,
            bool isChecked,
            bool isSelected,
            Action<DeviceRowViewModel> checkedChanged,
            Action<DeviceRowViewModel, bool> selectionChanged)
        {
            GroupKey = groupKey;
            Device = device;
            _isChecked = isChecked;
            _isSelected = isSelected;
            _checkedChanged = checkedChanged;
            _selectionChanged = selectionChanged;
        }

        public string GroupKey { get; }

        public DeviceDto Device { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked == value)
                {
                    return;
                }

                _isChecked = value;
                OnPropertyChanged();
                _checkedChanged(this);
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value)
                {
                    return;
                }

                _isSelected = value;
                OnPropertyChanged();
                _selectionChanged(this, value);
            }
        }

        public string AgentId => Device.AgentId;

        public string HostName => Device.HostName;

        public DeviceStatus Status => Device.Status;

        public string StatusDisplay => FormatDeviceStatus(Device.Status);

        public string IpAddress => Device.IpAddress;

        public string MacAddress => Device.MacAddress;

        public string CurrentUser => Device.CurrentUser;

        public DateTimeOffset LastSeenAt => Device.LastSeenAt;

        public string AgentVersion => Device.AgentVersion;

        public string UptimeDisplay => FormatUptime(Device.UptimeSeconds);

        public string ShutdownThresholdDisplay => $"{Device.ShutdownThresholdDays} 天";

        public void SetSelectedSilently(bool value)
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            OnPropertyChanged(nameof(IsSelected));
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    private sealed class AgentUpdateAssignmentRowViewModel
    {
        public AgentUpdateAssignmentRowViewModel(AgentUpdateAssignmentDto assignment, string deviceName)
        {
            AgentId = assignment.AgentId;
            CanRetry = assignment.Status is AgentUpdateStatus.Failed or AgentUpdateStatus.TimedOut or AgentUpdateStatus.Superseded;
            DeviceName = deviceName;
            TargetVersion = assignment.TargetVersion;
            ErrorMessage = assignment.ErrorMessage;
            StatusDisplay = assignment.Status switch
            {
                AgentUpdateStatus.Pending => "等待响应",
                AgentUpdateStatus.WaitingForOnline => "等待上线",
                AgentUpdateStatus.Unsupported => "不支持升级",
                AgentUpdateStatus.TimedOut => "执行超时",
                AgentUpdateStatus.Superseded => "已失效",
                AgentUpdateStatus.Downloading => "正在下载",
                AgentUpdateStatus.Verifying => "正在校验",
                AgentUpdateStatus.Installing => "正在安装",
                AgentUpdateStatus.Succeeded => "升级成功",
                AgentUpdateStatus.Failed => "升级失败",
                AgentUpdateStatus.UpToDate => "已是最新",
                _ => "未知状态"
            };
        }

        public string AgentId { get; }
        public bool CanRetry { get; }
        public string DeviceName { get; }
        public string TargetVersion { get; }
        public string StatusDisplay { get; }
        public string? ErrorMessage { get; }
    }

    private sealed record PrintAuditQueryOptions(
        DateTimeOffset From,
        DateTimeOffset To,
        string DisplayRange,
        string IpAddress,
        string HostName,
        string UserName,
        string DocumentName,
        string PrinterName,
        PrintColorMode? ColorMode,
        string? DuplexMode,
        PrintAuditStatus? Status);

    private sealed class PrintAuditRowViewModel
    {
        public PrintAuditRowViewModel(PrintAuditRecordDto record)
        {
            CompletedAt = record.CompletedAt;
            HostName = record.HostName;
            IpAddress = record.IpAddress;
            UserName = record.UserName;
            DocumentName = record.DocumentName;
            PrinterName = record.PrinterName;
            CountedPages = record.CountedPages;
            Copies = record.Copies;
            SheetCount = record.SheetCount;
            DuplexModeDisplay = record.DuplexMode switch
            {
                "Simplex" => "单面",
                "DuplexLongEdge" => "双面（长边）",
                "DuplexShortEdge" => "双面（短边）",
                _ => "未知"
            };
            ColorModeDisplay = record.ColorMode switch
            {
                PrintColorMode.Color => "彩色",
                PrintColorMode.Monochrome => "黑白",
                _ => "未知"
            };
            StatusDisplay = record.Status switch
            {
                PrintAuditStatus.Completed => "已完成",
                PrintAuditStatus.Failed => "失败",
                PrintAuditStatus.Canceled => "已取消",
                _ => "未知状态"
            };
        }

        public DateTimeOffset CompletedAt { get; }
        public string HostName { get; }
        public string IpAddress { get; }
        public string UserName { get; }
        public string? DocumentName { get; }
        public string PrinterName { get; }
        public int CountedPages { get; }
        public int SheetCount { get; }
        public int Copies { get; }
        public string DuplexModeDisplay { get; }
        public string ColorModeDisplay { get; }
        public string StatusDisplay { get; }
    }

    private sealed class DeviceGroupViewModel : INotifyPropertyChanged
    {
        private bool _areAllDevicesChecked;
        private bool _isSynchronizingCheckedState;

        public DeviceGroupViewModel(string key, long? groupId, string displayName, bool isExpanded, IReadOnlyList<DeviceRowViewModel> devices)
        {
            Key = key;
            GroupId = groupId;
            DisplayName = displayName;
            IsExpanded = isExpanded;
            Devices = new ObservableCollection<DeviceRowViewModel>(devices);

            foreach (var device in Devices)
            {
                device.PropertyChanged += Device_PropertyChanged;
            }

            var onlineCount = devices.Count(device => device.Status == DeviceStatus.Online);
            var offlineCount = devices.Count - onlineCount;
            Summary = $"共 {devices.Count} 台 | 在线 {onlineCount} | 离线 {offlineCount}";
            RefreshSelectionState();
        }

        public string Key { get; }

        public long? GroupId { get; }

        public string DisplayName { get; }

        public string Summary { get; }

        public ObservableCollection<DeviceRowViewModel> Devices { get; }

        public bool HasDevices => Devices.Count > 0;

        public Visibility DevicesVisibility => HasDevices ? Visibility.Visible : Visibility.Collapsed;

        public Visibility EmptyStateVisibility => HasDevices ? Visibility.Collapsed : Visibility.Visible;

        public bool IsExpanded { get; set; }

        public bool AreAllDevicesChecked
        {
            get => _areAllDevicesChecked;
            set
            {
                if (_areAllDevicesChecked == value)
                {
                    return;
                }

                SetAreAllDevicesChecked(value);
            }
        }

        public void RefreshSelectionState()
        {
            SetAreAllDevicesChecked(Devices.Count > 0 && Devices.All(device => device.IsChecked), updateChildren: false);
        }

        private void Device_PropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(DeviceRowViewModel.IsChecked))
            {
                RefreshSelectionState();
            }
        }

        private void SetAreAllDevicesChecked(bool value, bool updateChildren = true)
        {
            if (_isSynchronizingCheckedState)
            {
                _areAllDevicesChecked = value;
                OnPropertyChanged(nameof(AreAllDevicesChecked));
                return;
            }

            _isSynchronizingCheckedState = true;
            try
            {
                _areAllDevicesChecked = value;
                OnPropertyChanged(nameof(AreAllDevicesChecked));

                if (updateChildren)
                {
                    foreach (var device in Devices)
                    {
                        device.IsChecked = value;
                    }
                }
            }
            finally
            {
                _isSynchronizingCheckedState = false;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
