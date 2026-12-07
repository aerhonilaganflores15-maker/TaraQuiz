using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using TaraQuiz.Data;

namespace TaraQuiz.Services;

public sealed class GuestClaimsFactory : UserClaimsPrincipalFactory<ApplicationUser, IdentityRole>
{
    public GuestClaimsFactory(
        UserManager<ApplicationUser> userManager,
        RoleManager<IdentityRole> roleManager,
        IOptions<IdentityOptions> optionsAccessor)
        : base(userManager, roleManager, optionsAccessor)
    {
    }

    protected override async Task<ClaimsIdentity> GenerateClaimsAsync(ApplicationUser user)
    {
        var id = await base.GenerateClaimsAsync(user);
        if (user.IsGuestAccount)
            id.AddClaim(new Claim("tq_guest", "1"));
        return id;
    }
}