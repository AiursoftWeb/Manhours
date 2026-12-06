using System.Diagnostics;
using System.Globalization;
using Aiursoft.GitRunner;
using Aiursoft.Manhours.Models;
using Aiursoft.Manhours.Services;

namespace Aiursoft.Manhours.Tests.IntegrationTests;

[TestClass]
public class StreamingWorkTimeTests : TestBase
{
    [TestMethod]
    public async Task CalculateWorkTimeFromGitRepoAsync_MatchesInMemoryCalculationAndSupportsRangeSinglePass()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "manhours-stream-test-" + Guid.NewGuid().ToString("N"));
        var workingRepo = Path.Combine(tempRoot, "work");
        var bareRepo = Path.Combine(tempRoot, "bare.git");
        Directory.CreateDirectory(workingRepo);

        try
        {
            await RunGitAsync(workingRepo, "init");
            await CommitAtAsync(workingRepo, "Alice First", "Alice@Example.com", 1_700_000_000L, "c1");
            await CommitAtAsync(workingRepo, "Alice Later", "alice@example.com ", 1_700_000_600L, "c2"); // +10m
            await CommitAtAsync(workingRepo, "Alice NextDay", "ALICE@EXAMPLE.COM", 1_700_100_000L, "c3"); // >30m, next day
            await CommitAtAsync(workingRepo, "Bob", "bob@example.com", 1_700_050_000L, "c4");

            await RunGitAsync(tempRoot, "clone", "--bare", workingRepo, bareRepo);

            var workspace = GetService<WorkspaceManager>();
            var legacyCommits = await workspace.GetCommits(bareRepo);
            var expectedTotal = WorkTimeService.CalculateWorkTime(legacyCommits);

            var rangeStart = DateTime.UnixEpoch.AddSeconds(1_700_000_500L);
            var rangeEnd = DateTime.UnixEpoch.AddSeconds(1_700_100_000L);
            var expectedRange = WorkTimeService.CalculateWorkTimeInRange(legacyCommits, rangeStart, rangeEnd);

            var streamedTotal = await WorkTimeService.CalculateWorkTimeFromGitRepoAsync(bareRepo);
            AssertStatsEqual(expectedTotal, streamedTotal);

            var (streamedRange, singlePassTotal) = await WorkTimeService.CalculateWorkTimeInRangeFromGitRepoAsync(
                bareRepo,
                rangeStart,
                rangeEnd,
                includeTotalStats: true);
            AssertStatsEqual(expectedRange, streamedRange);
            Assert.IsNotNull(singlePassTotal);
            AssertStatsEqual(expectedTotal, singlePassTotal);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task CalculateWorkTimeFromGitRepoAsync_EmptyBareRepo_ReturnsEmptyStatsWithoutThrowing()
    {
        var bareRepo = Path.Combine(Path.GetTempPath(), "manhours-empty-bare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(bareRepo);

        try
        {
            await RunGitAsync(bareRepo, "init", "--bare");

            var stats = await WorkTimeService.CalculateWorkTimeFromGitRepoAsync(bareRepo);
            Assert.AreEqual(TimeSpan.Zero, stats.TotalWorkTime);
            Assert.IsEmpty(stats.Contributors);
        }
        finally
        {
            if (Directory.Exists(bareRepo))
            {
                Directory.Delete(bareRepo, recursive: true);
            }
        }
    }

    [TestMethod]
    public async Task StreamFromReaderAsync_StreamsQuarterMillionCommitsInMinimalMemory()
    {
        const int commitCount = 250_000;
        using var reader = new SyntheticGitLogReader(commitCount, contributorCount: 50);

        var (stats, _) = await WorkTimeService.StreamFromReaderAsync(reader);
        Assert.HasCount(50, stats.Contributors);
        Assert.AreEqual(commitCount, stats.Contributors.Sum(c => c.CommitCount));

        var expectedPerAuthor = TimeSpan.FromMinutes(30 + 4_999 * 15);
        foreach (var contributor in stats.Contributors)
        {
            Assert.AreEqual(5_000, contributor.CommitCount);
            Assert.AreEqual(expectedPerAuthor, contributor.WorkTime);
            Assert.IsGreaterThan(50, contributor.ContributionDays);
        }
    }

    private sealed class SyntheticGitLogReader(int totalCommits, int contributorCount) : TextReader
    {
        private const long BaseUnix = 1_700_000_000L;
        private int _remaining = totalCommits;

        public override string? ReadLine()
        {
            if (_remaining <= 0)
            {
                return null;
            }

            _remaining--;
            var authorIndex = _remaining % contributorCount;
            var seq = _remaining / contributorCount;
            var ts = BaseUnix + seq * 900L; // 15m apart
            return string.Create(
                CultureInfo.InvariantCulture,
                $"Kernel Dev {authorIndex}\0dev{authorIndex}@kernel.org\0{ts}");
        }

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            new(ReadLine());
    }

    private static void AssertStatsEqual(RepoStats expected, RepoStats actual)
    {
        Assert.AreEqual(expected.TotalWorkTime, actual.TotalWorkTime);
        Assert.HasCount(expected.Contributors.Count, actual.Contributors);
        for (var i = 0; i < expected.Contributors.Count; i++)
        {
            Assert.AreEqual(expected.Contributors[i].Name, actual.Contributors[i].Name);
            Assert.AreEqual(expected.Contributors[i].Email, actual.Contributors[i].Email);
            Assert.AreEqual(expected.Contributors[i].WorkTime, actual.Contributors[i].WorkTime);
            Assert.AreEqual(expected.Contributors[i].CommitCount, actual.Contributors[i].CommitCount);
            Assert.AreEqual(expected.Contributors[i].ContributionDays, actual.Contributors[i].ContributionDays);
        }
    }

    private static async Task CommitAtAsync(string repoPath, string name, string email, long unixSeconds, string fileName)
    {
        await File.WriteAllTextAsync(Path.Combine(repoPath, fileName), fileName);
        await RunGitAsync(repoPath, "add", fileName);

        var dateStr = string.Create(CultureInfo.InvariantCulture, $"@{unixSeconds} +0000");
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.Environment["GIT_AUTHOR_NAME"] = name;
        psi.Environment["GIT_AUTHOR_EMAIL"] = email;
        psi.Environment["GIT_AUTHOR_DATE"] = dateStr;
        psi.Environment["GIT_COMMITTER_NAME"] = name;
        psi.Environment["GIT_COMMITTER_EMAIL"] = email;
        psi.Environment["GIT_COMMITTER_DATE"] = dateStr;
        psi.ArgumentList.Add("commit");
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add($"Add {fileName}");

        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        Assert.AreEqual(0, proc.ExitCode);
    }

    private static async Task RunGitAsync(string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi)!;
        await proc.WaitForExitAsync();
        Assert.AreEqual(0, proc.ExitCode);
    }
}
