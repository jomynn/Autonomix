using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Autonomix.Developer;
using Autonomix.Platform.Persistence;
using Autonomix.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Autonomix.Tests;

/// <summary>
/// Fix 1, points 4 and 5. Every column of the EF model is probed with a real BLOB through the real read path, so a new column is covered
/// without anyone listing it. The columns that decide a completion, a status, a dependency, an approval, a permission or a token must be
/// given a role below (a new one fails <see cref="Every_deciding_column_has_a_role"/>), and the table in docs/20 is generated from the
/// probe. To regenerate it: <c>AUTONOMIX_WRITE_INVENTORY=1 dotnet test --filter BlobInventoryTests</c>.
/// </summary>
public class BlobInventoryTests
{
    /// <summary>Tables whose columns decide something. Every enum, boolean, date, JSON and *Id / *Sha / Hash column of these needs a role.</summary>
    private static readonly HashSet<string> Deciding = new()
    {
        "WorkItem", "DevelopmentNode", "NodeDependency", "Blocker", "Approvals", "AccessToken", "Agents", "McpServer", "McpToolPin",
        "PublishedAgent", "Evidence", "Tasks",
    };

    private static readonly Dictionary<string, string> Roles = new()
    {
        ["WorkItem.Status"] = "status", ["WorkItem.NodeId"] = "completion, dependency", ["WorkItem.CompletedAt"] = "completion",
        ["WorkItem.CompletedCommit"] = "completion", ["WorkItem.CompletionMethod"] = "completion", ["WorkItem.OwnerDecision"] = "approval",
        ["WorkItem.AcceptedDiffSha"] = "approval", ["WorkItem.VerificationPassed"] = "status", ["WorkItem.VerifiedDiffSha"] = "status",
        ["WorkItem.VerificationJson"] = "status", ["WorkItem.AuditPassed"] = "approval", ["WorkItem.AuditJson"] = "approval",
        ["WorkItem.AuditedDiffSha"] = "approval", ["WorkItem.ReviewVerdict"] = "status", ["WorkItem.ReviewedDiffSha"] = "status",
        ["WorkItem.ReviewsJson"] = "status", ["WorkItem.ReviewerChainJson"] = "permission", ["WorkItem.WriteRootsJson"] = "permission",
        ["WorkItem.DeveloperTaskId"] = "status", ["WorkItem.ReviewerTaskId"] = "status", ["WorkItem.DeveloperAgentId"] = "permission",
        ["WorkItem.ReviewerAgentId"] = "permission", ["WorkItem.TeamId"] = "permission", ["WorkItem.ProjectId"] = "dependency",
        ["WorkItem.DeveloperWorkspaceId"] = "permission", ["WorkItem.ReviewerWorkspaceId"] = "permission",
        ["WorkItem.CreatedAt"] = "status", ["WorkItem.UpdatedAt"] = "status",
        ["DevelopmentNode.NodeType"] = "dependency", ["DevelopmentNode.ParentNodeId"] = "dependency", ["DevelopmentNode.Deferred"] = "status",
        ["DevelopmentNode.ProjectId"] = "dependency", ["DevelopmentNode.CreatedAt"] = "dependency", ["DevelopmentNode.UpdatedAt"] = "dependency",
        ["NodeDependency.PredecessorNodeId"] = "dependency", ["NodeDependency.SuccessorNodeId"] = "dependency",
        ["NodeDependency.DependencyType"] = "dependency", ["NodeDependency.ProjectId"] = "dependency", ["NodeDependency.CreatedAt"] = "dependency",
        ["Blocker.Status"] = "status", ["Blocker.Severity"] = "status", ["Blocker.Category"] = "status", ["Blocker.ResolvedAt"] = "status",
        ["Blocker.NodeId"] = "dependency", ["Blocker.ProjectId"] = "dependency", ["Blocker.CreatedAt"] = "status",
        ["Approvals.Status"] = "approval", ["Approvals.ExpiresAt"] = "approval", ["Approvals.DecidedAt"] = "approval",
        ["Approvals.DecidedBy"] = "approval", ["Approvals.ArgsHash"] = "approval", ["Approvals.TaskId"] = "approval", ["Approvals.CreatedAt"] = "approval",
        ["AccessToken.Hash"] = "token", ["AccessToken.ScopesJson"] = "token, permission", ["AccessToken.ExpiresAt"] = "token",
        ["AccessToken.RevokedAt"] = "token", ["AccessToken.CreatedAt"] = "token", ["AccessToken.LastUsedAt"] = "token",
        ["Agents.Role"] = "permission", ["Agents.GrantsJson"] = "permission", ["Agents.CreatedAt"] = "permission",
        ["McpServer.Status"] = "permission", ["McpServer.ManifestSha"] = "permission", ["McpServer.ImageId"] = "permission",
        ["McpServer.ApprovedAt"] = "permission", ["McpServer.Transport"] = "permission", ["McpServer.CreatedAt"] = "permission",
        ["McpServer.CommandJson"] = "permission", ["McpServer.EnvJson"] = "permission",
        ["McpToolPin.Risk"] = "permission", ["McpToolPin.AutoAllow"] = "permission", ["McpToolPin.ServerId"] = "permission",
        ["McpToolPin.SchemaJson"] = "permission",
        ["PublishedAgent.Enabled"] = "permission", ["PublishedAgent.AgentId"] = "permission", ["PublishedAgent.CreatedAt"] = "permission",
        ["PublishedAgent.UpdatedAt"] = "permission",
        ["Evidence.Kind"] = "status", ["Evidence.Hash"] = "status", ["Evidence.PrevHash"] = "status", ["Evidence.DataJson"] = "status",
        ["Evidence.At"] = "status", ["Evidence.TaskId"] = "status",
        ["Tasks.Status"] = "status", ["Tasks.Kind"] = "permission", ["Tasks.WriteRootsJson"] = "permission", ["Tasks.WorkItemId"] = "status",
        ["Tasks.AgentId"] = "permission", ["Tasks.SessionId"] = "status", ["Approvals.ArgsJson"] = "approval", ["Tasks.WorkspaceId"] = "permission", ["Tasks.CreatedAt"] = "status", ["Tasks.StartedAt"] = "status",
        ["Tasks.FinishedAt"] = "status",
    };

