using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using PatentLens.Api.Data;
using PatentLens.Api.Search;

namespace PatentLens.Api;

public sealed record EvalQuery(string Tenant, string Query, string[] Expected);

/// <summary>
/// Retrieval benchmark: runs labelled queries through each search mode (through RLS, with the app role)
/// and reports Recall@5, MRR and latency as a Markdown table.
/// </summary>
public sealed class Evaluator(Db db, HybridSearch search)
{
    public const int K = 5;

    public async Task<string> RunAsync(string path, CancellationToken ct = default)
    {
        var queries = JsonSerializer.Deserialize<List<EvalQuery>>(
            await File.ReadAllTextAsync(path, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Retrieval eval: {queries.Count} queries, k={K}");
        sb.AppendLine();
        sb.AppendLine("| mode | Recall@5 | MRR | p50 ms | max ms |");
        sb.AppendLine("|---|---|---|---|---|");

        foreach (var mode in Enum.GetValues<SearchMode>())
        {
            var recalls = new List<double>();
            var rrs = new List<double>();
            var latencies = new List<double>();
            foreach (var q in queries)
            {
                var sw = Stopwatch.StartNew();
                var hits = await db.InTenantAsync(q.Tenant, (c, tx) => search.SearchAsync(c, tx, q.Query, K, mode: mode, ct: ct), ct);
                latencies.Add(sw.Elapsed.TotalMilliseconds);
                var refs = hits.Select(h => h.Reference).ToList();
                recalls.Add(Metrics.RecallAtK(refs, q.Expected, K));
                rrs.Add(Metrics.ReciprocalRank(refs, q.Expected));
            }
            latencies.Sort();
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {mode} | {recalls.DefaultIfEmpty().Average():0.000} | {rrs.DefaultIfEmpty().Average():0.000} | " +
                $"{(latencies.Count > 0 ? latencies[latencies.Count / 2] : 0):0.0} | {latencies.DefaultIfEmpty().Max():0.0} |");
        }
        return sb.ToString();
    }
}

public static class Metrics
{
    public static double RecallAtK(IReadOnlyList<string> ranked, IReadOnlyCollection<string> expected, int k) =>
        expected.Count == 0 ? 1.0 : ranked.Take(k).Count(expected.Contains) / (double)expected.Count;

    public static double ReciprocalRank(IReadOnlyList<string> ranked, IReadOnlyCollection<string> expected)
    {
        for (var i = 0; i < ranked.Count; i++)
            if (expected.Contains(ranked[i])) return 1.0 / (i + 1);
        return 0.0;
    }
}
