using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.ComponentModel.DataAnnotations;
using System.Threading.Tasks;
using TaraQuiz.Data;

namespace TaraQuiz.Pages.Account;

public class RegisterModel : PageModel
{
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly SignInManager<ApplicationUser> _signInManager;

    public RegisterModel(UserManager<ApplicationUser> userManager, SignInManager<ApplicationUser> signInManager)
    {
        _userManager = userManager;
        _signInManager = signInManager;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public string? StatusMessage { get; set; }

    public class InputModel
    {
        [Required] [EmailAddress] public string? Email { get; set; }
        [Required] [StringLength(100, ErrorMessage = "The {0} must be at least {2} and at most {1} characters.", MinimumLength = 6)] public string? Password { get; set; }
        public string? FullName { get; set; }
    }

    public async Task OnPostAsync()
    {
        if (!ModelState.IsValid) return;

        var user = new ApplicationUser
        {
            UserName = Input.Email,
            Email = Input.Email,
            FullName = Input.FullName
        };

        var result = await _userManager.CreateAsync(user, Input.Password ?? "");
        if (result.Succeeded)
        {
            await _signInManager.SignInAsync(user, isPersistent: false);
            StatusMessage = "Account created successfully! Welcome to TaraQuiz.";
        }
        else
        {
            foreach (var error in result.Errors)
                ModelState.AddModelError(string.Empty, error.Description);
            StatusMessage = "Registration failed. Please try again.";
        }
    }
}