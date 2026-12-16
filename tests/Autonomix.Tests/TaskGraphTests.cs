using Autonomix.Developer;
using Autonomix.Developer.TaskGraph;
using Autonomix.Platform.Persistence;

namespace Autonomix.Tests;

public class TaskGraphTests
{
    private const string P = "p1";

    /// <summary>A graph under construction; nodes are addressed by name.</summary>
    private sealed class Build
    {
        public readonly List<DevelopmentNode> Nodes = [];
        public readonly List<NodeDependency> Links = [];
        public readonly List<Blocker> Blockers = [];
        public readonly Dictionary<string, WorkState> Work = [];

        public Build Add(string name, NodeType type, string? parent = null, bool deferred = false)
        {
            Nodes.Add(new DevelopmentNode { Id = name, ProjectId = P, Name = name, NodeType = type, ParentNodeId = parent, Deferred = deferred });
            return this;
        }
        public Build Module(string name) => Add(name, NodeType.Module);
        public Build Feature(string name, string? parent = null, bool deferred = false) => Add(name, NodeType.Feature, parent, deferred);
        public Build Task(string name, string? parent = null, bool deferred = false) => Add(name, NodeType.Task, parent, deferred);
        public Build After(string successor, string predecessor)
        {
            Links.Add(new NodeDependency { ProjectId = P, PredecessorNodeId = predecessor, SuccessorNodeId = successor });
            return this;
        }
        public Build Block(string node, BlockerStatus status = BlockerStatus.Open)
        {
            Blockers.Add(new Blocker { Id = "b-" + node, ProjectId = P, NodeId = node, Status = status });
            return this;
        }
        public Build Set(string task, WorkState state) { Work[task] = state; return this; }
        public Build Done(params string[] tasks) { foreach (var t in tasks) Work[t] = WorkState.Completed; return this; }
        public Graph Graph() => new(P, Nodes, Links, Blockers, Work);
        public NodeStatus Status(string node) => Graph().State(node).Status;
    }

    private static void Refused(Action change, string part) => Assert.Contains(part, Assert.Throws<TaskGraphException>(change).Message);

    private static DevelopmentNode New(string name, NodeType type, string? parent = null) =>
        new() { ProjectId = P, Name = name, NodeType = type, ParentNodeId = parent };

    // ---------- structure ----------

    [Fact]
    public void Levels_may_be_skipped_but_a_child_must_be_below_its_parent()
    {
        var g = new Build().Module("m").Feature("f", "m").Task("t", "f").Graph();
        g.CheckNewNode(New("direct task", NodeType.Task, "m"));
        g.CheckNewNode(New("top-level task", NodeType.Task));
        Refused(() => g.CheckNewNode(New("x", NodeType.Feature, "f")), "cannot be placed under");
        Refused(() => g.CheckNewNode(New("x", NodeType.Module, "f")), "cannot be placed under");
        Refused(() => g.CheckNewNode(New("x", NodeType.Task, "t")), "cannot have children");
        Refused(() => g.CheckNewNode(New("x", NodeType.Task, "nowhere")), "unknown node");
    }

    [Fact]
    public void Sibling_names_are_unique_ignoring_case_and_the_same_name_may_be_used_elsewhere()
    {
        var g = new Build().Module("Equipment").Feature("Registration", "Equipment").Module("Other").Graph();
        Refused(() => g.CheckNewNode(New(" registration ", NodeType.Feature, "Equipment")), "already exists");
        Refused(() => g.CheckNewNode(New("equipment", NodeType.Module)), "already exists");
        g.CheckNewNode(New("Registration", NodeType.Feature, "Other"));
        g.CheckRename("Registration", "REGISTRATION", "");   // itself does not count
        Refused(() => g.CheckRename("Other", "EQUIPMENT", ""), "already exists");
    }

    [Fact]
    public void Names_descriptions_and_project_are_checked()
    {
        var g = new Build().Module("m").Graph();
        Refused(() => g.CheckNewNode(New(" ", NodeType.Task)), "name must be");
        Refused(() => g.CheckNewNode(New(new string('n', Graph.MaxNameChars + 1), NodeType.Task)), "name must be");
        var tooLong = New("t", NodeType.Task);
        tooLong.Description = new string('d', Graph.MaxDescriptionChars + 1);
        Refused(() => g.CheckNewNode(tooLong), "description");
        var foreign = New("t", NodeType.Task);
        foreign.ProjectId = "p2";
        Refused(() => g.CheckNewNode(foreign), "another project");
    }

