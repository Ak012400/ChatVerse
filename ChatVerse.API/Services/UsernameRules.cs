using System.Text.RegularExpressions;

namespace ChatVerse.API.Services;

/// <summary>
/// One rule for every NEW username (sign-up and rename). Before, only
/// "at least 3 characters" was checked, so names with spaces, emoji or
/// lookalikes of staff accounts ("admin", "support") went through.
/// Existing accounts keep whatever name they have.
/// </summary>
public static partial class UsernameRules
{
    public const string Message =
        "Username must be 3–30 characters: letters, numbers, _ or . — no spaces, starting with a letter or number.";

    public const string ReservedMessage = "That username is reserved. Please pick another.";

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin", "administrator", "support", "help", "moderator", "mod", "staff",
        "system", "official", "chatverse", "root", "owner", "team",
    };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.]{2,29}$")]
    private static partial Regex Shape();

    /// <summary>Null when the name is fine, otherwise the message to show.</summary>
    public static string? Problem(string? username)
    {
        var u = username ?? "";
        if (!Shape().IsMatch(u)) return Message;
        if (Reserved.Contains(u) || u.StartsWith("chatverse", StringComparison.OrdinalIgnoreCase))
            return ReservedMessage;
        return null;
    }
}
