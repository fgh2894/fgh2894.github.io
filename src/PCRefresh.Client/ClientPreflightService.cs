using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using PCRefresh.Shared;

namespace PCRefresh.Client;

public sealed class ClientPreflightService
{
    public PreflightResult Run()
    {
        var checks = new List<PreflightCheck>
        {
            CheckOperatingSystem(),
            CheckWindowsActivation(),
            CheckOfficeActivation(),
            CheckDomainUser(),
            CheckAdminRights(),
            CheckSystemDriveSpace()
        };

        return new PreflightResult(
            ComputerName: Environment.MachineName,
            DomainName: Environment.UserDomainName,
            CurrentUser: Environment.UserName,
            CheckedAt: DateTimeOffset.Now,
            Checks: checks);
    }

    private static PreflightCheck CheckWindowsActivation()
    {
        var result = RunProcess("cscript.exe", $"//Nologo \"{Path.Combine(Environment.SystemDirectory, "slmgr.vbs")}\" /xpr", TimeSpan.FromSeconds(8));
        var activated = result.Output.Contains("permanently activated", StringComparison.OrdinalIgnoreCase)
            || result.Output.Contains("已永久激活", StringComparison.OrdinalIgnoreCase)
            || result.Output.Contains("计算机已永久激活", StringComparison.OrdinalIgnoreCase);

        return new PreflightCheck(
            Id: "windows-activation",
            Name: "Windows 激活状态",
            IsBlocking: false,
            Passed: activated,
            Evidence: string.IsNullOrWhiteSpace(result.Output) ? result.Error : result.Output.Trim(),
            Recommendation: activated ? "Windows 已激活。" : "未确认 Windows 已激活，请在系统设置中检查激活状态。");
    }

    private static PreflightCheck CheckOfficeActivation()
    {
        var osppPaths = new[]
        {
            @"C:\Program Files\Microsoft Office\Office16\OSPP.VBS",
            @"C:\Program Files (x86)\Microsoft Office\Office16\OSPP.VBS",
            @"C:\Program Files\Microsoft Office\Office15\OSPP.VBS",
            @"C:\Program Files (x86)\Microsoft Office\Office15\OSPP.VBS"
        };

        var ospp = osppPaths.FirstOrDefault(File.Exists);
        if (ospp is null)
        {
            return new PreflightCheck(
                Id: "office-activation",
                Name: "Office 激活状态",
                IsBlocking: false,
                Passed: false,
                Evidence: "未找到 Office 激活检测脚本 OSPP.VBS。",
                Recommendation: "如已安装 Microsoft 365/Office，请打开任一 Office 应用确认账号和激活状态。");
        }

        var result = RunProcess("cscript.exe", $"//Nologo \"{ospp}\" /dstatus", TimeSpan.FromSeconds(12));
        var activated = result.Output.Contains("LICENSE STATUS:  ---LICENSED---", StringComparison.OrdinalIgnoreCase)
            || result.Output.Contains("许可证状态:  ---已授权---", StringComparison.OrdinalIgnoreCase)
            || result.Output.Contains("---LICENSED---", StringComparison.OrdinalIgnoreCase);

        return new PreflightCheck(
            Id: "office-activation",
            Name: "Office 激活状态",
            IsBlocking: false,
            Passed: activated,
            Evidence: BuildOfficeActivationEvidence(result.Output, result.Error),
            Recommendation: activated ? "Office 已激活。" : "未确认 Office 已激活，请打开 Office 应用或使用企业账号重新激活。");
    }

    private static PreflightCheck CheckOperatingSystem()
    {
        var isWindows10OrLater = OperatingSystem.IsWindowsVersionAtLeast(10);
        var isWindows11OrLater = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

        return new PreflightCheck(
            Id: "os-version",
            Name: "操作系统版本",
            IsBlocking: false,
            Passed: isWindows10OrLater,
            Evidence: Environment.OSVersion.VersionString,
            Recommendation: isWindows11OrLater
                ? "当前 Windows 版本满足新机迁移要求。"
                : "生产环境建议使用 Windows 11；开发或测试环境可继续使用 Windows 10 及以上版本。");
    }

    private static PreflightCheck CheckDomainUser()
    {
        var looksLikeDomainUser = !string.IsNullOrWhiteSpace(Environment.UserDomainName) &&
                                  !string.Equals(Environment.UserDomainName, Environment.MachineName, StringComparison.OrdinalIgnoreCase);

        return new PreflightCheck(
            Id: "domain-user",
            Name: "域账号登录状态",
            IsBlocking: false,
            Passed: looksLikeDomainUser,
            Evidence: $"{Environment.UserDomainName}\\{Environment.UserName}",
            Recommendation: looksLikeDomainUser
                ? "当前会话看起来已使用企业域账号登录。"
                : "迁移前建议使用企业域账号登录新电脑。");
    }

    private static PreflightCheck CheckAdminRights()
    {
        var isAdmin = false;

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            isAdmin = false;
        }

        return new PreflightCheck(
            Id: "admin-rights",
            Name: "本地管理员权限",
            IsBlocking: false,
            Passed: isAdmin,
            Evidence: isAdmin ? "当前程序已以管理员权限运行。" : "当前程序未提升到管理员权限。",
            Recommendation: isAdmin
                ? "权限要求已满足。"
                : "若后续需要恢复受保护配置，请以管理员身份运行主程序或使用受管服务账号。");
    }

    private static PreflightCheck CheckSystemDriveSpace()
    {
        var freeBytes = GetSystemDriveFreeBytes();
        var recommendedBytes = 20L * 1024 * 1024 * 1024;
        var minimumBytes = 1L * 1024 * 1024 * 1024;

        return new PreflightCheck(
            Id: "disk-space",
            Name: "系统盘可用空间",
            IsBlocking: true,
            Passed: freeBytes >= minimumBytes,
            Evidence: $"可用空间：{FormatBytes(freeBytes)}",
            Recommendation: freeBytes >= recommendedBytes
                ? "迁移缓存空间充足。"
                : "开发测试至少保留 1 GB；正式迁移建议系统盘至少预留 20 GB。");
    }

    private static (string Output, string Error) RunProcess(string fileName, string arguments, TimeSpan timeout)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };
            process.Start();
            if (!process.WaitForExit(timeout))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return (string.Empty, "检测命令超时。");
            }

            return (process.StandardOutput.ReadToEnd(), process.StandardError.ReadToEnd());
        }
        catch (Exception ex)
        {
            return (string.Empty, ex.Message);
        }
    }

    private static long GetSystemDriveFreeBytes()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        return new DriveInfo(root).AvailableFreeSpace;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var size = (double)bytes;
        var unit = 0;

        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.##} {units[unit]}";
    }

    private static string BuildOfficeActivationEvidence(string output, string error)
    {
        var lines = output.Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains("LICENSE", StringComparison.OrdinalIgnoreCase)
                           || line.Contains("LICENSE STATUS", StringComparison.OrdinalIgnoreCase)
                           || line.Contains("产品", StringComparison.OrdinalIgnoreCase)
                           || line.Contains("许可证", StringComparison.OrdinalIgnoreCase))
            .Take(6)
            .ToArray();
        if (lines.Length > 0)
        {
            return string.Join("；", lines.Select(line => line.Trim()));
        }

        return string.IsNullOrWhiteSpace(output) ? error : output.Trim();
    }
}
