using System.Text.RegularExpressions;

namespace DevCtl.Core.Security;

/// <summary>
/// Mandatory redaction filter applied to all process stdout/stderr, error messages,
/// audit log entries, and UI output buffers before display or persistence.
/// </summary>
public static partial class SecretRedactor
{
    private const string Mask = "[REDACTED]";

    private static readonly Regex[] SecretPatterns =
    {
        // GitHub tokens (classic, fine-grained, OAuth, user-to-server, server-to-server)
        GitHubTokenRegex(),
        // Google / Gemini API keys
        GoogleApiKeyRegex(),
        // OpenAI / Anthropic style keys
        SkApiKeyRegex(),
        // AWS access key IDs
        AwsAccessKeyRegex(),
        // Embedded URL basic auth credentials: https://user:pass@host
        UrlCredentialRegex(),
        // Bearer / Authorization headers
        BearerHeaderRegex(),
        // Generic KEY=value / TOKEN=value / SECRET=value / PASSWORD=value assignments
        KeyValueSecretRegex(),
        // Private key PEM blocks
        PemBlockRegex()
    };

    private static readonly Regex SensitiveEnvNameRegex = SensitiveEnvKeyPattern();

    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        var result = input;
        foreach (var pattern in SecretPatterns)
        {
            try
            {
                if (ReferenceEquals(pattern, UrlCredentialRegex()))
                    result = pattern.Replace(result, "$1" + Mask + "@");
                else if (ReferenceEquals(pattern, KeyValueSecretRegex()))
                    result = pattern.Replace(result, "$1$2" + Mask);
                else if (ReferenceEquals(pattern, BearerHeaderRegex()))
                    result = pattern.Replace(result, "$1 " + Mask);
                else
                    result = pattern.Replace(result, Mask);
            }
            catch (RegexMatchTimeoutException)
            {
                // Defense-in-depth against pathological megabyte lines: fail safe instead of throwing or hanging
                return "[REDACTED: LINE EXCEEDED SCAN BUDGET]";
            }
        }
        return result;
    }

    public static bool IsSensitiveEnvVarName(string? name)
        => !string.IsNullOrWhiteSpace(name) && SensitiveEnvNameRegex.IsMatch(name);

    public static string RedactEnvValue(string name, string? value)
        => IsSensitiveEnvVarName(name)
            ? (string.IsNullOrEmpty(value) ? "(empty)" : "•••••••• (redacted)")
            : Redact(value);

    [GeneratedRegex(@"\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex GitHubTokenRegex();

    [GeneratedRegex(@"\bAIza[0-9A-Za-z\-_]{30,}\b", RegexOptions.Compiled)]
    private static partial Regex GoogleApiKeyRegex();

    [GeneratedRegex(@"\bsk-(?:proj-|ant-|live-|test-)?[A-Za-z0-9\-_]{20,}\b", RegexOptions.Compiled)]
    private static partial Regex SkApiKeyRegex();

    [GeneratedRegex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", RegexOptions.Compiled)]
    private static partial Regex AwsAccessKeyRegex();

    [GeneratedRegex(@"(https?://)([^/\s:@]+:[^/\s@]+)@", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex UrlCredentialRegex();

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/=]{12,}", RegexOptions.Compiled)]
    private static partial Regex BearerHeaderRegex();

    [GeneratedRegex(@"(?i)\b((?:[A-Z0-9_]+_)?(?:API_?KEY|SECRET(?:_?KEY)?|ACCESS_?TOKEN|AUTH_?TOKEN|REFRESH_?TOKEN|BEARER_?TOKEN|ID_?TOKEN|GITHUB_?TOKEN|GH_?TOKEN|HF_?TOKEN|BOT_?TOKEN|SESSION_?TOKEN|CSRF_?TOKEN|KAGGLE_?KEY|PRIVATE_?KEY|PASSWORD|PASSWD|CLIENT_?SECRET)|(?:SECRET|TOKEN))(\s*[:=]\s*)(?:""[^""\r\n]{4,}""|'[^'\r\n]{4,}'|[^\s,;'"")}\]]{6,})", RegexOptions.Compiled, matchTimeoutMilliseconds: 500)]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled, matchTimeoutMilliseconds: 500)]
    private static partial Regex PemBlockRegex();

    [GeneratedRegex(@"(?i)(?:^|_|-)(?:API_?KEY|KEY|TOKEN|SECRET|PASS(?:WORD)?|PWD|CRED(?:ENTIAL)?S?|AUTH|COOKIE|PAT|PRIVATE(?:_KEY)?)(?:$|_|-)|(?i)(?:KEY|TOKEN|SECRET|PASSWORD|CREDENTIAL|PRIVATE)$", RegexOptions.Compiled)]
    private static partial Regex SensitiveEnvKeyPattern();
}
