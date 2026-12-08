using BetterScene.Core;

namespace BetterScene.Core.Tests;

/// <summary>
/// 自动更新的批处理脚本。
///
/// 这段脚本踩过两个大坑，测试把它们钉住：
/// 1. `if ( ... & echo robocopy (flat) failed )` 里的裸括号会让 cmd 报
///    "failed was unexpected at this time" 并<b>中止整个脚本</b>——表现为
///    "文件更新完了、程序再也没被重启"。
/// 2. 安装版以前走的是"解压便携 zip 再 robocopy 覆盖"，worker 进程锁文件时会漏拷
///    （现场日志就写着 robocopy failed）。现在安装版改成静默跑安装器。
/// </summary>
public class UpdateScriptTests
{
    private static string PortableScript() =>
        UpdateService.BuildUpdateScript(
            download: @"C:\temp\u\BetterScene-1.2.3-x64-merged-portable.zip",
            workDir: @"C:\temp\u",
            app: @"D:\APP\BetterScene",
            installed: false);

    private static string InstalledScript() =>
        UpdateService.BuildUpdateScript(
            download: @"C:\temp\u\BetterScene-1.2.3-x64-merged-setup.exe",
            workDir: @"C:\temp\u",
            app: @"D:\APP\BetterScene",
            installed: true);

    [Fact]
    public void RestartsWithShowArgument()
    {
        foreach (string script in new[] { PortableScript(), InstalledScript() })
        {
            // 更新后必须把窗口显示出来（--show 压过"启动时最小化"），
            // 否则用户只看到托盘，会以为程序没起来。
            Assert.Contains("--show", script);
            Assert.Contains("start \"\" /D ", script);
        }
    }

    [Fact]
    public void WaitsForBothProcesses()
    {
        // worker 活着会锁住 worker\ 下的文件，必须一起等它退出。
        Assert.Contains("BetterScene.exe", PortableScript());
        Assert.Contains("BetterScene.Displays.exe", PortableScript());
        Assert.Contains("BetterScene.Displays.exe", InstalledScript());
    }

    [Fact]
    public void Installed_RunsSilentInstaller()
    {
        string script = InstalledScript();

        Assert.Contains("/VERYSILENT", script);
        Assert.Contains("/NORESTART", script);
        Assert.Contains("/DIR=\"D:\\APP\\BetterScene\"", script);

        // 安装版不该再解压 zip 覆盖。
        Assert.DoesNotContain("Expand-Archive", script);
        Assert.DoesNotContain("robocopy", script);
    }

    [Fact]
    public void Portable_DoesNotUsePowerShell()
    {
        string script = PortableScript();

        // 解压改到 C# 里做了：PowerShell 的 Expand-Archive 会受 PSModulePath 影响，
        // 某些环境直接报 ExtractToDirectory 重载找不到，解压失败。
        Assert.DoesNotContain("Expand-Archive", script);
        Assert.DoesNotContain("powershell", script, StringComparison.OrdinalIgnoreCase);

        Assert.Contains(@"extract\BetterScene", script);
        Assert.Contains("robocopy", script);
        Assert.Contains("rmdir /s /q", script);
    }

    [Fact]
    public void NoLineHasUnbalancedParentheses()
    {
        // 历史坑：括号块里的裸括号会让 cmd 解析失败并中止脚本。
        // 逐行检查括号配对，比盯单个字符串可靠。
        foreach (string script in new[] { PortableScript(), InstalledScript() })
        {
            foreach (string line in script.Split('\n'))
            {
                int open = line.Count(c => c == '(');
                int close = line.Count(c => c == ')');
                Assert.True(open == close, $"括号不配对：{line.Trim()}");
            }

            Assert.DoesNotContain("& if errorlevel", script);
        }

        Assert.Contains("goto SKIPFLAT", PortableScript());
        Assert.Contains(":SKIPFLAT", PortableScript());
    }

    [Fact]
    public void Portable_CleansUpBeforeRestarting()
    {
        string script = PortableScript();

        int cleanup = script.IndexOf("rmdir /s /q", StringComparison.Ordinal);
        int restart = script.IndexOf("start \"\" /D", StringComparison.Ordinal);

        Assert.True(cleanup >= 0, "应当清理解压目录");
        Assert.True(restart > cleanup, "重启必须排在清理之后");
    }

    [Fact]
    public void LogsStepsForDiagnosis()
    {
        foreach (string script in new[] { PortableScript(), InstalledScript() })
        {
            // 下次再出问题时，update.log / update-failed.log 是唯一的现场证据。
            Assert.Contains("update.log", script);
            Assert.Contains("update-failed.log", script);
        }
    }

    [Fact]
    public void Installed_WritesInstallerLog()
    {
        // 静默安装没有任何界面，装失败只能靠安装器自己的日志。
        Assert.Contains("/LOG=", InstalledScript());
    }
}
