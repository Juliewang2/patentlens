using System.Text.RegularExpressions;

namespace PatentLens.Api.Search;

/// <summary>Sentence-aware chunking with a one-sentence overlap between consecutive chunks.</summary>
public sealed partial class Chunker(int maxChars = 600)
{
    public IReadOnlyList<string> Split(string text)
    {
        var sentences = SentenceRegex().Split(text.Trim())
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

        var chunks = new List<string>();
        var current = new List<string>();
        var length = 0;

        foreach (var sentence in sentences)
        {
            if (current.Count > 0 && length + sentence.Length + 1 > maxChars)
            {
                chunks.Add(string.Join(' ', current));
                var overlap = current[^1];
                current = overlap.Length + sentence.Length + 1 <= maxChars ? [overlap] : [];
                length = current.Sum(s => s.Length + 1);
            }
            current.Add(sentence);
            length += sentence.Length + 1;
        }
        if (current.Count > 0) chunks.Add(string.Join(' ', current));
        return chunks;
    }

    [GeneratedRegex(@"(?<=[.!?])\s+")]
    private static partial Regex SentenceRegex();
}
