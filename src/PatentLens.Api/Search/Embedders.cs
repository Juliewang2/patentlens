using System.Globalization;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace PatentLens.Api.Search;

public interface IEmbedder
{
    int Dimensions { get; }
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

/// <summary>
/// Offline embedder based on signed feature hashing of words, word bigrams and character
/// trigrams. Needs no model or API key, so the project runs anywhere; swap for Ollama in config.
/// </summary>
public sealed partial class HashingEmbedder(int dimensions) : IEmbedder
{
    private static readonly HashSet<string> StopWords =
    [
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "in", "is", "it", "of", "on",
        "or", "that", "the", "to", "with", "which", "this", "its", "into", "their", "has", "have", "was",
    ];

    public int Dimensions { get; } = dimensions;

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Embed).ToList());

    public float[] Embed(string text)
    {
        var v = new float[Dimensions];
        var tokens = Tokenize(text);
        for (var i = 0; i < tokens.Count; i++)
        {
            Add(v, "w:" + tokens[i], 1.0f);
            if (i + 1 < tokens.Count) Add(v, "b:" + tokens[i] + "_" + tokens[i + 1], 0.7f);
            var padded = "<" + tokens[i] + ">";
            for (var j = 0; j + 3 <= padded.Length; j++) Add(v, "c:" + padded.Substring(j, 3), 0.3f);
        }
        Normalize(v);
        return v;
    }

    internal static List<string> Tokenize(string text) =>
        WordRegex().Matches(text.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(t => !StopWords.Contains(t))
            .ToList();

    private void Add(float[] v, string feature, float weight)
    {
        var h = Fnv1a(feature);
        var index = (int)(h % (uint)Dimensions);
        v[index] += (h & 0x80000000) == 0 ? weight : -weight;
    }

    private static uint Fnv1a(string s)
    {
        var hash = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            hash ^= b;
            hash *= 16777619u;
        }
        return hash;
    }

    private static void Normalize(float[] v)
    {
        var norm = Math.Sqrt(v.Sum(x => (double)x * x));
        if (norm == 0) return;
        for (var i = 0; i < v.Length; i++) v[i] = (float)(v[i] / norm);
    }

    [GeneratedRegex(@"\p{L}[\p{L}\p{N}\-]+")]
    private static partial Regex WordRegex();
}

/// <summary>Embeddings from a local Ollama server (e.g. nomic-embed-text, 768 dimensions).</summary>
public sealed class OllamaEmbedder(HttpClient http, string model, int dimensions) : IEmbedder
{
    public int Dimensions { get; } = dimensions;

    private sealed record EmbedRequest(string Model, IReadOnlyList<string> Input);
    private sealed record EmbedResponse(float[][] Embeddings);

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        using var resp = await http.PostAsJsonAsync("/api/embed", new EmbedRequest(model, texts), ct);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<EmbedResponse>(cancellationToken: ct)
                   ?? throw new InvalidOperationException("Empty embedding response.");
        if (body.Embeddings.Any(e => e.Length != Dimensions))
            throw new InvalidOperationException(
                $"Model '{model}' returned vectors of another size than Embedding:Dimensions={Dimensions}.");
        return body.Embeddings;
    }
}

/// <summary>pgvector text format: '[0.1,0.2,...]', sent as text and cast with ::vector.</summary>
public static class VectorText
{
    public static string Format(float[] v) =>
        "[" + string.Join(",", v.Select(x => x.ToString("R", CultureInfo.InvariantCulture))) + "]";
}
