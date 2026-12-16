namespace Autonomix.Developer.TaskGraph;

public static class WorkStates
{
    /// <summary>
    /// A closed work item no longer occupies its task: it is completed or rejected. A run still under way for a rejected item changes
    /// nothing in the graph. A task has at most one work item that is not closed.
    /// </summary>
    public static bool IsClosed(WorkItem item) => item.CompletedAt != null || item.OwnerDecision == "rejected";

    /// <summary>
    /// The work state a work item stands for. <paramref name="completed"/> is the confirmed merge. A run that is under way counts as such
    /// whatever was decided before.
    /// </summary>
    public static WorkState Of(WorkItem item, bool completed) => completed ? WorkState.Completed : item.Status switch
    {
        WorkItemStatus.Developing => WorkState.InProgress,
        WorkItemStatus.Verifying or WorkItemStatus.Reviewing => WorkState.Verifying,
        _ when item.OwnerDecision == "rejected" => WorkState.None,
        WorkItemStatus.Created => WorkState.None,
        WorkItemStatus.ReadyForOwner => item.OwnerDecision == "accepted" ? WorkState.AwaitingMerge : WorkState.AwaitingOwner,
        WorkItemStatus.NeedsWork or WorkItemStatus.Failed => WorkState.Failed,
        _ => throw new TaskGraphException($"unknown work item status {item.Status}"),
    };
}