    private static bool NeedsRole(IProperty p)
    {
        var t = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;
        var n = p.GetColumnName();
        return t.IsEnum || t == typeof(bool) || t == typeof(DateTime) || n.EndsWith("Json") || n.EndsWith("Id") && n != "Id" || n.EndsWith("Sha") || n.EndsWith("Hash");
    }

    private static TestHost Host() => new(null, s => s.AddAutonomixDeveloper(), DeveloperServices.Assembly);

    [Fact]
    public async Task Every_deciding_column_has_a_role()
    {
        using var h = Host();
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        var missing = db.Model.GetEntityTypes().Where(e => Deciding.Contains(e.GetTableName()!)).SelectMany(e => e.GetProperties().Select(p => (e, p)))
            .Where(x => NeedsRole(x.p) && !Roles.ContainsKey(x.e.GetTableName() + "." + x.p.GetColumnName()))
            .Select(x => x.e.GetTableName() + "." + x.p.GetColumnName()).ToList();
        Assert.True(missing.Count == 0, "give these columns a role in BlobInventoryTests.Roles (or take the table out of Deciding): " + string.Join(", ", missing));
        var unknown = Roles.Keys.Where(k => !db.Model.GetEntityTypes().Any(e => e.GetProperties().Any(p => k == e.GetTableName() + "." + p.GetColumnName()))).ToList();
        Assert.True(unknown.Count == 0, "roles for columns that no longer exist: " + string.Join(", ", unknown));
    }

    private sealed record Row(string Table, string Column, string Clr, string Stored, string Role, string BlobGives, bool Safe);

