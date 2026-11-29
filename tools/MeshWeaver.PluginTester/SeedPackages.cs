using System.Collections.Immutable;
using System.Text;
using MeshWeaver.GitSync;
using MeshWeaver.Plugin.Packaging;
using MeshWeaver.PluginCatalog;

namespace MeshWeaver.PluginTester;

/// <summary>
/// Materializes the UPSTREAM packages a bake seed carries into the gate's repo snapshot, so the
/// gate INSTALLS its dependencies instead of expecting the repo to carry their source.
///
/// <para>🚨 <b>Why stamping assemblies alone was not an install.</b> A seed's bytes "only stamp
/// nodes that already exist" (<see cref="BundleReader.Manifest.Content"/>): without the upstream's
/// NODE DEFINITIONS in the mesh, its NodeTypes never register, and every satellite module typed by
/// them dies at install. Measured 2026-08-27 on the first run that ever reached this point
/// (Reinsurance run 33092019158): <c>Install of 'RiskTransfer' failed: NodeType(s) not registered:
/// Edu/Lesson, Edu/Exercise, Edu/Page, Edu/CourseInvite, Edu/Quiz</c> — the Edu bundle sat in the
/// seed with its assemblies adopted and its nodes nowhere. MeshWeaver#2478 put the definitions in
/// the bundle precisely so a consumer can reconstruct the package; this is that consumer.</para>
///
/// <para>The discriminator between "mine" and "upstream" is the repo itself: a bundle whose package
/// id already has a top-level folder in the snapshot is the repo's OWN module (its bundle sits in
/// the same seed directory because the gate seeds its own bake too) and is left alone — the gate
/// judges the repo's tree, never a bundle's copy of it. Everything else came from an upstream
/// publication and is materialized for INSTALL: its types register from the seed's node
/// definitions, its assemblies adopt from the seed's bytes (no recompile), and
/// <see cref="PluginGateRunner"/> excludes it from gating and from
/// <see cref="BakeOutput"/> persistence — consumed, never re-emitted and never judged here.</para>
/// </summary>
public static class SeedPackages
{
    /// <summary>The merged snapshot plus which package ids arrived from the seed.</summary>
    public sealed record Materialized(RepoSnapshot Snapshot, ImmutableHashSet<string> UpstreamIds);

    /// <summary>
    /// Merges the seed's upstream package trees into <paramref name="repo"/>. Pure over its
    /// inputs apart from reading the seed's bundle files; a null seed returns the snapshot
    /// unchanged with an empty upstream set.
    /// </summary>
    public static Materialized Materialize(RepoSnapshot repo, BakeSeed? seed, TextWriter output)
    {
        var none = ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal);
        if (seed is null)
            return new Materialized(repo, none);

        var present = repo.Files
            .Select(f => f.Path.IndexOf('/') is > 0 and var i ? f.Path[..i] : null)
            .Where(id => id is not null)
            .Select(id => id!)
            .ToImmutableHashSet(StringComparer.Ordinal);

