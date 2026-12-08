using BetterScene.Core;

namespace BetterScene.Core.Tests;

/// <summary>
/// 自动更新的批处理脚本。
///
/// 这段脚本踩过一个大坑：`if ( ... & echo robocopy (flat) failed )` 里的裸括号
/// 会让 cmd 报 "failed was unexpected at this time" 并<b>中止整个脚本</b>——
/// 表现为"文件更新完了、程序再也没被重启"。所以这里用测试把几条硬约束钉住。
/// </summary>
public class UpdateScriptTests
{
    private static string Script() =>
        UpdateService.BuildUpdateScript(
            zip: @"C:\temp\u\BetterScene-1.2.3-x64-merged-portable.zip",
            workDir: @"C:\temp\u",
            app: @"D:\APP\BetterScene");

    [Fact]
    public void RestartsWithShowArgument()
    {
        string script = Script();

        // 更新后必须把窗口显示出来（--show 压过"启动时最小化"），
        // 否则用户只看到托盘，会以为程序没起来。
        Assert.Contains("--show", script);
        Assert.Contains("start \"\" /D ", script);
    }

    [Fact]
    public void ContainsNoBareParenthesesInsideIfBlocks()
    {
        string script = Script();

        // 历史坑：括号块里的裸括号会让 cmd 解析失败并中止脚本。
        Assert.DoesNotContain("(flat)", script);
        Assert.DoesNotContain("& if errorlevel 8 echo", script);

        // 条件分支改用 goto，标签必须在。
        Assert.Contains("goto SKIPFLAT", script);
        Assert.Contains(":SKIPFLAT", script);
    }

    [Fact]
    public void CopiesFromTheOuterBetterSceneFolder()
    {
        Assert.Contains(@"extract\BetterScene", Script());
    }

    [Fact]
    public void CleansUpBeforeRestarting()
    {
        string script = Script();

        int cleanup = script.IndexOf("rmdir /s /q", StringComparison.Ordinal);
        int restart = script.IndexOf("start \"\" /D", StringComparison.Ordinal);

        Assert.True(cleanup >= 0, "应当清理解压目录");
        Assert.True(restart > cleanup, "重启必须排在清理之后");
    }

    [Fact]
    public void LogsStepsForDiagnosis()
    {
        string script = Script();

        // 下次再出问题时，update.log / update-failed.log 是唯一的现场证据。
        Assert.Contains("update.log", script);
        Assert.Contains("update-failed.log", script);
    }
}