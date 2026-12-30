using System.Text.Json;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;

namespace Autonomix.Developer.Audit;

/// <summary><see cref="Incomplete"/>: nothing wrong was found, but something could not be checked. It is not a pass.</summary>
public enum BundleVerdict { Passed, Failed, Incomplete }

/// <param name="NotChecked">What could not be checked. Not empty means the bundle does not pass.</param>
/// <param name="Notes">Limits of what was shown, which do not change the verdict.</param>
/// <param name="Bundle">The bundle as read; null if the file could not be read as one.</param>
public sealed record BundleResult(BundleVerdict Verdict, IReadOnlyList<string> Problems, IReadOnlyList<string> NotChecked, IReadOnlyList<string> Notes, AuditBundle? Bundle);

/// <summary>The file is not an audit bundle of a version this program knows, so it is not judged.</summary>
public sealed class BundleUnreadableException(string message) : Exception(message);

/// <summary>
/// Checks an audit bundle from its bytes alone. It computes every record's hash again, follows the chain to the checkpoint in the file, and
/// compares each result shown for a work item with the record of it. A bundle made again from scratch agrees with itself, so only a
/// checkpoint that was kept somewhere else can show that one.
/// </summary>
public static class AuditBundleVerifier
{
    private const int MaxListed = 50;

