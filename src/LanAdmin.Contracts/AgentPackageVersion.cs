using System.Diagnostics;

namespace LanAdmin.Contracts;

public static class AgentPackageVersion
{
    public static string Read(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (!string.Equals(info.ProductName?.Trim(), "LanAdmin Agent", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("请选择 LanAdmin Agent 安装包 LanAgentSetup.exe。");
        }

        var product = info.ProductVersion?.Trim();
        var file = info.FileVersion?.Trim();
        var version = Normalize(string.IsNullOrEmpty(product) ? file : product);
        if (!string.IsNullOrEmpty(file) && Normalize(file) != version)
        {
            throw new InvalidOperationException("安装包的产品版本与文件版本不一致，请重新打包。");
        }

        return version;
    }

    public static string Normalize(string? value)
    {
        if (!Version.TryParse(value?.Trim(), out var version) || version.Revision > 0)
        {
            throw new InvalidOperationException("无法识别 Agent 版本，请使用三段版本号重新打包，例如 1.2.6。");
        }

        return new Version(version.Major, version.Minor, Math.Max(0, version.Build)).ToString();
    }
}
