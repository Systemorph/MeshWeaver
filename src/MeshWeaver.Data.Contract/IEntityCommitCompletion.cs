namespace MeshWeaver.Mesh;

/// <summary>
/// Brings the DERIVED parts of an entity in line with what a write changed, at the owner's COMMIT
/// point: after the merge, before the <see cref="IEntityCommitGuard"/>s judge the result, inside the
/// turn that applies it. A writer that changes a source and does not know what was derived from it
/// (any merge patch) then cannot leave a derived value of the former source behind
/// (Systemorph/MeshWeaver#10529: a page's stored rendering).
///
/// <para><b>Contract.</b> Synchronous and pure, like a guard: it runs on the commit turn. It is asked
/// only for a change that is about to commit, never for an unchanged entity, so it cannot cause a
/// write of its own. Return <c>after</c> itself when there is nothing to do, which must be cheap.</para>
/// </summary>
public interface IEntityCommitCompletion
{
    /// <summary>The entity to commit: <paramref name="after"/>, or a copy of it with its derived parts settled.</summary>
    /// <param name="collection">The collection being committed to (e.g. <c>MeshNode</c>).</param>
    /// <param name="before">The entity the owner holds now.</param>
    /// <param name="after">The entity as the write left it.</param>
    /// <returns>The entity to commit, of the same type as <paramref name="after"/>.</returns>
    object Complete(string collection, object before, object after);
}

/// <summary>The ONE place the <see cref="IEntityCommitCompletion"/>s are asked; every commit turn calls it
/// directly before <see cref="EntityCommitGuards.FirstRefusal"/>.</summary>
public static class EntityCommitCompletions
{
    /// <summary><paramref name="after"/> as every completion leaves it.</summary>
    /// <param name="completions">The completions registered for the committing hub.</param>
    /// <param name="collection">The collection being committed to (e.g. <c>MeshNode</c>).</param>
    /// <param name="before">The entity the owner holds now, or null when it holds none: a create is kept as sent.</param>
    /// <param name="after">The entity as the write left it.</param>
    /// <returns>The entity to commit.</returns>
    public static object Complete(this IEnumerable<IEntityCommitCompletion> completions, string collection,
        object? before, object after)
        => before is null
            ? after
            : completions.Aggregate(after, (entity, completion) => completion.Complete(collection, before, entity));
}
