using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace VNotch.Services;

internal sealed record SourceUpdateProcessResult(int ExitCode, string StdOut, string StdErr);

internal interface ISourceUpdateProcessRunner
{
    Task<SourceUpdateProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken token);
}

internal sealed class SourceUpdateProcessRunner : ISourceUpdateProcessRunner
{
    public async Task<SourceUpdateProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken token)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = workingDirectory
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GCM_INTERACTIVE"] = "never";

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start {fileName}.");
        }

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(token);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(token);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Best effort cleanup after a timeout or cancellation.
            }

            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return new SourceUpdateProcessResult(process.ExitCode, stdout, stderr);
    }
}

internal sealed class SourceAutoUpdateService
{
    internal const string ForkUrl = "https://github.com/HoledkRTF/V-Notch.git";
    internal const string BranchName = "master";
    internal const string ForkDisplayName = "HoledkRTF/V-Notch";

    private const int MaxRetryAttempts = 3;
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(90);
    private static readonly JsonSerializerOptions PendingJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly string _repoRoot;
    private readonly string _exePath;
    private readonly string _dataDir;
    private readonly string _logPath;
    private readonly string _pendingPath;
    private readonly string _scriptPath;
    private readonly ISourceUpdateProcessRunner _runner;
    private readonly Func<string, string?> _resolveTool;
    private readonly Action<SourceUpdateLaunchRequest> _launcher;
    private readonly Func<DateTimeOffset> _utcNow;

    internal sealed class PendingSourceUpdate
    {
        public string TargetSha { get; set; } = string.Empty;
        public int Attempts { get; set; }
        public DateTimeOffset LastAttemptUtc { get; set; }

        public PendingSourceUpdate()
        {
        }

        public PendingSourceUpdate(string targetSha, int attempts, DateTimeOffset lastAttemptUtc)
        {
            TargetSha = targetSha;
            Attempts = attempts;
            LastAttemptUtc = lastAttemptUtc;
        }
    }

    internal sealed record SourceUpdateLaunchRequest(
        string PowerShellPath,
        string ScriptPath,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory);

    internal SourceAutoUpdateService(
        string repoRoot,
        string exePath,
        string dataDir,
        ISourceUpdateProcessRunner? runner = null,
        Func<string, string?>? resolveTool = null,
        Action<SourceUpdateLaunchRequest>? launcher = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        _repoRoot = Path.GetFullPath(repoRoot);
        _exePath = Path.GetFullPath(exePath);
        _dataDir = Path.GetFullPath(dataDir);
        _runner = runner ?? new SourceUpdateProcessRunner();
        _resolveTool = resolveTool ?? DefaultResolveTool;
        _launcher = launcher ?? LaunchProcess;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _logPath = Path.Combine(_dataDir, "source-update.log");
        _pendingPath = Path.Combine(_dataDir, "source-update-pending.json");
        _scriptPath = Path.Combine(_dataDir, "source-update-helper.ps1");
    }

    internal string RepoRoot => _repoRoot;

    internal static SourceAutoUpdateService? TryCreateDefault()
    {
        string? exePath = Environment.ProcessPath;
        string? repoRoot = FindRepoRoot(exePath);
        if (string.IsNullOrEmpty(exePath) || repoRoot is null)
        {
            return null;
        }

        return new SourceAutoUpdateService(repoRoot, exePath, AppPaths.RoamingAppDataRoot);
    }

    internal static string? FindRepoRoot(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        string fullExe;
        try
        {
            fullExe = Path.GetFullPath(exePath);
        }
        catch
        {
            return null;
        }

        string? directory = Path.GetDirectoryName(fullExe);
        for (int depth = 0; depth < 8 && !string.IsNullOrEmpty(directory); depth++)
        {
            string gitPath = Path.Combine(directory, ".git");
            if ((Directory.Exists(gitPath) || File.Exists(gitPath))
                && File.Exists(Path.Combine(directory, "V-Notch.csproj")))
            {
                string root = Path.GetFullPath(directory);
                string prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                return fullExe.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? root : null;
            }

            directory = Path.GetDirectoryName(directory);
        }

        return null;
    }