        var added = new List<RepoFile>();
        var upstream = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var bundle in seed.Bundles)
        {
            BundleReader.Manifest? manifest;
            IReadOnlyList<BundleReader.ContentFile> files;
            try
            {
                (manifest, files) = BundleReader.ReadContent(File.ReadAllBytes(bundle));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                // BakeSeed.Read already proved every bundle's manifest readable; a content read
                // failing here is a torn file, and installing half a package would be worse than
                // naming the miss. The install of whatever depends on it then fails LOUDLY.
                output.WriteLine(
                    $"::warning::{Path.GetFileName(bundle)}: content unreadable "
                    + $"({ex.GetType().Name}: {ex.Message}) — its package will not be installed");
                continue;
            }
            var id = manifest?.Plugin;
            if (string.IsNullOrWhiteSpace(id))
                continue;
            if (present.Contains(id))
                continue; // the repo's own module — under gate from its tree, never from a bundle
            if (files.Count == 0)
            {
                output.WriteLine(
                    $"::warning::{Path.GetFileName(bundle)} carries no node definitions "
                    + "(assemblies-only bundle, pre MeshWeaver#2478) — "
                    + $"'{id}' cannot be installed from it");
                continue;
            }
            foreach (var file in files)
                added.Add(Decode($"{id}/{file.RelativePath}", file.Bytes));
            upstream.Add(id);
        }

        var ids = upstream.ToImmutable();
        if (ids.Count == 0)
            return new Materialized(repo, ids);

        output.WriteLine(
            $"seed: materialized {ids.Count} upstream package(s) to INSTALL (never rebuild): "
            + string.Join(", ", ids.OrderBy(x => x, StringComparer.Ordinal)));
        var merged = repo with
        {
            Files = repo.Files
                .Concat(added)
                .OrderBy(f => f.Path, StringComparer.Ordinal)
                .ToImmutableList(),
        };
        return new Materialized(merged, ids);
    }

    /// <summary>
    /// The UPSTREAM packages this gate must install: those reachable from the repo's OWN packages
    /// over <see cref="LocalNodeRepo.DependencyMap"/> — the runtime's one reader of the three edge
    /// kinds (<c>requires</c>, source/tests queries, nodeType-by-path). Pure.
    ///
    /// <para>🚨 <b>Why not every bundle of the seed.</b> An upstream publication carries every package
    /// its repo publishes, and each one was installed — sequentially — although nothing here
    /// depends on most of them. Measured 2026-11-29 on MeshWeaver.Reinsurance PR run 46170599971: a
    /// shard whose own mount was 6 packages installed <b>51</b> upstream packages (AppleMusic,
    /// Games, ThreeBody, TvHome, …) for 87 s of its 122 s mesh time, while the runtime closure of all
    /// 16 Reinsurance packages reaches 10 of those 51. That cost grew with every package the
    /// UPSTREAM added — a satellite's gate time followed another repo's size, not its own change.</para>
    ///
    /// <para>Nothing loses a verdict: an upstream package is installed, never gated, here (see
    /// <see cref="PluginGateRunner"/>). A package of this repo that needs an upstream it reaches by
    /// no edge fails its install or render LOUDLY ("NodeType(s) not registered") — an undeclared
    /// dependency named, never a silent pass.</para>
    /// </summary>
    /// <param name="packages">Every discovered package of the merged snapshot.</param>
    /// <param name="snapshot">The merged snapshot they were discovered in.</param>
    /// <param name="upstreamIds">The ids <see cref="Materialize"/> added from the seed.</param>
    public static ImmutableHashSet<string> NeededUpstream(
        IReadOnlyList<PackageManifest> packages, RepoSnapshot snapshot,
        ImmutableHashSet<string> upstreamIds)
    {
        if (upstreamIds.Count == 0)
            return upstreamIds;
        var edges = LocalNodeRepo.DependencyMap(packages, snapshot);
        var reached = new HashSet<string>(StringComparer.Ordinal);
        var frontier = new Stack<string>(
            packages.Select(p => p.Id).Where(id => !upstreamIds.Contains(id)));
        while (frontier.Count > 0)
        {
            if (!edges.TryGetValue(frontier.Pop(), out var direct))
                continue;
            foreach (var dependency in direct)
                if (reached.Add(dependency))
                    frontier.Push(dependency);
        }
        return upstreamIds.Where(reached.Contains).ToImmutableHashSet(StringComparer.Ordinal);
    }

    // The SAME strict UTF-8 classification LocalNodeRepo applies to the repo's own files — which
    // files are text must not fork between the two ways a package reaches the gate.
    private static RepoFile Decode(string path, byte[] bytes) =>
        LocalNodeRepo.TryDecodeUtf8(bytes, out var text)
            ? new RepoFile(path, text)
            : new RepoFile(path, string.Empty, bytes);
}
