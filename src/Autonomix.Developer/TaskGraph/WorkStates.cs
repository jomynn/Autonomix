namespace Autonomix.Developer.TaskGraph;

public static class WorkStates
{
    /// <summary>
    /// The work state a work item stands for. <paramref name="completed"/> is the confirmed merge, which the persistence work package stores.
    /// <para>
    /// This assumes the Owner's decision belongs to the run the item is showing. The work item service does not guarantee that yet: nothing
    /// clears <see cref="WorkItem.OwnerDecision"/> when a new run or review starts, so after a rerun an earlier rejection can hide the item
    /// and an earlier acceptance can show as <see cref="WorkState.AwaitingMerge"/>. That must be fixed before this mapping is wired in.
    /// </para>
    /// A run that is under way counts as such whatever was decided before.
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
