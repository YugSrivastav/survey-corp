using System.Security.Cryptography;
using System.Text.Json;
using SurveyCorp.Eval.Contracts;

namespace SurveyCorp.Eval.Validation;

public sealed record DatasetValidationReport(
    bool AllHashesMatch,
    int TotalRecords,
    int DuplicateIds,
    int CrossSplitFamilyLeaks,
    int CrossSplitProjectLeaks,
    int ExactPromptCollisionsAcrossSplits,
    IReadOnlyList<string> Details);

public static class DatasetValidator
{
    public static DatasetValidationReport ValidateEnglishV1(string englishV1Dir)
    {
        var details = new List<string>();
        var manifestPath = Path.Combine(englishV1Dir, "manifest.json");
        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var shaMap = manifestDoc.RootElement.GetProperty("sha256");

        var splits = new[] { "train", "development", "calibration", "test_candidate" };
        var allHashesMatch = true;

        var idSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var dupIds = 0;
        var familyToSplit = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var projectToSplit = new Dictionary<int, string>();
        var promptToSplit = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var familyLeaks = 0;
        var projectLeaks = 0;
        var promptCollisions = 0;
        var totalRecords = 0;

        foreach (var split in splits)
        {
            var path = Path.Combine(englishV1Dir, $"{split}.jsonl");
            var actualHash = ComputeSha256(path);
            var expectedHash = shaMap.GetProperty(split).GetString() ?? string.Empty;
            var match = string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase);
            if (!match) allHashesMatch = false;
            details.Add($"Hash [{split}]: {(match ? "OK" : "MISMATCH")} ({actualHash[..16]}...)");

            // Read ONLY structural metadata + hashed prompt fingerprint (never expose test_candidate answers).
            foreach (var line in File.ReadLines(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                totalRecords++;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var id = root.GetProperty("id").GetString() ?? string.Empty;
                var family = root.GetProperty("family").GetString() ?? string.Empty;
                var project = root.TryGetProperty("project", out var pEl) && pEl.TryGetInt32(out var pv) ? pv : (int?)null;

                if (!idSet.Add(id)) dupIds++;

                if (familyToSplit.TryGetValue(family, out var existingFamSplit))
                {
                    if (!string.Equals(existingFamSplit, split, StringComparison.OrdinalIgnoreCase))
                    {
                        familyLeaks++;
                    }
                }
                else
                {
                    familyToSplit[family] = split;
                }

                if (project.HasValue)
                {
                    if (projectToSplit.TryGetValue(project.Value, out var existingProjSplit))
                    {
                        if (!string.Equals(existingProjSplit, split, StringComparison.OrdinalIgnoreCase))
                        {
                            projectLeaks++;
                        }
                    }
                    else
                    {
                        projectToSplit[project.Value] = split;
                    }
                }

                // Exact prompt fingerprint (goal + topic + app + minutes) — safe hash check across splits.
                var inp = root.GetProperty("input");
                var fp = $"{GetStr(inp, "goal")}|{GetStr(inp, "topic")}|{GetStr(inp, "app")}|{GetRaw(inp, "minutes")}";
                var fpHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fp)));
                if (promptToSplit.TryGetValue(fpHash, out var existingPromptSplit))
                {
                    if (!string.Equals(existingPromptSplit, split, StringComparison.OrdinalIgnoreCase))
                    {
                        promptCollisions++;
                    }
                }
                else
                {
                    promptToSplit[fpHash] = split;
                }
            }
        }

        details.Add($"Records validated: {totalRecords} | Duplicate IDs: {dupIds}");
        details.Add($"Cross-split family leaks: {familyLeaks} | project leaks: {projectLeaks} | exact prompt collisions: {promptCollisions}");

        return new DatasetValidationReport(
            allHashesMatch,
            totalRecords,
            dupIds,
            familyLeaks,
            projectLeaks,
            promptCollisions,
            details);
    }

    public static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string GetStr(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? "" : "";

    private static string GetRaw(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) ? p.GetRawText() : "";
}
