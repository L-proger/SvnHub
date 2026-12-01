using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using SvnHub.App.Storage;

namespace SvnHub.Web.Pages.Repos.Issues;

public sealed class DetailModel(IPortalStore portal, IRepositoryIssueStore issues) : IssuePageModel(portal, issues)
{
    public IssueThread Thread { get; private set; } = null!;
    [BindProperty, StringLength(MaxBodyLength)] public string? Body { get; set; }

    public IActionResult OnGet([FromRoute] int number)
    {
        var thread = Issues.Find(Repository.Id, number);
        if (thread is null) return NotFound();
        Thread = thread;
        return Page();
    }

    public IActionResult OnGetAttachment([FromRoute] int number, long attachmentId)
    {
        var file = Issues.GetAttachment(Repository.Id, number, attachmentId);
        if (file is null) return NotFound();
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "private, no-store";
        return File(file.Content, "application/octet-stream", file.FileName);
    }

    public async Task<IActionResult> OnPostReplyAsync([FromRoute] int number, string command, List<IFormFile> files)
    {
        var result = OnGet(number);
        if (result is NotFoundResult) return result;
        var comment = Body?.Trim() ?? "";
        if (command == "comment" && comment.Length == 0 && files.Count == 0)
            ModelState.AddModelError(nameof(Body), "Write a comment or attach a file before submitting.");
        if (command is not ("comment" or "close" or "reopen")) return BadRequest();
        var attachments = await ReadAttachmentsAsync(files);
        if (!ModelState.IsValid) return Page();
        bool? close = command == "comment" ? null : command == "close";
        if (!Issues.Reply(Repository.Id, number, Actor, comment, close, attachments))
        {
            var refreshed = OnGet(number);
            Response.StatusCode = StatusCodes.Status409Conflict;
            ModelState.AddModelError("", "The issue status has already changed. Review it before submitting.");
            return refreshed;
        }
        return RedirectToPage(new { repoName = RepoName, number });
    }
}