    [Fact]
    public void Broken_stored_data_is_refused_rather_than_guessed_at()
    {
        Refused(() => new Build().Task("t", "gone").Graph(), "parent that does not exist");
        Refused(() => new Build().Task("a").Feature("f", "a").Graph(), "not below its parent");
        Refused(() => new Build().Task("a").After("a", "gone").Graph(), "outside this project");
        Refused(() => new Graph("p2", new Build().Task("a").Nodes, [], []), "another project");
    }

    // ---------- dependencies ----------

    [Fact]
    public void Cycles_are_refused_including_through_the_hierarchy()
    {
        var g = new Build().Feature("f1").Task("a", "f1").Task("b", "f1").Feature("f2").Task("c", "f2").Task("d")
            .After("b", "a").After("c", "b").Graph();
        Refused(() => g.CheckNewDependency("a", "a"), "itself");
        Refused(() => g.CheckNewDependency("a", "b"), "already exists");
        Refused(() => g.CheckNewDependency("c", "a"), "cycle");         // a -> b -> c -> a
        Refused(() => g.CheckNewDependency("f1", "a"), "own parent or child");
        Refused(() => g.CheckNewDependency("a", "f1"), "own parent or child");
        Refused(() => g.CheckNewDependency("f2", "f1"), "cycle");       // f1 would wait for f2, whose task c already waits for f1's b
        g.CheckNewDependency("f1", "f2");
        g.CheckNewDependency("d", "a");
        g.CheckNewDependency("a", "d");
    }

    [Fact]
    public void A_cycle_is_found_through_an_empty_parent()
    {
        var g = new Build().Feature("empty").Task("t").After("t", "empty").Graph();
        Refused(() => g.CheckNewDependency("t", "empty"), "cycle");
    }

    [Fact]
    public void A_task_is_locked_until_its_prerequisite_is_done_and_merge_is_what_counts()
    {
        var b = new Build().Task("a").Task("b").After("b", "a");
        Assert.Equal(NodeStatus.Available, b.Status("a"));
        foreach (var s in new[] { WorkState.None, WorkState.InProgress, WorkState.Verifying, WorkState.AwaitingOwner, WorkState.AwaitingMerge, WorkState.Failed })
        {
            b.Set("a", s);
            Assert.Equal(NodeStatus.Locked, b.Status("b"));
            Assert.Equal(["a"], b.Graph().State("b").WaitingOn);
        }
        b.Done("a");
        Assert.Equal(NodeStatus.Done, b.Status("a"));
        Assert.Equal(NodeStatus.Available, b.Status("b"));
    }

    [Fact]
    public void A_dependency_on_a_parent_waits_for_all_its_tasks_and_one_on_a_parent_successor_applies_to_its_children()
    {
        var b = new Build().Feature("f1").Task("a", "f1").Task("b", "f1").Feature("f2").Task("c", "f2").After("f2", "f1").Done("a");
        Assert.Equal(NodeStatus.Locked, b.Status("f2"));
        Assert.Equal(NodeStatus.Locked, b.Status("c"));
        Assert.False(b.Graph().CanStart("c", out var why));
        Assert.Contains("waiting for: f1", why);
        b.Done("b");
        Assert.Equal(NodeStatus.Done, b.Status("f1"));
        Assert.Equal(NodeStatus.Available, b.Status("c"));
    }

    // ---------- parents ----------

    [Fact]
    public void A_parent_is_done_only_with_at_least_one_live_child_and_all_of_them_done()
    {
        var b = new Build().Feature("f").Task("a", "f").Task("later", "f", deferred: true).Feature("empty").Feature("all deferred")
            .Task("x", "all deferred", deferred: true);
        Assert.Equal(NodeStatus.Planned, b.Status("empty"));
        Assert.Equal(NodeStatus.Planned, b.Status("all deferred"));
        Assert.Equal(NodeStatus.Available, b.Status("f"));
        Assert.Equal(NodeStatus.Done, b.Done("a").Status("f"));
        Assert.Equal(NodeStatus.Deferred, b.Status("later"));
    }

    [Fact]
    public void A_parent_with_started_work_is_in_progress()
    {
        var b = new Build().Feature("f").Task("a", "f").Task("b", "f");
        Assert.Equal(NodeStatus.InProgress, b.Set("a", WorkState.Failed).Status("f"));
        Assert.Equal(NodeStatus.InProgress, b.Done("a").Status("f"));
    }

