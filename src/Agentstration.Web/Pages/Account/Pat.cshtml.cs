using System.ComponentModel.DataAnnotations;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace Agentstration.Web.Pages.Account;

[Authorize(Policy = AgentstrationPolicies.InteractiveUser)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PatModel(
    PersonalAccessTokenService personalAccessTokens,
    IdentityExperienceService identity,
    TimeProvider timeProvider,
    IStringLocalizer<AuthStrings> localizer) : PageModel
{
    [BindProperty]
    public CreateInput Input { get; set; } = new();

    public IReadOnlyList<PersonalAccessToken> Tokens { get; private set; } = [];
    public IReadOnlyList<ConsoleWorkspaceView> Workspaces { get; private set; } = [];
    public IReadOnlyList<ConsoleContextOptionView> AdministrativeScopes { get; private set; } = [];
    public IEnumerable<string> SupportedPermissions => AdministrativeScopes.Count == 0
        ? personalAccessTokens.WorkspacePermissions
        : personalAccessTokens.ScopePermissions;
    public string? CreatedToken { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken) => await LoadAsync(cancellationToken);

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        if (!ModelState.IsValid) return Page();

        try
        {
            ResourceScopeRef? scope = null;
            if (!string.IsNullOrEmpty(Input.ScopeRef))
            {
                if (!ResourceScopeRef.TryParse(Input.ScopeRef, out var selected))
                {
                    ModelState.AddModelError(string.Empty, localizer["TokenScopeInvalid"]);
                    return Page();
                }
                scope = selected;
            }
            var created = await personalAccessTokens.CreateAsync(
                new(
                    Input.Name,
                    Input.WorkspaceId,
                    Input.Permissions,
                    timeProvider.GetUtcNow().AddDays(Input.ExpiresInDays))
                { ScopeRef = scope },
                cancellationToken);
            CreatedToken = created.Token;
            Input = new();
            await LoadAsync(cancellationToken);
            return Page();
        }
        catch (ArgumentException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return Page();
        }
        catch (AuthorizationDeniedException exception)
        {
            ModelState.AddModelError(string.Empty, localizer["PermissionDenied", exception.Message].Value);
            return Page();
        }
        catch (InvalidOperationException exception)
        {
            ModelState.AddModelError(string.Empty, exception.Message);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostRevokeAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        await personalAccessTokens.RevokeCurrentAsync(tokenId, cancellationToken);
        return RedirectToPage("/Account/Pat");
    }

    public async Task<IActionResult> OnPostRotateAsync(Guid tokenId, CancellationToken cancellationToken)
    {
        try
        {
            var replacement = await personalAccessTokens.RotateCurrentAsync(tokenId, cancellationToken);
            CreatedToken = replacement.Token;
        }
        catch (Exception exception) when (exception is AuthorizationDeniedException or ArgumentException
            or KeyNotFoundException or InvalidOperationException)
        {
            ModelState.AddModelError(string.Empty, localizer["TokenRotationFailed"]);
        }
        await LoadAsync(cancellationToken);
        return Page();
    }

    public async Task<IActionResult> OnPostRevokeAllAsync(CancellationToken cancellationToken)
    {
        await personalAccessTokens.RevokeAllCurrentAsync(cancellationToken);
        return RedirectToPage("/Account/Pat");
    }

    public string Status(PersonalAccessToken token)
    {
        if (token.RevokedAt is not null) return "Revoked";
        return token.ExpiresAt <= timeProvider.GetUtcNow() ? "Expired" : "Active";
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        Tokens = await personalAccessTokens.ListCurrentAsync(cancellationToken);
        var context = await identity.GetContextAsync(cancellationToken);
        Workspaces = context.AvailableWorkspaces;
        AdministrativeScopes = context.AvailableContexts.Where(option => option.ScopeRef.Kind != ResourceScopeKind.Workspace).ToArray();
        if (Input.WorkspaceId == Guid.Empty) Input.WorkspaceId = Workspaces.FirstOrDefault()?.Id ?? Guid.Empty;
    }

    public sealed class CreateInput
    {
        [Required, StringLength(80, MinimumLength = 2)]
        public string Name { get; set; } = string.Empty;

        [Required]
        public Guid WorkspaceId { get; set; }
        public string? ScopeRef { get; set; }

        [Range(1, 365), Display(Name = "Expires in")]
        public int ExpiresInDays { get; set; } = 90;

        [MinLength(1, ErrorMessage = "Select at least one permission.")]
        public List<string> Permissions { get; set; } = [];
    }
}