    internal static bool IsHexSha(string? value) =>
        value is { Length: 40 } && value.All(static c =>
            (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'));

    internal static bool ShouldRetryPending(
        PendingSourceUpdate? pending,
        string targetSha,
        DateTimeOffset nowUtc,
        out int nextAttempt)
    {
        nextAttempt = 1;
        if (pending is null
            || !string.Equals(pending.TargetSha, targetSha, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (pending.Attempts >= MaxRetryAttempts)
        {
            return false;
        }

        if (nowUtc - pending.LastAttemptUtc < RetryCooldown)
        {
            return false;
        }

        nextAttempt = Math.Max(1, pending.Attempts + 1);
        return true;
    }

    internal async Task<bool> TryStartUpdateAsync(
        bool autoCheckEnabled,
        bool localOnly,
        CancellationToken token = default)
    {
        if (!autoCheckEnabled || localOnly)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(_dataDir);
            string? git = _resolveTool("git");
            if (string.IsNullOrEmpty(git))
            {
                AppendLog("git was not found; source update skipped.");
                return false;
            }

            SourceUpdateProcessResult status = await RunGitAsync(
                git,
                ["status", "--porcelain", "--untracked-files=no"],
                GitTimeout,
                token).ConfigureAwait(false);
            if (status.ExitCode != 0)
            {
                AppendLog($"git status failed ({status.ExitCode}): {Summary(status.StdErr)}");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(status.StdOut))
            {
                AppendLog("Local repository has uncommitted changes; source update skipped.");
                return false;
            }

            string? localSha = await ReadGitShaAsync(git, ["rev-parse", "HEAD"], token).ConfigureAwait(false);
            if (localSha is null)
            {
                AppendLog("Could not read local HEAD; source update skipped.");
                return false;
            }

            SourceUpdateProcessResult fetch = await RunGitAsync(
                git,
                ["fetch", "--quiet", "--no-tags", ForkUrl, BranchName],
                FetchTimeout,
                token).ConfigureAwait(false);
            if (fetch.ExitCode != 0)
            {
                AppendLog($"git fetch failed ({fetch.ExitCode}): {Summary(fetch.StdErr)}");
                return false;
            }

            string? remoteSha = await ReadGitShaAsync(git, ["rev-parse", "FETCH_HEAD"], token).ConfigureAwait(false);
            if (remoteSha is null)
            {
                AppendLog("Could not read remote HEAD; source update skipped.");
                return false;
            }

            PendingSourceUpdate? pending = TryReadPending(_pendingPath);
            if (string.Equals(localSha, remoteSha, StringComparison.Ordinal))
            {
                if (pending is null
                    || !string.Equals(pending.TargetSha, remoteSha, StringComparison.OrdinalIgnoreCase))
                {
                    AppendLog($"Already up to date at {ShortSha(remoteSha)}.");
                    return false;
                }

                if (!ShouldRetryPending(pending, remoteSha, _utcNow(), out int retryAttempt))
                {
                    AppendLog($"Pending update to {ShortSha(remoteSha)} will not retry yet (attempts={pending.Attempts}).");
                    return false;
                }

                return await LaunchHelperAsync(git, remoteSha, retryAttempt, token).ConfigureAwait(false);
            }

            SourceUpdateProcessResult ancestor = await RunGitAsync(
                git,
                ["merge-base", "--is-ancestor", localSha, remoteSha],
                GitTimeout,
                token).ConfigureAwait(false);
            if (ancestor.ExitCode != 0)
            {
                AppendLog($"Local HEAD {ShortSha(localSha)} is not behind {ForkDisplayName} {ShortSha(remoteSha)}; source update skipped.");
                return false;
            }

            int attempts = pending is not null
                && string.Equals(pending.TargetSha, remoteSha, StringComparison.OrdinalIgnoreCase)
                && pending.Attempts > 0
                && pending.Attempts < MaxRetryAttempts
                ? pending.Attempts + 1
                : 1;
            AppendLog($"Update available: {ShortSha(localSha)} -> {ShortSha(remoteSha)} (attempt {attempts}).");
            return await LaunchHelperAsync(git, remoteSha, attempts, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"Source update check failed: {ex.Message}");
            return false;
        }
    }

    internal static PendingSourceUpdate? TryReadPending(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize<PendingSourceUpdate>(File.ReadAllText(path), PendingJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    internal static void WritePending(string path, PendingSourceUpdate pending)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(pending, PendingJsonOptions), new UTF8Encoding(false));
    }

    private async Task<bool> LaunchHelperAsync(
        string git,
        string targetSha,
        int attempts,
        CancellationToken token)
    {
        string? cargo = _resolveTool("cargo");
        string? dotnet = _resolveTool("dotnet");
        if (string.IsNullOrEmpty(cargo) || string.IsNullOrEmpty(dotnet))
        {
            AppendLog("cargo or dotnet was not found; source update skipped.");
            return false;
        }

        string powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (!File.Exists(powershell))
        {
            AppendLog("Windows PowerShell was not found; source update skipped.");
            return false;
        }

        AppendLog($"Tools: git={git}, cargo={cargo}, dotnet={dotnet}.");
        Directory.CreateDirectory(_dataDir);
        WritePending(_pendingPath, new PendingSourceUpdate(targetSha, attempts, _utcNow()));
        File.WriteAllText(_scriptPath, ScriptContent, new UTF8Encoding(false));

        var arguments = new List<string>
        {
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass",
            "-File",
            _scriptPath,
            "-RepoRoot",
            _repoRoot,
            "-GitUrl",
            ForkUrl,
            "-Branch",
            BranchName,
            "-ExePath",
            _exePath,
            "-WaitPid",
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
            "-LogPath",
            _logPath,
            "-PendingPath",
            _pendingPath,
            "-Git",
            git,
            "-Cargo",
            cargo,
            "-Dotnet",
            dotnet
        };

        _launcher(new SourceUpdateLaunchRequest(powershell, _scriptPath, arguments, _repoRoot));
        AppendLog($"Started update helper for {ShortSha(targetSha)} (attempt {attempts}).");
        return true;
    }

    private static void LaunchProcess(SourceUpdateLaunchRequest request)
    {
        var startInfo = new ProcessStartInfo(request.PowerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = request.WorkingDirectory
        };
        foreach (string argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (Process.Start(startInfo) is null)
        {
            throw new InvalidOperationException("Could not start the update helper.");
        }
    }

    private Task<SourceUpdateProcessResult> RunGitAsync(
        string git,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken token) =>
        _runner.RunAsync(git, arguments, _repoRoot, timeout, token);

    private async Task<string?> ReadGitShaAsync(
        string git,
        IReadOnlyList<string> arguments,
        CancellationToken token)
    {
        SourceUpdateProcessResult result = await RunGitAsync(git, arguments, GitTimeout, token).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            return null;
        }

        string sha = result.StdOut.Trim().ToLowerInvariant();
        return IsHexSha(sha) ? sha : null;
    }

    private void AppendLog(string message)
    {
        RuntimeLog.Info("SOURCE-UPDATE", message);
        try
        {
            Directory.CreateDirectory(_dataDir);
            string line = $"[{_utcNow().ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}] {message}{Environment.NewLine}";
            File.AppendAllText(_logPath, line);
        }
        catch
        {
            // Logging must never break the update check.
        }
    }

    private static string ShortSha(string sha) => sha.Length > 8 ? sha[..8] : sha;

    private static string Summary(string value)
    {
        string singleLine = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length > 200 ? singleLine[..200] : singleLine;
    }

    private static string? DefaultResolveTool(string name)
    {
        string fileName = name + ".exe";
        var candidates = new List<string>();
        if (name == "dotnet")
        {
            // Prefer the SDK root from DOTNET_ROOT; a machine-wide install can be
            // runtime-only and have no SDK to build with.
            string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
            if (!string.IsNullOrWhiteSpace(dotnetRoot))
            {
                candidates.Add(Path.Combine(dotnetRoot.Trim().Trim('"'), fileName));
            }
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrEmpty(pathEnv))
        {
            foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string trimmed = segment.Trim().Trim('"');
                if (trimmed.Length == 0)
                {
                    continue;
                }

                try
                {
                    candidates.Add(Path.Combine(trimmed, fileName));
                }
                catch
                {
                    // Ignore malformed PATH entries.
                }
            }
        }

        if (name == "dotnet")
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", fileName));
            return ChooseDotnetWithSdk(candidates);
        }

        if (name == "cargo")
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cargo", "bin", fileName));
        }
        else if (name == "git")
        {
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", fileName));
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "cmd", fileName));
        }

        foreach (string candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
                // Ignore malformed fallback paths.
            }
        }

        return null;
    }

    internal static string? ChooseDotnetWithSdk(IEnumerable<string> candidates, Func<string, bool>? directoryHasSdk = null)
    {
        directoryHasSdk ??= static dir =>
        {
            try
            {
                string sdkDir = Path.Combine(dir, "sdk");
                return Directory.Exists(sdkDir) && Directory.EnumerateDirectories(sdkDir).Any();
            }
            catch
            {
                return false;
            }
        };

        string? firstExisting = null;
        foreach (string candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            try
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }
            }
            catch
            {
                continue;
            }

            firstExisting ??= candidate;
            string? directory = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrEmpty(directory) && directoryHasSdk(directory))
            {
                return candidate;
            }
        }

        return firstExisting;
    }

    internal const string ScriptContent = """
param(
    [Parameter(Mandatory = $true)][string]$RepoRoot,
    [Parameter(Mandatory = $true)][string]$GitUrl,
    [Parameter(Mandatory = $true)][string]$Branch,
    [Parameter(Mandatory = $true)][string]$ExePath,
    [Parameter(Mandatory = $true)][int]$WaitPid,
    [Parameter(Mandatory = $true)][string]$LogPath,
    [Parameter(Mandatory = $true)][string]$PendingPath,
    [string]$Git = "",
    [string]$Cargo = "",
    [string]$Dotnet = ""
)

$ErrorActionPreference = "Stop"
$env:GIT_TERMINAL_PROMPT = "0"
$env:GCM_INTERACTIVE = "never"
$env:DOTNET_NOLOGO = "1"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"

function Write-UpdateLog([string]$Message) {
    $line = "[{0}] {1}" -f (Get-Date).ToString("yyyy-MM-dd HH:mm:ss"), $Message
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

function Write-UpdateLines($Lines) {
    foreach ($item in @($Lines)) {
        $text = [string]$item
        if ($text.Trim().Length -gt 0) { Write-UpdateLog $text }
    }
}

function Invoke-Native([scriptblock]$Command) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = & $Command 2>&1
        $code = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = $previous
    }
    return @{ Output = $output; ExitCode = $code }
}

function Resolve-Tool([string]$Name, [string]$Configured) {
    if ($Configured -and (Test-Path -LiteralPath $Configured)) { return $Configured }
    $command = Get-Command $Name -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) {
        if ($command.Source) { return $command.Source }
        if ($command.Path) { return $command.Path }
        return $command.Definition
    }
    return $null
}

try {
    Write-UpdateLog "Waiting for V-Notch (PID $WaitPid) to exit."
    $deadline = (Get-Date).AddSeconds(45)
    while ((Get-Process -Id $WaitPid -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) {
        Start-Sleep -Milliseconds 500
    }
    if (Get-Process -Id $WaitPid -ErrorAction SilentlyContinue) {
        Write-UpdateLog "Timed out waiting for the app to exit. Update aborted."
        exit 1
    }
    Start-Sleep -Milliseconds 800
    Set-Location -LiteralPath $RepoRoot

    $git = Resolve-Tool "git" $Git
    if (-not $git) { throw "git was not found." }

    $statusResult = Invoke-Native { & $git status --porcelain --untracked-files=no }
    $status = $statusResult.Output
    if ($statusResult.ExitCode -ne 0) { throw "git status failed ($($statusResult.ExitCode))." }
    if (((@($status) | Out-String).Trim()).Length -gt 0) {
        Write-UpdateLog "Local repository has uncommitted changes. Update skipped."
        exit 2
    }

    $fetchResult = Invoke-Native { & $git -c credential.interactive=never fetch --quiet --no-tags $GitUrl $Branch }
    if ($fetchResult.ExitCode -ne 0) {
        Write-UpdateLines $fetchResult.Output
        throw "git fetch failed ($($fetchResult.ExitCode))."
    }

    $headResult = Invoke-Native { & $git rev-parse HEAD }
    if ($headResult.ExitCode -ne 0) { throw "Could not read local HEAD." }
    $head = ((@($headResult.Output) | Out-String).Trim())
    $targetResult = Invoke-Native { & $git rev-parse FETCH_HEAD }
    if ($targetResult.ExitCode -ne 0) { throw "Could not read remote HEAD." }
    $target = ((@($targetResult.Output) | Out-String).Trim())

    if ($head -ne $target) {
        $ancestorResult = Invoke-Native { & $git merge-base --is-ancestor $head $target }
        if ($ancestorResult.ExitCode -ne 0) {
            Write-UpdateLog "Local HEAD $head is not behind $target. Update skipped."
            exit 3
        }
        $mergeResult = Invoke-Native { & $git merge --ff-only FETCH_HEAD }
        if ($mergeResult.ExitCode -ne 0) {
            Write-UpdateLines $mergeResult.Output
            throw "git merge failed ($($mergeResult.ExitCode))."
        }
        Write-UpdateLog "Fast-forwarded to $target."
    } else {
        Write-UpdateLog "Already at $target; retrying the build."
    }

    $cargo = Resolve-Tool "cargo" $Cargo
    if (-not $cargo) { throw "cargo was not found." }
    Write-UpdateLog "Building native library."
    Push-Location -LiteralPath (Join-Path $RepoRoot "rust")
    try {
        $cargoResult = Invoke-Native { & $cargo build --locked --release -p vnotch-ffi }
    } finally {
        Pop-Location
    }
    if ($cargoResult.ExitCode -ne 0) {
        Write-UpdateLines $cargoResult.Output
        throw "cargo build failed ($($cargoResult.ExitCode))."
    }

    $dotnet = Resolve-Tool "dotnet" $Dotnet
    if (-not $dotnet) { throw "dotnet was not found." }
    Write-UpdateLog "Building app."
    $project = Join-Path $RepoRoot "V-Notch.csproj"
    $dotnetResult = Invoke-Native { & $dotnet build $project -c Release --nologo }
    if ($dotnetResult.ExitCode -ne 0) {
        Write-UpdateLines $dotnetResult.Output
        throw "dotnet build failed ($($dotnetResult.ExitCode))."
    }

    if (-not (Test-Path -LiteralPath $ExePath)) {
        throw "Built executable is missing: $ExePath"
    }

    Write-UpdateLog "Update complete. Starting $ExePath."
    Start-Process -FilePath $ExePath -WorkingDirectory (Split-Path -Parent $ExePath)
    try { Remove-Item -LiteralPath $PendingPath -Force -ErrorAction SilentlyContinue } catch { }
    Write-UpdateLog "Started updated V-Notch."
    exit 0
} catch {
    Write-UpdateLog ("Update failed: " + $_.Exception.Message)
    try {
        if (Test-Path -LiteralPath $ExePath) {
            Start-Process -FilePath $ExePath -WorkingDirectory (Split-Path -Parent $ExePath)
            Write-UpdateLog "Restarted the previous build after the failure."
        }
    } catch {
        Write-UpdateLog ("Restart failed: " + $_.Exception.Message)
    }
    exit 1
}
""";
}