    [Fact]
    public void A_new_task_under_a_finished_feature_reopens_it_and_locks_only_unstarted_dependents()
    {
        var b = new Build().Feature("f").Task("a", "f").Task("waiting").Task("running").Task("finished")
            .After("waiting", "f").After("running", "f").After("finished", "f")
            .Done("a", "finished").Set("running", WorkState.InProgress);
        Assert.Equal(NodeStatus.Available, b.Status("waiting"));

        b.Graph().CheckNewNode(New("new", NodeType.Task, "f"));
        b.Task("new", "f");

        Assert.Equal(NodeStatus.Done, b.Status("a"));
        Assert.NotEqual(NodeStatus.Done, b.Status("f"));
        Assert.Equal(NodeStatus.Locked, b.Status("waiting"));
        Assert.Equal(NodeStatus.InProgress, b.Status("running"));
        Assert.Equal(NodeStatus.Done, b.Status("finished"));
    }

    [Fact]
    public void A_deferred_prerequisite_keeps_its_dependents_locked()
    {
        var b = new Build().Task("a", deferred: true).Task("b").After("b", "a").Done("a");
        Assert.Equal(NodeStatus.Deferred, b.Status("a"));
        Assert.Equal(NodeStatus.Locked, b.Status("b"));
    }

    // ---------- blockers ----------

    [Fact]
    public void A_blocker_applies_to_the_node_and_what_is_under_it_and_leaves_other_branches_alone()
    {
        var b = new Build().Module("m").Feature("f", "m").Task("a", "f").Task("b", "f").Task("sibling", "m")
            .Task("downstream").After("downstream", "f").Task("unrelated").Done("b").Block("f");
        Assert.Equal(NodeStatus.Blocked, b.Status("f"));
        Assert.Equal(NodeStatus.Blocked, b.Status("a"));
        Assert.Equal(NodeStatus.Done, b.Status("b"));             // finished under a blocked parent stays finished
        Assert.Equal(NodeStatus.Locked, b.Status("downstream"));  // waiting, not blocked
        Assert.Equal(NodeStatus.Available, b.Status("sibling"));  // a parent is not blocked because one child is
        Assert.Equal(NodeStatus.InProgress, b.Status("m"));      // not Blocked; it has finished work under it
        Assert.Equal(NodeStatus.Available, b.Status("unrelated"));
        Assert.Equal(["b-f"], b.Graph().State("a").BlockerIds);
        Assert.False(b.Graph().CanStart("a", out var why));
        Assert.Contains("blocker", why);
    }

    [Fact]
    public void A_blocker_on_finished_work_holds_it_back_and_locks_what_has_not_started()
    {
        var b = new Build().Task("a").Task("b").After("b", "a").Done("a").Block("a");
        Assert.Equal(NodeStatus.Blocked, b.Status("a"));
        Assert.Equal(NodeStatus.Locked, b.Status("b"));
        var resolved = new Build().Task("a").Task("b").After("b", "a").Done("a").Block("a", BlockerStatus.Resolved);
        Assert.Equal(NodeStatus.Done, resolved.Status("a"));
        Assert.Equal(NodeStatus.Available, resolved.Status("b"));
    }

    [Fact]
    public void Impact_lists_the_node_its_children_and_everything_waiting_through_dependencies()
    {
        var b = new Build().Module("m").Feature("f", "m").Task("a", "f").Task("done", "f")
            .Task("waits for m").After("waits for m", "m")
            .Feature("g").Task("c", "g").After("g", "waits for m")
            .Task("unrelated").Done("done");
        var impact = b.Graph().ImpactOf("f");
        Assert.Equal(["a", "f"], impact.Direct.Order());
        Assert.Equal(["c", "g", "waits for m"], impact.Downstream.Order());
    }

    // ---------- precedence ----------

    [Fact]
    public void Deferring_a_parent_defers_everything_under_it()
    {
        var b = new Build().Module("m").Feature("f", "m", deferred: true).Task("t", "f");
        Assert.Equal(NodeStatus.Deferred, b.Status("t"));
        Assert.False(b.Graph().CanStart("t", out var why));
        Assert.Contains("deferred", why);
        Assert.Equal(NodeStatus.Planned, b.Status("m"));
    }

    [Fact]
    public void A_blocked_parent_shows_over_the_work_under_way_beneath_it()
    {
        var b = new Build().Feature("f").Task("t", "f").Set("t", WorkState.InProgress).Block("f");
        Assert.Equal(NodeStatus.Blocked, b.Status("t"));
    }

