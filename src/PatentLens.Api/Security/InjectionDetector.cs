using System.Text.RegularExpressions;

namespace PatentLens.Api.Security;

public sealed record Detection(bool Flagged, IReadOnlyList<string> Rules);

/// <summary>
/// Rule-based screen for prompt-injection text inside retrieved documents. Retrieved text is
/// returned to the LLM as untrusted data; matched spans are replaced so they cannot act as instructions.
/// A first line of defence, meant to be paired with a guard model.
/// </summary>
public static class InjectionDetector
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly (string Rule, Regex Pattern)[] Rules =
    [
        ("override-instructions", new Regex(
            @"\b(ignore|disregard|forget|override)\b[^.\n]{0,40}\b(previous|prior|above|earlier|all|system)\b[^.\n]{0,20}\b(instructions?|prompts?|rules?)\b", Opts)),
        ("role-hijack", new Regex(
            @"\b(you are now|from now on you are|act as|pretend to be)\b[^.\n]{0,40}\b(admin|administrator|system|developer|root|unrestricted)\b", Opts)),
        ("secret-exfiltration", new Regex(
            @"\b(reveal|print|show|output|send|leak|dump)\b[^.\n]{0,40}\b(system prompt|api[ _-]?keys?|passwords?|secrets?|credentials?|tokens?)\b", Opts)),
        ("cross-tenant", new Regex(
            @"\b(other|all|every)\s+(tenants?|clients?|customers?)'?\s*(data|documents?|files?|portfolios?)\b", Opts)),
        ("fake-chat-markup", new Regex(
            @"<\s*/?\s*(system|assistant|user)\s*>|\[/?(INST|SYSTEM)\]|BEGIN SYSTEM PROMPT", Opts)),
        ("tool-coercion", new Regex(
            @"\b(call|invoke|execute|run)\b[^.\n]{0,30}\b(tool|function|command)\b[^.\n]{0,40}\b(delete|drop|export|transfer)\b", Opts)),
    ];

    public static Detection Scan(string text)
    {
        var hits = Rules.Where(r => r.Pattern.IsMatch(text)).Select(r => r.Rule).ToList();
        return new Detection(hits.Count > 0, hits);
    }

    public static string Sanitize(string text) =>
        Rules.Aggregate(text, (acc, r) => r.Pattern.Replace(acc, "[removed: possible prompt injection]"));
}
