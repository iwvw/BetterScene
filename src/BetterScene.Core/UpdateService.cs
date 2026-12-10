using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BetterScene.Core;

/// <summary>更新检查结果。</summary>
public readonly record struct UpdateInfo(
    bool HasUpdate,
    string LatestVersion,
    string DownloadUrl,
    string ReleaseUrl,
    string Notes,
    string DownloadDigest)
{
    public static UpdateInfo None => new(false, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
}

/// <summary>
/// 通过 GitHub Releases 检查并自更新。
///
/// 两种形态走两条路（与 Momomi 的做法一致）：
/// <list type="bullet">
/// <item><b>安装版</b>（目录里有 <c>unins000.exe</c>）：下载 <c>-setup.exe</c>，
/// 静默跑安装器（<c>/VERYSILENT</c>）。由安装器负责替换文件、更新卸载记录，
/// 比"解压 zip 覆盖"可靠得多。</item>
/// <item><b>便携版</b>：下载 <c>-portable.zip</c>，等进程退出后解压覆盖程序目录。</item>
/// </list>
///
/// 用户数据在 %LocalAppData%\BetterScene，两条路都不会动到它。
/// 所有网络请求都走镜像链（自定义加速前缀优先，末尾空串表示直连兜底），
/// 任何失败都静默返回 None，不影响主流程。
/// </summary>
public static class UpdateService
{
    private const string Repo = "iwvw/BetterScene";

    private const string AppExeName = "BetterScene.exe";

    /// <summary>显示器工作进程。它活着会锁住 worker\ 下的文件，更新前必须一起等它退出。</summary>
    private const string WorkerExeName = "BetterScene.Displays.exe";

    /// <summary>镜像前缀链，末尾空串表示直连兜底。</summary>
    private static readonly string[] Mirrors =
    [
        "https://gh-proxy.org/",
        "https://ghproxy.net/",
        "https://ghfast.top/",
        string.Empty,
    ];

    private static string Arch =>
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";

    /// <summary>当前是否为安装版（Inno 会在安装目录放 unins000.exe）。</summary>
    public static bool IsInstalled =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>
    /// 合并版还是分离版。合并版自带 Windows App SDK 运行时（含 Microsoft.ui.xaml.dll），
    /// 分离版没有。自更新要按实际形态挑对应产物，挑错会装成一个跑不起来的包。
    /// </summary>
    public static bool IsMerged =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "Microsoft.ui.xaml.dll"));

    /// <summary>查询最新 Release。任何失败都返回 None。</summary>
    public static async Task<(UpdateInfo Info, bool Ok)> TryCheckAsync(string? accelerator = null,
        CancellationToken token = default)
    {
        string apiUrl = $"https://api.github.com/repos/{Repo}/releases/latest";
        string? json = await GetStringWithMirrorsAsync(apiUrl, accelerator, token);
        if (json is null) return (UpdateInfo.None, false);

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out JsonElement t)
                ? t.GetString() ?? string.Empty
                : string.Empty;

            string releaseUrl = root.TryGetProperty("html_url", out JsonElement h)
                ? h.GetString() ?? string.Empty
                : string.Empty;

            string notes = root.TryGetProperty("body", out JsonElement b)
                ? b.GetString() ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(tag)) return (UpdateInfo.None, false);

            // 只去掉一个前导 v,并把版本号限制在安全字符集内:
            // tag 会被拼进临时目录名和 .cmd 脚本,不能让它带 % / 空格 等。
            string trimmed = tag.Length > 0 && (tag[0] is 'v' or 'V') ? tag[1..] : tag;
            string latest = new string(trimmed.Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_').ToArray());
            if (latest.Length == 0) return (UpdateInfo.None, false);
            if (CompareVersions(latest, CurrentVersion()) <= 0) return (UpdateInfo.None, true);

            (string download, string digest) = FindDownloadAsset(root, latest);
            if (string.IsNullOrWhiteSpace(download)) return (UpdateInfo.None, true);

            return (new UpdateInfo(true, latest, download, releaseUrl, notes, digest), true);
        }
        catch
        {
            return (UpdateInfo.None, false);
        }
    }

    /// <summary>查询最新 Release。任何失败都返回 None(需要区分失败请用 <see cref="TryCheckAsync"/>)。</summary>
    public static async Task<UpdateInfo> CheckAsync(string? accelerator = null, CancellationToken token = default)
    {
        (UpdateInfo info, _) = await TryCheckAsync(accelerator, token).ConfigureAwait(false);
        return info;
    }

    /// <summary>
    /// 仅下载、校验并生成更新脚本，不退出进程。
    /// 用于「后台静默下载，就绪后由用户决定何时重启」流程。
    /// 成功返回脚本路径，失败返回 null。
    /// </summary>
    public static async Task<string?> PrepareAsync(
        UpdateInfo info,
        string? accelerator = null,
        IProgress<double>? progress = null,
        CancellationToken token = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(info.DownloadUrl)) return null;

            string version = info.LatestVersion;
            string workDir = Path.Combine(Path.GetTempPath(), "BetterScene", $"update-{version}");

            CleanStaleDownloads();
            Directory.CreateDirectory(workDir);

            string target = Path.Combine(
                workDir,
                Path.GetFileName(new Uri(info.DownloadUrl).AbsolutePath));

            string? downloaded = await DownloadWithMirrorsAsync(
                info.DownloadUrl, target, accelerator, progress, token);

            if (downloaded is null) return null;

            // GitHub 会给每个产物一个 sha256 摘要,对不上直接丢弃,
            // 绝不安包装被篡改的包。
            if (!await VerifyDigestAsync(downloaded, info.DownloadDigest, token).ConfigureAwait(false))
            {
                try { File.Delete(downloaded); } catch { }
                return null;
            }

            // 便携版在退出前就用 C# 解压好，脚本只负责 robocopy：
            // 不再依赖 powershell 的 Expand-Archive（它会受 PSModulePath 影响，
            // 某些环境下直接报 ExtractToDirectory 重载找不到而解压失败）。
            if (!IsInstalled)
            {
                string extractDir = Path.Combine(workDir, "extract");
                try
                {
                    if (Directory.Exists(extractDir)) Directory.Delete(extractDir, recursive: true);
                    ZipFile.ExtractToDirectory(downloaded, extractDir, overwriteFiles: true);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "update: extract portable zip failed");
                    return null;
                }
            }

            return WriteUpdateScript(downloaded, workDir, IsInstalled);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>启动已准备好的更新脚本并退出当前进程。</summary>
    public static bool LaunchPreparedAndExit(string script)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(script) || !File.Exists(script)) return false;

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{script}\"\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });

            // 硬退出：Application.Exit() 要等消息循环收尾，
            // 更新脚本的进程等待轮询可能一直看不到退出。
            Environment.Exit(0);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "update: launch script failed");
            return false;
        }
    }

    /// <summary>下载更新包并生成应用脚本，成功后硬退出本进程。</summary>
    public static async Task<bool> ApplyAsync(
        UpdateInfo info,
        string? accelerator = null,
        IProgress<double>? progress = null,
        CancellationToken token = default)
    {
        string? script = await PrepareAsync(info, accelerator, progress, token).ConfigureAwait(false);
        if (script is null) return false;
        return LaunchPreparedAndExit(script);
    }

    /// <summary>
    /// 等待本进程退出 → 更新程序目录 → 重启。
    /// 只覆盖程序文件，用户配置在 %LocalAppData% 不受影响。
    /// </summary>
    private static string WriteUpdateScript(string download, string workDir, bool installed)
    {
        string app = AppContext.BaseDirectory.TrimEnd('\\');
        string script = Path.Combine(workDir, "update.cmd");

        string body = BuildUpdateScript(download, workDir, app, installed);

        // 必须无 BOM:cmd.exe 对带 BOM 的批处理首行会解析失败。
        File.WriteAllText(script, body, new UTF8Encoding(false));
        return script;
    }

    /// <summary>
    /// 生成更新批处理的内容（抽出来是为了能单测——这段脚本踩过一次大坑）。
    ///
    /// 两条路：
    /// <list type="bullet">
    /// <item><paramref name="installed"/> = true：静默跑安装器
    /// （<c>/VERYSILENT /NORESTART /DIR=...</c>）。这条是 Momomi 验证过的做法：
    /// 让安装器自己替换文件、更新卸载记录，比解压覆盖稳。</item>
    /// <item>false：把已解压好的便携包内容 robocopy 覆盖过去
    /// （解压在 <see cref="ApplyAsync"/> 里用 C# 做，不依赖 PowerShell）。</item>
    /// </list>
    ///
    /// <b>绝不要在这里生成带裸括号的 echo 文本</b>：`if ( ... & echo xx (flat) failed )`
    /// 这种写法会让 cmd 报 "xxx was unexpected at this time" 并<b>中止整个脚本</b>，
    /// 表现就是"文件更新完了、程序再也没被重启起来"。所以需要条件分支时用 goto，
    /// 不要用括号块。
    /// </summary>
    public static string BuildUpdateScript(string download, string workDir, string app, bool installed)
    {
        string extract = Path.Combine(workDir, "extract");

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");

        // 主进程和显示器工作进程都要等：worker 活着会锁住自己那份文件，
        // 安装器/robocopy 都替换不掉，结果是"更新了但没完全更新"。
        sb.AppendLine(":WAIT");
        sb.AppendLine($"tasklist /FI \"IMAGENAME eq {AppExeName}\" 2>nul | find /I \"{AppExeName}\" >nul");
        sb.AppendLine("if not errorlevel 1 ( timeout /t 1 /nobreak >nul & goto WAIT )");
        sb.AppendLine($"tasklist /FI \"IMAGENAME eq {WorkerExeName}\" 2>nul | find /I \"{WorkerExeName}\" >nul");
        sb.AppendLine("if not errorlevel 1 ( timeout /t 1 /nobreak >nul & goto WAIT )");

        sb.AppendLine("echo %DATE% %TIME% begin >> \"%~dp0update.log\"");

        if (installed)
        {
            // /DIR 显式指向当前目录：安装器默认会沿用上次安装位置，
            // 但写死更保险，避免升级时又装出一份到别处。
            sb.AppendLine($"\"{download}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{app}\" /LOG=\"%~dp0install.log\"");
            sb.AppendLine("if errorlevel 1 echo installer-failed >> \"%~dp0update-failed.log\"");
            sb.AppendLine("echo %DATE% %TIME% installed >> \"%~dp0update.log\"");
            sb.AppendLine($"del /f /q \"{download}\" >nul 2>&1");
        }
        else
        {
            // 解压已经在进程退出前用 C# 做完了（见 ApplyAsync），这里只管覆盖。
            // 压缩包里是一个 BetterScene 文件夹，robocopy 从它覆盖到程序目录。
            sb.AppendLine($"robocopy \"{extract}\\BetterScene\" \"{app}\" /E /NFL /NDL /NJH /NJS /R:1 /W:1 >nul");
            sb.AppendLine($"if errorlevel 8 echo robocopy-failed >> \"%~dp0update-failed.log\"");
            sb.AppendLine("echo %DATE% %TIME% copied >> \"%~dp0update.log\"");

            // 兜底：如果压缩包是散落的文件（没有外层文件夹），再直接从 extract 覆盖一次。
            //
            // 这里刻意用 goto 而不是 if ( ... )：批处理的括号块里只要出现裸括号
            // （比如 echo 文本里写 "(flat)"），cmd 就会解析失败并中止整个脚本——
            // 表现为"文件更新了但程序再也没被重启起来"。
            sb.AppendLine($"if not exist \"{extract}\\{AppExeName}\" goto SKIPFLAT");
            sb.AppendLine($"robocopy \"{extract}\" \"{app}\" /E /NFL /NDL /NJH /NJS /R:1 /W:1 >nul");
            sb.AppendLine(":SKIPFLAT");

            sb.AppendLine($"rmdir /s /q \"{extract}\" 2>nul");
            sb.AppendLine($"del /f /q \"{download}\" >nul 2>&1");
        }

        // 重启时带上 --show：即使设置了「启动时最小化」，也把窗口显示出来——
        // 否则用户只看到托盘，会以为程序没有被启动。
        sb.AppendLine($"start \"\" /D \"{app}\" \"{app}\\{AppExeName}\" --show");
        sb.AppendLine("echo %DATE% %TIME% restart-issued >> \"%~dp0update.log\"");
        sb.AppendLine("del \"%~f0\"");

        return sb.ToString();
    }

    /// <summary>清理历史更新下载，避免临时目录越堆越大。</summary>
    private static void CleanStaleDownloads()
    {
        try
        {
            string root = Path.Combine(Path.GetTempPath(), "BetterScene");

            // 只删 update-* 子目录：临时目录里可能还有别的东西。
            if (!Directory.Exists(root)) return;

            foreach (string dir in Directory.GetDirectories(root, "update-*"))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// 挑这次要下载的产物：安装版取 <c>-setup.exe</c>、便携版取 <c>-portable.zip</c>，
    /// 并按合并/分离版区分。顺带取出 GitHub 给的 sha256 摘要（可能为空）。
    /// </summary>
    private static (string Url, string Digest) FindDownloadAsset(JsonElement release, string version)
    {
        if (!release.TryGetProperty("assets", out JsonElement assets)
            || assets.ValueKind != JsonValueKind.Array)
        {
            return (string.Empty, string.Empty);
        }

        string arch = Arch;
        string variant = IsMerged ? "merged" : "split";
        string kind = IsInstalled ? "-setup.exe" : "-portable.zip";

        // 优先精确命名，其次退化为「含架构 + 以对应后缀结尾」。
        string exact = $"BetterScene-{version}-{arch}-{variant}{kind}";
        string fallbackUrl = string.Empty;
        string fallbackDigest = string.Empty;

        foreach (JsonElement asset in assets.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out JsonElement n)
                ? n.GetString() ?? string.Empty
                : string.Empty;

            string url = asset.TryGetProperty("browser_download_url", out JsonElement u)
                ? u.GetString() ?? string.Empty
                : string.Empty;

            string digest = asset.TryGetProperty("digest", out JsonElement d) && d.ValueKind == JsonValueKind.String
                ? d.GetString() ?? string.Empty
                : string.Empty;

            if (string.IsNullOrWhiteSpace(url)) continue;

            if (name.Equals(exact, StringComparison.OrdinalIgnoreCase)) return (url, digest);

            if (string.IsNullOrEmpty(fallbackUrl)
                && name.Contains(arch, StringComparison.OrdinalIgnoreCase)
                && name.EndsWith(kind, StringComparison.OrdinalIgnoreCase))
            {
                fallbackUrl = url;
                fallbackDigest = digest;
            }
        }

        return (fallbackUrl, fallbackDigest);
    }

    /// <summary>
    /// 用 GitHub 给的摘要文件校验下载内容。摘要为空或算法不认识时跳过（记日志）。
    /// </summary>
    private static async Task<bool> VerifyDigestAsync(string file, string digest, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(digest))
        {
            Log.Warn("update: release asset has no digest, integrity check skipped");
            return true;
        }

        string algorithm = "sha256";
        string expected = digest.Trim();

        int colon = expected.IndexOf(':');
        if (colon >= 0)
        {
            algorithm = expected[..colon].Trim().ToLowerInvariant();
            expected = expected[(colon + 1)..].Trim();
        }

        if (expected.Length == 0) return true;

        if (algorithm != "sha256")
        {
            Log.Warn($"update: unsupported digest algorithm '{algorithm}', integrity check skipped");
            return true;
        }

        string actual = await ComputeSha256Async(file, token).ConfigureAwait(false);

        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            Log.Error($"update: digest mismatch for {Path.GetFileName(file)} expected={expected} actual={actual}");
            return false;
        }

        Log.Info($"update: digest verified for {Path.GetFileName(file)}");
        return true;
    }

    private static async Task<string> ComputeSha256Async(string file, CancellationToken token)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        await using FileStream stream = File.OpenRead(file);
        byte[] hash = await sha.ComputeHashAsync(stream, token).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static IEnumerable<string> MirrorChain(string? accelerator)
    {
        string custom = accelerator?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(custom))
        {
            yield return custom.EndsWith('/') ? custom : custom + "/";
        }

        foreach (string mirror in Mirrors)
        {
            yield return mirror;
        }
    }

    private static string ApplyMirror(string mirror, string url)
        => string.IsNullOrEmpty(mirror) ? url : mirror + url;

    private static async Task<string?> GetStringWithMirrorsAsync(
        string url, string? accelerator, CancellationToken token)
    {
        foreach (string mirror in MirrorChain(accelerator))
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("BetterScene");
                http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

                return await http.GetStringAsync(ApplyMirror(mirror, url), token);
            }
            catch
            {
                // 换下一个镜像。
            }
        }

        return null;
    }

    private static async Task<string?> DownloadWithMirrorsAsync(
        string url,
        string target,
        string? accelerator,
        IProgress<double>? progress,
        CancellationToken token)
    {
        foreach (string mirror in MirrorChain(accelerator))
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("BetterScene");

                using HttpResponseMessage response = await http.GetAsync(
                    ApplyMirror(mirror, url), HttpCompletionOption.ResponseHeadersRead, token);

                response.EnsureSuccessStatusCode();

                long total = response.Content.Headers.ContentLength ?? -1;

                await using Stream source = await response.Content.ReadAsStreamAsync(token);
                await using FileStream dest = File.Create(target);

                byte[] buffer = new byte[81920];
                long read = 0;
                int n;

                while ((n = await source.ReadAsync(buffer, token)) > 0)
                {
                    await dest.WriteAsync(buffer.AsMemory(0, n), token);
                    read += n;

                    if (total > 0) progress?.Report((double)read / total);
                }

                // 下载不完整就当这个镜像失败，换下一个。
                if (total > 0 && read < total) continue;

                return target;
            }
            catch
            {
                // 换下一个镜像。
            }
        }

        return null;
    }

    public static string CurrentVersion()
    {
        var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        return version is null ? "0.0.0" : $"{version.Major}.{version.Minor}.{version.Build}";
    }

    /// <summary>比较两个版本号，返回 a 相对 b 的大小（-1 / 0 / 1）。</summary>
    public static int CompareVersions(string a, string b)
    {
        int[] pa = ParseParts(a);
        int[] pb = ParseParts(b);

        for (int i = 0; i < 3; i++)
        {
            int cmp = pa[i].CompareTo(pb[i]);
            if (cmp != 0) return cmp;
        }

        return 0;
    }

    private static int[] ParseParts(string v)
    {
        string[] parts = v.Split('.');
        int[] result = new int[3];

        for (int i = 0; i < 3; i++)
        {
            result[i] = i < parts.Length && int.TryParse(parts[i], out int n) ? n : 0;
        }

        return result;
    }
}
