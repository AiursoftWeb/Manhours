using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Aiursoft.GitRunner.Exceptions;
using Aiursoft.GitRunner.Models;
using Aiursoft.Manhours.Models;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.Manhours.Services;

public class WorkTimeService : ITransientDependency
{
    private const long SessionGapSeconds = 30 * 60;

    public static RepoStats CalculateWorkTime(IEnumerable<Commit> commits)
    {
        var accumulator = new WorkTimeAccumulator();
        foreach (var commit in commits)
        {
            var unixSeconds = (long)(commit.Time.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
            accumulator.Add(commit.Author, commit.Email, unixSeconds);
        }

        return accumulator.BuildStats();
    }

    public static RepoStats CalculateWorkTimeInRange(IEnumerable<Commit> commits, DateTime startDate, DateTime endDate)
    {
        var accumulator = new WorkTimeAccumulator();
        foreach (var commit in commits)
        {
            if (commit.Time >= startDate && commit.Time <= endDate)
            {
                var unixSeconds = (long)(commit.Time.ToUniversalTime() - DateTime.UnixEpoch).TotalSeconds;
                accumulator.Add(commit.Author, commit.Email, unixSeconds);
            }
        }

        return accumulator.BuildStats();
    }

    public static async Task<RepoStats> CalculateWorkTimeFromGitRepoAsync(
        string repoPath,
        CancellationToken cancellationToken = default)
    {
        var (totalStats, _) = await StreamGitLogStatsAsync(
            repoPath,
            range: null,
            includeTotalWhenRanged: true,
            cancellationToken);
        return totalStats;
    }

    public static async Task<(RepoStats RangeStats, RepoStats? TotalStats)> CalculateWorkTimeInRangeFromGitRepoAsync(
        string repoPath,
        DateTime startDate,
        DateTime endDate,
        bool includeTotalStats,
        CancellationToken cancellationToken = default)
    {
        var (totalStats, rangeStats) = await StreamGitLogStatsAsync(
            repoPath,
            range: (startDate, endDate),
            includeTotalWhenRanged: includeTotalStats,
            cancellationToken);
        return (rangeStats!, includeTotalStats ? totalStats : null);
    }

    public static async Task<(RepoStats TotalStats, RepoStats? RangeStats)> StreamFromReaderAsync(
        TextReader reader,
        (DateTime Start, DateTime End)? range = null,
        bool includeTotalWhenRanged = true,
        CancellationToken cancellationToken = default)
    {
        var totalAccumulator = range == null || includeTotalWhenRanged ? new WorkTimeAccumulator() : null;
        var rangeAccumulator = range != null ? new WorkTimeAccumulator() : null;

        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            ParseAndAccumulateLine(line, range, totalAccumulator, rangeAccumulator);
        }

        var builtTotal = totalAccumulator?.BuildStats() ?? new RepoStats();
        var builtRange = rangeAccumulator?.BuildStats();
        return (builtTotal, builtRange);
    }

    private static async Task<(RepoStats TotalStats, RepoStats? RangeStats)> StreamGitLogStatsAsync(
        string repoPath,
        (DateTime Start, DateTime End)? range,
        bool includeTotalWhenRanged,
        CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(repoPath);
        const string gitArguments = "--no-pager log --format=%an%x00%ae%x00%at";

        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = fullPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["AIURSOFT_GITRUNNER_SAFE_DIRECTORY"] = fullPath;
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.ArgumentList.Add("--config-env=safe.directory=AIURSOFT_GITRUNNER_SAFE_DIRECTORY");
        psi.ArgumentList.Add("--no-pager");
        psi.ArgumentList.Add("log");
        psi.ArgumentList.Add("--format=%an%x00%ae%x00%at");

        using var process = Process.Start(psi)
            ?? throw new GitCommandException(
                "Start Git failed! Process could not be started.",
                gitArguments,
                string.Empty,
                "Start git failed.",
                fullPath);

        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var streamed = await StreamFromReaderAsync(
            process.StandardOutput,
            range,
            includeTotalWhenRanged,
            cancellationToken);

        await process.WaitForExitAsync(cancellationToken);
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            if (error.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase))
            {
                return (new RepoStats(), range != null ? new RepoStats() : null);
            }