    public static BundleResult Verify(byte[] file, CheckpointData? kept = null)
    {
        AuditBundle b;
        try
        {
            using (var doc = JsonDocument.Parse(file))
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var f) || f.ValueKind != JsonValueKind.String || f.GetString() != AuditBundle.FormatName)
                    throw new BundleUnreadableException("The file is not an Autonomix audit bundle.");
                if (!root.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version) || version != AuditBundle.CurrentVersion)
                    throw new BundleUnreadableException($"The bundle has a format version this program does not know (it knows {AuditBundle.CurrentVersion}).");
            }
            b = JsonSerializer.Deserialize<AuditBundle>(file, AuditBundle.Json)!;
        }
        catch (JsonException e)
        {
            return new(BundleVerdict.Failed, [$"the file is cut short or was changed: it cannot be read as a complete bundle (line {e.LineNumber + 1 ?? 0}{(string.IsNullOrEmpty(e.Path) ? "" : ", at " + e.Path)})"], [], [], null);
        }

        // A null inside an array is not refused by the reader.
        if (b.Chain.Records.Contains(null!) || b.Chain.NodeRecords.Contains(null!) || b.Chain.Unresolved.Contains(null!) || b.WorkItems.Any(w => w == null || w.Reviews.Contains(null!) || w.Audit?.Checks.Contains(null!) == true))
            return new(BundleVerdict.Failed, ["the file was changed: a list holds an empty entry"], [], [], null);

        var r = new Findings();
        if (b.ComputeContentSha() != b.ContentSha256) r.Problem("the content does not match the file's own content hash: something in the file was changed");
        Chain(b, r);
        if (kept != null) Against(b, kept, r);
        else r.Notes.Add("Compared with nothing outside the file: a bundle that was made again as a whole is found only with a checkpoint kept elsewhere (--checkpoint).");
        foreach (var w in b.WorkItems) Item(b, w, r);
        foreach (var u in b.Chain.Unresolved) r.NotChecked.Add("the export could not attribute a record: " + u);
        if (b.Checkpoint.Baseline) r.Notes.Add("The checkpoint was first taken when the database was upgraded: records removed before then cannot be ruled out.");
        if (b.Chain.FirstId > 1) r.Notes.Add($"Records before #{b.Chain.FirstId} are not in the bundle.");
        var verdict = r.Problems.Count > 0 ? BundleVerdict.Failed : r.NotChecked.Count > 0 ? BundleVerdict.Incomplete : BundleVerdict.Passed;
        return new(verdict, r.Problems, r.NotChecked, r.Notes, b);
    }

    private sealed class Findings
    {
        public List<string> Problems { get; } = [];
        public List<string> NotChecked { get; } = [];
        public List<string> Notes { get; } = [];
        public void Problem(string p) { if (Problems.Count < MaxListed) Problems.Add(p); }
    }

    private static readonly string[] Kinds = Enum.GetNames<EvidenceKind>();

    private static void Chain(AuditBundle b, Findings r)
    {
        var c = b.Chain;
        if (c.Records.Length == 0 || c.NodeRecords.Length == 0) { r.Problem("the bundle holds no records of the node"); return; }
        if (c.FirstId < 1 || c.Records[0].Id != c.FirstId) r.Problem($"the first record is #{c.Records[0].Id}, not #{c.FirstId}: records were removed or moved");
        if (c.FirstId == 1 && c.PrevHash != "") r.Problem("record #1 cannot follow another record");

        var (prev, expected) = (c.PrevHash, c.FirstId);
        long lastWithheld = 0;
        foreach (var x in c.Records)
        {
            if (x.Id != expected) r.Problem($"record #{expected} is missing, or the records are in another order (found #{x.Id})");
            if (x.PrevHash != prev) r.Problem($"record #{x.Id} does not follow the record before it");
            if (!Kinds.Contains(x.Kind) || x.At.Kind != DateTimeKind.Utc || HasLineBreak(x.TaskId) || HasLineBreak(x.Type) || HasLineBreak(x.DataJson))
                r.Problem($"record #{x.Id} is not in the form the platform writes");     // the hash joins the fields with line breaks, so none may hold one
            else if (x.Withheld)
            {
                lastWithheld = x.Id;
                r.NotChecked.Add($"record #{x.Id} ({x.Type}): text was masked on export, so its content cannot be checked against its hash");
            }
            else if (HashOf(x) != x.Hash) r.Problem($"record #{x.Id} does not match its hash: it was changed");
            (prev, expected) = (x.Hash, x.Id + 1);
        }
        if (lastWithheld > c.FirstId)
            r.NotChecked.Add($"records #{c.FirstId} to #{lastWithheld - 1} are not tied to the checkpoint, because record #{lastWithheld} after them cannot be checked");

        var last = c.Records[^1];
        if (last.Id != c.LastId) r.Problem($"the last record is #{last.Id}, not #{c.LastId}: records were removed or added");
        if (b.Checkpoint.Id != last.Id || b.Checkpoint.Hash != last.Hash || b.Checkpoint.Count != b.Checkpoint.Id)
            r.Problem($"the checkpoint (record #{b.Checkpoint.Id}) does not match the last record #{last.Id}");

        long before = 0;
        foreach (var t in c.NodeRecords)
        {
            if (t.Id < c.FirstId || t.Id > c.LastId) r.Problem($"record #{t.Id} is listed as the node's but is not in the bundle");
            if (t.Id <= before) r.Problem("the list of the node's records is not in order");
            before = t.Id;
        }
        if (c.NodeRecords[0].Id != c.FirstId) r.Problem("the bundle does not start at the node's first record");
    }

    private static bool HasLineBreak(string? s) => s != null && s.Contains('\n');

    private static string HashOf(BundleRecord x) => EvidenceService.ComputeHash(new EvidenceRecord
    {
        Id = x.Id, TaskId = x.TaskId, Kind = Enum.Parse<EvidenceKind>(x.Kind), Type = x.Type, At = x.At, DataJson = x.DataJson, PrevHash = x.PrevHash,
    });

    private static void Against(AuditBundle b, CheckpointData kept, Findings r)
    {
        var x = b.Chain.Records.FirstOrDefault(x => x.Id == kept.Id);
        if (kept.Id == 0 || kept.Id < b.Chain.FirstId)
            r.NotChecked.Add($"the kept checkpoint (record #{kept.Id}) is older than the bundle's first record #{b.Chain.FirstId}, so it says nothing about this bundle");
        else if (kept.Id > b.Chain.LastId)
            r.NotChecked.Add($"the kept checkpoint (record #{kept.Id}) is newer than the bundle's last record #{b.Chain.LastId}; compare a bundle that was exported after it");
        else if (x == null || x.Hash != kept.Hash)
            r.Problem($"record #{kept.Id} is not the one in the kept checkpoint: the bundle was rewritten, or it comes from another log");
        else
        {
            r.Notes.Add($"Record #{kept.Id} is the one in the kept checkpoint.");
            if (kept.Id < b.Chain.LastId) r.Notes.Add($"Records after #{kept.Id} are newer than the kept checkpoint: they agree only with this file.");
        }
    }

    // ---------------------------------------------------------------- results against their records

    private static void Item(AuditBundle b, BundleWorkItem w, Findings r)
    {
        var mine = new List<(BundleRecord Record, JsonElement Data)>();
        foreach (var x in b.Chain.Records)
        {
            if (!(x.Type.StartsWith("verification_") || x.Type.StartsWith("audit_") || x.Type.StartsWith("owner_") || x.Type is "review_submitted" or "work_item_completed")) continue;
            try
            {
                using var doc = JsonDocument.Parse(x.DataJson);
                if (Text(doc.RootElement, "id") == w.Id) mine.Add((x, doc.RootElement.Clone()));
            }
            catch (JsonException) { r.Problem($"record #{x.Id} does not hold JSON"); }
        }
        (BundleRecord Record, JsonElement Data)? Last(params string[] types) => mine.Where(m => types.Contains(m.Record.Type)).Select(m => ((BundleRecord, JsonElement)?)m).LastOrDefault();
        var name = "work item " + w.Id;
        void Same(string what, long record, JsonElement data, string field, string? shown)
        {
            if (!data.TryGetProperty(field, out var v)) { r.NotChecked.Add($"{name}: record #{record} does not say the {what}"); return; }
            var stored = v.ValueKind == JsonValueKind.Null ? null : v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
            if (stored != shown) r.Problem($"{name}: the {what} shown is not the one in record #{record}");
        }
        void NoRecord(string what) => r.Problem($"{name}: the {what} shown has no record in the bundle");

        // verification: the newest record decides
        var ver = Last("verification_passed", "verification_failed");
        if (w.Verification is { } s)
        {
            if (ver is not { } v) NoRecord("verification");
            else
            {
                if (s.Passed != (v.Record.Type == "verification_passed")) r.Problem($"{name}: the verification result shown is not the one in record #{v.Record.Id}");
                Same("verified diff", v.Record.Id, v.Data, "diffSha", s.DiffSha);
                Same("number of passed tests", v.Record.Id, v.Data, "passed", s.TestsPassed?.ToString());
                Same("number of failed tests", v.Record.Id, v.Data, "failed", s.TestsFailed?.ToString());
                Same("number of tests", v.Record.Id, v.Data, "total", s.TestsTotal?.ToString());
            }
        }
        else if (ver is { } v) r.Notes.Add($"{name}: it was verified (record #{v.Record.Id}), but a later developer run cleared that result.");
        if (w.DiffHashes.Verified != w.Verification?.DiffSha) r.Problem($"{name}: the verified diff hash is not the verification's");

        foreach (var review in w.Reviews)
        {
            var m = mine.Where(m => m.Record.Type == "review_submitted" && m.Record.TaskId == review.TaskId).ToList();
            if (m.Count == 0) { NoRecord("review of task " + review.TaskId); continue; }
            var (rec, data) = m[^1];
            Same("review verdict", rec.Id, data, "verdict", review.Verdict);
            Same("reviewed diff", rec.Id, data, "sha", review.DiffSha);
            if (rec.Withheld || rec.DataJson.Contains(Redactor.Mask)) continue;      // the text may be what was masked
            Same("review summary", rec.Id, data, "summary", review.Summary);
            Same("review findings", rec.Id, data, "findings", review.Findings);
        }
        if (w.DiffHashes.Reviewed is { } reviewed)
        {
            if (Last("review_submitted") is not { } m) NoRecord("review");
            else Same("reviewed diff", m.Record.Id, m.Data, "sha", reviewed);
        }

        // An audit is never cleared, so a recorded one must be shown.
        var aud = Last("audit_passed", "audit_failed");
        if (w.Audit is { } a)
        {
            if (aud is not { } m) NoRecord("audit");
            else
            {
                if (a.Passed != (m.Record.Type == "audit_passed")) r.Problem($"{name}: the audit result shown is not the one in record #{m.Record.Id}");
                Same("audited diff", m.Record.Id, m.Data, "diffSha", a.DiffSha);
                Same("audit model", m.Record.Id, m.Data, "model", a.Model);
                Optional("provider", a.Provider);
                Optional("requestedBy", a.RequestedBy);
                var stored = m.Data.TryGetProperty("checks", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Select(x => $"{Text(x, "name")}={Text(x, "status")}") : null;
                if (stored == null) r.NotChecked.Add($"{name}: record #{m.Record.Id} does not say the audit's checks");
                else if (!stored.SequenceEqual(a.Checks.Select(x => $"{x.Name}={x.Status}"))) r.Problem($"{name}: the audit's checks shown are not those in record #{m.Record.Id}");

                // Older records do not have these. What is shown must then be "not recorded" too.
                void Optional(string field, string? shown)
                {
                    if (Text(m.Data, field) != shown) r.Problem($"{name}: the audit's {field} shown is not the one in record #{m.Record.Id}");
                }
            }
        }
        else if (aud is { } m) r.Problem($"{name}: record #{m.Record.Id} holds an audit that is not shown");
        if (w.DiffHashes.Audited != w.Audit?.DiffSha) r.Problem($"{name}: the audited diff hash is not the audit's");

        // The decision that stands: the newest of these.
        var (decision, accepted, at) = Last("owner_accepted_work_item", "owner_rejected_work_item", "owner_decision_cleared", "owner_decision_restored") is { } d
            ? d.Record.Type switch
            {
                "owner_accepted_work_item" => ("accepted", Text(d.Data, "diffSha"), d.Record.Id),
                "owner_rejected_work_item" => ("rejected", null, d.Record.Id),
                "owner_decision_restored" => (Text(d.Data, "decision"), Text(d.Data, "diffSha"), d.Record.Id),
                _ => (null, null, d.Record.Id),
            }
            : ((string?)null, (string?)null, 0L);
        if (at == 0) { if (w.OwnerDecision != null || w.DiffHashes.Accepted != null) NoRecord("Owner's decision"); }
        else if (w.OwnerDecision != decision || w.DiffHashes.Accepted != accepted) r.Problem($"{name}: the Owner's decision shown is not the one in record #{at}");
        else if (Last("owner_accepted_work_item", "owner_rejected_work_item") is { } n && n.Record.Id == at && !n.Record.Withheld && !n.Record.DataJson.Contains(Redactor.Mask))
            Same("Owner's note", at, n.Data, "note", w.OwnerNote);

        var end = Last("work_item_completed");
        if (w.Completion is { } done)
        {
            if (end is not { } e) NoRecord("completion");
            else { Same("completed commit", e.Record.Id, e.Data, "commit", done.Commit); Same("completion method", e.Record.Id, e.Data, "method", done.Method); }
        }
        else if (end is { } e) r.Problem($"{name}: record #{e.Record.Id} holds a completion that is not shown");
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
