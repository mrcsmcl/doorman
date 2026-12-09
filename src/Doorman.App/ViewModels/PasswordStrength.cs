namespace Doorman.App.ViewModels;

/// <summary>Rough strength of a master password, 0 (empty) to 4 (strong). Only a hint: the minimum length is enforced separately.</summary>
internal static class PasswordStrength
{
    public static int Level(string password)
    {
        if (password.Length == 0)
        {
            return 0;
        }

        var points = 0;
        if (password.Length >= 8)
        {
            points++;
        }

        if (password.Length >= 12)
        {
            points++;
        }

        if (password.Any(char.IsLower) && password.Any(char.IsUpper))
        {
            points++;
        }

        if (password.Any(char.IsDigit))
        {
            points++;
        }

        if (password.Any(c => !char.IsLetterOrDigit(c)))
        {
            points++;
        }

        return points switch
        {
            <= 1 => 1,
            2 => 2,
            3 => 3,
            _ => 4,
        };
    }
}
