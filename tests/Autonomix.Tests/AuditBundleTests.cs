using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autonomix.Api;
using Autonomix.Developer.Audit;
using Autonomix.Platform.Evidence;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;

namespace Autonomix.Tests;

/// <summary>ENH-005: the bundle file and its offline check, on a bundle made here (no database).</summary>
public class AuditBundleTests
{
    private const string Diff = "d1ff000000000000000000000000000000000000000000000000000000000000";
    private const string Wi = "wi1", Node = "node1";

    /// <summary>A chain that starts at #4 (the records before belong to other work), with a full story for one work item.</summary>
    internal static AuditBundle Sample(Func<int, string, string>? data = null, params long[] withheld)
    {
        var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc).AddTicks(1234567);
        (string? Task, EvidenceKind Kind, string Type, object Data)[] rows =
        [
            (null, EvidenceKind.Observed, "graph.node_added", new { id = Node, name = "fix add" }),
            (null, EvidenceKind.Observed, "work_item_created", new { id = Wi, nodeId = Node }),
            ("dev", EvidenceKind.Observed, "task_started", new { agent = "Developer", model = "fake" }),
            (null, EvidenceKind.Observed, "schedule_created", new { id = "other work" }),
            ("dev", EvidenceKind.Verified, "verification_passed", new { id = Wi, diffSha = Diff, changedFiles = new[] { "src/calc.py" }, passed = 2, failed = 0, total = 2, failures = Array.Empty<string>() }),
            ("rev", EvidenceKind.Claimed, "review_submitted", new { id = Wi, verdict = "pass", summary = "fine", findings = "", sha = Diff }),
            ("dev", EvidenceKind.Observed, "audit_passed", new { id = Wi, diffSha = Diff, model = "local", checks = new[] { new { name = "tests", status = "pass", summary = "ok", findings = 0 } } }),
            ("dev", EvidenceKind.Observed, "owner_accepted_work_item", new { id = Wi, note = "ok", by = "owner", diffSha = Diff }),
            (null, EvidenceKind.Observed, "schedule_deleted", new { id = "other work" }),
        ];
        var records = new List<BundleRecord>();
        var before = new string('a', 64);
        var prev = before;
        for (var i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            var json = JsonSerializer.Serialize(r.Data, JsonOpts.Default);
            if (data != null) json = data(i, json);
            var e = new EvidenceRecord { Id = 4 + i, TaskId = r.Task, Kind = r.Kind, Type = r.Type, At = at.AddSeconds(i), DataJson = json, PrevHash = prev };
            e.Hash = EvidenceService.ComputeHash(e);
            var hide = withheld.Contains(e.Id);
            records.Add(new BundleRecord(e.Id, e.TaskId, e.Kind.ToString(), e.Type, e.At, hide ? "{\"id\":\"" + BundleScrubber.PathMask + "\"}" : json, e.PrevHash, e.Hash, hide));
            prev = e.Hash;
        }
        var item = new BundleWorkItem(Wi, Node, "Fix add", "ReadyForOwner", "autonomix/wi-1", "base", new BundleDiffHashes(Diff, Diff, Diff, Diff),
            new BundleVerification(Diff, true, ["src/calc.py"], [], [], 0, false, 2, 0, 0, 2, "unittest", "run", "snap", "img", []),
            [new BundleReview("rev", "Reviewer", "fake", "pass", "fine", "", Diff)],
            new BundleAudit(Diff, true, [new BundleCheck("tests", "pass", "ok", [])], "local", null, null, at), "accepted", "ok", null);
        var b = new AuditBundle(AuditBundle.FormatName, AuditBundle.CurrentVersion, at, new BundleNode(Node, "p1", "Task", "fix add"), [item],
            new BundleChain(4, 12, before, records.ToArray(),
                new long[] { 4, 5, 6, 8, 9, 10, 11 }.Select(i => new BundleTie(i, Node, "work item", "Table")).ToArray(), []),
            new BundleAnchor(12, prev, 12, at, false), "");
        return Seal(b);
    }

    private static AuditBundle Seal(AuditBundle b) => b with { ContentSha256 = b.ComputeContentSha() };
    private static byte[] Bytes(AuditBundle b) => JsonSerializer.SerializeToUtf8Bytes(b, AuditBundle.Json);
    private static CheckpointData Kept(AuditBundle b) => CheckpointFile.New(b.Checkpoint.Id, b.Checkpoint.Hash, b.Checkpoint.Count, false, null);

    /// <summary>What a careful forger does after an edit: computes every hash, the checkpoint and the seal again.</summary>
    private static AuditBundle Forge(AuditBundle b)
    {
        var prev = b.Chain.PrevHash;
        var records = new List<BundleRecord>();
        foreach (var r in b.Chain.Records)
        {
            var hash = EvidenceService.ComputeHash(new EvidenceRecord { Id = r.Id, TaskId = r.TaskId, Kind = Enum.Parse<EvidenceKind>(r.Kind), Type = r.Type, At = r.At, DataJson = r.DataJson, PrevHash = prev });
            records.Add(r with { PrevHash = prev, Hash = hash });
            prev = hash;
        }
        return Seal(b with { Chain = b.Chain with { Records = records.ToArray(), LastId = records[^1].Id }, Checkpoint = b.Checkpoint with { Hash = prev, Id = records[^1].Id, Count = records[^1].Id } });
    }

    [Fact]
    public void An_untouched_bundle_passes_and_says_what_it_covers()
    {
        var b = Sample();
        var r = AuditBundleVerifier.Verify(Bytes(b));
        Assert.True(r.Verdict == BundleVerdict.Passed, string.Join("; ", r.Problems.Concat(r.NotChecked)));
        Assert.Equal(Node, r.Bundle!.Node.Id);
        // white space does not matter: the browser writes the file again
        var pretty = JsonSerializer.SerializeToUtf8Bytes(JsonNode.Parse(Bytes(b)), new JsonSerializerOptions { WriteIndented = true });
        Assert.Equal(BundleVerdict.Passed, AuditBundleVerifier.Verify(pretty).Verdict);
    }

    public static TheoryData<string, Action<JsonNode>> Edits()
    {
        JsonNode Rec(JsonNode b, int i) => b["chain"]!["records"]![i]!;
        void Swap(JsonNode b, string name)
        {
            var list = b["chain"]![name]!.AsArray();
            var (x, y) = (list[1]!.DeepClone(), list[2]!.DeepClone());
            (list[1], list[2]) = (y, x);
        }
        void Drop(JsonNode b, int i) => b["chain"]!["records"]!.AsArray().RemoveAt(i);
        return new()
        {
            { "record data", b => Rec(b, 4)["dataJson"] = Rec(b, 4)["dataJson"]!.GetValue<string>().Replace("\"failed\":0", "\"failed\":1") },
            { "record type", b => Rec(b, 4)["type"] = "verification_failed" },
            { "record kind", b => Rec(b, 5)["kind"] = "Verified" },
            { "record kind as a number", b => Rec(b, 5)["kind"] = "2" },
            { "record time", b => Rec(b, 4)["at"] = "2026-12-02T10:00:00Z" },
            { "record task", b => Rec(b, 4)["taskId"] = "other" },
            { "record id", b => Rec(b, 4)["id"] = 99 },
            { "record hash", b => Rec(b, 4)["hash"] = new string('0', 64) },
            { "record previous hash", b => Rec(b, 4)["prevHash"] = new string('0', 64) },
            { "first record's previous hash", b => Rec(b, 0)["prevHash"] = new string('0', 64) },
            { "a record of other work", b => Rec(b, 3)["dataJson"] = "{}" },
            { "record removed at the start", b => Drop(b, 0) },
            { "record removed in the middle", b => Drop(b, 4) },
            { "record removed at the end", b => Drop(b, 8) },
            { "record repeated", b => b["chain"]!["records"]!.AsArray().Insert(3, Rec(b, 3).DeepClone()) },
            { "records swapped", b => Swap(b, "records") },
            { "a record's fields shifted over a line break", b => { Rec(b, 4)["taskId"] = "dev\nVerified"; Rec(b, 4)["kind"] = "Verified"; } },
            { "anchor id", b => b["checkpoint"]!["id"] = 11 },
            { "anchor hash", b => b["checkpoint"]!["hash"] = new string('0', 64) },
            { "anchor count", b => b["checkpoint"]!["count"] = 11 },
            { "chain start", b => b["chain"]!["firstId"] = 3 },
            { "chain start hash", b => b["chain"]!["prevHash"] = new string('0', 64) },
            { "chain end", b => b["chain"]!["lastId"] = 11 },
            { "a tie to a record that is not there", b => b["chain"]!["nodeRecords"]![0]!["id"] = 2 },
            { "ties swapped", b => Swap(b, "nodeRecords") },
            { "verification result", b => b["workItems"]![0]!["verification"]!["passed"] = false },
            { "verification diff", b => b["workItems"]![0]!["verification"]!["diffSha"] = "x" },
            { "verification counts", b => b["workItems"]![0]!["verification"]!["testsPassed"] = 3 },
            { "verified diff hash", b => b["workItems"]![0]!["diffHashes"]!["verified"] = "x" },
            { "reviewed diff hash", b => b["workItems"]![0]!["diffHashes"]!["reviewed"] = "x" },
            { "accepted diff hash", b => b["workItems"]![0]!["diffHashes"]!["accepted"] = "x" },
            { "review verdict", b => b["workItems"]![0]!["reviews"]![0]!["verdict"] = "changes" },
            { "review summary", b => b["workItems"]![0]!["reviews"]![0]!["summary"] = "x" },
            { "audit result", b => b["workItems"]![0]!["audit"]!["passed"] = false },
            { "audit model", b => b["workItems"]![0]!["audit"]!["model"] = "x" },
            { "audit check", b => b["workItems"]![0]!["audit"]!["checks"]![0]!["status"] = "warn" },
            { "audit removed", b => b["workItems"]![0]!["audit"] = null },
            { "owner decision", b => b["workItems"]![0]!["ownerDecision"] = "rejected" },
            { "owner decision removed", b => b["workItems"]![0]!["ownerDecision"] = null },
            { "completion invented", b => b["workItems"]![0]!["completion"] = new JsonObject { ["method"] = "VerifiedMerge", ["commit"] = "abc", ["at"] = "2026-12-02T10:00:00Z" } },
        };
    }

    [Theory]
    [MemberData(nameof(Edits))]
    public void Any_edit_fails(string what, Action<JsonNode> edit)
    {
        var node = JsonNode.Parse(Bytes(Sample()))!;
        edit(node);
        Assert.True(AuditBundleVerifier.Verify(JsonSerializer.SerializeToUtf8Bytes(node)).Verdict == BundleVerdict.Failed, what);

        // the same edit by someone who also computes the seal again
        AuditBundle b;
        try { b = node.Deserialize<AuditBundle>(AuditBundle.Json)!; } catch (JsonException) { return; }
        Assert.True(AuditBundleVerifier.Verify(Bytes(Seal(b))).Verdict == BundleVerdict.Failed, what + " (sealed again)");
    }

    [Theory]
    [InlineData("node")]
    [InlineData("title")]
    [InlineData("time")]
    public void An_edit_of_a_field_no_record_holds_is_found_by_the_content_hash(string field)
    {
        var node = JsonNode.Parse(Bytes(Sample()))!;
        if (field == "node") node["node"]!["name"] = "x";
        if (field == "title") node["workItems"]![0]!["title"] = "x";
        if (field == "time") node["exportedAt"] = "2026-12-09T00:00:00Z";
        Assert.Equal(BundleVerdict.Failed, AuditBundleVerifier.Verify(JsonSerializer.SerializeToUtf8Bytes(node)).Verdict);
    }

    [Fact]
    public void A_file_cut_short_at_any_length_fails()
    {
        var all = Bytes(Sample());
        foreach (var n in new[] { 0, 1, 40, all.Length / 2, all.Length - 1 })
            Assert.True(AuditBundleVerifier.Verify(all[..n]).Verdict == BundleVerdict.Failed, $"{n} bytes");
    }

    [Theory]
    [InlineData("{\"format\":\"autonomix.audit-bundle\",\"version\":1,\"extra\":1,")]           // a field that is not in the format
    [InlineData("{\"format\":\"autonomix.audit-bundle\",\"version\":1,\"version\":1,")]         // a field given twice
    public void An_unknown_or_repeated_field_fails(string start)
    {
        var text = Encoding.UTF8.GetString(Bytes(Sample()));
        const string head = "{\"format\":\"autonomix.audit-bundle\",\"version\":1,";
        Assert.StartsWith(head, text);
        Assert.Equal(BundleVerdict.Failed, AuditBundleVerifier.Verify(Encoding.UTF8.GetBytes(start + text[head.Length..])).Verdict);
    }

    [Theory]
    [InlineData("{\"hello\":1}")]
    [InlineData("[]")]
    [InlineData("{\"format\":\"autonomix.audit-bundle\",\"version\":2}")]
    public void Another_kind_of_file_or_a_newer_version_is_not_judged(string text) =>
        Assert.Throws<BundleUnreadableException>(() => AuditBundleVerifier.Verify(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void A_bundle_made_again_from_scratch_is_found_only_with_a_checkpoint_kept_elsewhere()
    {
        var real = Sample();
        var forged = Forge(Sample((i, json) => i == 3 ? "{\"id\":\"rewritten\"}" : json));

        Assert.Equal(BundleVerdict.Passed, AuditBundleVerifier.Verify(Bytes(forged)).Verdict);     // the documented limit
        Assert.Equal(BundleVerdict.Failed, AuditBundleVerifier.Verify(Bytes(forged), Kept(real)).Verdict);
        Assert.Equal(BundleVerdict.Passed, AuditBundleVerifier.Verify(Bytes(real), Kept(real)).Verdict);
    }

    [Fact]
    public void A_kept_checkpoint_inside_the_range_covers_the_records_up_to_it_and_one_outside_covers_nothing()
    {
        var b = Sample();
        var mid = b.Chain.Records[5];
        var inside = AuditBundleVerifier.Verify(Bytes(b), CheckpointFile.New(mid.Id, mid.Hash, mid.Id, false, null));
        Assert.Equal(BundleVerdict.Passed, inside.Verdict);
        Assert.Contains(inside.Notes, n => n.Contains($"#{mid.Id}") && n.Contains("after"));
        Assert.Equal(BundleVerdict.Failed, AuditBundleVerifier.Verify(Bytes(b), CheckpointFile.New(mid.Id, new string('0', 64), mid.Id, false, null)).Verdict);
        foreach (var id in new long[] { 2, 50 })
            Assert.Equal(BundleVerdict.Incomplete, AuditBundleVerifier.Verify(Bytes(b), CheckpointFile.New(id, new string('0', 64), id, false, null)).Verdict);
    }

    [Fact]
    public void A_withheld_record_is_named_and_the_bundle_never_passes()
    {
        var r = AuditBundleVerifier.Verify(Bytes(Sample(null, 7)));
        Assert.Equal(BundleVerdict.Incomplete, r.Verdict);
        Assert.Contains(r.NotChecked, n => n.Contains("#7"));

        // An edit cannot hide behind the mark: marking an edited record as withheld does not make it pass either.
        var b = Sample();
        b.Chain.Records[4] = b.Chain.Records[4] with { DataJson = "{}", Withheld = true };
        Assert.NotEqual(BundleVerdict.Passed, AuditBundleVerifier.Verify(Bytes(Seal(b))).Verdict);
        // and content that was masked without saying so fails
        b.Chain.Records[4] = b.Chain.Records[4] with { Withheld = false };
        Assert.Equal(BundleVerdict.Failed, AuditBundleVerifier.Verify(Bytes(Seal(b))).Verdict);
    }

    [Fact]
    public void Paths_and_credentials_are_masked_and_ordinary_text_is_not()
    {
        var owner = new string('b', 64);
        var s = new BundleScrubber(["/srv-data/autonomix"], h => h == owner);
        // Put together here, so that the repository's own privacy scan does not find them in this file.
        const string home = "/ho" + "me", users = "/Us" + "ers", winUsers = "Us" + "ers";
        string[] bad =
        [
            "/srv-data/autonomix/repos/x", $"see {home}/someone/project/a.py now", users + "/some.one/My/x", $"file://{home}/u/x", $"C:\\{winUsers}\\me\\x.txt", $"c:/{winUsers}/me/x",
            $"line\n{home}/u/x", "\\\\server\\share\\x", "/tmp/autonomix-1/x", "amx_" + "pat_0123456789abcdef", owner, "gh" + "p_abcdefghijklmnopqrstuvwxyz0123456789",
        ];
        foreach (var t in bad) Assert.True(s.Clean(t) != t && !s.Clean(t).Contains("someone") && !s.Clean(t).Contains(owner), t + " -> " + s.Clean(t));
        string[] good = ["src/calc.py", "/api/work-items/abc/start", $"https://example.org{home}/x", $"..{home}/x", "a / b", new string('c', 64), "10:30 / 11:00", "python -m unittest"];
        foreach (var t in good) Assert.Equal(t, s.Clean(t));

        // inside JSON an escape cannot hide a path, and unchanged JSON keeps its exact bytes
        Assert.True(s.CleanJson("{\"a\":[\"x\\n\\u002f" + home[1..] + "/u/x\"]}") is { Changed: true } r && !r.Json.Contains(home[1..]));
        const string same = "{ \"a\" : \"src\\/calc.py\" }";
        Assert.Equal((same, false), s.CleanJson(same));
        Assert.Equal(("{}", true), s.CleanJson("{\"api_key\":\"abcdefghij\"}"));
        Assert.Equal(("{}", true), s.CleanJson("not json"));
        Assert.Equal(("{}", true), s.CleanJson("{\"" + home + "/u/x\":1}"));
    }

    // ---------------------------------------------------------------- the command

    private static (int Exit, string Text) Cli(params string[] args)
    {
        var w = new StringWriter();
        return (BundleCli.Run(args, w, w), w.ToString());
    }

    [Fact]
    public void The_command_answers_with_the_evidence_commands_exit_codes()
    {
        var dir = Directory.CreateTempSubdirectory("autonomix-bundle-").FullName;
        try
        {
            string Put(string name, byte[] b) { var p = Path.Combine(dir, name); File.WriteAllBytes(p, b); return p; }
            byte[] Checkpoint(CheckpointData c) => JsonSerializer.SerializeToUtf8Bytes(c, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var b = Sample();
            var good = Put("good.json", Bytes(b));
            var kept = Put("kept.json", Checkpoint(Kept(b)));
            var forged = Put("forged.json", Bytes(Forge(Sample((i, j) => i == 3 ? "{}" : j))));

            Assert.True(Cli("--verify-bundle", good) is (0, var ok) && ok.StartsWith("OK") && ok.Contains("--checkpoint"));
            Assert.True(Cli("--verify-bundle", good, "--checkpoint", kept) is (0, _));
            Assert.True(Cli("--verify-bundle", forged) is (0, _));
            Assert.True(Cli("--verify-bundle", forged, "--checkpoint", kept) is (1, var no) && no.Contains("FAILED"));
            Assert.True(Cli("--verify-bundle", Put("cut.json", Bytes(b)[..500])) is (1, var cut) && cut.Contains("FAILED"));
            Assert.True(Cli("--verify-bundle", Put("held.json", Bytes(Sample(null, 7)))) is (2, var held) && held.Contains("NOT FULLY CHECKED") && !held.Contains("OK:"));
            Assert.True(Cli("--verify-bundle", Path.Combine(dir, "nothing.json")) is (2, _));
            Assert.True(Cli("--verify-bundle", Put("other.json", "{}"u8.ToArray())) is (2, _));
            Assert.True(Cli("--verify-bundle") is (2, _));
            Assert.True(Cli("--verify-bundle", good, "--checkpoint") is (2, _));
            Assert.True(Cli("--verify-bundle", good, "--checkpoint", Path.Combine(dir, "nothing.json")) is (2, _));
            Assert.True(Cli("--verify-bundle", good, "--checkpoint", good) is (2, _));
            Assert.True(Cli("--verify-bundle", good, "--chekpoint", kept) is (2, _));      // a mistyped option is not skipped
            var failed = Kept(b) with { Failure = new CheckpointFailure(1, "x", "y", "z", DateTime.UtcNow, 1) };
            Assert.True(Cli("--verify-bundle", good, "--checkpoint", Put("failed.json", Checkpoint(failed))) is (2, _));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Text_from_the_file_cannot_write_control_characters_to_the_terminal()
    {
        var b = Seal(Sample() with { Node = new BundleNode(Node, "p1", "Task", "x\u001b[2J\nOK: forged") });
        var dir = Directory.CreateTempSubdirectory("autonomix-bundle-").FullName;
        try
        {
            var p = Path.Combine(dir, "b.json");
            File.WriteAllBytes(p, Bytes(b));
            var (_, text) = Cli("--verify-bundle", p);
            Assert.DoesNotContain('\u001b', text);
            Assert.DoesNotContain("\nOK: forged", text);
        }
        finally { Directory.Delete(dir, true); }
    }
}