    private static string Dummy(IProperty p)
    {
        var t = Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType;
        var ct = (p.GetColumnType() ?? "TEXT").ToUpperInvariant();
        if (t == typeof(DateTime)) return "'2026-12-17 00:00:00'";
        if (t == typeof(Guid)) return "'6f9619ff-8b86-d011-b42d-00c04fc964ff'";
        if (ct.Contains("INT")) return "1";
        if (ct.Contains("REAL") || ct.Contains("FLOA") || ct.Contains("DOUB")) return "1.5";
        return "'x'";
    }

    private static async Task<(string Gives, bool Safe)> ProbeAsync<E, T>(AutonomixDb db, IProperty p) where E : class
    {
        try
        {
            var v = await db.Set<E>().AsNoTracking().Select(e => EF.Property<T>(e, p.Name)).FirstAsync();
            if (v is string s && s == BlobGuardInterceptor.Value) return ("text `\\u0001blob` (matches no stored name)", true);
            var strict = p.PropertyInfo?.GetCustomAttribute<StrictTextAttribute>();
            if (strict != null && Equals(v, strict.Fallback)) return ($"fallback `{strict.Fallback}`", true);
            if (v is byte[]) return ("bytes", true);
            return ($"**usable value `{v}`**", false);
        }
        catch (Exception e)
        {
            var inner = e; while (inner.InnerException != null && inner is not InvalidCastException) inner = inner.InnerException;
            return ($"row unreadable (`{inner.GetType().Name}`)", true);   // any exception: no usable value came out
        }
    }

    private static async Task<List<Row>> ProbeAllAsync()
    {
        using var h = Host();
        await using var db = await h.Get<IDbContextFactory<AutonomixDb>>().CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
        var rows = new List<Row>();
        var probe = typeof(BlobInventoryTests).GetMethod(nameof(ProbeAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var et in db.Model.GetEntityTypes().OrderBy(e => e.GetTableName()))
        {
            var table = et.GetTableName()!;
            var props = et.GetProperties().ToList();
            await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\"");
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync($"INSERT INTO \"{table}\" ({string.Join(",", props.Select(p => $"\"{p.GetColumnName()}\""))}) VALUES ({string.Join(",", props.Select(Dummy))})");
            foreach (var p in props)
            {
                var col = p.GetColumnName();
                try { await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"{col}\" = CAST(\"{col}\" AS BLOB)"); }
                catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 20)
                {
                    rows.Add(new Row(table, col, p.ClrType.Name, p.GetColumnType() ?? "INTEGER", Roles.GetValueOrDefault(table + "." + col, ""), "cannot be stored (an integer primary key is the row id)", true));
                    continue;
                }
                var stored = (await db.Database.SqlQueryRaw<string>($"SELECT typeof(\"{col}\") AS \"Value\" FROM \"{table}\"").ToListAsync()).Single();
                Assert.Equal("blob", stored);
                var gives = await (Task<(string, bool)>)probe.MakeGenericMethod(et.ClrType, p.ClrType).Invoke(null, [db, p])!;
                Roles.TryGetValue(table + "." + col, out var role);
                var clr = (Nullable.GetUnderlyingType(p.ClrType) is { } u ? u.Name + "?" : p.ClrType.Name);
                rows.Add(new Row(table, col, clr, p.GetColumnType() ?? "TEXT", role ?? "", gives.Item1, gives.Item2));
                await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"{col}\" = {Dummy(p)}");
            }
