using Aiursoft.Manhours.Entities;
using Aiursoft.Manhours.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using System.Text.RegularExpressions;
using Aiursoft.Manhours.Models;
using Aiursoft.Manhours.Models.BadgeViewModels;
using Aiursoft.Manhours.Models.ErrorViewModels;

namespace Aiursoft.Manhours.Controllers;

public class BadgeController(
    ILogger<BadgeController> logger,
    RepoService repoService,
    UserManager<User> userManager)
    : Controller
{
    private const int MaxRepoLength = 500;
    private const int MaxSegmentLength = 200;
    private static readonly Regex RepoNameRegex = new("^[a-zA-Z0-9._/-]+$", RegexOptions.Compiled);
    private static readonly string[] ValidExtensions = ["git", "svg", "json", "html"];

    [Route("r/{**repo}")]
    public async Task<IActionResult> RenderRepo([FromRoute] string? repo, [FromQuery] int page = 1)
    {
        if (string.IsNullOrWhiteSpace(repo) || repo.Length > MaxRepoLength)
        {
            logger.LogInformation("Invalid repo (empty or too long): {Length}", repo?.Length ?? 0);
            return NotFound();
        }

        var lastDot = repo.LastIndexOf('.');
        if (lastDot < 0 || lastDot == repo.Length - 1)
        {
            logger.LogInformation("Invalid extension in repo: {Repo}", repo);
            return NotFound();
        }

        var extension = repo[(lastDot + 1)..];
        var lowerExtension = extension.ToLowerInvariant();
        if (!ValidExtensions.Contains(lowerExtension))
        {
            logger.LogInformation("Invalid extension: {Extension}", extension);
            return NotFound();
        }

        // Trim path splitters
        repo = repo.Replace('\\', '/').Trim('/');

        // Trim HTTPS
        if (repo.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            repo = repo["https://".Length..].Trim('/');
        }

        // Don't allow '..'
        if (repo.Contains("..", StringComparison.Ordinal))
        {
            logger.LogInformation("Invalid repo (contains ..): {Repo}", repo);
            return NotFound();
        }

        // At least one Path separator
        if (!repo.Contains('/', StringComparison.Ordinal))
        {
            logger.LogInformation("Invalid repo (no path separator): {Repo}", repo);
            return NotFound();
        }

        if (!RepoNameRegex.IsMatch(repo))
        {
            logger.LogWarning("Invalid repo characters: {Repo}", repo);
            return BadRequest("Invalid characters in repo name.");
        }

        var suffixLength = extension.Length + 1;
        if (repo.Length <= suffixLength)
        {
            logger.LogInformation("Invalid repo (missing path before extension): {Repo}", repo);
            return NotFound();
        }

        var repoWithoutExtension =
            repo[..(repo.Length - suffixLength)].ToLowerInvariant().Trim().TrimEnd('/');

        if (string.IsNullOrWhiteSpace(repoWithoutExtension) ||
            !repoWithoutExtension.Contains('/', StringComparison.Ordinal) ||
            repoWithoutExtension.Split('/').Any(segment => segment.Length > MaxSegmentLength))
        {
            logger.LogInformation("Invalid repo (incomplete or oversized path segment): {Repo}", repo);
            return NotFound();
        }

        logger.LogInformation("Requesting repo: {Repo}", repoWithoutExtension);
        var repoUrl = $"https://{repoWithoutExtension}.git";

        RepoStats stats;
        try
        {
            stats = await repoService.GetRepoStatsAsync(repoWithoutExtension, repoUrl);
        }
        catch (Exception ex) when (OriginFailure.IsOriginFailure(ex))
        {
            logger.LogWarning(ex, "Failed to get repo stats for {Repo}", repoWithoutExtension);
            if (lowerExtension == "svg" || lowerExtension == "git")
            {
                var errorBadge = new Badge
                {
                    Label = "man-hours",
                    Message = "error",
                    Color = "e05d44" // Red
                };
                return File(errorBadge.Draw(), "image/svg+xml");
            }

            if (lowerExtension == "json")
            {
                return BadRequest(new { error = "Failed to fetch repository statistics.", message = ex.Message });
            }

            return this.StackView(new ErrorViewModel
            {
                ErrorCode = 404,
                PageTitle = "Repository Not Found",
                RequestId = HttpContext.TraceIdentifier
            }, "~/Views/Error/Error.cshtml");
        }

        var hours = stats.TotalWorkTime.TotalHours;
        var badge = new Badge
        {
            Label = "man-hours",
            Message = $"{(int)hours}",
            //#e05d44 Red
            //#fe7d37 Orange
            //#dfb317 Yellow
            //#4c1 Green
            Color =
                hours < 10 ? "e05d44" :
                hours < 30 ? "fe7d37" :
                hours < 90 ? "dfb317" :
                "4c1",
            Link = $"{Request.Scheme}://{Request.Host}/r/{repoWithoutExtension}.html"
        };

        // Access-Control-Allow-Origin:
        Response.Headers.Append("Access-Control-Allow-Origin", "*");

        if (lowerExtension == "svg" || lowerExtension == "git")
        {
            return File(badge.Draw(), "image/svg+xml");
        }
        else if (lowerExtension == "json")
        {
            return Ok(badge);
        }
        else if (lowerExtension == "html")
        {
            var user = await userManager.GetUserAsync(User);

            // Sort all contributors
            var allContributors = stats.Contributors.OrderByDescending(c => c.WorkTime).ToList();
            var totalContributors = allContributors.Count;

            // Pagination
            const int pageSize = 50;
            var maxPage = Math.Max(1, (totalContributors + pageSize - 1) / pageSize);
            page = Math.Clamp(page, 1, maxPage);
            var pagedContributors = allContributors
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToList();

            return this.StackView(new RenderRepoViewModel(repoWithoutExtension)
            {
                Stats = new RepoStats
                {
                    TotalWorkTime = stats.TotalWorkTime,
                    Contributors = pagedContributors
                },
                CurrentUserEmail = user?.Email,
                CurrentPage = page,
                PageSize = pageSize,
                TotalContributors = totalContributors
            }, "Render");
        }
        else
        {
            return NotFound();
        }
    }
}
