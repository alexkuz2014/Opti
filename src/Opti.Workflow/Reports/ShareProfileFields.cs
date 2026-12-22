using Opti.Workflow.Dev;

namespace Opti.Workflow.Reports;

internal static class ShareProfileFields
{
    public static string? Model(string? value, string? profileLabel)
    {
        // Не используем имена экранов, томов или схем питания. Даже строку модели
        // из WMI или импортированного профиля отбрасываем целиком, если она подозрительна.
        if (string.IsNullOrWhiteSpace(value) || value.Length > 120 ||
            value.Any(c => !char.IsLetterOrDigit(c) && c is not (' ' or '-' or '+' or '(' or ')' or '®' or '™')) ||
            value.Contains("S-1-5-", StringComparison.OrdinalIgnoreCase) || Guid.TryParse(value, out _) ||
            (!string.IsNullOrWhiteSpace(profileLabel) && value.Contains(profileLabel.Trim(), StringComparison.OrdinalIgnoreCase)) ||
            value.Trim().Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase) ||
            DevBundle.Redact(value) != value)
            return null;
        return value.Trim();
    }
}
