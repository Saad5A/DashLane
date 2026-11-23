using System.Text;
using System.Text.RegularExpressions;

namespace DashLane.Services;

public record ModerationResult(bool IsFlagged, string ViolationCategory, string MatchedTrigger, string SanitizedPreview);

/// <summary>Deterministic heuristics for review, not proof that either participant acted improperly.</summary>
public class ChatModerationService
{
    public const string BlockedMessage = "[Message blocked: off-platform contact or payment info is not permitted on DashLane]";
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);
    private static string Replace(string input, string pattern, string replacement) => Regex.Replace(input, pattern, replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
    private static readonly string[] Numbers = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];

    public ModerationResult AnalyzeMessage(string rawContent)
    {
        var value = (rawContent ?? "").Normalize(NormalizationForm.FormKC);
        value = string.Concat(value.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format));
        value = Regex.Replace(value, @"(?<!\w)(?:[a-z]\s+){1,}[a-z](?!\w)", m => Replace(m.Value, @"\s+", ""), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
        value = Replace(value, @"\p{Pd}", "-");
        for (var i = 0; i < Numbers.Length; i++) value = Replace(value, @"\b" + Numbers[i] + @"\b", i.ToString());
        value = Replace(value, @"(?<=\w)\s*(?:\(at\)|\[at\]|\bat\b)\s*(?=[a-z0-9._\-]+\s*(?:\.|\(dot\)|\[dot\]|\bdot\b))", "@");
        value = Replace(value, @"\s*(?:\(dot\)|\[dot\]|\bdot\b)\s*", ".");
        value = Replace(value, @"(?<=\d)[\s().+\-]+(?=\d)", "");
        foreach (var rule in new[] {
            ("Off-platform payment", @"\b(?:e[\s-]*transfer|interac|venmo|cash\s*app|pay\s*pal|pay\s*cash|off\s*the\s*app|outside\s*the\s*app|direct\s*payment|book\s*direct)\b"),
            ("Email address", @"[a-z0-9._%+\-]+@[a-z0-9.\-]+\.[a-z]{2,}"),
            ("Phone number", @"(?<!\d)(?:1)?[2-9]\d{2}[2-9]\d{6}(?!\d)"),
            ("External messaging", @"\b(?:whats\s*app|telegram|instagram|ig|snapchat|snap|discord|signal)\b|(?<![\w@])@[a-z0-9_][a-z0-9_.]{1,31}") })
        {
            var match = Regex.Match(value, rule.Item2, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);
            if (match.Success) return new(true, rule.Item1, match.Value, BlockedMessage);
        }
        return new(false, "", "", (rawContent ?? "").Trim());
    }
}