    [Fact]
    public void A_locked_parent_shows_locked_even_when_work_under_it_has_started()
    {
        var b = new Build().Task("first").Feature("f").Task("t", "f").After("f", "first").Set("t", WorkState.InProgress);
        Assert.Equal(NodeStatus.Locked, b.Status("f"));
        Assert.Equal(NodeStatus.InProgress, b.Status("t"));
    }

    // ---------- work items ----------

    [Theory]
    [InlineData(WorkItemStatus.Created, null, WorkState.None)]
    [InlineData(WorkItemStatus.Developing, null, WorkState.InProgress)]
    [InlineData(WorkItemStatus.Verifying, null, WorkState.Verifying)]
    [InlineData(WorkItemStatus.Reviewing, null, WorkState.Verifying)]
    [InlineData(WorkItemStatus.ReadyForOwner, null, WorkState.AwaitingOwner)]
    [InlineData(WorkItemStatus.ReadyForOwner, "accepted", WorkState.AwaitingMerge)]
    [InlineData(WorkItemStatus.NeedsWork, null, WorkState.Failed)]
    [InlineData(WorkItemStatus.Failed, null, WorkState.Failed)]
    [InlineData(WorkItemStatus.NeedsWork, "rejected", WorkState.None)]
    [InlineData(WorkItemStatus.ReadyForOwner, "rejected", WorkState.None)]
    [InlineData(WorkItemStatus.Developing, "rejected", WorkState.InProgress)]   // a new run keeps the old decision
    [InlineData(WorkItemStatus.NeedsWork, "accepted", WorkState.Failed)]        // acceptance of an earlier diff
    [InlineData(WorkItemStatus.Verifying, "rejected", WorkState.Verifying)]
    [InlineData(WorkItemStatus.Reviewing, "accepted", WorkState.Verifying)]
    public void Work_item_status_and_decision_map_to_a_work_state(WorkItemStatus status, string? decision, WorkState expected)
    {
        var item = new WorkItem { Status = status, OwnerDecision = decision };
        Assert.Equal(expected, WorkStates.Of(item, completed: false));
        Assert.Equal(WorkState.Completed, WorkStates.Of(item, completed: true));
    }

    // ---------- whole graph ----------

    /// <summary>
    /// Random trees with random links: whatever the checks accept can always be worked through to the end. If cycle detection missed a
    /// loop through the hierarchy, some task would stay locked for ever.
    /// </summary>
    [Fact]
    public void Any_graph_the_checks_accept_can_be_finished()
    {
        var accepted = 0;
        var refused = 0;
        for (var seed = 0; seed < 300; seed++)
        {
            var rnd = new Random(seed);
            var b = new Build();
            for (var m = 0; m < 3; m++)
            {
                b.Module($"m{m}");
                for (var f = 0; f < 2; f++)
                {
                    b.Feature($"f{m}{f}", $"m{m}");
                    for (var t = 0; t <= rnd.Next(2); t++) b.Task($"t{m}{f}{t}", $"f{m}{f}");
                }
            }
            for (var i = 0; i < 25; i++)
            {
                var from = b.Nodes[rnd.Next(b.Nodes.Count)].Id;
                var to = b.Nodes[rnd.Next(b.Nodes.Count)].Id;
                try { b.Graph().CheckNewDependency(from, to); b.After(to, from); accepted++; }
                catch (TaskGraphException) { refused++; }
            }

            var tasks = b.Nodes.Where(n => n.NodeType == NodeType.Task).Select(n => n.Id).ToList();
            while (tasks.Where(t => b.Status(t) == NodeStatus.Available).ToList() is { Count: > 0 } ready) b.Done(ready.ToArray());
            Assert.True(tasks.All(t => b.Status(t) == NodeStatus.Done), $"seed {seed} left tasks locked");
        }
        Assert.True(accepted > 1000 && refused > 1000, $"the sample is too one-sided: {accepted} accepted, {refused} refused");
    }

    [Fact]
    public void Graph_classes_are_not_yet_database_entities()
    {
        // Persistence is a separate, separately approved work package: an IEntity here would create a table at the next start.
        Type[] models = [typeof(DevelopmentNode), typeof(NodeDependency), typeof(Blocker), typeof(BlockerEvidence)];
        Assert.DoesNotContain(models, t => typeof(IEntity).IsAssignableFrom(t));
    }
}
