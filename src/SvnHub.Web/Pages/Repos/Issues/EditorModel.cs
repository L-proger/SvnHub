using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using SvnHub.App.Storage;
using SvnHub.App.Support;

namespace SvnHub.Web.Pages.Repos.Issues;

public sealed class EditorModel(IPortalStore portal, IRepositoryIssueStore issues) : IssuePageModel(portal, issues)
{
    protected override bool RequiresWriteAccess => true;

    [BindProperty, Required, StringLength(200)] public string? Title { get; set; }
    [BindProperty, StringLength(MaxBodyLength)] public string? Body { get; set; }
    [BindProperty] public string? Labels { get; set; }
    [BindProperty] public Guid? Assignee { get; set; }
    [BindProperty] public int Version { get; set; }

    public IActionResult OnGet([FromRoute] int? number)
    {
        if (number is null) return Page();
        var thread = Issues.Find(Repository.Id, number.Value);
        if (thread is null) return NotFound();
        Title = thread.Issue.Title;
        Body = thread.Body;
        Labels = string.Join(", ", thread.Issue.Labels);
        Assignee = thread.Issue.Assignee;
        Version = thread.EditVersion;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync([FromRoute] int? number, List<IFormFile> files)
    {
        if (!RepositoryLabels.TryParse(Labels, out var labels, out var error))
            ModelState.AddModelError(nameof(Labels), error!);
        if (Assignee.HasValue && !Assignees.Any(u => u.Value == Assignee.Value.ToString()))
            ModelState.AddModelError(nameof(Assignee), "Select a user with access to this repository.");
        if (number.HasValue && files.Count > 0) return BadRequest();
        var attachments = await ReadAttachmentsAsync(files);
        if (!ModelState.IsValid) return Page();
        var draft = new IssueDraft(Title!.Trim(), Body?.Trim() ?? "", labels, Assignee);
        if (number is null)
            number = Issues.Create(Repository.Id, Actor, draft, attachments);
        else if (!Issues.Edit(Repository.Id, number.Value, Version, draft))
        {
            if (Issues.Find(Repository.Id, number.Value) is null) return NotFound();
            Response.StatusCode = StatusCodes.Status409Conflict;
            ModelState.AddModelError("", "Another edit was saved. Reload the issue and merge your changes.");
            return Page();
        }
        return RedirectToPage("Detail", new { repoName = RepoName, number });
    }
}