#pragma warning restore EF1002
            await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\"");
        }
        return rows;
    }

    [Fact]
    public async Task A_blob_in_any_column_of_the_model_never_reads_as_a_usable_value()
    {
        var rows = await ProbeAllAsync();
        Assert.True(rows.Count > 200);
        var bad = rows.Where(r => !r.Safe).Select(r => $"{r.Table}.{r.Column}: {r.BlobGives}").ToList();
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    private const string Start = "<!-- inventory:start (generated by BlobInventoryTests) -->", End = "<!-- inventory:end -->";

    private static string DocPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Autonomix.slnx"))) dir = dir.Parent;
        return Path.Combine(dir!.FullName, "docs", "20-M1-INTEGRITY-REPORT.md");
    }

    private static readonly Dictionary<string, string> ReadPath = new()
    {
        ["GrantsJson"] = "EF string, then `JsonSerializer` in `AgentProfile.GetGrants`: the marker text is not JSON, so the read throws and no tool is granted",
        ["ScopesJson"] = "EF string, then `JsonSerializer` in `AccessToken.GetScopes`: the marker text is not JSON, so the read throws and the token authorises nothing",
        ["VerificationJson"] = "EF string, then `JsonSerializer` in the review start: not JSON, so the review is refused",
        ["ReviewsJson"] = "EF string, then `WorkItem.GetReviews`: not JSON, so the item cannot become ready",
        ["ReviewerChainJson"] = "EF string, then `WorkItem.GetReviewerChain`: not JSON, so the chain cannot be resolved",
        ["WriteRootsJson"] = "EF string, then `GetWriteRoots`: not JSON, so no folder is writable",
    };

    private static string Table(List<Row> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Entity (table) | Column | Type | Stored as | Decides | Read path | A BLOB gives |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var r in rows.Where(r => r.Role != "").OrderBy(r => r.Table).ThenBy(r => r.Column))
            sb.AppendLine($"| {r.Table} | {r.Column} | {r.Clr} | {r.Stored} | {r.Role} | {(ReadPath.TryGetValue(r.Column, out var rp) ? rp : "EF")} | {r.BlobGives} |");
        return sb.ToString().TrimEnd();
    }

    [Fact]
    public async Task The_inventory_in_the_report_is_the_one_generated_from_the_model()
    {
        var generated = Table(await ProbeAllAsync());
        var path = DocPath();
        var doc = File.ReadAllText(path);
        var block = $"{Start}\n{generated}\n{End}";
        if (Environment.GetEnvironmentVariable("AUTONOMIX_WRITE_INVENTORY") == "1")
        {
            var a = doc.IndexOf(Start, StringComparison.Ordinal);
            var b = doc.IndexOf(End, StringComparison.Ordinal);
            Assert.True(a >= 0 && b > a, "docs/20 needs the inventory markers");
            File.WriteAllText(path, doc[..a] + block + doc[(b + End.Length)..]);
            return;
        }
        var i = doc.IndexOf(Start, StringComparison.Ordinal);
        var j = doc.IndexOf(End, StringComparison.Ordinal);
        Assert.True(i >= 0 && j > i, "docs/20 has no inventory block");
        Assert.True(doc[i..(j + End.Length)] == block, "the inventory in docs/20 is out of date: run AUTONOMIX_WRITE_INVENTORY=1 dotnet test --filter BlobInventoryTests");
    }

    // ---------- direct reads outside EF ----------

    /// <summary>Every source file that reads the database by hand. A new one must be added to the table in docs/20 and here.</summary>
    private static readonly string[] DirectReaders =
    [
        "Autonomix.Platform/Backup/BackupCheck.cs",
        "Autonomix.Platform/Evidence/CheckpointBaseline.cs", "Autonomix.Platform/Evidence/EvidenceService.cs", "Autonomix.Platform/Evidence/EvidenceTailBaseline.cs",
        "Autonomix.Platform/Persistence/SchemaVersion.cs",
    ];

    [Fact]
    public void Every_direct_database_read_is_in_the_documented_list()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Autonomix.slnx"))) dir = dir.Parent;
        var src = Path.Combine(dir!.FullName, "src");
        var found = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("/obj/") && !f.Contains("/bin/"))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"ExecuteReader|ExecuteScalar|SqlQuery(Raw)?<|\.FromSql"))
            .Select(f => Path.GetRelativePath(src, f).Replace('\\', '/')).OrderBy(x => x).ToList();
        Assert.Equal(DirectReaders.OrderBy(x => x), found);
        var doc = File.ReadAllText(DocPath());
        foreach (var f in DirectReaders) Assert.Contains(f, doc);
    }
}
