using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using VNotch.Services;
using Xunit;

namespace VNotch.Tests;

public sealed class SourceAutoUpdateTests : IDisposable
{
    private static readonly string LocalSha = new('a', 40);
    private static readonly string RemoteSha = new('b', 40);
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "vnotch-source-update-tests-" + Guid.NewGuid().ToString("N"));

    public SourceAutoUpdateTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best effort cleanup for the temporary test directory.
        }
    }

    [Fact]
    public void FindRepoRoot_OnlyAcceptsExecutablesInsideACheckout()
    {
        string repoRoot = Path.Combine(_tempRoot, "repo");
        string exeDir = Path.Combine(repoRoot, "bin", "Release", "net10.0-windows10.0.19041.0", "win-x64");
        Directory.CreateDirectory(Path.Combine(repoRoot, ".git"));
        Directory.CreateDirectory(exeDir);
        File.WriteAllText(Path.Combine(repoRoot, "V-Notch.csproj"), "<Project />");
        string exePath = Path.Combine(exeDir, "V-Notch.exe");
        File.WriteAllText(exePath, string.Empty);
        string outsideExe = Path.Combine(_tempRoot, "outside", "V-Notch.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(outsideExe)!);
        File.WriteAllText(outsideExe, string.Empty);

        Assert.Equal(Path.GetFullPath(repoRoot), SourceAutoUpdateService.FindRepoRoot(exePath));
        Assert.Null(SourceAutoUpdateService.FindRepoRoot(outsideExe));
        Assert.Null(SourceAutoUpdateService.FindRepoRoot(null));
    }

    [Fact]
    public void ShouldRetryPending_HonorsAttemptLimitAndCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

        Assert.True(SourceAutoUpdateService.ShouldRetryPending(null, RemoteSha, now, out int firstAttempt));
        Assert.Equal(1, firstAttempt);

        Assert.True(SourceAutoUpdateService.ShouldRetryPending(
            new SourceAutoUpdateService.PendingSourceUpdate(RemoteSha, 1, now.AddMinutes(-20)),
            RemoteSha,
            now,
            out int secondAttempt));
        Assert.Equal(2, secondAttempt);

        Assert.False(SourceAutoUpdateService.ShouldRetryPending(
            new SourceAutoUpdateService.PendingSourceUpdate(RemoteSha, 1, now.AddMinutes(-1)),
            RemoteSha,
            now,
            out _));

        Assert.False(SourceAutoUpdateService.ShouldRetryPending(
            new SourceAutoUpdateService.PendingSourceUpdate(RemoteSha, 3, now.AddHours(-1)),
            RemoteSha,
            now,
            out _));
    }

    [Fact]
    public async Task TryStartUpdateAsync_SkipsWhenDisabledOrLocalOnly()
    {
        var runner = new FakeRunner((_, _) => throw new InvalidOperationException("Runner should not be called."));
        TestContext context = CreateContext(runner);

        Assert.False(await context.Service.TryStartUpdateAsync(autoCheckEnabled: false, localOnly: false));
        Assert.False(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: true));
        Assert.Empty(runner.Calls);
        Assert.Null(context.Launch);
    }

    [Fact]
    public async Task TryStartUpdateAsync_SkipsWhenWorkingTreeIsDirty()
    {
        var runner = new FakeRunner((_, args) =>
            IsCommand(args, "status")
                ? new SourceUpdateProcessResult(0, " M Windows/MainWindow.xaml.cs\n", string.Empty)
                : throw new InvalidOperationException("Unexpected command."));
        TestContext context = CreateContext(runner);

        Assert.False(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: false));
        Assert.Null(context.Launch);
        Assert.Single(runner.Calls);
    }

    [Fact]
    public async Task TryStartUpdateAsync_SkipsWhenLocalHeadIsAheadOrDiverged()
    {
        var runner = new FakeRunner((_, args) =>
        {
            if (IsCommand(args, "status")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "HEAD") return new SourceUpdateProcessResult(0, LocalSha + "\n", string.Empty);
            if (IsCommand(args, "fetch")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "FETCH_HEAD") return new SourceUpdateProcessResult(0, RemoteSha + "\n", string.Empty);
            if (IsCommand(args, "merge-base")) return new SourceUpdateProcessResult(1, string.Empty, string.Empty);
            throw new InvalidOperationException("Unexpected command: " + string.Join(' ', args));
        });
        TestContext context = CreateContext(runner);

        Assert.False(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: false));
        Assert.Null(context.Launch);
        Assert.Contains(runner.Calls, call => call.Contains("merge-base", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TryStartUpdateAsync_SkipsWhenAlreadyUpToDate()
    {
        var runner = new FakeRunner((_, args) =>
        {
            if (IsCommand(args, "status")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "HEAD") return new SourceUpdateProcessResult(0, LocalSha + "\n", string.Empty);
            if (IsCommand(args, "fetch")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "FETCH_HEAD") return new SourceUpdateProcessResult(0, LocalSha + "\n", string.Empty);
            throw new InvalidOperationException("Unexpected command: " + string.Join(' ', args));
        });
        TestContext context = CreateContext(runner);

        Assert.False(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: false));
        Assert.Null(context.Launch);
    }

    [Fact]
    public async Task TryStartUpdateAsync_LaunchesHelperWhenRemoteIsAhead()
    {
        var runner = new FakeRunner((_, args) =>
        {
            if (IsCommand(args, "status")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "HEAD") return new SourceUpdateProcessResult(0, LocalSha + "\n", string.Empty);
            if (IsCommand(args, "fetch")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "FETCH_HEAD") return new SourceUpdateProcessResult(0, RemoteSha + "\n", string.Empty);
            if (IsCommand(args, "merge-base")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            throw new InvalidOperationException("Unexpected command: " + string.Join(' ', args));
        });
        TestContext context = CreateContext(runner);

        Assert.True(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: false));
        Assert.NotNull(context.Launch);
        Assert.Contains("-RepoRoot", context.Launch!.Arguments);
        Assert.Contains(SourceAutoUpdateService.ForkUrl, context.Launch.Arguments);
        Assert.Contains("-WaitPid", context.Launch.Arguments);
        Assert.True(File.Exists(context.Launch.ScriptPath));
        Assert.Contains("git merge --ff-only FETCH_HEAD", File.ReadAllText(context.Launch.ScriptPath), StringComparison.Ordinal);
        var pending = SourceAutoUpdateService.TryReadPending(Path.Combine(context.DataDir, "source-update-pending.json"));
        Assert.NotNull(pending);
        Assert.Equal(RemoteSha, pending!.TargetSha);
        Assert.Equal(1, pending.Attempts);
    }

    [Fact]
    public async Task TryStartUpdateAsync_RetriesFailedBuildAfterCooldown()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var runner = new FakeRunner((_, args) =>
        {
            if (IsCommand(args, "status")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "HEAD") return new SourceUpdateProcessResult(0, RemoteSha + "\n", string.Empty);
            if (IsCommand(args, "fetch")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "FETCH_HEAD") return new SourceUpdateProcessResult(0, RemoteSha + "\n", string.Empty);
            throw new InvalidOperationException("Unexpected command: " + string.Join(' ', args));
        });
        TestContext context = CreateContext(runner, now);
        string pendingPath = Path.Combine(context.DataDir, "source-update-pending.json");
        SourceAutoUpdateService.WritePending(
            pendingPath,
            new SourceAutoUpdateService.PendingSourceUpdate(RemoteSha, 1, now.AddMinutes(-20)));

        Assert.True(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: false));
        Assert.NotNull(context.Launch);
        var pending = SourceAutoUpdateService.TryReadPending(pendingPath);
        Assert.NotNull(pending);
        Assert.Equal(2, pending!.Attempts);
    }

    [Fact]
    public async Task TryStartUpdateAsync_DoesNotRetryRecentFailedBuild()
    {
        var now = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var runner = new FakeRunner((_, args) =>
        {
            if (IsCommand(args, "status")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "HEAD") return new SourceUpdateProcessResult(0, RemoteSha + "\n", string.Empty);
            if (IsCommand(args, "fetch")) return new SourceUpdateProcessResult(0, string.Empty, string.Empty);
            if (IsCommand(args, "rev-parse") && args[1] == "FETCH_HEAD") return new SourceUpdateProcessResult(0, RemoteSha + "\n", string.Empty);
            throw new InvalidOperationException("Unexpected command: " + string.Join(' ', args));
        });
        TestContext context = CreateContext(runner, now);
        string pendingPath = Path.Combine(context.DataDir, "source-update-pending.json");
        SourceAutoUpdateService.WritePending(
            pendingPath,
            new SourceAutoUpdateService.PendingSourceUpdate(RemoteSha, 1, now.AddMinutes(-1)));

        Assert.False(await context.Service.TryStartUpdateAsync(autoCheckEnabled: true, localOnly: false));
        Assert.Null(context.Launch);
    }

    [Fact]
    public void ChooseDotnetWithSdk_SkipsRuntimeOnlyInstall()
    {
        string runtimeDir = Path.Combine(_tempRoot, "dotnet-runtime");
        string sdkDir = Path.Combine(_tempRoot, "dotnet-sdk");
        Directory.CreateDirectory(runtimeDir);
        Directory.CreateDirectory(Path.Combine(sdkDir, "sdk", "10.0.405"));
        string runtimeDotnet = Path.Combine(runtimeDir, "dotnet.exe");
        string sdkDotnet = Path.Combine(sdkDir, "dotnet.exe");
        File.WriteAllText(runtimeDotnet, string.Empty);
        File.WriteAllText(sdkDotnet, string.Empty);

        Assert.Equal(sdkDotnet, SourceAutoUpdateService.ChooseDotnetWithSdk(new[] { runtimeDotnet, sdkDotnet }));
        Assert.Equal(runtimeDotnet, SourceAutoUpdateService.ChooseDotnetWithSdk(new[] { runtimeDotnet }));
        Assert.Null(SourceAutoUpdateService.ChooseDotnetWithSdk(Array.Empty<string>()));
    }

    [Fact]
    public void PendingMarker_RoundTripsAndRejectsInvalidJson()
    {
        string path = Path.Combine(_tempRoot, "pending.json");
        var expected = new SourceAutoUpdateService.PendingSourceUpdate(RemoteSha, 2, DateTimeOffset.UtcNow);
        SourceAutoUpdateService.WritePending(path, expected);

        var actual = SourceAutoUpdateService.TryReadPending(path);
        Assert.NotNull(actual);
        Assert.Equal(expected.TargetSha, actual!.TargetSha);
        Assert.Equal(expected.Attempts, actual.Attempts);

        File.WriteAllText(path, "{not json");
        Assert.Null(SourceAutoUpdateService.TryReadPending(path));
    }

    private TestContext CreateContext(ISourceUpdateProcessRunner runner, DateTimeOffset? now = null)
    {
        string repoRoot = Path.Combine(_tempRoot, "repo-" + Guid.NewGuid().ToString("N"));
        string exePath = Path.Combine(repoRoot, "bin", "Release", "net10.0-windows10.0.19041.0", "win-x64", "V-Notch.exe");
        string dataDir = Path.Combine(_tempRoot, "data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoRoot);
        Directory.CreateDirectory(dataDir);
        var context = new TestContext { DataDir = dataDir };
        context.Service = new SourceAutoUpdateService(
            repoRoot,
            exePath,
            dataDir,
            runner,
            name => name switch
            {
                "git" => "C:\\tools\\git.exe",
                "cargo" => "C:\\tools\\cargo.exe",
                "dotnet" => "C:\\tools\\dotnet.exe",
                _ => null
            },
            request => context.Launch = request,
            now is null ? null : () => now.Value);
        return context;
    }

    private static bool IsCommand(IReadOnlyList<string> args, string command) =>
        args.Count > 0 && string.Equals(args[0], command, StringComparison.Ordinal);

    private sealed class TestContext
    {
        public string DataDir { get; init; } = string.Empty;
        public SourceAutoUpdateService Service { get; set; } = null!;
        public SourceAutoUpdateService.SourceUpdateLaunchRequest? Launch { get; set; }
    }

    private sealed class FakeRunner : ISourceUpdateProcessRunner
    {
        private readonly Func<string, IReadOnlyList<string>, SourceUpdateProcessResult> _handler;

        public FakeRunner(Func<string, IReadOnlyList<string>, SourceUpdateProcessResult> handler)
        {
            _handler = handler;
        }

        public List<string> Calls { get; } = new();

        public Task<SourceUpdateProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            TimeSpan timeout,
            CancellationToken token)
        {
            Calls.Add(fileName + " " + string.Join(' ', arguments));
            return Task.FromResult(_handler(fileName, arguments));
        }
    }
}