            throw new GitCommandException(
                $"Git command resulted an error: git {gitArguments} on {fullPath} got error: {error}",
                gitArguments,
                string.Empty,
                error,
                fullPath);
        }

        return streamed;
    }

    private static void ParseAndAccumulateLine(
        ReadOnlySpan<char> line,
        (DateTime Start, DateTime End)? range,
        WorkTimeAccumulator? totalAccumulator,
        WorkTimeAccumulator? rangeAccumulator)
    {
        var firstNull = line.IndexOf('\0');
        if (firstNull < 0)
        {
            return;
        }

        var lastNull = line.LastIndexOf('\0');
        if (lastNull <= firstNull)
        {
            return;
        }

        if (!long.TryParse(line[(lastNull + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
        {
            return;
        }

        var authorSpan = line[..firstNull];
        var emailSpan = line.Slice(firstNull + 1, lastNull - firstNull - 1);

        totalAccumulator?.Add(authorSpan, emailSpan, unixSeconds);

        if (range is { } r && rangeAccumulator != null)
        {
            var commitTime = DateTime.UnixEpoch.AddSeconds(unixSeconds);
            if (commitTime >= r.Start && commitTime <= r.End)
            {
                rangeAccumulator.Add(authorSpan, emailSpan, unixSeconds);
            }
        }
    }

    private sealed class WorkTimeAccumulator
    {
        private readonly Dictionary<string, AuthorBucket> _buckets = new(StringComparer.OrdinalIgnoreCase);

        public void Add(ReadOnlySpan<char> author, ReadOnlySpan<char> email, long unixSeconds)
        {
            var trimmedEmail = email.Trim();
            var lookup = _buckets.GetAlternateLookup<ReadOnlySpan<char>>();
            if (!lookup.TryGetValue(trimmedEmail, out var bucket))
            {
                var normalizedEmail = trimmedEmail.ToString().ToLowerInvariant();
                if (!_buckets.TryGetValue(normalizedEmail, out bucket))
                {
                    bucket = new AuthorBucket(author.ToString(), normalizedEmail);
                    _buckets[normalizedEmail] = bucket;
                }
            }

            bucket.Timestamps.Add(unixSeconds);
        }

        public RepoStats BuildStats()
        {
            var stats = new RepoStats();
            if (_buckets.Count == 0)
            {
                return stats;
            }

            var contributors = new List<ContributorStat>(_buckets.Count);
            foreach (var bucket in _buckets.Values)
            {
                var stat = bucket.BuildStat();
                stats.TotalWorkTime += stat.WorkTime;
                contributors.Add(stat);
            }

            contributors.Sort((a, b) => b.WorkTime.CompareTo(a.WorkTime));
            stats.Contributors = contributors;
            return stats;
        }
    }

    private sealed class AuthorBucket(string firstAuthorName, string normalizedEmail)
    {
        public List<long> Timestamps { get; } = [];

        public ContributorStat BuildStat()
        {
            var span = CollectionsMarshal.AsSpan(Timestamps);
            span.Sort();

            var prevSeconds = span[0];
            var totalSeconds = SessionGapSeconds;
            var prevDayTicks = DateTime.UnixEpoch.AddSeconds(prevSeconds).Date.Ticks;
            var contributionDays = 1;

            for (var i = 1; i < span.Length; i++)
            {
                var currentSeconds = span[i];
                var diffSeconds = currentSeconds - prevSeconds;
                totalSeconds += diffSeconds <= SessionGapSeconds ? diffSeconds : SessionGapSeconds;
                prevSeconds = currentSeconds;

                var dayTicks = DateTime.UnixEpoch.AddSeconds(currentSeconds).Date.Ticks;
                if (dayTicks != prevDayTicks)
                {
                    contributionDays++;
                    prevDayTicks = dayTicks;
                }
            }

            return new ContributorStat
            {
                Name = firstAuthorName,
                Email = normalizedEmail,
                WorkTime = TimeSpan.FromSeconds(totalSeconds),
                CommitCount = span.Length,
                ContributionDays = contributionDays
            };
        }
    }
}
